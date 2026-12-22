using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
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
    private sealed record GiPipelines(
        Pipeline Trace, Pipeline BlendIrradiance, Pipeline BlendDistance, Pipeline BordersIrradiance, Pipeline BordersDistance, Pipeline Relocate, Pipeline ProbesGather, Pipeline ProbesActive, Pipeline ProbesInactive);

    private static readonly string[] s_giModules = ["shaders://gi_trace.slang", "shaders://gi_blend.slang", "shaders://gi_borders.slang", "shaders://gi_relocate.slang", "shaders://gi_probes.slang"];

    private readonly OnDemandPipelines<GiPipelines> _gi = new("Global illumination: the probe shaders did not build, the ambient light is the environment's");
    private readonly Dictionary<ulong, GiVolumeState> _giStates = [];
    private readonly List<int> _giSelected = [];
    private uint _giFrame;
    private GiStats _giStats;
    private GpuBuffer? _giSphereIndices;
    private int _giSphereIndexCount;

    // The probes' states, copied to a host-visible buffer at the end of each frame and counted once the frame is done (the slot's next frame finds them here): a count for each volume of the frame, in order.
    private readonly GpuBuffer?[] _giReadback;
    private readonly int[]?[] _giReadbackProbes;
    private (int Active, int Inactive, int Relocated) _giCounts = (-1, -1, -1);

    /// <summary>What global illumination did in the frame rendered last: the volumes that were active, their probes, what the frame traced, and the atlases' memory. All zero when it did not run.</summary>
    public GiStats GiStats => _giStats with { ProbesActive = _giCounts.Active, ProbesInactive = _giCounts.Inactive, ProbesRelocated = _giCounts.Relocated };

    /// <summary>For tests: the test that turns off the probes' visibility term (<see cref="GiFrameFlags.NoVisibility"/>).</summary>
    internal bool GiNoVisibility { get; set; }

    /// <summary>For tests: the test that leaves out "GI relocate": every probe stays active at its place in the grid, as before relocation and classification were made.</summary>
    internal bool GiNoRelocation { get; set; }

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

        /// <summary>The graph's handle of the probe data (the offsets and states): written by "GI relocate", read by the trace, the blends and the forward pass.</summary>
        public BufferHandle ProbeHandle { get; set; }

        /// <summary>The probes' data is to be zeroed before the frame's passes (the volume was made or moved).</summary>
        public bool ResetProbes { get; set; }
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
    private bool EnsureGiPipelines() => _gi.TryEnsure(() => new ReloadablePipelines<GiPipelines>(_shaders, "Global illumination pipelines", s_giModules, scope =>
    {
        CompiledShader trace = _shaders.Load(s_giModules[0], backend: _device.ShaderBackend);
        CompiledShader blend = _shaders.Load(s_giModules[1], backend: _device.ShaderBackend);
        CompiledShader borders = _shaders.Load(s_giModules[2], backend: _device.ShaderBackend);
        CompiledShader relocate = _shaders.Load(s_giModules[3], backend: _device.ShaderBackend);
        CompiledShader probes = _shaders.Load(s_giModules[4], backend: _device.ShaderBackend);
        Pipeline Sphere(string vertex, string fragment, string name) => scope.Add(_device.CreateGraphicsPipeline(
            new GraphicsPipelineDescription(probes.Code(vertex), probes.Code(fragment), [PixelFormat.R16G16B16A16Sfloat], PixelFormat.D32Sfloat, CullMode: CullMode.Back, DepthTest: true, DepthWrite: false), name));
        return new GiPipelines(
            scope.Add(_device.CreateComputePipeline(trace.Code("giTrace"), "GI trace")),
            scope.Add(_device.CreateComputePipeline(blend.Code("giBlendIrradiance"), "GI blend irradiance")),
            scope.Add(_device.CreateComputePipeline(blend.Code("giBlendDistance"), "GI blend distance")),
            scope.Add(_device.CreateComputePipeline(borders.Code("giBordersIrradiance"), "GI borders irradiance")),
            scope.Add(_device.CreateComputePipeline(borders.Code("giBordersDistance"), "GI borders distance")),
            scope.Add(_device.CreateComputePipeline(relocate.Code("giRelocate"), "GI relocate")),
            scope.Add(_device.CreateComputePipeline(probes.Code("giProbesGather"), "GI probes gather")),
            Sphere("giProbesActiveVs", "giProbesActiveFs", "GI probes"),
            Sphere("giProbesInactiveVs", "giProbesInactiveFs", "GI probes (inactive)"));
    }));

    /// <summary>Gives back the atlases of every volume (the frames in flight that read them are done when this frame is).</summary>
    private void ReleaseGi(Frame frame)
    {
        Array.Clear(_giReadbackProbes);
        _giCounts = (-1, -1, -1);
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
        CompleteGiReadback(frame.SlotIndex);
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
                Misc = new UInt4(_linearClampSamplerIndex, (uint)state.ProbeData.Address, (uint)(state.ProbeData.Address >> 32), 0),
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
            bytes += a.State.Bytes + a.State.ProbeDataBytes;
        }

        _giStats = new GiStats(n, plan.TotalProbes, traced, plan.TotalRays, bytes);
        return plan;
    }

    /// <summary>
    /// Adds the passes of global illumination, after the structures are built and the sky is made and before the forward pass: "GI clear" (the atlases of a volume that was just made), "GI trace" (every probe that is updated
    /// shoots its rays and shades what they hit), "GI blend irradiance" and "GI blend distance" (the rays are folded into the atlases, with the hysteresis), and "GI borders" (the border texels of the tiles are copied so that
    /// the sampler's filter finds the other side of the octahedron). The graph's handles of the atlases are left in the plan for the forward pass to read.
    /// </summary>
    private void AddGiPasses(RenderGraph graph, GiFramePlan plan, BufferHandle tlas, int slot, uint traceFlags, BufferHandle skinnedVertices, SkyRenderer? sky)
    {
        bool clear = false;
        foreach (GiActive a in plan.Volumes)
        {
            GiVolumeState s = a.State;
            a.IrradianceHandle = graph.ImportImage($"GI irradiance {s.Key}", s.Irradiance, s.State, ImageState.ShaderRead, output: true, sampledIndex: s.IrradianceSampled, storageIndex: s.IrradianceStorage);
            a.DistanceHandle = graph.ImportImage($"GI distance {s.Key}", s.Distance, s.State, ImageState.ShaderRead, output: true, sampledIndex: s.DistanceSampled, storageIndex: s.DistanceStorage);
            a.ProbeHandle = graph.ImportBuffer($"GI probes {s.Key}", s.ProbeData, s.ProbeDataState, BufferState.ShaderRead, output: true);
            a.ResetProbes = s.ProbeDataReset;
            s.ProbeDataReset = false;
            clear |= s.State == ImageState.Undefined || a.ResetProbes;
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

                    if (a.ResetProbes)
                    {
                        pass.CopyTo(a.ProbeHandle);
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

                        if (a.ResetProbes)
                        {
                            context.Recorder.FillBuffer(a.State.ProbeData, 0u);   // every probe active, at its place in the grid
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
                pass.Read(a.ProbeHandle);               // where the probes are, and which are traced
            }

            ReadIfValid(pass, skinnedVertices);
            sky?.DeclareReads(pass);
            pass.Execute(context =>
            {
                ulong baseAddress = context.Buffer(rays).Address;
                context.Recorder.BindPipeline(_gi.Current.Trace);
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
                pass.Read(a.ProbeHandle);
            }

            pass.Execute(context => RecordGiBlend(context, plan, rays, frameIndex, _gi.Current.BlendIrradiance));
        });

        graph.AddPass("GI blend distance", PassType.Compute, pass =>
        {
            pass.Read(rays);
            foreach (GiActive a in plan.Volumes)
            {
                pass.ReadWriteStorage(a.DistanceHandle);
                pass.Read(a.ProbeHandle);
            }

            pass.Execute(context => RecordGiBlend(context, plan, rays, frameIndex, _gi.Current.BlendDistance));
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
                    context.Recorder.BindPipeline(step == 0 ? _gi.Current.BordersIrradiance : _gi.Current.BordersDistance);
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

        if (!GiNoRelocation)
        {
            AddGiRelocatePass(graph, plan, rays, frameIndex);
        }

        AddGiStatsReadback(graph, plan, slot);
    }

    /// <summary>"GI relocate": after the blends (which read the states the trace did), the probes that were traced decide where they are next time, and whether they count.</summary>
    private void AddGiRelocatePass(RenderGraph graph, GiFramePlan plan, BufferHandle rays, uint frameIndex)
    {
        int volumeCount = plan.Volumes.Count;
        graph.AddPass("GI relocate", PassType.Compute, pass =>
        {
            pass.Read(rays);
            foreach (GiActive a in plan.Volumes)
            {
                pass.ReadWrite(a.ProbeHandle);
            }

            pass.Execute(context =>
            {
                ulong baseAddress = context.Buffer(rays).Address;
                context.Recorder.BindPipeline(_gi.Current.Relocate);
                for (int v = 0; v < volumeCount; v++)
                {
                    GiActive a = plan.Volumes[v];
                    if (a.Probes > 0)
                    {
                        context.Recorder.PushConstants(new GpuGiBlendPush { Frame = plan.FrameAddress, Rays = baseAddress + ((ulong)a.RayBase * 16UL), Volume = (uint)v, FrameIndex = frameIndex });
                        context.Recorder.Dispatch((uint)(a.Probes + 63) / 64);
                    }
                }
            });
        });
    }

    /// <summary>
    /// Copies the probes' data to this slot's host-visible buffer once the frame's passes are done with it; the frame that next uses the slot (the GPU is done with this one by then) counts the states from it
    /// (<see cref="CompleteGiReadback"/>), for <see cref="GiStats"/>.
    /// </summary>
    private void AddGiStatsReadback(RenderGraph graph, GiFramePlan plan, int slot)
    {
        long bytes = 0;
        var probes = new int[plan.Volumes.Count];
        for (int v = 0; v < probes.Length; v++)
        {
            probes[v] = plan.Volumes[v].State.Grid.Probes;
            bytes += (long)probes[v] * 16;
        }

        GpuBuffer? buffer = _giReadback[slot];
        if (buffer is null || buffer.Size < (ulong)bytes)
        {
            buffer?.Dispose();   // the frame that used this slot has finished and been counted
            buffer = _giReadback[slot] = _device.CreateBuffer((ulong)Math.Max(bytes, 16), BufferUsage.TransferDestination, MemoryKind.Readback, $"GI probe states {slot}");
        }

        GpuBuffer target = buffer;
        BufferHandle copy = graph.ImportBuffer("GI probe states readback", target, BufferState.TransferDestination, BufferState.TransferDestination, output: true);
        graph.AddPass("GI probe states", PassType.Transfer, pass =>
        {
            pass.CopyTo(copy);
            foreach (GiActive a in plan.Volumes)
            {
                pass.CopyFrom(a.ProbeHandle);
            }

            pass.Execute(context =>
            {
                ulong offset = 0;
                for (int v = 0; v < probes.Length; v++)
                {
                    ulong size = (ulong)probes[v] * 16UL;
                    context.Recorder.CopyBuffer(plan.Volumes[v].State.ProbeData, target, size, 0, offset);
                    offset += size;
                }
            });
        });

        _giReadbackProbes[slot] = probes;
    }

    /// <summary>Counts the probes of a finished frame that were active, inactive and moved, from the copy of their data the frame left in the slot's readback buffer.</summary>
    private void CompleteGiReadback(int slot)
    {
        int[]? probes = _giReadbackProbes[slot];
        if (probes is null)
        {
            return;
        }

        _giReadbackProbes[slot] = null;
        int total = 0;
        foreach (int count in probes)
        {
            total += count;
        }

        ReadOnlySpan<float> data = MemoryMarshal.Cast<byte, float>(_giReadback[slot]!.Read(0, total * 16));
        int active = 0;
        int inactive = 0;
        int relocated = 0;
        for (int i = 0; i < total; i++)
        {
            float state = data[(i * 4) + 3];
            if (state >= 1f)
            {
                inactive++;
                continue;
            }

            active++;
            float x = data[i * 4];
            float y = data[(i * 4) + 1];
            float z = data[(i * 4) + 2];
            if ((x * x) + (y * y) + (z * z) > 1e-6f)
            {
                relocated++;
            }
        }

        _giCounts = (active, inactive, relocated);
    }

    /// <summary>
    /// The probe visualisation (the dev overlay's "GI probes"), drawn over <paramref name="target"/> where the debug draw is: for each active volume the probes' lists are made (the indirect draws' instance counts are what
    /// the gather adds up, so one sphere is drawn for each active probe, and with <see cref="RenderSettings.GiDebugInactive"/> a small grey one for each inactive probe), then drawn, tested against <paramref name="depth"/>.
    /// </summary>
    private void AddGiProbePasses(RenderGraph graph, GiFramePlan plan, ImageHandle depth, ImageHandle target, ulong frameAddress, bool showInactive)
    {
        EnsureGiSphere();
        int volumeCount = plan.Volumes.Count;
        var arguments = new BufferHandle[volumeCount];
        var actives = new BufferHandle[volumeCount];
        var inactives = new BufferHandle[volumeCount];
        for (int v = 0; v < volumeCount; v++)
        {
            GiVolumeState s = plan.Volumes[v].State;
            s.EnsureVisualisation();
            arguments[v] = graph.ImportBuffer($"GI probes arguments {s.Key}", s.VisArguments!, s.VisArgumentsState, BufferState.IndirectRead, output: true);
            actives[v] = graph.ImportBuffer($"GI probes active {s.Key}", s.VisActive!, s.VisListsState, BufferState.ShaderRead, output: true);
            inactives[v] = graph.ImportBuffer($"GI probes inactive {s.Key}", s.VisInactive!, s.VisListsState, BufferState.ShaderRead, output: true);
        }

        graph.AddPass("GI probes clear", PassType.Transfer, pass =>
        {
            foreach (BufferHandle handle in arguments)
            {
                pass.CopyTo(handle);
            }

            pass.Execute(context =>
            {
                foreach (BufferHandle handle in arguments)
                {
                    context.Recorder.FillBuffer(context.Buffer(handle), 0u);
                }
            });
        });

        graph.AddPass("GI probes gather", PassType.Compute, pass =>
        {
            for (int v = 0; v < volumeCount; v++)
            {
                pass.ReadWrite(arguments[v]);
                pass.Write(actives[v]);
                pass.Write(inactives[v]);
                pass.Read(plan.Volumes[v].ProbeHandle);
            }

            pass.Execute(context =>
            {
                context.Recorder.BindPipeline(_gi.Current.ProbesGather);
                for (int v = 0; v < volumeCount; v++)
                {
                    context.Recorder.PushConstants(ProbesPush(plan, context, v, arguments[v], actives[v], inactives[v], frameAddress, showInactive));
                    context.Recorder.Dispatch((uint)(plan.Volumes[v].State.Grid.Probes + 63) / 64);
                }
            });
        });

        graph.AddPass("GI probes", PassType.Graphics, pass =>
        {
            pass.ReadDepth(depth);
            pass.WriteColor(target);
            for (int v = 0; v < volumeCount; v++)
            {
                pass.ReadIndirect(arguments[v]);
                pass.Read(actives[v]);
                pass.Read(inactives[v]);
                pass.ReadSampled(plan.Volumes[v].IrradianceHandle);
                pass.Read(plan.Volumes[v].ProbeHandle);
            }

            pass.Execute(context =>
            {
                CommandRecorder recorder = context.Recorder;
                recorder.BindIndexBuffer(_giSphereIndices!, IndexFormat.Index32);
                for (int v = 0; v < volumeCount; v++)
                {
                    GpuBuffer args = context.Buffer(arguments[v]);
                    GpuGiProbesPush push = ProbesPush(plan, context, v, arguments[v], actives[v], inactives[v], frameAddress, showInactive);
                    recorder.BindPipeline(_gi.Current.ProbesActive);
                    recorder.PushConstants(push);
                    recorder.DrawIndexedIndirect(args, 0, 1);
                    if (showInactive)
                    {
                        recorder.BindPipeline(_gi.Current.ProbesInactive);
                        recorder.PushConstants(push);
                        recorder.DrawIndexedIndirect(args, 32, 1);
                    }
                }
            });
        });

        foreach (GiActive a in plan.Volumes)
        {
            a.State.VisArgumentsState = BufferState.IndirectRead;
            a.State.VisListsState = BufferState.ShaderRead;
        }
    }

    private GpuGiProbesPush ProbesPush(GiFramePlan plan, PassContext context, int volume, BufferHandle arguments, BufferHandle active, BufferHandle inactive, ulong frameAddress, bool showInactive) => new()
    {
        Frame = frameAddress,
        Arguments = context.Buffer(arguments).Address,
        Active = context.Buffer(active).Address,
        Inactive = context.Buffer(inactive).Address,
        Volume = (uint)volume,
        IndexCount = (uint)_giSphereIndexCount,
        ShowInactive = showInactive ? 1u : 0u,
    };

    /// <summary>The index buffer of the probes' sphere (<c>gi_probes.slang</c> finds each vertex's place from its number), made the first time it is drawn.</summary>
    private void EnsureGiSphere()
    {
        if (_giSphereIndices is not null)
        {
            return;
        }

        const int Segments = 12;
        const int Rings = 8;
        var indices = new uint[Rings * Segments * 6];
        int n = 0;
        for (int ring = 0; ring < Rings; ring++)
        {
            for (int segment = 0; segment < Segments; segment++)
            {
                uint a = (uint)((ring * (Segments + 1)) + segment);
                uint b = a + 1;
                uint c = a + (uint)(Segments + 1);
                uint d = c + 1;
                indices[n++] = a;
                indices[n++] = b;
                indices[n++] = c;
                indices[n++] = b;
                indices[n++] = d;
                indices[n++] = c;
            }
        }

        _giSphereIndexCount = indices.Length;
        _giSphereIndices = _device.CreateBuffer(MemoryMarshal.AsBytes<uint>(indices), BufferUsage.Index, "GI probe sphere");
    }

    /// <summary>The frame has run: the atlases are in the state the graph left them in.</summary>
    private static void FinishGi(GiFramePlan plan)
    {
        foreach (GiActive a in plan.Volumes)
        {
            a.State.State = ImageState.ShaderRead;
            a.State.ProbeDataState = BufferState.ShaderRead;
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
