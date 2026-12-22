using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Core.Graphics;
using Weft.Core.Logging;
using Weft.Core.Numerics;
using Weft.Graphics;
using Weft.Graphics.Shaders;
using Weft.Rendering.Graph;
using Weft.Rendering.Shaders;

namespace Weft.Rendering;

/// <summary>
/// Global illumination's share of <see cref="SceneRenderer"/> (Docs/engine/graphics/gi.md): the volumes' atlases that live between frames, the plan of what a frame updates, and the passes that trace the probes' rays,
/// blend them into the atlases and copy the atlases' borders.
/// </summary>
public sealed unsafe partial class SceneRenderer
{
    private sealed record GiPipelines(Pipeline Trace, Pipeline BlendIrradiance, Pipeline BlendDistance, Pipeline BordersIrradiance, Pipeline BordersDistance);

    private static readonly string[] s_giModules = ["shaders://gi_trace.slang", "shaders://gi_blend.slang", "shaders://gi_borders.slang"];

    private ReloadablePipelines<GiPipelines>? _gi;
    private bool _giFailed;
    private readonly Dictionary<ulong, GiVolumeState> _giStates = [];
    private readonly List<int> _giSelected = [];
    private uint _giFrame;
    private GiStats _giStats;

    /// <summary>What global illumination did in the frame rendered last: the volumes that were active, their probes, what the frame traced, and the atlases' memory. All zero when it did not run.</summary>
    public GiStats GiStats => _giStats;

    /// <summary>For tests: the test that turns off the probes' visibility term (<see cref="GiFrameFlags.NoVisibility"/>).</summary>
    internal bool GiNoVisibility { get; set; }

    /// <summary>For tests: whether the last frame ran the global illumination passes.</summary>
    internal bool LastFrameUsedGi { get; private set; }

    /// <summary>For tests: the state of the volume an entity (or a scene's volume, numbered from 1) has, null when it has none.</summary>
    internal GiVolumeState? GiVolume(ulong key) => _giStates.GetValueOrDefault(key);

    /// <summary>What a frame does for one volume.</summary>
    private sealed class GiActive(GiVolumeState state, GpuGiVolume record, int rays)
    {
        public GiVolumeState State { get; } = state;

        public GpuGiVolume Record { get; set; } = record;

        /// <summary>Probes this frame updates, and the rays each traces.</summary>
        public int Probes => (int)Record.Update.Y;

        public int Rays { get; } = rays;

        /// <summary>Where this volume's rays begin in the frame's ray buffer.</summary>
        public int RayBase { get; set; }

        public ImageHandle IrradianceHandle { get; set; }

        public ImageHandle DistanceHandle { get; set; }
    }

    private sealed class GiFramePlan
    {
        public List<GiActive> Volumes { get; } = [];

        public int TotalRays { get; set; }

        public int TotalProbes { get; set; }

        public ulong RecordsAddress { get; set; }

        /// <summary>The device address of the frame's <see cref="GpuFrameData"/>, which the passes read the records through (set once the frame's data is written).</summary>
        public ulong FrameAddress { get; set; }
    }

    /// <summary>Makes the global illumination pipelines the first time a frame needs them; false (and one error in the log) when they do not build, and the frame has no probes.</summary>
    private bool EnsureGiPipelines()
    {
        if (_giFailed || !_device.SupportsRayQuery)
        {
            return false;
        }

        if (_gi is null)
        {
            try
            {
                _gi = new ReloadablePipelines<GiPipelines>(_shaders, "Global illumination pipelines", s_giModules, scope =>
                {
                    CompiledShader trace = _shaders.Load(s_giModules[0], backend: _device.ShaderBackend);
                    CompiledShader blend = _shaders.Load(s_giModules[1], backend: _device.ShaderBackend);
                    CompiledShader borders = _shaders.Load(s_giModules[2], backend: _device.ShaderBackend);
                    return new GiPipelines(
                        scope.Add(_device.CreateComputePipeline(trace.Code("giTrace"), "GI trace")),
                        scope.Add(_device.CreateComputePipeline(blend.Code("giBlendIrradiance"), "GI blend irradiance")),
                        scope.Add(_device.CreateComputePipeline(blend.Code("giBlendDistance"), "GI blend distance")),
                        scope.Add(_device.CreateComputePipeline(borders.Code("giBordersIrradiance"), "GI borders irradiance")),
                        scope.Add(_device.CreateComputePipeline(borders.Code("giBordersDistance"), "GI borders distance")));
                });
            }
            catch (Exception e) when (e is ShaderCompileException or InvalidOperationException)
            {
                _giFailed = true;
                Log.Error("Rendering", $"Global illumination: the probe shaders did not build, the ambient light is the environment's: {e.Message}");
                return false;
            }
        }

        return true;
    }

    /// <summary>Gives back the atlases of every volume (the frames in flight that read them are done when this frame is).</summary>
    private void ReleaseGi(Frame frame)
    {
        if (_giStates.Count == 0)
        {
            _giStats = default;
            return;
        }

        foreach (GiVolumeState state in _giStates.Values)
        {
            frame.Defer(state);
        }

        _giStates.Clear();
        _giStats = default;
    }

    /// <summary>
    /// Decides what the frame does for global illumination: which volumes are active (the nearest four), makes or remakes their atlases, shares the probe budget among them, and writes their records for the shaders (in the order they
    /// are layered in). A volume whose probes changed is made again and cleared; one that moved starts its sweep again.
    /// </summary>
    private GiFramePlan PlanGi(Frame frame, RenderSettings settings, Double3 camera)
    {
        GiMath.SelectActive(_gather.GiVolumes, camera, _giSelected);

        // What is not active any more goes (the atlas of a volume that is far away is not kept).
        List<ulong>? gone = null;
        foreach (ulong key in _giStates.Keys)
        {
            bool kept = false;
            foreach (int i in _giSelected)
            {
                kept |= _gather.GiVolumes[i].Key == key;
            }

            if (!kept)
            {
                (gone ??= []).Add(key);
            }
        }

        if (gone is not null)
        {
            foreach (ulong key in gone)
            {
                frame.Defer(_giStates[key]);
                _giStates.Remove(key);
            }
        }

        var plan = new GiFramePlan();
        var actives = new List<GiActive>(_giSelected.Count);
        int n = _giSelected.Count;
        Span<int> probes = stackalloc int[n];
        Span<int> cursors = stackalloc int[n];
        Span<int> first = stackalloc int[n];
        Span<int> count = stackalloc int[n];
        Span<bool> swept = stackalloc bool[n];
        var states = new GiVolumeState[n];
        for (int v = 0; v < n; v++)
        {
            GiVolumeSource source = _gather.GiVolumes[_giSelected[v]];
            GiGrid grid = GiMath.Resolve(source.Volume);
            if (!_giStates.TryGetValue(source.Key, out GiVolumeState? state) || state.Grid != grid)
            {
                if (state is not null)
                {
                    frame.Defer(state);
                }

                state = new GiVolumeState(_device, source.Key, grid, source.Position);
                _giStates[source.Key] = state;
                if (grid.Grown)
                {
                    Vector3 size = GiMath.Size(source.Volume);
                    Log.Warn("Rendering", $"Global illumination: a volume of {size.X:0.#} x {size.Y:0.#} x {size.Z:0.#} m with a probe every {GiMath.Spacing(source.Volume):0.##} m needs more than {GiMath.MaxProbesPerAxis} probes along an axis or {GiMath.MaxProbes} in all: the spacing is {grid.Spacing:0.##} m ({grid.CountX} x {grid.CountY} x {grid.CountZ} probes).");
                }
            }
            else if (Vector3.DistanceSquared((Vector3)(source.Position - state.Center), Vector3.Zero) > 1e-6f)
            {
                // A volume that moved has the old light in its probes at the wrong place: they are updated again from nothing.
                state.Center = source.Position;
                state.Restart();
            }

            states[v] = state;
            probes[v] = grid.Probes;
            cursors[v] = state.Cursor;
        }

        GiMath.PlanUpdates(probes, settings.GiProbesPerFrame, cursors, first, count, swept);
        for (int v = 0; v < n; v++)
        {
            GiVolumeSource source = _gather.GiVolumes[_giSelected[v]];
            GiVolumeState state = states[v];
            GiGrid grid = state.Grid;
            Vector3 extent = grid.Extent;
            float spacing = grid.Spacing;
            int rays = GiMath.Rays(source.Volume);
            var record = new GpuGiVolume
            {
                Origin = new Vector4((Vector3)(source.Position - camera) - (extent * 0.5f), spacing),
                Counts = new UInt4((uint)grid.CountX, (uint)grid.CountY, (uint)grid.CountZ, state.TilesAcross),
                Params = new Vector4(GiMath.Bias(source.Volume.NormalBias) * spacing, GiMath.Bias(source.Volume.ViewBias) * spacing, GiMath.Hysteresis(source.Volume), GiMath.MaxDistanceSpacings * spacing),
                Irradiance = new UInt4(state.IrradianceSampled, state.IrradianceStorage, state.Irradiance.Width, state.Irradiance.Height),
                Distance = new UInt4(state.DistanceSampled, state.DistanceStorage, state.Distance.Width, state.Distance.Height),
                Update = new UInt4((uint)first[v], (uint)count[v], (uint)rays, state.Swept ? 0u : GiVolumeFlags.FirstSweep),
                Misc = new UInt4(_linearClampSamplerIndex, 0, 0, 0),
            };
            var active = new GiActive(state, record, rays) { RayBase = plan.TotalRays };
            actives.Add(active);
            plan.TotalRays += count[v] * rays;
            plan.TotalProbes += grid.Probes;
            state.Cursor = cursors[v];
            state.Swept |= swept[v];
        }

        plan.Volumes.AddRange(actives);
        if (n > 0)
        {
            FrameAllocation memory = frame.Allocate(n * sizeof(GpuGiVolume), 16);
            var records = (GpuGiVolume*)memory.Memory;
            for (int v = 0; v < n; v++)
            {
                records[v] = actives[v].Record;
            }

            plan.RecordsAddress = memory.Address;
        }

        int traced = 0;
        long bytes = 0;
        foreach (GiActive a in actives)
        {
            traced += a.Probes;
            bytes += a.State.Bytes;
        }

        _giStats = new GiStats(n, plan.TotalProbes, traced, plan.TotalRays, bytes);
        return plan;
    }

    /// <summary>
    /// Adds the passes of global illumination, after the structures are built and the sky is made and before the forward pass: "GI clear" (the atlases of a volume that was just made), "GI trace" (every probe that is updated
    /// shoots its rays and shades what they hit), "GI blend irradiance" and "GI blend distance" (the rays are folded into the atlases, with the hysteresis), and "GI borders" (the border texels of the tiles are copied so that
    /// the sampler's filter finds the other side of the octahedron). The graph's handles of the atlases are left in the plan for the forward pass to read.
    /// </summary>
    private void AddGiPasses(RenderGraph graph, GiFramePlan plan, BufferHandle tlas, int slot, GpuFrameData* frameData, uint traceFlags, BufferHandle skinnedVertices, SkyRenderer? sky)
    {
        bool clear = false;
        foreach (GiActive a in plan.Volumes)
        {
            GiVolumeState s = a.State;
            a.IrradianceHandle = graph.ImportImage($"GI irradiance {s.Key}", s.Irradiance, s.State, ImageState.ShaderRead, output: true, sampledIndex: s.IrradianceSampled, storageIndex: s.IrradianceStorage);
            a.DistanceHandle = graph.ImportImage($"GI distance {s.Key}", s.Distance, s.State, ImageState.ShaderRead, output: true, sampledIndex: s.DistanceSampled, storageIndex: s.DistanceStorage);
            clear |= s.State == ImageState.Undefined;
        }

        if (clear)
        {
            graph.AddPass("GI clear", PassType.Transfer, pass =>
            {
                foreach (GiActive a in plan.Volumes)
                {
                    if (a.State.State == ImageState.Undefined)
                    {
                        pass.CopyTo(a.IrradianceHandle);
                        pass.CopyTo(a.DistanceHandle);
                    }
                }

                pass.Execute(context =>
                {
                    foreach (GiActive a in plan.Volumes)
                    {
                        if (a.State.State == ImageState.Undefined)
                        {
                            context.Recorder.ClearImage(a.State.Irradiance, Vector4.Zero);
                            context.Recorder.ClearImage(a.State.Distance, Vector4.Zero);
                        }
                    }
                });
            });
        }

        int rayCount = Math.Max(plan.TotalRays, 1);
        BufferHandle rays = graph.CreateBuffer("GI rays", (ulong)rayCount * 16UL, BufferUsage.Storage);
        uint frameIndex = _giFrame++;
        int volumeCount = plan.Volumes.Count;

        graph.AddPass("GI trace", PassType.Compute, pass =>
        {
            pass.ReadAccelerationStructure(tlas);   // ordered after "Build TLAS", which wrote it
            pass.Write(rays);
            foreach (GiActive a in plan.Volumes)
            {
                pass.ReadSampled(a.IrradianceHandle);   // the previous frames' light: what a hit adds of the light that bounced
                pass.ReadSampled(a.DistanceHandle);
            }

            if (skinnedVertices.IsValid)
            {
                pass.Read(skinnedVertices);
            }

            sky?.DeclareReads(pass);
            pass.Execute(context =>
            {
                frameData->Tlas = _rayTracing!.Tlas(slot)!.Address;
                ulong baseAddress = context.Buffer(rays).Address;
                context.Recorder.BindPipeline(_gi!.Current.Trace);
                for (int v = 0; v < volumeCount; v++)
                {
                    GiActive a = plan.Volumes[v];
                    if (a.Probes == 0)
                    {
                        continue;
                    }

                    context.Recorder.PushConstants(new GpuGiTracePush { Frame = plan.FrameAddress, Rays = baseAddress + ((ulong)a.RayBase * 16UL), Volume = (uint)v, FrameIndex = frameIndex, Flags = traceFlags });
                    context.Recorder.Dispatch((uint)(((long)a.Probes * a.Rays) + 63) / 64);
                }
            });
        });

        graph.AddPass("GI blend irradiance", PassType.Compute, pass =>
        {
            pass.Read(rays);
            foreach (GiActive a in plan.Volumes)
            {
                pass.ReadWriteStorage(a.IrradianceHandle);
            }

            pass.Execute(context => RecordGiBlend(context, plan, rays, frameIndex, _gi!.Current.BlendIrradiance));
        });

        graph.AddPass("GI blend distance", PassType.Compute, pass =>
        {
            pass.Read(rays);
            foreach (GiActive a in plan.Volumes)
            {
                pass.ReadWriteStorage(a.DistanceHandle);
            }

            pass.Execute(context => RecordGiBlend(context, plan, rays, frameIndex, _gi!.Current.BlendDistance));
        });

        graph.AddPass("GI borders", PassType.Compute, pass =>
        {
            foreach (GiActive a in plan.Volumes)
            {
                pass.ReadWriteStorage(a.IrradianceHandle);
                pass.ReadWriteStorage(a.DistanceHandle);
            }

            pass.Execute(context =>
            {
                for (int step = 0; step < 2; step++)
                {
                    context.Recorder.BindPipeline(step == 0 ? _gi!.Current.BordersIrradiance : _gi!.Current.BordersDistance);
                    for (int v = 0; v < volumeCount; v++)
                    {
                        GiActive a = plan.Volumes[v];
                        if (a.Probes > 0)
                        {
                            context.Recorder.PushConstants(new GpuGiBlendPush { Frame = plan.FrameAddress, Volume = (uint)v, FrameIndex = frameIndex });
                            context.Recorder.Dispatch((uint)a.Probes);
                        }
                    }
                }
            });
        });
    }

    /// <summary>The frame has run: the atlases are in the state the graph left them in.</summary>
    private static void FinishGi(GiFramePlan plan)
    {
        foreach (GiActive a in plan.Volumes)
        {
            a.State.State = ImageState.ShaderRead;
        }
    }

    private static void RecordGiBlend(PassContext context, GiFramePlan plan, BufferHandle rays, uint frameIndex, Pipeline pipeline)
    {
        ulong baseAddress = context.Buffer(rays).Address;
        context.Recorder.BindPipeline(pipeline);
        for (int v = 0; v < plan.Volumes.Count; v++)
        {
            GiActive a = plan.Volumes[v];
            if (a.Probes > 0)
            {
                context.Recorder.PushConstants(new GpuGiBlendPush { Frame = plan.FrameAddress, Rays = baseAddress + ((ulong)a.RayBase * 16UL), Volume = (uint)v, FrameIndex = frameIndex });
                context.Recorder.Dispatch((uint)a.Probes);
            }
        }
    }
}
