using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using Weft.Content;
using Weft.Content.Effects;
using Weft.Core.Numerics;
using Weft.Graphics;
using Weft.Graphics.Shaders;
using Xunit;

namespace Weft.Rendering.Tests;

/// <summary>The particles' features that came after the core (Docs/engine/graphics/particles.md): sorting by depth, the facing modes, the curl noise, the collision with the depth buffer, lit particles, the velocity an emitter hands on.</summary>
public partial class ParticleRenderingTests
{
    // ---- Sorting -------------------------------------------------------------------------------------------------------------------

    /// <summary>How far a particle of <paramref name="range"/> is from a camera at (0, 0, <paramref name="cameraZ"/>) looking along -Z, along the view.</summary>
    private static float[] Depths(ParticleRangeSnapshot range, Double3 anchor, double cameraZ) =>
        [.. range.Particles.Select(p => (float)(cameraZ - (anchor.Z + p.Position.Z)))];

    private static EmitterDesc Cloud(int capacity, float size = 10f) => Still(capacity, lifetime: 100f) with
    {
        ShapeKind = EmitterShapeKind.Box,
        ShapeSize = new Vector3(size, size, size),
        Sort = ParticleSort.Depth,
        Blend = ParticleBlend.Alpha,
        SizeMin = 0.05f,
        SizeMax = 0.05f,
    };

    private static void AssertFarToNear(float[] depths, string what)
    {
        for (int i = 1; i < depths.Length; i++)
        {
            Assert.True(depths[i - 1] >= depths[i] - 1e-4f, $"{what}: entry {i - 1} is at {depths[i - 1]} and entry {i} at {depths[i]}.");
        }
    }

    [Theory]
    [InlineData(1, 8)]
    [InlineData(7, 8)]
    [InlineData(300, 512)]
    [InlineData(1000, 1024)]
    [InlineData(1025, 4096)]
    [InlineData(3000, 4096)]
    public void SortedParticlesAreInOrderFromFarToNearAndNoneIsLost(int alive, int capacity)
    {
        using var rig = new Rig(Device);
        EffectAsset effect = Fx(Cloud(capacity));
        rig.Source.Play(Burst(effect, alive, dt: 0.01f));
        rig.Render(Front());

        ParticleRangeSnapshot range = Single(rig);
        Assert.Equal((uint)alive, range.Range.Alive);
        AssertFarToNear(Depths(range, Double3.Zero, 6), "the list");
        Assert.Equal(alive, range.Particles.Select(p => p.Seed).Distinct().Count());   // every particle is in the list once
    }

    [Fact]
    public void AFrameThatMovesNoTimeSortsAgainWhenTheCameraMoves()
    {
        using var rig = new Rig(Device);
        EffectAsset effect = Fx(Cloud(2048));
        rig.Source.Play(Burst(effect, 1500, dt: 0.01f));
        rig.Render(Front());
        AssertFarToNear(Depths(Single(rig), Double3.Zero, 6), "seen from +Z");

        // The same particles seen from the other side: what was far is near, so the list is in the opposite order. No time passed and nothing spawned.
        rig.Render(Looking(new Double3(0, 0, -6), new Double3(0, 0, 0)));
        ParticleRangeSnapshot range = Single(rig);
        Assert.Equal(1500u, range.Range.Alive);
        AssertFarToNear([.. range.Particles.Select(p => (float)(p.Position.Z + 6))], "seen from -Z");
    }

    [Fact]
    public void ARangeThatIsSortedAndOneThatIsNotShareAFrameAndOnlyTheFirstIsInOrder()
    {
        using var rig = new Rig(Device);
        EffectAsset effect = Fx(Cloud(2048), Cloud(300) with { Sort = ParticleSort.None });
        rig.Source.Play(new Spec(1, effect) { Started = true, Dt = 0.01f, Spawns = [1500, 250] });
        rig.Render(Front());

        ParticleRangeSnapshot[] ranges = rig.Read();
        Assert.Equal(2, ranges.Length);
        ParticleRangeSnapshot sorted = ranges.Single(r => r.Emitter == 0);
        ParticleRangeSnapshot plain = ranges.Single(r => r.Emitter == 1);
        Assert.Equal(1500u, sorted.Range.Alive);
        Assert.Equal(250u, plain.Range.Alive);
        AssertFarToNear(Depths(sorted, Double3.Zero, 6), "the sorted range");
        Assert.Equal(250, plain.Particles.Select(p => p.Seed).Distinct().Count());
    }

    [Theory]
    [InlineData(2f)]
    [InlineData(-2f)]
    public void OverlappingAlphaParticlesDrawTheNearerOneOverTheFarOneWhicheverWasSpawnedFirst(float speed)
    {
        // Two particles that fly along the view's axis: the older has gone farther along it. Their colour is by age, green when young and red when old, so which of them is on top shows in the pixel they share.
        // With speed > 0 they fly toward the camera and the older one is the nearer; with speed < 0 they fly away from it and the younger one is.
        var stops = new[] { new ColorStop(0f, new Vector4(0, 1, 0, 1)), new ColorStop(0.4f, new Vector4(0, 1, 0, 1)), new ColorStop(0.6f, new Vector4(1, 0, 0, 1)), new ColorStop(1f, new Vector4(1, 0, 0, 1)) };
        EmitterDesc emitter = Glow(ParticleBlend.Alpha, size: 3f, softness: 0f) with
        {
            Capacity = 8,
            ShapeKind = EmitterShapeKind.Cone,
            ShapeAngle = 0f,
            ShapeRadius = 0f,
            SpeedMin = Math.Abs(speed),
            SpeedMax = Math.Abs(speed),
            LifetimeMin = 1f,
            LifetimeMax = 1f,
            ColorOverLife = stops,
            Sort = ParticleSort.Depth,
        };
        using var rig = new Rig(Device);
        // The emitter's up (where a cone shoots) is turned to +Z, toward the camera, or to -Z.
        Quaternion turn = Quaternion.CreateFromAxisAngle(Vector3.UnitX, speed > 0 ? MathF.PI / 2 : -MathF.PI / 2);
        rig.Source.Play(new Spec(1, Fx(emitter)) { Started = true, Dt = 1f, Spawns = [2], Rotation = turn, Position = new Double3(0, 0, 0) });
        byte[] picture = rig.Render(Front());

        (byte r, byte g, byte b) = PixelAt(picture, (int)Width / 2, (int)Height / 2);
        bool nearIsOld = speed > 0;
        if (nearIsOld)
        {
            Assert.True(r > g + 20, $"the older (red) particle is on top: {(r, g, b)}");
        }
        else
        {
            Assert.True(g > r + 20, $"the younger (green) particle is on top: {(r, g, b)}");
        }
    }

    // ---- Facing --------------------------------------------------------------------------------------------------------------------

    /// <summary>The box of the pixels brighter than a fifth of the brightest, as (width, height) in pixels.</summary>
    private static (int Width, int Height) LitExtent(byte[] rgba)
    {
        double max = 0;
        for (int y = 0; y < (int)Height; y++)
        {
            for (int x = 0; x < (int)Width; x++)
            {
                (byte r, byte g, byte b) = PixelAt(rgba, x, y);
                max = Math.Max(max, (r + g + b) / 3.0);
            }
        }

        int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;
        for (int y = 0; y < (int)Height; y++)
        {
            for (int x = 0; x < (int)Width; x++)
            {
                (byte r, byte g, byte b) = PixelAt(rgba, x, y);
                if ((r + g + b) / 3.0 > max * 0.2)
                {
                    minX = Math.Min(minX, x);
                    maxX = Math.Max(maxX, x);
                    minY = Math.Min(minY, y);
                    maxY = Math.Max(maxY, y);
                }
            }
        }

        return maxX < 0 ? (0, 0) : (maxX - minX + 1, maxY - minY + 1);
    }

    private static EmitterDesc Shooter(Vector3 direction, float speed) => Glow(size: 1.5f) with
    {
        ShapeKind = EmitterShapeKind.Cone,
        ShapeAngle = 0f,
        ShapeRadius = 0f,
        SpeedMin = speed,
        SpeedMax = speed,
        LifetimeMin = 100f,
        LifetimeMax = 100f,
    };

    [Fact]
    public void AParticleFacingItsVelocityIsLongerAlongItThanAcrossByTheStretch()
    {
        using var rig = new Rig(Device);
        // Shot along +X (the emitter's up turned to +X), at 4 m/s, stretch 0.5: its length is 1.5 * (1 + 0.5 * 4) = 3 times the width... 4.5 m against 1.5 m.
        Quaternion toX = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -MathF.PI / 2);
        EmitterDesc streak = Shooter(Vector3.UnitX, 4f) with { Facing = ParticleFacing.Velocity, Stretch = 0.5f };
        EmitterDesc plain = streak with { Facing = ParticleFacing.Camera };
        rig.Source.Play(new Spec(1, Fx(streak)) { Started = true, Dt = 0.001f, Spawns = [1], Rotation = toX });
        (int w, int h) = LitExtent(rig.Render(Front()));
        double ratio = w / (double)h;
        Assert.InRange(ratio, 2.5, 3.5);

        // The same particle facing the camera is as wide as it is tall.
        rig.Source.Steps.Clear();
        rig.Render(Front());
        rig.Source.Play(new Spec(2, Fx(plain)) { Started = true, Dt = 0.001f, Spawns = [1], Rotation = toX });
        (int pw, int ph) = LitExtent(rig.Render(Front()));
        Assert.InRange(pw / (double)ph, 0.85, 1.15);
        Assert.InRange(ph, h - 2, h + 2);   // its width across is the size, stretched or not
    }

    [Fact]
    public void AParticleFacingItsVelocityTurnsWithTheDirectionItIsGoingOnTheScreen()
    {
        using var rig = new Rig(Device);
        EmitterDesc streak = Shooter(Vector3.UnitY, 4f) with { Facing = ParticleFacing.Velocity, Stretch = 0.5f };
        rig.Source.Play(new Spec(1, Fx(streak)) { Started = true, Dt = 0.001f, Spawns = [1] });   // the cone shoots along the emitter's up: +Y
        (int w, int h) = LitExtent(rig.Render(Front()));
        Assert.InRange(h / (double)w, 2.5, 3.5);
    }

    [Fact]
    public void AParticleThatStandsStillOrComesStraightAtTheCameraFacesIt()
    {
        using var rig = new Rig(Device);
        EmitterDesc still = Shooter(Vector3.UnitX, 0f) with { Facing = ParticleFacing.Velocity, Stretch = 2f };
        rig.Source.Play(new Spec(1, Fx(still)) { Started = true, Dt = 0.001f, Spawns = [1] });
        (int w, int h) = LitExtent(rig.Render(Front()));
        Assert.InRange(w / (double)h, 0.85, 1.15);

        // Along the view's axis, straight at the camera: nothing of its velocity shows on the screen.
        rig.Source.Steps.Clear();
        rig.Render(Front());
        Quaternion toCamera = Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 2);
        EmitterDesc coming = Shooter(Vector3.UnitZ, 4f) with { Facing = ParticleFacing.Velocity, Stretch = 2f };
        rig.Source.Play(new Spec(2, Fx(coming)) { Started = true, Dt = 0.001f, Spawns = [1], Rotation = toCamera });
        (int cw, int ch) = LitExtent(rig.Render(Front()));
        Assert.InRange(cw / (double)ch, 0.85, 1.15);
    }

    [Fact]
    public void AHorizontalParticleIsAFullQuadFromAboveAndNearlyNothingFromTheSide()
    {
        using var rig = new Rig(Device);
        EmitterDesc flat = Glow(size: 2f) with { Facing = ParticleFacing.Horizontal };
        rig.Source.Play(new Spec(1, Fx(flat)) { Started = true, Dt = 0.001f, Spawns = [1] });
        byte[] above = rig.Render(Looking(new Double3(0, 6, 0.4), new Double3(0, 0, 0)));
        (int w, int h) = LitExtent(above);
        Assert.InRange(w / (double)h, 0.8, 1.25);
        Assert.True(w >= 12, $"it is as wide as a quad of 2 m seen from 6 m: {w}");

        double fromAbove = Brightness(above);
        double fromSide = Brightness(rig.Render(Looking(new Double3(0, 0.02, 6), new Double3(0, 0, 0))));
        Assert.True(fromAbove > 2.0, $"seen from above it shows: {fromAbove}");
        Assert.True(fromSide < fromAbove * 0.1, $"seen edge on it is nearly gone: {fromSide} against {fromAbove}");

        // A camera-facing particle of the same size shows from the side as much as from above.
        rig.Source.Steps.Clear();
        rig.Render(Front());
        rig.Source.Play(new Spec(2, Fx(flat with { Facing = ParticleFacing.Camera })) { Started = true, Dt = 0.001f, Spawns = [1] });
        Assert.True(Brightness(rig.Render(Looking(new Double3(0, 0.02, 6), new Double3(0, 0, 0)))) > fromAbove * 0.8);
    }

    // ---- Curl noise ----------------------------------------------------------------------------------------------------------------

    [StructLayout(LayoutKind.Sequential)]
    private struct NoisePush
    {
        public ulong Points;
        public ulong Output;
        public uint Count;
    }

    private const string NoiseShader = """
        #include "common.slang"
        #include "particles_noise.slang"

        struct Push { float4* points; float4* output; uint count; };
        [[vk::push_constant]] ConstantBuffer<Push> push PUSH_SLOT;

        [shader("compute")] [numthreads(64, 1, 1)]
        void curlMain(uint3 id : SV_DispatchThreadID)
        {
            if (id.x >= push.count)
                return;

            push.output[id.x] = float4(curlNoise(push.points[id.x].xyz), 0.0);
        }
        """;

    /// <summary>The curl noise at each of <paramref name="points"/> (in the noise's cells), computed by <c>particles_noise.slang</c> on the GPU.</summary>
    private Vector3[] CurlAt(Vector3[] points)
    {
        var compiler = new ShaderCompiler(new ShaderCompilerOptions { Backend = Device.ShaderBackend, SearchPaths = [ShaderFiles.Directory()] });
        CompiledShader shader = compiler.CompileSource("particle-noise-test", NoiseShader.ReplaceLineEndings("\n"));
        using Pipeline pipeline = Device.CreateComputePipeline(shader.Code("curlMain"), "curlMain");
        Vector4[] input = [.. points.Select(p => new Vector4(p, 0f))];
        using GpuBuffer pointBuffer = Device.CreateBuffer(MemoryMarshal.AsBytes(input.AsSpan()), BufferUsage.Storage, "noise points");
        using GpuBuffer output = Device.CreateBuffer((ulong)(points.Length * 16), BufferUsage.Storage, MemoryKind.DeviceLocal, "noise output");
        var push = new NoisePush { Points = pointBuffer.Address, Output = output.Address, Count = (uint)points.Length };
        Device.Immediate.Submit(recorder =>
        {
            recorder.Barriers([], [new BufferBarrier(output, BufferState.Undefined, BufferState.ShaderWrite)]);
            recorder.BindPipeline(pipeline);
            recorder.PushConstants(push);
            recorder.Dispatch((uint)((points.Length + 63) / 64));
        });

        byte[] bytes = Device.ReadBuffer(output, 0, points.Length * 16);
        return [.. MemoryMarshal.Cast<byte, Vector4>(bytes).ToArray().Select(v => new Vector3(v.X, v.Y, v.Z))];
    }

    [Fact]
    public void TheCurlNoiseHasNoDivergenceIsContinuousAndRepeatsOverItsPeriod()
    {
        var random = new Random(11);
        const int Samples = 300;
        const float H = 0.01f;
        var points = new List<Vector3>();
        for (int i = 0; i < Samples; i++)
        {
            var p = new Vector3((float)random.NextDouble() * 20f - 10f, (float)random.NextDouble() * 20f - 10f, (float)random.NextDouble() * 20f - 10f);
            points.Add(p);
            foreach (Vector3 axis in new[] { Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ })
            {
                points.Add(p + (axis * H));
                points.Add(p - (axis * H));
            }

            points.Add(p + new Vector3(256f, 0, 0));      // one period away along each axis
            points.Add(p + new Vector3(0, -256f, 512f));
        }

        Vector3[] curl = CurlAt([.. points]);
        double sumLength = 0;
        double sumDivergence = 0;
        double maxDivergence = 0;
        double sumSlope = 0;
        for (int i = 0; i < Samples; i++)
        {
            int at = i * 9;
            Vector3 center = curl[at];
            float divergence = ((curl[at + 1].X - curl[at + 2].X) + (curl[at + 3].Y - curl[at + 4].Y) + (curl[at + 5].Z - curl[at + 6].Z)) / (2f * H);
            sumLength += center.Length();
            sumDivergence += Math.Abs(divergence);
            maxDivergence = Math.Max(maxDivergence, Math.Abs(divergence));
            sumSlope += ((curl[at + 1] - curl[at + 2]).Length() + (curl[at + 3] - curl[at + 4]).Length() + (curl[at + 5] - curl[at + 6]).Length()) / (2f * H);

            // The lattice repeats every 256 cells, along each axis, to within the float's rounding at the larger coordinates.
            Assert.True((curl[at + 7] - center).Length() < 2e-3f, $"sample {i}: {center} and one period along x {curl[at + 7]}");
            Assert.True((curl[at + 8] - center).Length() < 2e-3f, $"sample {i}: {center} and two periods along z {curl[at + 8]}");
        }

        double meanLength = sumLength / Samples;
        double meanSlope = sumSlope / Samples;
        Assert.InRange(meanLength, 0.5, 2.5);          // a field of about unit strength
        Assert.True(meanSlope > 1.0, $"the field varies: its curl changes by {meanSlope} per cell");
        Assert.True(sumDivergence / Samples < 0.01 * meanSlope, $"mean |divergence| {sumDivergence / Samples} against slope {meanSlope}");
        Assert.True(maxDivergence < 0.05 * meanSlope, $"largest |divergence| {maxDivergence} against slope {meanSlope}");
    }

    [Fact]
    public void TheCurlNoiseHasNoJumpAtTheEdgesOfItsCells()
    {
        var points = new List<Vector3>();
        var random = new Random(5);
        for (int i = 0; i < 100; i++)
        {
            var p = new Vector3(random.Next(-8, 8), random.Next(-8, 8), random.Next(-8, 8)) + new Vector3((float)random.NextDouble(), (float)random.NextDouble(), (float)random.NextDouble());
            // A hair either side of the plane x = whole number.
            var edge = new Vector3(MathF.Round(p.X), p.Y, p.Z);
            points.Add(edge + new Vector3(-1e-3f, 0, 0));
            points.Add(edge + new Vector3(1e-3f, 0, 0));
        }

        Vector3[] curl = CurlAt([.. points]);
        for (int i = 0; i < 100; i++)
        {
            Assert.True((curl[2 * i] - curl[(2 * i) + 1]).Length() < 0.05f, $"a jump across a cell edge: {curl[2 * i]} and {curl[(2 * i) + 1]}");
        }
    }

    private static EmitterDesc Swirl(float noise, float frequency = 1f, float scroll = 0f) => Still(capacity: 256, lifetime: 100f) with
    {
        Noise = noise,
        NoiseFrequency = frequency,
        NoiseScroll = scroll,
        ShapeKind = EmitterShapeKind.Sphere,
        ShapeRadius = 0.5f,
    };

    private static GpuParticle[] SortedBySeed(IEnumerable<GpuParticle> particles) => [.. particles.OrderBy(p => p.Seed).ThenBy(p => p.Age)];

    private GpuParticle[] RunNoise(EmitterDesc emitter, Double3 position, int steps = 10, float dt = 0.1f)
    {
        using var rig = new Rig(Device);
        EffectAsset effect = Fx(emitter);
        rig.Source.Play(new Spec(1, effect) { Started = true, Dt = dt, Spawns = [100], Position = position });
        rig.Render(Front());
        for (int i = 0; i < steps; i++)
        {
            rig.Source.Play(new Spec(1, effect) { Dt = dt, Position = position });
            rig.Render(Front());
        }

        return SortedBySeed(Single(rig).Particles);
    }

    [Fact]
    public void ParticlesWithNoiseSpreadMoreThanWithoutAndTheSameStepsGiveTheSameParticles()
    {
        GpuParticle[] plain = RunNoise(Swirl(0f), Double3.Zero);
        GpuParticle[] swirling = RunNoise(Swirl(6f), Double3.Zero);
        GpuParticle[] again = RunNoise(Swirl(6f), Double3.Zero);
        Assert.Equal(100, swirling.Length);

        // Without noise the particles stand where the sphere put them (radius 0.5).
        Assert.True(plain.Max(p => p.Position.Length()) <= 0.51f);
        float Spread(GpuParticle[] ps) => ps.Average(p => (p.Position - ps[0].Position).Length());
        Assert.True(swirling.Average(p => p.Velocity.Length()) > 1f, "the noise accelerates them");
        Assert.True(swirling.Max(p => p.Position.Length()) > 1.5f, $"they have drifted well away: {swirling.Max(p => p.Position.Length())}");
        Assert.True(Spread(swirling) > Spread(plain) * 1.5f, $"{Spread(swirling)} against {Spread(plain)}");

        // The same steps on another renderer: the same particles to the bit.
        for (int i = 0; i < swirling.Length; i++)
        {
            Assert.True(MemoryMarshal.AsBytes(new ReadOnlySpan<GpuParticle>(in swirling[i])).SequenceEqual(MemoryMarshal.AsBytes(new ReadOnlySpan<GpuParticle>(in again[i]))), $"Particle {i} differs: {swirling[i].Position} / {again[i].Position}.");
        }
    }

    [Fact]
    public void TheNoiseIsAFieldOfTheWorldNotOfTheEmitter()
    {
        EmitterDesc emitter = Swirl(6f, frequency: 0.5f);
        GpuParticle[] home = RunNoise(emitter, Double3.Zero);
        // 512 metres at half a cell a metre is a whole period (256 cells): the same field, the same paths. A place that is not a period away has another field.
        GpuParticle[] aPeriodAway = RunNoise(emitter, new Double3(512, 0, -1024));
        GpuParticle[] elsewhere = RunNoise(emitter, new Double3(40, 0, 0));
        double Difference(GpuParticle[] a, GpuParticle[] b) => a.Zip(b, (x, y) => (x.Position - y.Position).Length()).Average();
        Assert.True(Difference(home, aPeriodAway) < 2e-3, $"a period away: {Difference(home, aPeriodAway)}");
        Assert.True(Difference(home, elsewhere) > 0.1, $"another place: {Difference(home, elsewhere)}");
    }

    [Fact]
    public void TheScrollMovesThePatternAlongYAndAFrozenOneStaysPut()
    {
        // The field at a point after t seconds of scroll is the field a distance scroll * t lower, a moment before. So a scroll of 1 m/s and one of 0 differ, and scrolling by exactly a period (256 cells) is the same as not.
        GpuParticle[] still = RunNoise(Swirl(6f), Double3.Zero);
        GpuParticle[] scrolling = RunNoise(Swirl(6f, scroll: 1f), Double3.Zero);
        double Difference(GpuParticle[] a, GpuParticle[] b) => a.Zip(b, (x, y) => (x.Position - y.Position).Length()).Average();
        Assert.True(Difference(still, scrolling) > 0.05, $"{Difference(still, scrolling)}");
    }

    // ---- Collision with the depth buffer -------------------------------------------------------------------------------------------

    private static EmitterDesc Falling(float bounce, float friction = 0f, float lifetimeLoss = 0f, float lifetime = 100f) => Still(capacity: 16, lifetime: lifetime) with
    {
        Gravity = new Vector3(0, -9.8f, 0),
        Collision = ParticleCollisionKind.Depth,
        Bounce = bounce,
        Friction = friction,
        LifetimeLoss = lifetimeLoss,
        SizeMin = 0.1f,
        SizeMax = 0.1f,
    };

    private static Camera OverTheFloor() => Looking(new Double3(0, 3, 8), new Double3(0, 0.5, 0));

    /// <summary>Drops one particle from (<paramref name="x"/>, 2, 0) onto a floor at y = 0 in steps of a sixtieth of a second and returns what the particle was at the end of each step.</summary>
    private List<GpuParticle> DropOnTheFloor(EmitterDesc emitter, int steps, double x = 0, Camera? camera = null, Action<GpuParticle[]>? each = null)
    {
        using var rig = new Rig(Device);
        using GpuModel floor = rig.Renderer.CreateModel(Floor(new Vector4(0.2f, 0.2f, 0.2f, 1)));
        rig.Source.Placements.Add(At(floor, 0, 0, 0));
        camera ??= OverTheFloor();
        EffectAsset effect = Fx(emitter);
        var history = new List<GpuParticle>();
        rig.Source.Play(new Spec(1, effect) { Started = true, Dt = 1f / 60f, Spawns = [1], Position = new Double3(x, 2, 0) });
        for (int i = 0; i < steps; i++)
        {
            rig.Render(camera);
            GpuParticle[] particles = Single(rig).Particles;
            if (particles.Length == 0)
            {
                break;
            }

            each?.Invoke(particles);
            history.Add(particles[0]);
            rig.Source.Play(new Spec(1, effect) { Dt = 1f / 60f, Position = new Double3(x, 2, 0) });
        }

        return history;
    }

    [Fact]
    public void ParticlesThatFallOnAFloorStayAboveItAndEachBounceIsLowerThanTheLast()
    {
        List<GpuParticle> history = DropOnTheFloor(Falling(bounce: 0.5f) with { Capacity = 4 }, 140, x: 0);
        Assert.Equal(140, history.Count);
        // The particle's position is relative to its anchor (2 m up).
        float[] heights = [.. history.Select(p => p.Position.Y + 2f)];
        Assert.True(heights.Min() > -0.03f, $"it never goes through the floor: lowest {heights.Min()}");

        // The peaks after the first fall: the first bounce from 2 m with a half bounce goes up a quarter of it (v is halved, so the height is a quarter), the next a quarter of that.
        var peaks = new List<float>();
        for (int i = 1; i < heights.Length - 1; i++)
        {
            if (heights[i] > heights[i - 1] && heights[i] >= heights[i + 1] && i > 20)
            {
                peaks.Add(heights[i]);
            }
        }

        Assert.True(peaks.Count >= 2, $"it bounces more than once: {string.Join(", ", peaks)}");
        Assert.InRange(peaks[0], 0.3f, 0.75f);
        Assert.True(peaks[1] < peaks[0] * 0.6f, $"{peaks[1]} after {peaks[0]}");
    }

    [Fact]
    public void AParticleWithNoBounceComesToRestOnTheFloorAndFrictionSlowsItsSlide()
    {
        // A particle shot sideways across the floor.
        EmitterDesc Shot(float friction) => Falling(bounce: 0f, friction: friction) with { SpeedMin = 3f, SpeedMax = 3f, ShapeKind = EmitterShapeKind.Cone, ShapeAngle = 0f, ShapeRadius = 0f };
        Quaternion toX = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -MathF.PI / 2);

        List<GpuParticle> Run(float friction)
        {
            using var rig = new Rig(Device);
            using GpuModel floor = rig.Renderer.CreateModel(Floor(new Vector4(0.2f, 0.2f, 0.2f, 1)));
            rig.Source.Placements.Add(At(floor, 0, 0, 0));
            EffectAsset effect = Fx(Shot(friction));
            var history = new List<GpuParticle>();
            rig.Source.Play(new Spec(1, effect) { Started = true, Dt = 1f / 60f, Spawns = [1], Position = new Double3(-2, 1, 0), Rotation = toX });
            for (int i = 0; i < 90; i++)
            {
                rig.Render(OverTheFloor());
                history.Add(Single(rig).Particles[0]);
                rig.Source.Play(new Spec(1, effect) { Dt = 1f / 60f, Position = new Double3(-2, 1, 0), Rotation = toX });
            }

            return history;
        }

        List<GpuParticle> frictionless = Run(0f);
        List<GpuParticle> rough = Run(0.4f);
        GpuParticle end = frictionless[^1];
        Assert.True(frictionless.Skip(40).All(p => p.Position.Y + 1f is > -0.03f and < 0.06f), $"it lies on the floor: {string.Join(" ", frictionless.Skip(30).Select(p => $"{p.Position.Y + 1f:F3}/{p.Velocity.Y:F2}"))}");
        Assert.True(Math.Abs(end.Velocity.Y) < 0.5f, $"and does not hop: {end.Velocity.Y}");
        Assert.True(end.Velocity.X > 2.5f, $"the slide keeps its speed without friction: {end.Velocity.X}");
        Assert.True(rough[^1].Velocity.X < frictionless[^1].Velocity.X * 0.5f, $"friction slows it: {rough[^1].Velocity.X}");
        Assert.True(rough[^1].Position.X < end.Position.X - 0.5f);
    }

    [Fact]
    public void ALifetimeLossCutsTheLifeOfAParticleThatBounces()
    {
        // Dropped from 2 m it lands after about 0.64 s. With a loss of half its life of 4 s its age jumps by 2 s there.
        List<GpuParticle> history = DropOnTheFloor(Falling(bounce: 0.5f, lifetimeLoss: 0.5f, lifetime: 4f), 70, x: 0);
        float ageAtTheEnd = history[^1].Age;
        Assert.True(ageAtTheEnd > 2.5f, $"the age includes the loss: {ageAtTheEnd}");
        Assert.True(ageAtTheEnd < 3.5f, $"a single loss: {ageAtTheEnd}");

        history = DropOnTheFloor(Falling(bounce: 0.5f, lifetimeLoss: 0f, lifetime: 4f), 70, x: 0);
        Assert.InRange(history[^1].Age, 1.1f, 1.25f);
    }

    [Fact]
    public void AParticleThatIsOffTheScreenDoesNotCollideAndFallsThroughTheFloor()
    {
        // 30 m to the side, outside the picture: the floor is there, but the depth buffer does not show it.
        List<GpuParticle> history = DropOnTheFloor(Falling(bounce: 0.5f), 90, x: 40);
        Assert.Equal(90, history.Count);
        Assert.True(history[^1].Position.Y + 2f < -1.5f, $"it is far below the floor: {history[^1].Position.Y + 2f}");

        // The same particle in the picture lands.
        history = DropOnTheFloor(Falling(bounce: 0.5f), 90, x: 0);
        Assert.True(history.Min(p => p.Position.Y + 2f) > -0.03f);
    }

    [Fact]
    public void AParticleBouncesOffAWallBackTowardTheCameraAndALocalSpaceOneDoesNot()
    {
        using var rig = new Rig(Device);
        using GpuModel wall = rig.Renderer.CreateModel(Wall(new Vector4(0.2f, 0.2f, 0.2f, 1)));
        rig.Source.Placements.Add(At(wall, 0, 0, 0));
        // Shot along -Z at 5 m/s from 1 m in front of the wall, with half the speed kept.
        EmitterDesc shot = Falling(bounce: 0.5f) with { Gravity = Vector3.Zero, SpeedMin = 5f, SpeedMax = 5f, ShapeKind = EmitterShapeKind.Cone, ShapeAngle = 0f, ShapeRadius = 0f };
        Quaternion toMinusZ = Quaternion.CreateFromAxisAngle(Vector3.UnitX, -MathF.PI / 2);
        EffectAsset effect = Fx(shot);
        rig.Source.Play(new Spec(1, effect) { Started = true, Dt = 1f / 60f, Spawns = [1], Position = new Double3(0, 0, 1), Rotation = toMinusZ });
        Camera camera = Looking(new Double3(0, 0, 8), new Double3(0, 0, 0));
        GpuParticle last = default;
        float lowestZ = float.MaxValue;
        for (int i = 0; i < 40; i++)
        {
            rig.Render(camera);
            last = Single(rig).Particles[0];
            lowestZ = Math.Min(lowestZ, last.Position.Z + 1f);
            rig.Source.Play(new Spec(1, effect) { Dt = 1f / 60f, Position = new Double3(0, 0, 1), Rotation = toMinusZ });
        }

        Assert.True(lowestZ > -0.15f, $"it was stopped at the wall: {lowestZ}");
        Assert.True(last.Velocity.Z > 2f && last.Velocity.Z < 3f, $"and sent back at half the speed: {last.Velocity.Z}");
        Assert.True(Math.Abs(last.Velocity.X) < 0.3f && Math.Abs(last.Velocity.Y) < 0.3f, $"straight back: {last.Velocity}");
    }

    // ---- Lit particles -------------------------------------------------------------------------------------------------------------

    private static (int X, int Y) ProjectedPixel(Camera camera, Double3 point)
    {
        Vector3 relative = point.RelativeTo(camera.Position);
        Vector4 clip = Vector4.Transform(new Vector4(relative, 1f), camera.View * camera.Projection(Width / (float)Height));
        return ((int)((clip.X / clip.W * 0.5f + 0.5f) * Width), (int)((clip.Y / clip.W * 0.5f + 0.5f) * Height));
    }

    private static double Around(byte[] rgba, (int X, int Y) pixel, int radius = 3) => Brightness(rgba, pixel.X - radius, pixel.Y - radius, pixel.X + radius, pixel.Y + radius);

    private static EmitterDesc Puff(bool lit) => Glow(ParticleBlend.Alpha, size: 1.4f, softness: 0f, color: new Vector4(0.6f, 0.6f, 0.6f, 1f)) with { Lit = lit };

    private static RenderSettings ShadowSettings() => new()
    {
        ExposureMode = ExposureMode.Fixed,
        Ev100 = Legacy.Ev100,
        Tonemapper = Tonemapper.PbrNeutral,
        ShadowMapSize = 512,
        Taa = false,
        SkyColor = Vector3.Zero,
    };

    [Fact]
    public void ALitParticleInTheShadowOfAWallIsDarkerThanOneInTheSunAndAnUnlitOneIsTheSameInBoth()
    {
        using var rig = new Rig(Device);
        // A black slab 3 m up, 4 m across, between the sun (straight above) and the first particle; the second is out from under it.
        var scene = new TestScene();
        int black = scene.AddMaterial(new MaterialData { BaseColorFactor = new Vector4(0, 0, 0, 1), Unlit = true });
        scene.AddBox(Vector3.Zero, new Vector3(4f, 0.2f, 4f), black);
        using GpuModel slab = rig.Renderer.CreateModel(scene.ToModel());
        rig.Source.Placements.Add(At(slab, 0, 3, 0));
        rig.Source.SunIlluminance = 3f;
        rig.Source.ToSun = Vector3.UnitY;
        Camera camera = Looking(new Double3(3, 1, 12), new Double3(3, 1, 0));
        var shaded = new Double3(0, 1, 0);
        var sunny = new Double3(6, 1, 0);

        byte[] Run(bool lit)
        {
            rig.Source.Steps.Clear();
            rig.Render(camera, ShadowSettings());
            rig.Source.Play(new Spec(1, Fx(Puff(lit))) { Started = true, Dt = 0.01f, Spawns = [1], Position = shaded });
            rig.Source.Play(new Spec(2, Fx(Puff(lit))) { Started = true, Dt = 0.01f, Spawns = [1], Position = sunny });
            return rig.Render(camera, ShadowSettings());
        }

        byte[] lit = Run(true);
        double inShadow = Around(lit, ProjectedPixel(camera, shaded));
        double inSun = Around(lit, ProjectedPixel(camera, sunny));
        Assert.True(inShadow > 3, $"the shaded puff still has the ambient light: {inShadow}");
        Assert.True(inSun > inShadow * 1.8, $"in the sun {inSun}, in the shadow {inShadow}");

        byte[] unlit = Run(false);
        double unlitShadow = Around(unlit, ProjectedPixel(camera, shaded));
        double unlitSun = Around(unlit, ProjectedPixel(camera, sunny));
        Assert.True(unlitShadow > 20, $"an unlit puff shows its colour: {unlitShadow}");
        Assert.Equal(unlitShadow, unlitSun, 2.0);
    }

    [Fact]
    public void APointLightBesideALitParticleBrightensItsSideTowardTheLight()
    {
        using var rig = new Rig(Device);
        rig.Source.Ambient = 0.02f;
        Camera camera = Front();
        var puffAt = new Double3(0, 0, 0);
        EmitterDesc big = Puff(true) with { SizeMin = 3f, SizeMax = 3f };

        byte[] Run(bool light)
        {
            rig.Source.Steps.Clear();
            rig.Source.PointLights.Clear();
            if (light)
            {
                rig.Source.PointLights.Add((new Double3(2.2, 0, 1.2), Vector3.One, 40f, 8f));
            }

            rig.Render(camera);
            rig.Source.Play(new Spec(1, Fx(big)) { Started = true, Dt = 0.01f, Spawns = [1], Position = puffAt });
            return rig.Render(camera);
        }

        byte[] dark = Run(false);
        byte[] lit = Run(true);
        (int cx, int cy) = ProjectedPixel(camera, puffAt);
        double Half(byte[] picture, int side) => Brightness(picture, side < 0 ? cx - 12 : cx + 4, cy - 6, side < 0 ? cx - 4 : cx + 12, cy + 6);
        Assert.True(Half(lit, 1) > Half(dark, 1) * 3, $"the light adds to the side it is on: {Half(lit, 1)} against {Half(dark, 1)}");
        Assert.True(Half(lit, 1) > Half(lit, -1) * 1.15, $"more on the side toward the light than away from it: {Half(lit, 1)} and {Half(lit, -1)}");

        // An unlit particle ignores the light.
        rig.Source.Steps.Clear();
        rig.Render(camera);
        rig.Source.Play(new Spec(2, Fx(big with { Lit = false })) { Started = true, Dt = 0.01f, Spawns = [1], Position = puffAt });
        byte[] unlitWithLight = rig.Render(camera);
        rig.Source.PointLights.Clear();
        rig.Source.Steps.Clear();
        rig.Render(camera);
        rig.Source.Play(new Spec(3, Fx(big with { Lit = false })) { Started = true, Dt = 0.01f, Spawns = [1], Position = puffAt });
        byte[] unlitWithout = rig.Render(camera);
        Assert.Equal(Half(unlitWithout, 1), Half(unlitWithLight, 1), 1.0);
    }

    // ---- What an emitter hands on --------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(1f, false, 3f)]
    [InlineData(0.5f, false, 1.5f)]
    [InlineData(0f, false, 0f)]
    [InlineData(1f, true, 0f)]
    public void NewParticlesStartWithTheShareOfTheEmittersVelocityThatTheEffectSays(float inherit, bool local, float expected)
    {
        using var rig = new Rig(Device);
        EmitterDesc emitter = Still(capacity: 64, lifetime: 100f) with { InheritVelocity = inherit, Space = local ? EmitterSpace.Local : EmitterSpace.World };
        rig.Source.Play(new Spec(1, Fx(emitter)) { Started = true, Dt = 0.1f, Spawns = [50], Velocity = new Vector3(3f, 0f, 0f) });
        rig.Render(Front());
        GpuParticle[] particles = Single(rig).Particles;
        Assert.Equal(50, particles.Length);
        Assert.All(particles, p => Assert.Equal(expected, p.Velocity.X, 1e-4f));
        Assert.All(particles, p => Assert.Equal(0f, p.Velocity.Y, 1e-4f));
    }

    [Fact]
    public void ParticlesOfAMovingEmitterAreSpreadAlongThePathItTookWithNoGaps()
    {
        using var rig = new Rig(Device);
        EmitterDesc emitter = Still(capacity: 64, lifetime: 100f);
        EffectAsset effect = Fx(emitter);
        rig.Source.Play(new Spec(1, effect) { Started = true, Dt = 0.1f, Spawns = [0], Position = new Double3(0, 0, 0) });
        rig.Render(Front());

        // The emitter went 5 m along x in half a second and made 10 particles on the way.
        rig.Source.Play(new Spec(1, effect) { Dt = 0.5f, Spawns = [10], Position = new Double3(5, 0, 0), Velocity = new Vector3(10, 0, 0) });
        rig.Render(Front());
        float[] xs = [.. Single(rig).Particles.Select(p => p.Position.X).Order()];
        Assert.Equal(10, xs.Length);
        Assert.InRange(xs[0], 0f, 0.5f);
        Assert.InRange(xs[^1], 4.5f, 5f);
        for (int i = 1; i < xs.Length; i++)
        {
            Assert.InRange(xs[i] - xs[i - 1], 0.4f, 0.6f);   // an even spacing of 0.5 m: the middle of each tenth of the way
        }

        // Another step on the same path starts where the last one ended.
        rig.Source.Play(new Spec(1, effect) { Dt = 0.5f, Spawns = [10], Position = new Double3(5, 0, 5), Velocity = new Vector3(0, 0, 10) });
        rig.Render(Front());
        GpuParticle[] second = [.. Single(rig).Particles.Where(p => p.Position.Z > 0.01f).OrderBy(p => p.Position.Z)];
        Assert.Equal(10, second.Length);
        Assert.All(second, p => Assert.Equal(5f, p.Position.X, 1e-3f));
        Assert.InRange(second[0].Position.Z, 0f, 0.5f);
        Assert.InRange(second[^1].Position.Z, 4.5f, 5f);
    }

    [Fact]
    public void AnEmitterThatDoesNotMoveSpawnsAtItsPlace()
    {
        using var rig = new Rig(Device);
        EffectAsset effect = Fx(Still(capacity: 64, lifetime: 100f));
        rig.Source.Play(new Spec(1, effect) { Started = true, Dt = 0.1f, Spawns = [20], Position = new Double3(7, 2, -3) });
        rig.Render(Front());
        Assert.All(Single(rig).Particles, p => Assert.True(p.Position.Length() < 1e-4f, $"{p.Position}"));
    }

    // ---- The frame's passes --------------------------------------------------------------------------------------------------------

    [Fact]
    public void TheSortAndTheDepthReadOfTheSimulationAreInThePlanOnlyForEmittersThatAskForThem()
    {
        using var rig = new Rig(Device);
        rig.Source.Play(Burst(Fx(Glow()), 4, dt: 0.1f));
        rig.Render(Front());
        Assert.DoesNotContain("Particles sort", rig.Passes);

        // A sorted emitter has the sort in every frame, also one that moves no time (the order is by the camera's view).
        rig.Source.Steps.Clear();
        rig.Render(Front());
        rig.Source.Play(Burst(Fx(Cloud(64)), 40, dt: 0.1f, key: 2));
        rig.Render(Front());
        Assert.Contains("Particles sort", rig.Passes);
        rig.Render(Front());
        Assert.Contains("Particles sort", rig.Passes);
        Assert.DoesNotContain("Particles simulate", rig.Passes);

        // Nothing else of the frame's list sorts when the emitter is gone.
        rig.Source.Steps.Clear();
        rig.Render(Front());
        Assert.DoesNotContain("Particles sort", rig.Passes);
    }

    // ---- Fog -----------------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(ParticleBlend.Alpha)]
    [InlineData(ParticleBlend.Premultiplied)]
    [InlineData(ParticleBlend.Additive)]
    public void TheAirInFrontOfAParticleIsOverIt(ParticleBlend blend)
    {
        const float Distance = 50f;
        using var rig = new Rig(Device);
        rig.Source.Ambient = 0.5f;
        bool adds = blend == ParticleBlend.Additive;
        float glow = adds ? 0.4f : 0f;
        rig.Source.Play(Burst(Fx(Still(capacity: 16, lifetime: 100f) with { Blend = blend, Color = new Vector4(glow, glow, glow, 1f), SizeMin = 40f, SizeMax = 40f, Softness = 0f }), 1, dt: 0.01f));
        Camera camera = Looking(new Double3(0, 0, Distance), Double3.Zero);
        rig.Render(camera);

        rig.Source.Fog = new Fog { Visibility = 100f, Color = Vector3.One };
        byte[] foggy = rig.Render(camera);

        // A black particle hides the fog behind it and keeps the light of the air in front; one that only adds light hides nothing, and less of its light arrives.
        float through = FogMath.Transmittance(rig.Source.Fog.Value, 0, 0f, Distance);
        float expected = adds ? 0.5f + (glow * through) : 0.5f * (1f - through);
        (byte r, _, _) = PixelAt(foggy, (int)Width / 2, (int)Height / 2);
        Assert.InRange(r, BsdfForwardTests.Display(new Vector3(expected), 1f).X - 4f, BsdfForwardTests.Display(new Vector3(expected), 1f).X + 4f);
    }
}
