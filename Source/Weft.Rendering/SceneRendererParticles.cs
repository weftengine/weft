using System;
using System.Numerics;
using Weft.Content.Effects;
using Weft.Core.Diagnostics;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Graphics;
using Weft.Graphics.Shaders;
using Weft.Rendering.Graph;
using Weft.Rendering.Shaders;

namespace Weft.Rendering;

/// <summary>
/// The particles' share of <see cref="SceneRenderer"/> (Docs/engine/graphics/particles.md): the plan of a frame (<see cref="ParticleRenderer"/> turns the steps of the effects that play into jobs), the compute passes that reset, move
/// and spawn the particles of every range and write their draws, and the pass that draws them after the anti-aliasing, so that they are not in the history it keeps.
/// </summary>
public sealed unsafe partial class SceneRenderer
{
    private sealed record ParticlePipelines(Pipeline Reset, Pipeline Simulate, Pipeline Emit, Pipeline Args, Pipeline SortLocal, Pipeline SortStep, Pipeline SortMerge, Pipeline Additive, Pipeline Alpha, Pipeline Premultiplied);

    private static readonly string[] s_particleModules = ["shaders://particles_sim.slang", "shaders://particles_draw.slang", "shaders://particles_sort.slang"];
    private static readonly ProfilerPlot s_particlesPlot = Profiler.PlotName("Particles");

    private readonly OnDemandPipelines<ParticlePipelines> _particlePipelines = new("Particles: the particle shaders did not build, effects are not drawn");
    private ParticleRenderer? _particles;

    /// <summary>The graph's handles of the buffers the particle passes share.</summary>
    private readonly record struct ParticleHandles(BufferHandle Pool, BufferHandle Lists, BufferHandle Ranges, BufferHandle Args, BufferHandle Emitters);

    /// <summary>The particles of the renderer's last frame, for tests; null until a frame played an effect.</summary>
    internal ParticleRenderer? Particles => _particles;

    /// <summary>
    /// The particles alive of the effect instance of the entity with the id <paramref name="entityId"/> (<see cref="Weft.Ecs.Entity.Id"/>), as of a recent frame (the count is read back from the GPU, like <see cref="RenderStats.Particles"/>):
    /// all the emitters of the effect added up. 0 for an entity that plays nothing.
    /// </summary>
    public int ParticlesAliveOf(ulong entityId) => _particles?.AliveOf(entityId) ?? 0;

    /// <summary>For tests: whether the last frame had passes for particles.</summary>
    internal bool LastFrameDrewParticles { get; private set; }

    /// <summary>
    /// For tests: the pool, the ranges and the alive particles as the GPU left them (the renderer waits for the GPU), one entry for each emitter of each instance.
    /// </summary>
    internal ParticleRangeSnapshot[] ReadParticles() => _particles?.ReadSnapshot() ?? [];

    private bool EnsureParticlePipelines() => _particlePipelines.TryEnsure(() => new ReloadablePipelines<ParticlePipelines>(_shaders, "Particle pipelines", s_particleModules, scope =>
    {
        CompiledShader sim = _shaders.Load(s_particleModules[0], backend: _device.ShaderBackend);
        CompiledShader draw = _shaders.Load(s_particleModules[1], backend: _device.ShaderBackend);
        CompiledShader sort = _shaders.Load(s_particleModules[2], backend: _device.ShaderBackend);
        Pipeline Draw(BlendMode blend, string name) => scope.Add(_device.CreateGraphicsPipeline(
            new GraphicsPipelineDescription(draw.Code("particlesVs"), draw.Code("particlesFs"), [PixelFormat.R16G16B16A16Sfloat], CullMode: CullMode.None, Blend: blend), name));
        return new ParticlePipelines(
            scope.Add(_device.CreateComputePipeline(sim.Code("particlesReset"), "Particles reset")),
            scope.Add(_device.CreateComputePipeline(sim.Code("particlesSimulate"), "Particles simulate")),
            scope.Add(_device.CreateComputePipeline(sim.Code("particlesEmit"), "Particles emit")),
            scope.Add(_device.CreateComputePipeline(sim.Code("particlesArgs"), "Particles draw args")),
            scope.Add(_device.CreateComputePipeline(sort.Code("particlesSortLocal"), "Particles sort (blocks)")),
            scope.Add(_device.CreateComputePipeline(sort.Code("particlesSortStep"), "Particles sort (step)")),
            scope.Add(_device.CreateComputePipeline(sort.Code("particlesSortMerge"), "Particles sort (merge)")),
            Draw(BlendMode.Additive, "Particles (additive)"),
            Draw(BlendMode.Alpha, "Particles (alpha)"),
            Draw(BlendMode.Premultiplied, "Particles (premultiplied)"));
    }));

    /// <summary>
    /// What the frame does for the particles, or null when it draws none: the effects that play are given their ranges, the jobs are written, and with the setting off or a path traced frame everything the particles hold is let go. The
    /// frame has particles when some instance is in the pool.
    /// </summary>
    private ParticleFramePlan? PlanParticles(Frame frame, RenderSettings settings, bool pathTracing, Double3 camera)
    {
        bool wanted = settings.Particles && !pathTracing;
        if (_particles is null && (!wanted || _gather.Particles.Count == 0))
        {
            return null;
        }

        bool built = wanted && (_gather.Particles.Count == 0 ? _particlePipelines.IsMade : EnsureParticlePipelines());
        _particles ??= new ParticleRenderer(_device, _pendingCounts.Length);
        ParticleFramePlan? plan = _particles.Prepare(frame, _gather, camera, built, settings.ParticleBudget, TextureStreaming ? _textures.Value : null, TextureQuality);
        return plan;
    }

    /// <summary>
    /// Adds the compute passes of the particles, after the depth prepass: "Particles upload" (the baked emitters that are new), "Particles reset" (the ranges that start empty), "Particles simulate" (everything alive ages and moves, or dies),
    /// "Particles emit" (the new particles) and "Particles draw args" (the lists the frame built become the current ones, and the draws get their sizes); an idle frame, with nothing to move or spawn, has none of them. Then
    /// "Particles sort" for the ranges that are sorted by depth (every frame that has some: the order depends on where the camera is). The simulation reads <paramref name="depth"/> when an emitter collides with it.
    /// </summary>
    private ParticleHandles AddParticleSimulation(RenderGraph graph, ParticleFramePlan plan, ulong frameAddress, int slot, ImageHandle depth)
    {
        ParticleRenderer particles = _particles!;
        BufferHandle pool = graph.ImportBuffer("Particle pool", particles.Pool!, BufferState.ShaderRead, BufferState.ShaderRead, output: true);
        BufferHandle lists = graph.ImportBuffer("Particle lists", particles.Lists!, BufferState.ShaderRead, BufferState.ShaderRead, output: true);
        BufferHandle ranges = graph.ImportBuffer("Particle ranges", particles.Ranges!, BufferState.ShaderRead, BufferState.ShaderRead, output: true);
        BufferHandle args = graph.ImportBuffer("Particle draws", particles.Args!, BufferState.IndirectRead, BufferState.IndirectRead, output: true);
        BufferHandle emitters = graph.ImportBuffer("Particle emitters", particles.Emitters!, BufferState.ShaderRead, BufferState.ShaderRead, output: true);
        var handles = new ParticleHandles(pool, lists, ranges, args, emitters);

        GpuParticlePush push = PushFor(plan, frameAddress);
        if (plan.Uploads.Count > 0)
        {
            GpuBuffer staging = plan.Staging!;
            BufferHandle source = graph.ImportBuffer("Particle emitter staging", staging, BufferState.TransferSource, BufferState.TransferSource, output: true);
            graph.AddPass("Particles upload", PassType.Transfer, pass =>
            {
                pass.CopyFrom(source);
                pass.CopyTo(emitters);
                pass.Execute(context =>
                {
                    GpuBuffer table = context.Buffer(emitters);
                    foreach ((int record, ulong offset) in plan.Uploads)
                    {
                        context.Recorder.CopyBuffer(staging, table, GpuEmitter.Size, offset, (ulong)record * GpuEmitter.Size);
                    }
                });
            });
        }

        if (plan.AnyWork)
        {
            if (plan.AnyReset)
            {
                graph.AddPass("Particles reset", PassType.Compute, pass =>
                {
                    pass.ReadWrite(lists);
                    pass.ReadWrite(ranges);
                    pass.Execute(context =>
                    {
                        context.Recorder.BindPipeline(_particlePipelines.Current.Reset);
                        context.Recorder.PushConstants(push with { Threads = plan.SlotThreads });
                        context.Recorder.Dispatch((plan.SlotThreads + 63) / 64);
                    });
                });
            }

            graph.AddPass("Particles simulate", PassType.Compute, pass =>
            {
                pass.Read(emitters);
                pass.ReadWrite(pool);
                pass.ReadWrite(lists);
                pass.ReadWrite(ranges);
                if (plan.AnyCollision && depth.IsValid)
                {
                    pass.ReadSampled(depth);   // this frame's depth: what the particles bounce off
                }

                pass.Execute(context =>
                {
                    uint depthIndex = plan.AnyCollision && depth.IsValid ? context.Image(depth).SampledIndex : 0;
                    context.Recorder.BindPipeline(_particlePipelines.Current.Simulate);
                    context.Recorder.PushConstants(push with { Threads = plan.SlotThreads, Depth = depthIndex });
                    context.Recorder.Dispatch((plan.SlotThreads + 63) / 64);
                });
            });

            if (plan.SpawnThreads > 0)
            {
                graph.AddPass("Particles emit", PassType.Compute, pass =>
                {
                    pass.Read(emitters);
                    pass.ReadWrite(pool);
                    pass.ReadWrite(lists);
                    pass.ReadWrite(ranges);
                    pass.Execute(context =>
                    {
                        context.Recorder.BindPipeline(_particlePipelines.Current.Emit);
                        context.Recorder.PushConstants(push with { Threads = plan.SpawnThreads });
                        context.Recorder.Dispatch((plan.SpawnThreads + 63) / 64);
                    });
                });
            }

            graph.AddPass("Particles draw args", PassType.Compute, pass =>
            {
                pass.ReadWrite(ranges);
                pass.Write(args);
                pass.Execute(context =>
                {
                    context.Recorder.BindPipeline(_particlePipelines.Current.Args);
                    context.Recorder.PushConstants(push);
                    context.Recorder.Dispatch(((uint)plan.JobCount + 63) / 64);
                });
            });
        }

        if (plan.SortJobCount > 0)
        {
            AddParticleSort(graph, plan, push, pool, lists, ranges);
        }

        // The counters of the ranges are copied for the frame's slot: the particles alive are counted when the slot is next used.
        GpuBuffer readback = particles.ReadbackFor(slot);
        BufferHandle copy = graph.ImportBuffer("Particle counts readback", readback, BufferState.TransferDestination, BufferState.HostRead, output: true);
        int span = plan.RangeSpan;
        graph.AddPass("Particle counts", PassType.Transfer, pass =>
        {
            pass.CopyFrom(ranges);
            pass.CopyTo(copy);
            pass.Execute(context => context.Recorder.CopyBuffer(context.Buffer(ranges), readback, (ulong)span * (ulong)sizeof(GpuParticleRange)));
        });

        particles.SetReadback(slot);
        return handles;
    }

    /// <summary>
    /// "Particles sort": the ranges whose emitters sort by depth are put in order, far to near, after their lists were made (<see cref="ParticleSorting"/>): the blocks sorted in shared memory, then for ranges larger than a block
    /// the steps between blocks and the merges within them, as many stages as the largest sorted range needs, each dispatch after a barrier on what it wrote. Ranges with less alive than the stage needs have threads that return at once.
    /// </summary>
    private void AddParticleSort(RenderGraph graph, ParticleFramePlan plan, GpuParticlePush push, BufferHandle pool, BufferHandle lists, BufferHandle ranges)
    {
        GpuBuffer entries = _particles!.SortEntries!;
        BufferHandle sorting = graph.ImportBuffer("Particle sort", entries, BufferState.ShaderRead, BufferState.ShaderRead, output: true);
        graph.AddPass("Particles sort", PassType.Compute, pass =>
        {
            pass.Read(pool);
            pass.Read(ranges);
            pass.ReadWrite(lists);
            pass.ReadWrite(sorting);
            pass.Execute(context =>
            {
                CommandRecorder recorder = context.Recorder;
                ParticlePipelines pipelines = _particlePipelines.Current;
                GpuParticlePush sortPush = push with { JobCount = (uint)plan.SortJobCount, SortEntries = entries.Address };
                GpuBuffer listBuffer = context.Buffer(lists);
                bool first = true;
                foreach ((ParticleSorting.Kind kind, int k, int j) in ParticleSorting.Dispatches(plan.SortLargest))
                {
                    if (!first)
                    {
                        recorder.Barriers([], [new BufferBarrier(entries, BufferState.ShaderWrite, BufferState.ShaderWrite), new BufferBarrier(listBuffer, BufferState.ShaderWrite, BufferState.ShaderWrite)]);
                    }

                    first = false;
                    switch (kind)
                    {
                        case ParticleSorting.Kind.Local:
                            recorder.BindPipeline(pipelines.SortLocal);
                            recorder.PushConstants(sortPush);
                            recorder.Dispatch(plan.SortBlocks);
                            break;
                        case ParticleSorting.Kind.Step:
                            recorder.BindPipeline(pipelines.SortStep);
                            recorder.PushConstants(sortPush with { SortK = (uint)k, SortJ = (uint)j, Threads = plan.SortPairs });
                            recorder.Dispatch((plan.SortPairs + ParticleSorting.StepThreads - 1) / ParticleSorting.StepThreads);
                            break;
                        default:
                            recorder.BindPipeline(pipelines.SortMerge);
                            recorder.PushConstants(sortPush with { SortK = (uint)k });
                            recorder.Dispatch(plan.SortBlocks);
                            break;
                    }
                }
            });
        });
    }

    private GpuParticlePush PushFor(ParticleFramePlan plan, ulong frameAddress)
    {
        ParticleRenderer particles = _particles!;
        return new GpuParticlePush
        {
            Frame = frameAddress,
            Pool = particles.Pool!.Address,
            Lists = particles.Lists!.Address,
            Ranges = particles.Ranges!.Address,
            Jobs = plan.JobsAddress,
            Emitters = particles.Emitters!.Address,
            Args = particles.Args!.Address,
            SortEntries = particles.SortEntries?.Address ?? 0,
            SortJobs = plan.SortJobsAddress,
            Budget = (uint)particles.Budget,
            JobCount = (uint)plan.JobCount,
            Sampler = _linearClampSamplerIndex,
        };
    }

    /// <summary>
    /// "Particles": every range drawn with one indirect draw, far to near (the instances' order), into <paramref name="target"/> (the picture the exposure, the bloom and the tone mapper read), with no depth attachment: the
    /// fragment shader reads <paramref name="depth"/>, so what the scene hides is not drawn and what is close in front of it fades. With <paramref name="count"/> every particle adds the same little (<see cref="DebugView.Overdraw"/>).
    /// </summary>
    private void AddParticleDraw(RenderGraph graph, ParticleFramePlan plan, ParticleHandles handles, ImageHandle depth, ImageHandle target, ulong frameAddress, ForwardInputs lighting, bool count, PanelDraws? panels)
    {
        graph.AddPass("Particles", PassType.Graphics, pass =>
        {
            pass.ReadSampled(depth);
            pass.WriteColor(target);
            panels?.DeclareReads(pass, inScene: true);
            pass.Read(handles.Pool);
            pass.Read(handles.Lists);
            pass.Read(handles.Ranges);
            pass.Read(handles.Emitters);
            pass.ReadIndirect(handles.Args);
            if (plan.AnyLit)
            {
                // What lights a lit emitter's particles is what lights a surface: the clusters' lights, the sun's shadow map, the sky's light and the volumes of light probes (the transients of the frame that the forward pass read).
                pass.Read(lighting.ClusterLists);
                ReadSampledIfValid(pass, lighting.SunShadowMap);
                if (lighting.Sky)
                {
                    _sky!.DeclareReads(pass);
                }

                foreach (GiActive volume in lighting.Gi?.Volumes ?? [])
                {
                    pass.ReadSampled(volume.IrradianceHandle);
                    pass.ReadSampled(volume.DistanceHandle);
                    pass.Read(volume.ProbeHandle);
                }
            }

            pass.Execute(context =>
            {
                CommandRecorder recorder = context.Recorder;
                ParticlePipelines pipelines = _particlePipelines.Current;
                GpuParticlePush push = PushFor(plan, frameAddress) with { Depth = context.Image(depth).SampledIndex };
                recorder.BindIndexBuffer(_particles!.Indices!, IndexFormat.Index32);
                ParticleBlend? bound = null;
                GpuBuffer args = context.Buffer(handles.Args);
                int panel = 0;
                for (int job = 0; job < plan.Draws.Count; job++)
                {
                    (int range, ParticleBlend blend, double distance) = plan.Draws[job];
                    // The panels of the scene that are farther than this effect come first: both lists go from far to near.
                    if (panels is not null && panels.Draw(context, this, frameAddress, push.Depth, ref panel, distance))
                    {
                        bound = null;
                        recorder.BindIndexBuffer(_particles!.Indices!, IndexFormat.Index32);
                    }

                    if (bound != blend)
                    {
                        recorder.BindPipeline(count ? pipelines.Additive : blend switch { ParticleBlend.Alpha => pipelines.Alpha, ParticleBlend.Premultiplied => pipelines.Premultiplied, _ => pipelines.Additive });
                        bound = blend;
                    }

                    recorder.PushConstants(push with { Job = (uint)job });
                    ulong command = (ulong)range * 5UL * sizeof(uint);
                    if (UseDrawIndirectCount)
                    {
                        // The draw's own instance count (1) is the count of draws. A plain indirect draw that came after the forward pass's count draws was seen not to draw on Mesa's lavapipe (it took the count of the
                        // draw before it), so with the count variant available the particles use it too.
                        recorder.DrawIndexedIndirectCount(args, command, args, command + sizeof(uint), 1);
                    }
                    else
                    {
                        recorder.DrawIndexedIndirect(args, command, 1);
                    }
                }

                panels?.Draw(context, this, frameAddress, push.Depth, ref panel, double.NegativeInfinity);
            });
        });
    }
}
