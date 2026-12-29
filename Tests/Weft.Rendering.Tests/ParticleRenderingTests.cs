using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using Weft.Content;
using Weft.Content.Effects;
using Weft.Core.Assets;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Graphics;
using Weft.Graphics.Tests;
using Xunit;

namespace Weft.Rendering.Tests;

/// <summary>
/// The particles on the GPU (<c>particles_sim.slang</c>, <c>particles_draw.slang</c>): the pool and its ranges as the compute passes leave them (read back after the GPU is done), and the picture the draw makes. The tests give the
/// renderer the steps an effect instance would (<see cref="ParticleStep"/>) through a source of their own, so that the time and the spawns of each frame are exactly what a test says.
/// </summary>
public partial class ParticleRenderingTests(GpuFixture gpu) : GpuTest(gpu)
{
    private const uint Width = 192;
    private const uint Height = 108;

    private static readonly string s_shaderCache = GpuFixture.ShaderCacheFolder;

    /// <summary>What one instance does in the next frame; <see cref="Source.Settle"/> turns it into a step that only places the instance (no time, no spawns) for the frames after.</summary>
    private sealed record Spec(ulong Key, EffectAsset Effect)
    {
        public Double3 Position { get; init; }

        public Quaternion Rotation { get; init; } = Quaternion.Identity;

        public Vector3 Scale { get; init; } = Vector3.One;

        public float Dt { get; init; }

        public float Age { get; init; }

        public bool Started { get; init; }

        public bool Cleared { get; init; }

        public int[] Spawns { get; init; } = [];

        public uint Seed { get; init; } = 1;

        /// <summary>The emitter's velocity in metres per second: what <c>inheritVelocity</c> takes.</summary>
        public Vector3 Velocity { get; init; }
    }

    private sealed class Source : IRenderSource
    {
        public List<Placement> Placements { get; } = [];

        public SortedDictionary<ulong, Spec> Steps { get; } = [];

        public Func<AssetRef, TextureCaps, TextureData?>? Textures { get; set; }

        /// <summary>The point lights of the frame: where they are in the world, their colour and their intensity in candela.</summary>
        public List<(Double3 Position, Vector3 Color, float Intensity, float Range)> PointLights { get; } = [];

        /// <summary>The direction toward the sun and its illuminance (zero: no sun).</summary>
        public Vector3 ToSun { get; set; } = Vector3.UnitY;

        public float SunIlluminance { get; set; }

        public float Ambient { get; set; } = 0.1f;

        public Fog? Fog { get; set; }

        public void Gather(SceneGather into, Double3 camera)
        {
            into.Placements.AddRange(Placements);
            into.AmbientSky = new Vector3(Ambient);
            into.AmbientGround = new Vector3(Ambient);
            into.Fog = Fog;
            if (SunIlluminance > 0f)
            {
                into.SunDirection = Vector3.Normalize(ToSun);
                into.SunColor = new Vector3(SunIlluminance);
                into.SunCastsShadows = true;
            }

            foreach ((Double3 position, Vector3 color, float intensity, float range) in PointLights)
            {
                into.Lights.Add(SceneRenderer.ToGpu(LightKind.Point, position.RelativeTo(camera), Vector3.UnitY, color, intensity, range, 0f, 0f));
                into.LightCastsShadows.Add(false);
            }

            foreach (Spec spec in Steps.Values)
            {
                int start = into.ParticleSpawns.Count;
                into.ParticleSpawns.AddRange(spec.Spawns);
                into.Particles.Add(new ParticleStep(spec.Key, spec.Effect, 1u, spec.Position, spec.Rotation, spec.Scale, spec.Velocity, spec.Dt, spec.Age, spec.Started, spec.Cleared, false, 0f, spec.Seed, start, spec.Spawns.Length));
            }

            into.ParticleTextures = Textures;
        }

        public void Play(Spec spec) => Steps[spec.Key] = spec;

        public void Settle()
        {
            foreach (ulong key in Steps.Keys.ToArray())
            {
                Steps[key] = Steps[key] with { Dt = 0f, Spawns = [], Started = false, Cleared = false };
            }
        }
    }

    private sealed class Rig : IDisposable
    {
        private readonly GraphicsDevice _device;
        private readonly GpuImage _target;
        private readonly FrameLoop _loop;

        public Rig(GraphicsDevice device)
        {
            _device = device;
            Renderer = new SceneRenderer(device, cacheDirectory: s_shaderCache);
            _target = device.CreateImage(new ImageDescription(PixelFormat.R8G8B8A8Unorm, Width, Height, ImageUsage.ColorAttachment), "Particle target");
            _loop = device.CreateFrameLoop();
        }

        public SceneRenderer Renderer { get; }

        public Source Source { get; } = new();

        public RenderStats Stats => Renderer.LastStats!;

        /// <summary>Renders <paramref name="frames"/> frames; the first plays the source's steps, the ones after only place the instances. Reads the last.</summary>
        public byte[] Render(Camera camera, RenderSettings? settings = null, int frames = 1)
        {
            for (int i = 0; i < frames; i++)
            {
                Frame frame = _loop.BeginFrame()!;
                Renderer.RenderSource(frame, Source, camera, RenderTarget.Offscreen(_target), settings ?? Settings(), null);
                _loop.EndFrame(frame);
                _loop.WaitIdle();
                Source.Settle();
            }

            return _device.ReadImage(_target, ImageState.TransferSource);
        }

        /// <summary>The instances' ranges as the GPU left them.</summary>
        public ParticleRangeSnapshot[] Read() => Renderer.ReadParticles();

        public IReadOnlyList<string> Passes => [.. Renderer.LastPlan!.Passes.Where(p => !p.Culled).Select(p => p.Name)];

        public void Dispose()
        {
            _loop.WaitIdle();
            _loop.Dispose();
            _target.Dispose();
            Renderer.Dispose();
        }
    }

    private static RenderSettings Settings(bool taa = false) => new()
    {
        ExposureMode = ExposureMode.Fixed,
        Ev100 = Legacy.Ev100,
        Tonemapper = Tonemapper.PbrNeutral,
        Shadows = false,
        Taa = taa,
        SkyColor = Vector3.Zero,
    };

    private static EffectAsset Fx(params EmitterDesc[] emitters) => new() { Emitters = emitters };

    /// <summary>An emitter whose particles stay where they are born and live <paramref name="lifetime"/> seconds: what the counting tests spawn.</summary>
    private static EmitterDesc Still(int capacity = 256, float lifetime = 1f) => new()
    {
        Capacity = capacity,
        LifetimeMin = lifetime,
        LifetimeMax = lifetime,
        SpeedMin = 0f,
        SpeedMax = 0f,
        SizeMin = 0.1f,
        SizeMax = 0.1f,
        Rate = 0f,
    };

    private static Camera Looking(Double3 from, Double3 at)
    {
        var camera = new Camera { Position = from };
        camera.LookAt(at);
        return camera;
    }

    private static Camera Front() => Looking(new Double3(0, 0, 6), new Double3(0, 0, 0));

    private static Spec Burst(EffectAsset effect, int count, float dt = 0.25f, ulong key = 1) => new(key, effect) { Started = true, Dt = dt, Spawns = [count] };

    private static ModelData Wall(Vector4 color, float half = 10f)
    {
        var scene = new TestScene();
        int material = scene.AddMaterial(new MaterialData { BaseColorFactor = color, Unlit = true });
        scene.AddWall(Vector3.Zero, half, half, material);
        return scene.ToModel();
    }

    private static ModelData Floor(Vector4 color)
    {
        var scene = new TestScene();
        int material = scene.AddMaterial(new MaterialData { BaseColorFactor = color, Unlit = true });
        scene.AddGround(20f, material);
        return scene.ToModel();
    }

    private static Placement At(GpuModel model, double x, double y, double z) => new(model, new Double3(x, y, z), Quaternion.Identity, Vector3.One);

    private static (byte R, byte G, byte B) PixelAt(byte[] rgba, int x, int y)
    {
        int i = ((y * (int)Width) + x) * 4;
        return (rgba[i], rgba[i + 1], rgba[i + 2]);
    }

    private static double Brightness(byte[] rgba, int x0, int y0, int x1, int y1)
    {
        double sum = 0;
        int count = 0;
        for (int y = y0; y < y1; y++)
        {
            for (int x = x0; x < x1; x++)
            {
                (byte r, byte g, byte b) = PixelAt(rgba, x, y);
                sum += (r + g + b) / 3.0;
                count++;
            }
        }

        return sum / count;
    }

    private static double Brightness(byte[] rgba) => Brightness(rgba, 0, 0, (int)Width, (int)Height);

    /// <summary>The brightness-weighted mean column of the picture.</summary>
    private static double CentroidX(byte[] rgba)
    {
        double sum = 0;
        double weight = 0;
        for (int y = 0; y < (int)Height; y++)
        {
            for (int x = 0; x < (int)Width; x++)
            {
                (byte r, byte g, byte b) = PixelAt(rgba, x, y);
                double w = (r + g + b) / 3.0;
                sum += w * x;
                weight += w;
            }
        }

        return weight > 0 ? sum / weight : double.NaN;
    }

    private static ParticleRangeSnapshot Single(Rig rig)
    {
        ParticleRangeSnapshot[] ranges = rig.Read();
        return Assert.Single(ranges);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NoParticleIsCountedOnceTheLastEffectIsGoneOrParticlesAreOff(bool gone)
    {
        using var rig = new Rig(Device);
        rig.Source.Play(Burst(Fx(Still(capacity: 256, lifetime: 100f)), 100));
        rig.Render(Front(), frames: 6);
        Assert.Equal(100, rig.Stats.Particles);

        if (gone)
        {
            rig.Source.Steps.Clear();
        }

        RenderSettings settings = Settings();
        settings.Particles = gone;
        rig.Render(Front(), settings, frames: 6);
        Assert.Equal(0, rig.Stats.Particles);
        Assert.Equal(0, rig.Stats.ParticleInstances);
    }

    // ---- The pool ------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void ABurstIsAliveAfterOneFrameAndEveryParticleIsGoneAfterItsLife()
    {
        using var rig = new Rig(Device);
        EffectAsset effect = Fx(Still(capacity: 256, lifetime: 1f));
        rig.Source.Play(Burst(effect, 100));
        rig.Render(Front());

        ParticleRangeSnapshot range = Single(rig);
        Assert.Equal(100u, range.Range.Alive);
        Assert.Equal(100, range.Particles.Length);
        Assert.Equal(156u, range.Range.Dead);   // every slot is alive or on the free stack
        Assert.Equal(256u, range.Range.Capacity);
        Assert.All(range.Particles, p =>
        {
            Assert.InRange(p.Age, 0f, 0.25f);   // spawned somewhere in the frame's time
            Assert.Equal(1f, p.Lifetime);
        });

        // Frames that do not move time change nothing; the stats see the instance and its particles (read back some frames later).
        rig.Render(Front(), frames: 6);
        Assert.Equal(100u, Single(rig).Range.Alive);
        Assert.Equal(100, rig.Stats.Particles);
        Assert.Equal(100, rig.Renderer.ParticlesAliveOf(1));
        Assert.Equal(1, rig.Stats.ParticleInstances);
        Assert.Equal(0, rig.Stats.ParticlesDropped);

        // Part of the life passes: all still alive. Then the rest and a frame more: none, and every slot is back on the stack.
        rig.Source.Play(new Spec(1, effect) { Dt = 0.5f });
        rig.Render(Front());
        Assert.Equal(100u, Single(rig).Range.Alive);
        rig.Source.Play(new Spec(1, effect) { Dt = 0.75f });
        rig.Render(Front());
        ParticleRangeSnapshot gone = Single(rig);
        Assert.Equal(0u, gone.Range.Alive);
        Assert.Equal(256u, gone.Range.Dead);
        Assert.Empty(gone.Particles);

        // The slots can be used again, all of them.
        rig.Source.Play(new Spec(1, effect) { Dt = 0.25f, Spawns = [256] });
        rig.Render(Front());
        Assert.Equal(256u, Single(rig).Range.Alive);
        Assert.Equal(0u, Single(rig).Range.Dead);
    }

    [Fact]
    public void TheParticlesAliveAreCountedForEachInstanceAndAllOfAnInstancesEmittersAreAddedUp()
    {
        using var rig = new Rig(Device);
        EffectAsset one = Fx(Still(capacity: 64, lifetime: 10f));
        EffectAsset two = Fx(Still(capacity: 64, lifetime: 10f), Still(capacity: 64, lifetime: 10f));
        rig.Source.Play(Burst(one, 10, key: 7));
        rig.Source.Play(new Spec(9, two) { Started = true, Dt = 0.25f, Spawns = [20, 5] });
        rig.Render(Front(), frames: 6);

        Assert.Equal(10, rig.Renderer.ParticlesAliveOf(7));
        Assert.Equal(25, rig.Renderer.ParticlesAliveOf(9));
        Assert.Equal(0, rig.Renderer.ParticlesAliveOf(8));               // an entity that plays nothing
        Assert.Equal(35, rig.Stats.Particles);

        // An instance that ends is no longer counted.
        rig.Source.Steps.Remove(7);
        rig.Render(Front(), frames: 6);
        Assert.Equal(0, rig.Renderer.ParticlesAliveOf(7));
        Assert.Equal(25, rig.Renderer.ParticlesAliveOf(9));
    }

    [Fact]
    public void AnEmitterNeverHoldsMoreThanItsCapacity()
    {
        using var rig = new Rig(Device);
        EffectAsset effect = Fx(Still(capacity: 64, lifetime: 10f));
        rig.Source.Play(Burst(effect, 128));
        rig.Render(Front());
        Assert.Equal(64u, Single(rig).Range.Alive);

        // Full: another burst finds no free slot and its particles are dropped; the ones alive are still there.
        rig.Source.Play(new Spec(1, effect) { Dt = 0.1f, Spawns = [50] });
        rig.Render(Front());
        ParticleRangeSnapshot range = Single(rig);
        Assert.Equal(64u, range.Range.Alive);
        Assert.Equal(0u, range.Range.Dead);
        Assert.Equal(64, range.Particles.Select(p => p.Seed).Distinct().Count());   // no slot was given twice
    }

    [Fact]
    public void AnInstanceThatDoesNotFitTheBudgetIsSkippedAndCountedWhileTheOthersDraw()
    {
        using var rig = new Rig(Device);
        EffectAsset big = Fx(Still(capacity: 256));
        EffectAsset small = Fx(Still(capacity: 64));
        rig.Source.Play(Burst(big, 10, key: 1));
        rig.Source.Play(Burst(small, 10, key: 2));
        rig.Render(Front(), new RenderSettings { ParticleBudget = 100, ExposureMode = ExposureMode.Fixed, Ev100 = Legacy.Ev100, Shadows = false });

        Assert.Equal(1, rig.Stats.ParticleInstances);
        Assert.Equal(1, rig.Stats.ParticlesDropped);
        ParticleRangeSnapshot range = Single(rig);
        Assert.Equal(2ul, range.Key);
        Assert.Equal(10u, range.Range.Alive);
    }

    private static RenderSettings Budget(int particles) => new() { ParticleBudget = particles, ExposureMode = ExposureMode.Fixed, Ev100 = Legacy.Ev100, Shadows = false };

    [Theory]
    [InlineData(1ul, 2ul)]
    [InlineData(2ul, 1ul)]
    public void WhenThePoolIsShortTheNearestInstanceGetsIt(ulong near, ulong far)
    {
        using var rig = new Rig(Device);
        EffectAsset effect = Fx(Still(capacity: 64));
        rig.Source.Play(Burst(effect, 10, key: near) with { Position = new Double3(0, 0, 2) });
        rig.Source.Play(Burst(effect, 10, key: far) with { Position = new Double3(0, 0, -20) });
        rig.Render(Front(), Budget(100));

        Assert.Equal(1, rig.Stats.ParticlesDropped);
        Assert.Equal(near, Single(rig).Key);
    }

    [Fact]
    public void InstancesThatDoNotFitCostNothingUntilRoomIsMade()
    {
        using var rig = new Rig(Device);
        EffectAsset effect = Fx(Still(capacity: 64), Still(capacity: 64), Still(capacity: 64));
        RenderSettings settings = Budget(200);

        long Frame()
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            rig.Render(Front(), settings);
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }

        rig.Source.Play(Burst(effect, 1, key: 1) with { Position = new Double3(0, 0, 2) });
        rig.Render(Front(), settings, frames: 3);
        long alone = Frame();
        for (ulong key = 2; key < 802; key++)
        {
            rig.Source.Play(new Spec(key, effect) { Spawns = [1, 1, 1] });
        }

        rig.Render(Front(), settings, frames: 3);
        Assert.Equal(800, rig.Stats.ParticlesDropped);
        long crowded = Frame();
        Assert.True(crowded - alone < 800 * 200, $"{crowded - alone} bytes more for 800 instances that do not fit"); // the test's own source makes about 130 bytes of each

        rig.Source.Steps.Remove(1);      // the one in the pool ends: another takes its place
        rig.Render(Front(), settings);
        Assert.Equal(799, rig.Stats.ParticlesDropped);
        Assert.Equal(3, rig.Read().Length);
    }

    [Fact]
    public void ChangingTheBudgetStartsEveryInstanceAgainInTheNewPool()
    {
        using var rig = new Rig(Device);
        EffectAsset effect = Fx(Still(capacity: 64, lifetime: 10f));
        rig.Source.Play(Burst(effect, 30));
        rig.Render(Front());
        Assert.Equal(30u, Single(rig).Range.Alive);

        var smaller = new RenderSettings { ParticleBudget = 1000, ExposureMode = ExposureMode.Fixed, Ev100 = Legacy.Ev100, Shadows = false };
        rig.Render(Front(), smaller);
        Assert.Equal(1000, rig.Renderer.Particles!.Budget);
        ParticleRangeSnapshot range = Single(rig);
        Assert.Equal(0u, range.Range.Alive);        // the particles of the old pool are gone, the instance plays on in the new one
        Assert.Equal(64u, range.Range.Dead);
        rig.Source.Play(new Spec(1, effect) { Dt = 0.1f, Spawns = [5] });
        rig.Render(Front(), smaller);
        Assert.Equal(5u, Single(rig).Range.Alive);
    }

    [Fact]
    public void InstancesThatStartAndEndGiveEverythingBack()
    {
        using var rig = new Rig(Device);
        EffectAsset a = Fx(Still(capacity: 100), Still(capacity: 30));
        EffectAsset b = Fx(Still(capacity: 17));
        for (int cycle = 0; cycle < 40; cycle++)
        {
            ulong key = (ulong)(cycle % 5) + 1;
            EffectAsset effect = cycle % 2 == 0 ? a : b;
            int[] spawns = effect.Emitters.Count == 2 ? [10, 5] : [4];
            rig.Source.Play(new Spec(key, effect) { Started = true, Dt = 0.1f, Spawns = spawns });
            rig.Render(Front());
            if (cycle % 3 == 2)
            {
                rig.Source.Steps.Clear();   // all of them end
                rig.Render(Front());
            }
        }

        rig.Source.Steps.Clear();
        rig.Render(Front());
        rig.Renderer.Particles!.IdleBakeMilliseconds = 0;     // what is kept in case an effect is played again soon
        rig.Render(Front());
        Assert.Equal(0, rig.Renderer.Particles.Allocator.Used);
        Assert.Equal(0, rig.Renderer.Particles.RangesInUse);
        Assert.Equal(0, rig.Renderer.Particles.BakedEffects);
        Assert.Empty(rig.Read());
    }

    [Fact]
    public void AnInstanceWhoseFirstFrameIsAtNoPlaceIsDrawnFromWhenItIsAtOne()
    {
        using var rig = new Rig(Device);
        EffectAsset effect = Fx(Still());
        rig.Source.Play(Burst(effect, 5) with { Position = new Double3(double.NaN, 0, 0) });
        rig.Render(Front());
        Assert.Empty(rig.Read());

        rig.Source.Play(new Spec(1, effect) { Position = new Double3(1, 2, 3), Dt = 0.1f, Spawns = [5] });
        rig.Render(Front());
        ParticleRangeSnapshot range = Single(rig);
        Assert.Equal(5, range.Particles.Length);
        Assert.All(range.Particles, p => Assert.Equal(Vector3.Zero, p.Position));      // relative to where it began
    }

    [Fact]
    public void AnEffectPlayedAgainDoesNotReadItsTexturesAgainForAWhile()
    {
        using var rig = new Rig(Device);
        int read = 0;
        rig.Source.Textures = (_, _) =>
        {
            read++;
            return new TextureData("dot", PixelFormat.R8G8B8A8Unorm, 1, 1, [[255, 255, 255, 255]], false, new SamplerData(TextureFilter.Linear, false, TextureWrap.ClampToEdge, TextureWrap.ClampToEdge));
        };
        EffectAsset effect = Fx(Still() with { Texture = AssetRef.FromPath("res://dot.png") });

        void PlayAndEnd()
        {
            rig.Source.Play(Burst(effect, 5));
            rig.Render(Front());
            Assert.Equal(5u, Single(rig).Range.Alive);
            rig.Source.Steps.Clear();
            rig.Render(Front(), frames: 3);
            Assert.Empty(rig.Read());
        }

        PlayAndEnd();
        PlayAndEnd();
        Assert.Equal(1, read);

        rig.Renderer.Particles!.IdleBakeMilliseconds = 0;     // the while is over
        rig.Render(Front());
        Assert.Equal(0, rig.Renderer.Particles.BakedEffects);
        PlayAndEnd();
        Assert.Equal(2, read);
    }

    [Fact]
    public void BakesThatNoInstancePlaysMakeRoomForTheOnesThatDo()
    {
        using var rig = new Rig(Device);
        EmitterDesc[] sixteen = [.. Enumerable.Repeat(Still(capacity: 1), EffectAsset.MaxEmitters)];
        for (int i = 0; i < (ParticleRenderer.MaxEmitterRecords / EffectAsset.MaxEmitters) + 5; i++)
        {
            rig.Source.Steps.Clear();
            rig.Source.Play(new Spec((ulong)i + 1, Fx(sixteen)) { Started = true, Dt = 0.1f, Spawns = new int[sixteen.Length] });
            rig.Render(Front());
            Assert.Equal(1, rig.Stats.ParticleInstances);
        }
    }

    // ---- The simulation ------------------------------------------------------------------------------------------------------------

    /// <summary>Where a particle that is shot with velocity <paramref name="v0"/> from the origin is after <paramref name="t"/> seconds under gravity <paramref name="g"/> and drag <paramref name="k"/>.</summary>
    private static (Vector3 Position, Vector3 Velocity) Ballistic(Vector3 v0, Vector3 g, float k, double t)
    {
        if (k <= 1e-4f)
        {
            return (v0 * (float)t + (g * (float)(0.5 * t * t)), v0 + (g * (float)t));
        }

        double decay = Math.Exp(-k * t);
        Vector3 terminal = g / k;
        Vector3 velocity = terminal + ((v0 - terminal) * (float)decay);
        Vector3 position = (terminal * (float)t) + ((v0 - terminal) * (float)((1.0 - decay) / k));
        return (position, velocity);
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(0.7f)]
    public void GravityAndDragMoveAParticleAsTheirExactSolutionDoes(float drag)
    {
        using var rig = new Rig(Device);
        var gravity = new Vector3(0.5f, -9.8f, 0.25f);
        EmitterDesc emitter = Still(capacity: 8, lifetime: 100f) with
        {
            ShapeKind = EmitterShapeKind.Cone,
            ShapeAngle = 0f,
            ShapeRadius = 0f,
            SpeedMin = 2f,
            SpeedMax = 2f,
            Gravity = gravity,
            Drag = drag,
        };
        EffectAsset effect = Fx(emitter);
        var v0 = new Vector3(0f, 2f, 0f);   // a cone of no angle shoots along the emitter's up

        rig.Source.Play(Burst(effect, 1, dt: 0.0625f));
        rig.Render(Front());
        GpuParticle p = Single(rig).Particles.Single();
        (Vector3 position, Vector3 velocity) = Ballistic(v0, gravity, drag, p.Age);
        Assert.InRange(p.Age, 0f, 0.0625f);
        AssertNear(position, p.Position, 2e-3f);
        AssertNear(velocity, p.Velocity, 2e-3f);

        // Ten more fixed steps of a sixteenth of a second: the particle is where the solution says at its age (the age is what the GPU summed, so its rounding is part of the check).
        for (int step = 0; step < 10; step++)
        {
            rig.Source.Play(new Spec(1, effect) { Dt = 0.0625f });
            rig.Render(Front());
        }

        p = Single(rig).Particles.Single();
        Assert.Equal(p.Age, 0.0625f * 10 + p.Age - 0.625f, 1e-4f);
        Assert.InRange(p.Age, 0.625f, 0.6875f);
        (position, velocity) = Ballistic(v0, gravity, drag, p.Age);
        AssertNear(position, p.Position, 5e-3f);
        AssertNear(velocity, p.Velocity, 5e-3f);
    }

    private static void AssertNear(Vector3 expected, Vector3 actual, float tolerance) =>
        Assert.True((expected - actual).Length() <= tolerance, $"Expected {expected}, got {actual} (tolerance {tolerance}).");

    [Fact]
    public void TwoRenderersGiveTheSameParticlesFromTheSameSteps()
    {
        EmitterDesc emitter = Still(capacity: 512, lifetime: 1f) with
        {
            LifetimeMax = 3f,
            ShapeKind = EmitterShapeKind.Sphere,
            ShapeRadius = 1f,
            SpeedMin = 0.5f,
            SpeedMax = 2f,
            SizeMin = 0.1f,
            SizeMax = 0.3f,
            RotationMax = 3f,
            SpinMin = -1f,
            SpinMax = 1f,
            Gravity = new Vector3(0, -1f, 0),
            Drag = 0.3f,
        };
        EffectAsset effect = Fx(emitter);

        GpuParticle[] Run()
        {
            using var rig = new Rig(Device);
            rig.Source.Play(Burst(effect, 200, dt: 0.1f));
            rig.Render(Front());
            foreach (int count in new[] { 100, 50, 0, 80 })
            {
                rig.Source.Play(new Spec(1, effect) { Dt = 0.1f, Spawns = [count] });
                rig.Render(Front());
            }

            return Single(rig).Particles;
        }

        // Which slot a particle takes depends on the order the GPU's threads reach the free stack, and so does the order of the list: the set of particles does not. They are compared sorted.
        static GpuParticle[] Sorted(GpuParticle[] particles) => [.. particles.OrderBy(p => p.Seed).ThenBy(p => p.Age)];

        GpuParticle[] first = Sorted(Run());
        GpuParticle[] second = Sorted(Run());
        Assert.InRange(first.Length, 100, 512);
        Assert.Equal(first.Length, second.Length);
        for (int i = 0; i < first.Length; i++)
        {
            Assert.True(MemoryMarshal.AsBytes(new ReadOnlySpan<GpuParticle>(in first[i])).SequenceEqual(MemoryMarshal.AsBytes(new ReadOnlySpan<GpuParticle>(in second[i]))), $"Particle {i} differs: {first[i].Position} / {second[i].Position}.");
        }
    }

    // ---- Drawing -------------------------------------------------------------------------------------------------------------------

    private static EmitterDesc Glow(ParticleBlend blend = ParticleBlend.Additive, float size = 2f, float softness = 0.1f, Vector4? color = null) => Still(capacity: 8, lifetime: 100f) with
    {
        SizeMin = size,
        SizeMax = size,
        Blend = blend,
        Softness = softness,
        Color = color ?? new Vector4(1f, 1f, 1f, 1f),
    };

    [Fact]
    public void AnAdditiveParticleBrightensWhatIsBehindItAndIsHiddenBehindAWall()
    {
        using var rig = new Rig(Device);
        using GpuModel wall = rig.Renderer.CreateModel(Wall(new Vector4(0, 0, 0, 1)));
        rig.Source.Placements.Add(At(wall, 0, 0, 0));
        byte[] without = rig.Render(Front());
        Assert.Equal(0.0, Brightness(without), 1.0);

        // In front of the wall: its light is added.
        rig.Source.Play(new Spec(1, Fx(Glow())) { Started = true, Dt = 0.01f, Spawns = [1], Position = new Double3(0, 0, 2) });
        byte[] front = rig.Render(Front());
        Assert.True(Brightness(front, 80, 40, 112, 68) > 40, $"the particle lights the middle of the picture: {Brightness(front, 80, 40, 112, 68)}");
        Assert.Equal(0.0, Brightness(front, 0, 0, 20, 20), 1.0);   // far from it, nothing changed

        // A particle two meters behind the wall is not drawn.
        rig.Source.Steps.Clear();
        rig.Render(Front());
        rig.Source.Play(new Spec(2, Fx(Glow())) { Started = true, Dt = 0.01f, Spawns = [1], Position = new Double3(0, 0, -2) });
        byte[] behind = rig.Render(Front());
        Assert.Equal(1, rig.Stats.ParticleInstances);
        Assert.Equal(0.0, Brightness(behind), 1.0);
    }

    [Fact]
    public void TheParticlesAlsoDrawOnADeviceWithoutIndirectCounts()
    {
        using var rig = new Rig(Device);
        rig.Renderer.UseDrawIndirectCount = false;
        using GpuModel wall = rig.Renderer.CreateModel(Wall(new Vector4(0, 0, 0, 1)));
        rig.Source.Placements.Add(At(wall, 0, 0, 0));
        rig.Render(Front(), frames: 2);   // the second frame has the occlusion passes too
        rig.Source.Play(new Spec(1, Fx(Glow())) { Started = true, Dt = 0.01f, Spawns = [1], Position = new Double3(0, 0, 2) });
        Assert.True(Brightness(rig.Render(Front(), frames: 3), 80, 40, 112, 68) > 40);
    }

    [Fact]
    public void AParticleFadesTowardTheSurfaceItCrosses()
    {
        using var rig = new Rig(Device);
        using GpuModel floor = rig.Renderer.CreateModel(Floor(new Vector4(0, 0, 0, 1)));
        rig.Source.Placements.Add(At(floor, 0, 0, 0));
        Camera camera = Looking(new Double3(0, 1.5, 5), new Double3(0, 0.3, 0));

        byte[] Render(float softness)
        {
            rig.Source.Steps.Clear();
            rig.Render(camera);
            rig.Source.Play(new Spec(1, Fx(Glow(size: 4f, softness: softness))) { Started = true, Dt = 0.01f, Spawns = [1], Position = new Double3(0, 0.5, 0) });
            return rig.Render(camera);
        }

        byte[] hard = Render(0f);
        byte[] soft = Render(1f);
        int x = (int)Width / 2;

        // Down a column, from the picture's top: where the hard particle is lit, the soft one is as lit or less, and the ratio falls the closer the pixel is to where the particle meets the floor (the bottom of the lit run).
        var rows = new List<(int Y, double Hard, double Soft)>();
        for (int y = 0; y < (int)Height; y++)
        {
            (byte hr, byte hg, byte hb) = PixelAt(hard, x, y);
            (byte sr, byte sg, byte sb) = PixelAt(soft, x, y);
            double h = (hr + hg + hb) / 3.0;
            if (h >= 12)
            {
                rows.Add((y, h, (sr + sg + sb) / 3.0));
            }
        }

        Assert.True(rows.Count >= 10, $"the particle covers some rows ({rows.Count})");
        int line = rows[^1].Y;   // the lowest lit row: the floor starts below it
        List<(int Y, double Ratio)> ratios = [.. rows.Select(r => (r.Y, Ratio: r.Soft / r.Hard))];
        Assert.All(rows, r => Assert.True(r.Soft <= r.Hard + 2.0, $"row {r.Y}: soft {r.Soft} hard {r.Hard}"));
        double nearLine = ratios.Where(r => line - r.Y <= 1).Average(r => r.Ratio);
        double away = ratios.Where(r => line - r.Y >= 8).Average(r => r.Ratio);
        Assert.True(nearLine < 0.35, $"the particle is nearly gone at the floor: {nearLine}");
        Assert.True(away > nearLine + 0.3, $"and strong away from it: {away} against {nearLine}");

        // Going up from the line the ratio only rises (a little slack for the 8 bits of the picture).
        double previous = 0;
        foreach ((int y, double ratio) in ratios.OrderByDescending(r => r.Y))
        {
            Assert.True(ratio >= previous - 0.06, $"row {y}: {ratio} after {previous}");
            previous = Math.Max(previous, ratio);
        }
    }

    [Fact]
    public void ABlackParticleOfTheAlphaBlendDarkensABrightBackground()
    {
        using var rig = new Rig(Device);
        using GpuModel wall = rig.Renderer.CreateModel(Wall(new Vector4(1, 1, 1, 1)));
        rig.Source.Placements.Add(At(wall, 0, 0, 0));
        byte[] without = rig.Render(Front());
        double before = Brightness(without, 88, 48, 104, 60);
        Assert.True(before > 150, $"the wall is bright: {before}");

        rig.Source.Play(new Spec(1, Fx(Glow(ParticleBlend.Alpha, size: 4f, color: new Vector4(0, 0, 0, 1)))) { Started = true, Dt = 0.01f, Spawns = [1], Position = new Double3(0, 0, 2) });
        byte[] with = rig.Render(Front());
        Assert.True(Brightness(with, 88, 48, 104, 60) < before * 0.25, $"the middle is dark: {Brightness(with, 88, 48, 104, 60)} (was {before})");
        Assert.Equal(before, Brightness(with, 0, 0, 20, 20), 2.0);
    }

    [Fact]
    public void AFlipbookShowsTheFrameOfTheParticlesAge()
    {
        using var rig = new Rig(Device);
        using GpuModel wall = rig.Renderer.CreateModel(Wall(new Vector4(0, 0, 0, 1)));
        rig.Source.Placements.Add(At(wall, 0, 0, 0));

        // Four frames of a 2x2 sheet: red, green, blue, white (the first row first).
        byte[] texels =
        [
            255, 0, 0, 255, 0, 255, 0, 255,
            0, 0, 255, 255, 255, 255, 255, 255,
        ];
        var sheet = new TextureData("sheet", PixelFormat.R8G8B8A8Unorm, 2, 2, [texels], false, new SamplerData(TextureFilter.Linear, false, TextureWrap.ClampToEdge, TextureWrap.ClampToEdge));
        AssetRef reference = AssetRef.FromPath("res://sheet.png");
        rig.Source.Textures = (asked, _) => asked == reference ? sheet : null;
        EmitterDesc emitter = Glow(ParticleBlend.Alpha, size: 3f) with
        {
            LifetimeMin = 4f,
            LifetimeMax = 4f,
            Texture = reference,
            FlipbookColumns = 2,
            FlipbookRows = 2,
            FrameOverLife = true,
        };
        EffectAsset effect = Fx(emitter);

        // The age is between 0 and a quarter of a second after the first step, then grows by the steps: a frame lasts a quarter of the life, a second.
        (float Step, (bool R, bool G, bool B) Expected)[] plan =
        [
            (0.25f, (true, false, false)),   // age 0.25 to 0.5: the first frame
            (1.0f, (false, true, false)),    // 1.25 to 1.5: the second
            (1.0f, (false, false, true)),    // 2.25 to 2.5: the third
            (1.0f, (true, true, true)),      // 3.25 to 3.5: the fourth
        ];

        rig.Source.Play(new Spec(1, effect) { Started = true, Dt = 0.25f, Spawns = [1], Position = new Double3(0, 0, 2) });
        for (int i = 0; i < plan.Length; i++)
        {
            if (i > 0)
            {
                rig.Source.Play(new Spec(1, effect) { Dt = plan[i].Step, Position = new Double3(0, 0, 2) });
            }

            // Several frames: the texture is streamed in, the first frames may show a coarser level of the same colours.
            byte[] image = rig.Render(Front(), frames: 4);
            (byte r, byte g, byte b) = PixelAt(image, (int)Width / 2, (int)Height / 2);
            (bool expectR, bool expectG, bool expectB) = plan[i].Expected;
            bool Matches(byte channel, bool on) => on ? channel > 150 : channel < 60;
            Assert.True(Matches(r, expectR) && Matches(g, expectG) && Matches(b, expectB), $"frame {i}: ({r}, {g}, {b})");
        }
    }

    // ---- Where the particles are ---------------------------------------------------------------------------------------------------

    [Fact]
    public void ALocalSpaceEmitterTakesItsParticlesWhenItMovesAndAWorldSpaceOneDoesNot()
    {
        double Moved(EmitterSpace space)
        {
            using var rig = new Rig(Device);
            using GpuModel wall = rig.Renderer.CreateModel(Wall(new Vector4(0, 0, 0, 1)));   // a black background: the centroid is of the particle alone
            rig.Source.Placements.Add(At(wall, 0, 0, -1));
            EffectAsset effect = Fx(Glow(size: 1f) with { Space = space });
            rig.Source.Play(new Spec(1, effect) { Started = true, Dt = 0.01f, Spawns = [1] });
            double start = CentroidX(rig.Render(Front()));
            Assert.InRange(start, Width / 2.0 - 2, Width / 2.0 + 2);

            // The emitter goes two meters to the right in the next steps.
            rig.Source.Play(new Spec(1, effect) { Dt = 0.01f, Position = new Double3(2, 0, 0) });
            double after = CentroidX(rig.Render(Front()));
            return after - start;
        }

        Assert.InRange(Moved(EmitterSpace.World), -1.0, 1.0);
        Assert.True(Moved(EmitterSpace.Local) > 15.0, "the particle follows the emitter to the right");
    }

    [Fact]
    public void AnEmitterThatTravelsFarTakesItsAnchorWithItAndItsParticlesStayWhereTheyAre()
    {
        using var rig = new Rig(Device);
        EffectAsset effect = Fx(Still(lifetime: 100f));
        rig.Source.Play(new Spec(1, effect) { Started = true, Dt = 0.1f, Spawns = [1] });
        rig.Render(Front());
        foreach (double x in new[] { 3000, 6000.5, 1_000_000.25 })
        {
            rig.Source.Play(new Spec(1, effect) { Dt = 0.1f, Spawns = [1], Position = new Double3(x, 0, 0) });
            rig.Render(Front());
        }

        rig.Source.Play(new Spec(1, effect) { Dt = 0.1f, Spawns = [1], Position = new Double3(1_000_000.375, 0, 0) });
        rig.Render(Front());

        // Each was born half way between two places of the emitter; they are relative to where the emitter was in the frame before the last.
        float[] expected = [-1_000_000.25f, -998_500.25f, -995_500f, -496_999.875f, 0.0625f];
        Assert.Equal(expected, Single(rig).Particles.Select(p => p.Position.X).Order());
    }

    [Fact]
    public void AnEmitterAMillionMetersFromTheOriginDrawsTheSamePictureAsOneAtTheOrigin()
    {
        EmitterDesc emitter = Glow(size: 0.4f) with
        {
            Capacity = 256,
            LifetimeMin = 5f,
            LifetimeMax = 5f,
            ShapeKind = EmitterShapeKind.Sphere,
            ShapeRadius = 0.5f,
            SpeedMin = 0.2f,
            SpeedMax = 0.8f,
        };
        EffectAsset effect = Fx(emitter);

        byte[] Picture(double x, double z)
        {
            using var rig = new Rig(Device);
            var at = new Double3(x, 0, z);
            rig.Source.Play(new Spec(1, effect) { Started = true, Dt = 0.1f, Spawns = [200], Position = at });
            rig.Render(Looking(at + new Double3(0, 0, 4), at));
            rig.Source.Play(new Spec(1, effect) { Dt = 0.4f, Position = at });
            return rig.Render(Looking(at + new Double3(0, 0, 4), at));
        }

        byte[] near = Picture(0, 0);
        byte[] far = Picture(1_000_000, 1_000_000);
        Assert.True(Brightness(near) > 2, $"something was drawn: {Brightness(near)}");
        int worst = 0;
        for (int i = 0; i < near.Length; i++)
        {
            worst = Math.Max(worst, Math.Abs(near[i] - far[i]));
        }

        Assert.True(worst <= 1, $"the pictures differ by up to {worst} levels");
    }

    // ---- The frame's passes --------------------------------------------------------------------------------------------------------

    [Fact]
    public void ThePassesAreThereOnlyWhenEffectsPlayAndTheyAreDrawn()
    {
        using var rig = new Rig(Device);
        rig.Render(Front());
        Assert.False(rig.Renderer.LastFrameDrewParticles);
        Assert.DoesNotContain(rig.Passes, name => name.StartsWith("Particle", StringComparison.Ordinal));

        EffectAsset effect = Fx(Glow());
        rig.Source.Play(Burst(effect, 4, dt: 0.1f));
        rig.Render(Front());
        Assert.True(rig.Renderer.LastFrameDrewParticles);
        foreach (string name in new[] { "Particles upload", "Particles reset", "Particles simulate", "Particles emit", "Particles draw args", "Particles" })
        {
            Assert.Contains(name, rig.Passes);
        }

        // A frame that only places the instance draws it, with nothing to simulate.
        rig.Render(Front());
        Assert.Contains("Particles", rig.Passes);
        Assert.DoesNotContain("Particles simulate", rig.Passes);
        Assert.DoesNotContain("Particles reset", rig.Passes);

        // Off, they are not drawn and everything the pool held is let go.
        rig.Render(Front(), new RenderSettings { Particles = false, ExposureMode = ExposureMode.Fixed, Ev100 = Legacy.Ev100 });
        Assert.False(rig.Renderer.LastFrameDrewParticles);
        Assert.DoesNotContain(rig.Passes, name => name.StartsWith("Particle", StringComparison.Ordinal));
        Assert.Equal(0, rig.Renderer.Particles!.Allocator.Used);
    }

    [Fact]
    public void ThePathTracerDrawsNoParticles()
    {
        if (!Device.SupportsRayQuery)
        {
            Assert.Skip($"{Device.Name} cannot trace rays (acceleration structures and ray queries).");
        }

        using var rig = new Rig(Device);
        rig.Source.Play(Burst(Fx(Glow()), 4, dt: 0.1f));
        rig.Render(Front(), new RenderSettings { PathTracing = true, PathTracerSamples = 4, ExposureMode = ExposureMode.Fixed, Ev100 = Legacy.Ev100 });
        Assert.False(rig.Renderer.LastFrameDrewParticles);
        Assert.DoesNotContain(rig.Passes, name => name.StartsWith("Particle", StringComparison.Ordinal));
    }

    [Fact]
    public void TheParticlesAreNotInTheAntiAliasingHistory()
    {
        using var rig = new Rig(Device);
        using GpuModel wall = rig.Renderer.CreateModel(Wall(new Vector4(0.2f, 0.2f, 0.2f, 1)));
        rig.Source.Placements.Add(At(wall, 0, 0, 0));
        RenderSettings settings = Settings(taa: true);

        double baseline = Brightness(rig.Render(Front(), settings, frames: 12));

        rig.Source.Play(new Spec(1, Fx(Glow(size: 3f))) { Started = true, Dt = 0.01f, Spawns = [1], Position = new Double3(0, 0, 2) });
        double lit = Brightness(rig.Render(Front(), settings, frames: 12));
        Assert.True(lit > baseline + 10, $"the particle is drawn with TAA on: {lit} against {baseline}");
        Assert.Contains("Particles", rig.Passes);

        // The particle is gone: the next frame is the scene alone, as the history (which never had the particle) has it.
        rig.Source.Steps.Clear();
        double gone = Brightness(rig.Render(Front(), settings));
        Assert.Equal(baseline, gone, 1.0);
    }
}
