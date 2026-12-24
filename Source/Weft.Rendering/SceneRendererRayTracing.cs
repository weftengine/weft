using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Weft.Core.Logging;
using Weft.Graphics;
using Weft.Graphics.Shaders;
using Weft.Rendering.Graph;
using Weft.Rendering.Shaders;

namespace Weft.Rendering;

/// <summary>
/// Ray tracing's share of <see cref="SceneRenderer"/> (Docs/engine/graphics/ray-tracing.md): whether a frame keeps the acceleration structures, the passes that build them, and the pipelines of the forward pass that
/// traces rays and of the ray-traced ambient occlusion, made the first time a frame asks for them.
/// </summary>
public sealed unsafe partial class SceneRenderer
{
    /// <summary>The preprocessor define of the variant of <c>forward.slang</c> that traces rays (the engine's <c>forward.slang.wimp</c> lists it for the import).</summary>
    internal const string RayDefine = "WEFT_RT";

    private readonly ReloadablePipelines<TlasPipelines>? _tlasInstances; // only on a device that can trace rays
    private RayTracingScene? _rayTracing;                                // made the first frame that asks for ray tracing
    private RayTracingStats _rayTracingStats;
    private bool _warnedNoRayQuery;

    // The forward pass that traces rays (shadows, reflections) and the ray-traced ambient occlusion: made the first frame that asks for them.
    private readonly OnDemandPipelines<ForwardPipelines> _forwardRt = new("Ray tracing: the forward pass that traces rays did not build, the shadow maps and the environment's reflections are used");
    private readonly OnDemandPipelines<RtAoPipelines> _rtAo = new("Ray tracing: the ray-traced ambient occlusion did not build, GTAO is used");

    private sealed record RtAoPipelines(Pipeline Compute);

    private sealed record TlasPipelines(Pipeline Instances);

    /// <summary>What ray tracing's acceleration structures did in the last frame that built them (all zero when ray tracing is off or the device cannot trace rays).</summary>
    public RayTracingStats RayTracingStats => _rayTracingStats;

    /// <summary>For tests: whether the last frame drew its forward pass with the variant that traces rays (<see cref="RayDefine"/>), and whether the variant was ever made.</summary>
    internal bool LastFrameUsedRayForward { get; private set; }

    internal bool RayForwardBuilt => _forwardRt.IsMade;

    /// <summary>The top-level acceleration structure of a frame slot, for tests and the passes of later steps; null when no frame has built one.</summary>
    internal AccelerationStructure? RayTracingStructure(int slot) => _rayTracing?.Tlas(slot);

    /// <summary>The most triangles of new bottom-level structures a frame builds (tests lower it); 0 when ray tracing has not started.</summary>
    internal long RayTracingTrianglesPerFrame
    {
        get => _rayTracing?.TrianglesPerFrame ?? RayTracingScene.DefaultTrianglesPerFrame;
        set => (_rayTracing ??= new RayTracingScene(_device, _instanceBuffers.Length)).TrianglesPerFrame = value;
    }

    /// <summary>
    /// Whether the frame keeps ray tracing's acceleration structures: a bottom-level one for every mesh drawn and a top-level one for the frame's instances. Anything that traces rays asks for them (global illumination
    /// only when there is a volume to light, <paramref name="asksForGi"/>); on a device that cannot trace rays what asks is ignored, with one log line. Starts the structures' frame, or gives the top-level structures
    /// back when nothing asks any more (a model's own bottom-level ones go with the model).
    /// </summary>
    private bool PrepareRayTracing(Frame frame, RenderSettings settings, bool asksForGi)
    {
        (bool On, string Name)[] asked =
        [
            (settings.RayTracing == RayTracingMode.On, "RayTracing"),
            (settings.RayTracedShadows, "RayTracedShadows"),
            (settings.RayTracedReflections, "RayTracedReflections"),
            (settings.RayTracedAo, "RayTracedAo"),
            (settings.PathTracing, "PathTracing"),
            (asksForGi, "Gi (the scene has a GiVolume)"),
        ];
        bool asks = asked.Any(static a => a.On);
        bool rayTracing = asks && _device.SupportsRayQuery;
        if (asks && !rayTracing && !_warnedNoRayQuery)
        {
            _warnedNoRayQuery = true;
            string[] names = [.. asked.Where(static a => a.On).Select(static a => a.Name)];
            string named = (names.Length == 1 ? names[0] : string.Join(", ", names[..^1]) + " and " + names[^1]) + (names.Length == 1 ? " is" : " are");
            Log.Warn("Rendering", $"Ray tracing: {named} on in the render settings, but {_device.Name} cannot trace rays (no acceleration structures and ray queries): the setting is ignored.");
        }

        if (rayTracing)
        {
            _rayTracing ??= new RayTracingScene(_device, _instanceBuffers.Length);
            _rayTracing.BeginFrame();
        }
        else
        {
            if (_rayTracing is { HasStructures: true })
            {
                _rayTracing.Release(frame);
            }

            ReleaseTerrainRayTracing(frame);
        }

        return rayTracing;
    }

    /// <summary>
    /// Makes the forward pass that traces rays (the <c>WEFT_RT</c> variant of <c>forward.slang</c>: ray-traced shadows and reflections) the first time a frame asks for it, and says whether it can be drawn with. Without
    /// it the frame has the shadow maps and the environment's reflections.
    /// </summary>
    private bool EnsureRayForwardPipelines() => _forwardRt.TryEnsure(() =>
    {
        var defines = new Dictionary<string, string> { [RayDefine] = "1" };
        return new ReloadablePipelines<ForwardPipelines>(_shaders, "Forward pipelines (ray tracing)", ["shaders://forward.slang"], scope =>
        {
            CompiledShader forward = _shaders.Load("shaders://forward.slang", defines, _device.ShaderBackend);
            return ForwardPipelines.Create(_device, scope, forward.Code("forwardVs"), forward.Code("forwardFs"), " (ray tracing)");
        });
    });

    /// <summary>Makes the ray-traced ambient occlusion's pipeline the first time a frame asks for it, and says whether it can be run. Without it GTAO is what runs.</summary>
    private bool EnsureRtAoPipelines() => _rtAo.TryEnsure(() => new ReloadablePipelines<RtAoPipelines>(_shaders, "Ray-traced AO pipelines", ["shaders://rt_ao.slang"], scope =>
    {
        CompiledShader rtAo = _shaders.Load("shaders://rt_ao.slang", backend: _device.ShaderBackend);
        return new RtAoPipelines(scope.Add(_device.CreateComputePipeline(rtAo.Code("computeRtAo"), "Compute RT AO")));
    }));

    /// <summary>
    /// The passes that keep ray tracing's acceleration structures up to date: "Build BLAS" records the bottom-level structures of the meshes drawn for the first time (under the frame's triangle budget), "Update skinned BLAS"
    /// builds or refits the ones of the skinned meshes from this frame's skinned vertices (after the "Skinning" pass wrote them), "TLAS instances" writes one instance record for every mesh instance of the frame (the whole
    /// frame, not what the camera sees: a ray leaves the screen), and "Build TLAS" builds this slot's top-level structure from them. Returns the graph's handle of the top-level structure, which the passes that trace read,
    /// and its address, which they trace against.
    /// </summary>
    private (BufferHandle Handle, ulong Address) AddRayTracingPasses(RenderGraph graph, Frame frame, int slot, in FrameInstances instances, BufferHandle skinnedVertices)
    {
        RayTracingScene rt = _rayTracing!;
        ulong alignment = _device.AccelerationStructureScratchAlignment;
        AccelerationStructure tlas = rt.PrepareTlas(frame, slot, instances.Count);
        int built = rt.Pending.Count;
        int skinned = rt.SkinnedPending.Count;
        AddBlasPass(graph, "Build BLAS", "BLAS scratch", rt.Pending, skinned: false, default, alignment);
        AddBlasPass(graph, "Update skinned BLAS", "Skinned BLAS scratch", rt.SkinnedPending, skinned: true, skinnedVertices, alignment);

        int instanceCount = instances.Count;
        ulong instanceAddress = instances.Buffer.Address;
        uint capacity = BitOperations.RoundUpToPowerOf2(Math.Max((uint)instanceCount, 64u));
        BufferHandle records = graph.CreateBuffer("TLAS instances", (ulong)capacity * AccelerationStructure.InstanceBytes, BufferUsage.Storage | BufferUsage.AccelerationStructureInput);
        BufferHandle tlasScratch = graph.CreateBuffer("TLAS scratch", BitOperations.RoundUpToPowerOf2(tlas.BuildScratchBytes + alignment), BufferUsage.Storage);
        BufferHandle structure = graph.ImportBuffer("TLAS", tlas.Storage, BufferState.AccelerationStructureRead, BufferState.AccelerationStructureRead, output: true);

        graph.AddPass("TLAS instances", PassType.Compute, pass =>
        {
            pass.Write(records);
            pass.Execute(context =>
            {
                context.Recorder.BindPipeline(_tlasInstances!.Current.Instances);
                context.Recorder.PushConstants(new GpuTlasPush { Instances = instanceAddress, Output = context.Buffer(records).Address, Count = (uint)instanceCount });
                context.Recorder.Dispatch(((uint)instanceCount + 63) / 64);
            });
        });

        graph.AddPass("Build TLAS", PassType.Compute, pass =>
        {
            pass.ReadAccelerationStructureInput(records);
            pass.WriteAccelerationStructure(tlasScratch);
            pass.WriteAccelerationStructure(structure);
            pass.Execute(context =>
            {
                // The bottom-level structures built just before, and those of earlier frames, are finished before this build refers to them.
                context.Recorder.AccelerationStructureBarrier();
                context.Recorder.BuildTlas(tlas, context.Buffer(records).Address, (uint)instanceCount, AlignUp(context.Buffer(tlasScratch).Address, alignment));
            });
        });

        _rayTracingStats = new RayTracingStats(built + rt.SkinnedRebuilt, rt.PendingTriangles, rt.Deferred, instanceCount, instances.RayTracingActive, _device.AccelerationStructureBytes, rt.SkinnedUpdated, skinned, _terrainRayTracing?.LastBuilt ?? 0, _terrainRayTracing?.Instances.Count ?? 0);
        return (structure, tlas.Address);
    }

    /// <summary>
    /// A pass that builds <paramref name="pending"/> (bottom-level structures, built or refitted) in one call, each in its own range of one scratch buffer; nothing when there are none. The structures are memory the graph
    /// does not track, so the pass is never culled. The <paramref name="skinned"/> meshes' structures are built from this frame's <paramref name="skinnedVertices"/>, after the "Skinning" pass wrote them; and they are
    /// the same ones from one frame to the next, which the frames before this one that are still running trace against: those finish before the refit begins.
    /// </summary>
    private void AddBlasPass(RenderGraph graph, string name, string scratchName, List<BlasBuild> pending, bool skinned, BufferHandle skinnedVertices, ulong alignment)
    {
        if (pending.Count == 0)
        {
            return;
        }

        BlasBuild[] builds = [.. pending];
        ulong[] offsets = new ulong[builds.Length];
        ulong scratchBytes = _rayTracing!.ScratchLayout(pending, offsets);
        BufferHandle scratch = graph.CreateBuffer(scratchName, BitOperations.RoundUpToPowerOf2(scratchBytes + alignment), BufferUsage.Storage);
        graph.AddPass(name, PassType.Compute, pass =>
        {
            if (skinnedVertices.IsValid)
            {
                pass.ReadAccelerationStructureInput(skinnedVertices);
            }

            pass.WriteAccelerationStructure(scratch);
            pass.NoCull();
            pass.Execute(context =>
            {
                if (skinned)
                {
                    context.Recorder.AccelerationStructureBarrier(afterShaders: true);
                }

                ulong start = AlignUp(context.Buffer(scratch).Address, alignment);
                var placed = new BlasBuild[builds.Length];
                for (int i = 0; i < builds.Length; i++)
                {
                    placed[i] = builds[i] with { ScratchAddress = start + offsets[i] };
                }

                context.Recorder.BuildBlas(placed);
            });
        });
    }

    private static ulong AlignUp(ulong value, ulong alignment) => (value + alignment - 1) / alignment * alignment;
}
