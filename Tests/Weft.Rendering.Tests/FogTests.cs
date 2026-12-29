using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using Weft.Content;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Graphics;
using Weft.Graphics.Shaders;
using Weft.Graphics.Tests;
using Weft.Rendering.Shaders;
using Xunit;

namespace Weft.Rendering.Tests;

/// <summary>The maths of the fog on the CPU: what the frame's record gets, and the closed form against a sum of many small steps.</summary>
public class FogMathTests
{
    [Fact]
    public void AVisibilityIsWhereADarkThingKeepsTwoPercentOfItsContrast()
    {
        var fog = new Fog { Visibility = 250f };
        Assert.Equal(0.02f, FogMath.Transmittance(fog, 0, 0f, 250f), 3);
        Assert.Equal(MathF.Sqrt(0.02f), FogMath.Transmittance(fog, 0, 0f, 125f), 3);
        Assert.Equal(1f, FogMath.Transmittance(fog, 0, 0f, 0f));
        Assert.Equal(1f, FogMath.Transmittance(default, 0, 0f, 1000f));
    }

    [Theory]
    [InlineData(2f, 0.3f, 400f)]       // from inside the fog, up and out of it
    [InlineData(2f, 0.004f, 400f)]     // nearly level: the middle's density
    [InlineData(80f, -0.4f, 400f)]     // from above down through where it begins to thin out
    [InlineData(-30f, 0.9f, 200f)]     // from under its height
    [InlineData(-30f, -0.5f, 200f)]    // under it all the way
    [InlineData(500f, -1f, 520f)]      // straight down from high above
    [InlineData(3000f, 0.2f, 1000f)]   // where there is nothing left of it
    public void TheClosedFormIsTheSumAlongTheWay(float cameraHeight, float slope, float distance)
    {
        var fog = new Fog { Visibility = 300f, Height = 10f, Thickness = 25f, StartDistance = 15f };
        const int Steps = 200_000;
        double step = (distance - 15.0) / Steps;
        double sum = 0;
        for (int i = 0; i < Steps; i++)
        {
            double above = cameraHeight + (slope * (15.0 + ((i + 0.5) * step))) - 10.0;
            sum += Math.Exp(-Math.Max(above, 0) / 25.0) * step;
        }

        double expected = Math.Exp(-sum * 3.912 / 300.0);
        Assert.Equal(expected, FogMath.Transmittance(fog, cameraHeight, slope, distance), 3e-3);
    }

    [Theory]
    [InlineData(1700f, 2f, 0.01f)]
    [InlineData(1700f, -2f, 0.01f)]
    [InlineData(400f, -100f, 0.04f)]
    [InlineData(60f, -61f, 1f)]
    [InlineData(-5f, 40f, 0.2f)]
    [InlineData(-5f, -40f, 0.2f)]
    public void TheMeanDensityHasItsDigitsAlsoHighAboveTheFog(float height, float rise, float falloff)
    {
        double low = Math.Min(height, height + (double)rise), high = Math.Max(height, height + (double)rise);
        double below = Math.Min(high, 0) - Math.Min(low, 0);
        double above = (Math.Exp(-falloff * Math.Max(low, 0)) - Math.Exp(-falloff * Math.Max(high, 0))) / falloff;
        double expected = (below + above) / (high - low);
        Assert.Equal(1.0, FogMath.MeanDensity(height, rise, falloff) / expected, 1e-3);
    }

    [Fact]
    public void WhatIsAlwaysVisibleStaysHoweverFarItIs()
    {
        var fog = new Fog { Visibility = 100f, AlwaysVisible = 0.3f };
        Assert.Equal(0.3f, FogMath.Transmittance(fog, 0, 0f, FogMath.Far), 4);
        Assert.InRange(FogMath.Transmittance(fog, 0, 0f, 20f), 0.3f, 1f);
        Assert.Equal(1f, FogMath.Transmittance(fog with { AlwaysVisible = 1f }, 0, 0f, FogMath.Far));
    }

    [Fact]
    public void NoFogAndNoHazeIsAllZerosAndNoValueIsEverNotANumber()
    {
        Assert.Equal(default, FogMath.Pack(null, 12));
        Assert.Equal(default, FogMath.Pack(default(Fog), 12));
        Assert.Equal(default, FogMath.Pack(new Fog { Visibility = 100f, AlwaysVisible = 1f }, 12));
        Assert.Equal(1f, FogMath.Pack(new Fog { Haze = 1f }, 12).Air.W);

        foreach (float bad in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity, -5f, float.MaxValue })
        {
            var fog = new Fog { Visibility = 100f, Haze = 1f };
            foreach (Fog f in new[] { fog with { Visibility = bad }, fog with { Height = bad }, fog with { Thickness = bad }, fog with { Color = new Vector3(bad) }, fog with { StartDistance = bad }, fog with { AlwaysVisible = bad }, fog with { SunGlow = bad }, fog with { Haze = bad } })
            {
                (Vector4 density, Vector4 color, Vector4 air) = FogMath.Pack(f, 12);
                foreach (Vector4 v in new[] { density, color, air })
                {
                    Assert.True(float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z) && float.IsFinite(v.W), $"{bad}: {density} {color} {air}");
                }

                Assert.InRange(FogMath.Transmittance(f, 12, 0.1f, 500f), 0f, 1f);
            }
        }
    }

    [Fact]
    public void TheGlowSendsAllTheLightOnWhateverItsDirection()
    {
        foreach (float g in new[] { 0f, 0.3f, 0.6f, 0.9f })
        {
            const int Steps = 20_000;
            double sum = 0;
            for (int i = 0; i < Steps; i++)
            {
                sum += FogMath.Phase(-1f + ((i + 0.5f) * 2f / Steps), g) * 2.0 / Steps;
            }

            Assert.Equal(1.0, sum * 2.0 * Math.PI, 2e-3);
        }

        Assert.True(FogMath.Phase(1f, 0.6f) > 10f * FogMath.Phase(-1f, 0.6f));
    }
}

/// <summary><c>fog.slang</c> on the GPU against <see cref="FogMath"/>, and the fog in pictures: over surfaces, over the sky and over the clear colour.</summary>
public class FogTests(GpuFixture gpu) : GpuTest(gpu)
{
    private const uint Size = 96;

    [StructLayout(LayoutKind.Sequential)]
    private struct Push
    {
        public ulong Cases;
        public ulong Output;
        public uint Count;
        public uint Pad;
    }

    private const string Shader = """
        #include "fog.slang"

        struct Push { float4* cases; float4* output; uint count; uint pad; };
        [[vk::push_constant]] ConstantBuffer<Push> push PUSH_SLOT;

        // Case i: (height, rise, falloff, 0), (cosine, g, 0, 0).
        [shader("compute")] [numthreads(64, 1, 1)]
        void fogMain(uint3 id : SV_DispatchThreadID)
        {
            if (id.x >= push.count)
                return;

            float4 a = push.cases[id.x * 2];
            float4 b = push.cases[id.x * 2 + 1];
            push.output[id.x] = float4(fogMeanDensity(a.x, a.y, a.z), fogPhase(b.x, b.y), 0.0, 0.0);
        }
        """;

    [Fact]
    public void TheShadersFunctionsAreTheCpus()
    {
        var random = new Random(11);
        var cases = new List<Vector4>();
        for (int i = 0; i < 256; i++)
        {
            float rise = i % 4 == 0 ? (float)(random.NextDouble() - 0.5) : (float)(random.NextDouble() - 0.5) * 800f;
            cases.Add(new Vector4((float)(random.NextDouble() - 0.3) * (i % 5 == 0 ? 6000f : 300f), rise, i % 9 == 0 ? 0f : 1f / (1f + ((float)random.NextDouble() * 200f)), 0f));
            cases.Add(new Vector4(((float)random.NextDouble() * 2f) - 1f, (float)random.NextDouble() * 0.95f, 0f, 0f));
        }

        var compiler = new ShaderCompiler(new ShaderCompilerOptions { Backend = Device.ShaderBackend, SearchPaths = [ShaderFiles.Directory()] });
        CompiledShader shader = compiler.CompileSource("fog-test", Shader.ReplaceLineEndings("\n"));
        using Pipeline pipeline = Device.CreateComputePipeline(shader.Code("fogMain"), "fogMain");
        using GpuBuffer input = Device.CreateBuffer(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(cases)), BufferUsage.Storage, "fog cases");
        using GpuBuffer output = Device.CreateBuffer(256 * 16, BufferUsage.Storage, MemoryKind.DeviceLocal, "fog output");
        var push = new Push { Cases = input.Address, Output = output.Address, Count = 256 };
        Device.Immediate.Submit(recorder =>
        {
            recorder.Barriers([], [new BufferBarrier(output, BufferState.Undefined, BufferState.ShaderWrite)]);
            recorder.BindPipeline(pipeline);
            recorder.PushConstants(push);
            recorder.Dispatch(4);
        });

        Vector4[] result = [.. MemoryMarshal.Cast<byte, Vector4>(Device.ReadBuffer(output, 0, 256 * 16))];
        for (int i = 0; i < result.Length; i++)
        {
            Vector4 a = cases[i * 2];
            Vector4 b = cases[(i * 2) + 1];
            float density = FogMath.MeanDensity(a.X, a.Y, a.Z);
            float phase = FogMath.Phase(b.X, b.Y);
            Assert.True(MathF.Abs(density - result[i].X) <= 2e-3f * density + 1e-5f, $"case {i} {a}: density {density} and {result[i].X}");
            Assert.True(MathF.Abs(phase - result[i].Y) <= 2e-3f * phase + 1e-5f, $"case {i} {b}: phase {phase} and {result[i].Y}");
        }
    }

    // ---- Pictures --------------------------------------------------------------------------------------------------------------------

    private sealed class Rig : IDisposable
    {
        private readonly GraphicsDevice _device;
        private readonly GpuImage _target;
        private readonly FrameLoop _loop;

        public Rig(GraphicsDevice device, ModelData model)
        {
            _device = device;
            Renderer = new SceneRenderer(device, cacheDirectory: GpuFixture.ShaderCacheFolder);
            Scene = Renderer.CreateScene(model);
            Scene.SunColor = Vector3.Zero;
            Scene.AmbientSky = Scene.AmbientGround = new Vector3(0.5f);
            _target = device.CreateImage(new ImageDescription(PixelFormat.R8G8B8A8Unorm, Size, Size, ImageUsage.ColorAttachment), "Fog target");
            _loop = device.CreateFrameLoop();
        }

        public SceneRenderer Renderer { get; }

        public RenderScene Scene { get; }

        public byte[] Render(Camera camera, Fog? fog)
        {
            Scene.Fog = fog;
            RenderSettings settings = Legacy.Settings();
            settings.SkyColor = new Vector3(0f, 0.25f, 0f);
            Frame frame = _loop.BeginFrame()!;
            Renderer.Render(frame, Scene, camera, RenderTarget.Offscreen(_target), settings);
            _loop.EndFrame(frame);
            _loop.WaitIdle();
            return _device.ReadImage(_target, ImageState.TransferSource);
        }

        public void Dispose()
        {
            _loop.WaitIdle();
            _loop.Dispose();
            _target.Dispose();
            Scene.Dispose();
            Renderer.Dispose();
        }
    }

    // A black unlit wall at z = 0, 40 m wide and as high: the camera in front of it sees the background to its left and right when it is far enough.
    private static ModelData BlackWall()
    {
        var model = new TestScene();
        model.AddWall(Vector3.Zero, 20f, 20f, model.AddMaterial(new MaterialData { BaseColorFactor = new Vector4(0f, 0f, 0f, 1f), Unlit = true }));
        return model.ToModel();
    }

    private static Camera From(Double3 position, Double3 target)
    {
        var camera = new Camera { Position = position, VerticalFov = 0.9f };
        camera.LookAt(target);
        return camera;
    }

    private static Vector3 Middle(byte[] image) => BsdfForwardTests.Pixel(image, (int)Size / 2, (int)Size / 2, (int)Size);

    private static Vector3 Corner(byte[] image) => BsdfForwardTests.Pixel(image, 2, 2, (int)Size);

    private static void Near(Vector3 expected, Vector3 actual, string what) => BsdfForwardTests.AssertPixel(BsdfForwardTests.Display(expected, 1f), actual, 2.5f, what);

    private static readonly Fog s_even = new() { Visibility = 200f, Color = Vector3.One };

    [Fact]
    public void AFogOfNothingIsThePictureWithoutOne()
    {
        using var rig = new Rig(Device, BlackWall());
        Camera camera = From(new Double3(0, 0, 100), Double3.Zero);
        byte[] without = rig.Render(camera, null);
        Near(new Vector3(0f, 0.25f, 0f), Corner(without), "the clear colour");
        Assert.Equal(without, rig.Render(camera, default(Fog)));
        Assert.Equal(without, rig.Render(camera, new Fog { Visibility = 50f, StartDistance = FogMath.Far }));
    }

    [Fact]
    public void ADarkWallTakesTheLightOfTheAirInFrontOfItAndTheSkyIsHidden()
    {
        using var rig = new Rig(Device, BlackWall());
        foreach (float distance in new[] { 50f, 100f, 180f })
        {
            byte[] image = rig.Render(From(new Double3(0, 0, distance), Double3.Zero), s_even);
            Near(new Vector3(0.5f * (1f - FogMath.Transmittance(s_even, 0, 0f, distance))), Middle(image), $"the wall at {distance} m");
        }

        byte[] far = rig.Render(From(new Double3(0, 0, 100), Double3.Zero), s_even);
        Near(new Vector3(0.5f), Corner(far), "the sky behind an endless fog");

        byte[] half = rig.Render(From(new Double3(0, 0, 100), Double3.Zero), s_even with { AlwaysVisible = 0.5f });
        Near(new Vector3(0.25f, 0.375f, 0.25f), Corner(half), "half of the sky stays");

        byte[] smoke = rig.Render(From(new Double3(0, 0, 100), Double3.Zero), s_even with { Color = new Vector3(0.4f, 0.2f, 0.1f) });
        Near(new Vector3(0.2f, 0.1f, 0.05f), Corner(smoke), "a brown smoke");
    }

    [Fact]
    public void AFogOnTheGroundLeavesWhatIsAboveIt()
    {
        using var rig = new Rig(Device, BlackWall());
        var mist = new Fog { Visibility = 50f, Height = -500f, Thickness = 5f, Color = Vector3.One };
        Camera level = From(new Double3(0, 0, 100), Double3.Zero);
        // Above the horizon: the rays below it reach the fog in the end.
        const int Above = (int)(Size * (Size / 2) * 4);
        Assert.Equal(rig.Render(level, null)[..Above], rig.Render(level, mist)[..Above]);

        // Straight down from the same place: the ground is a sea of it.
        Near(new Vector3(0.5f), Middle(rig.Render(From(new Double3(0, 100, 100), new Double3(0.01, -500, 100)), mist)), "down into the fog");
    }

    [Fact]
    public void TheFogIsBrighterTowardTheSun()
    {
        using var rig = new Rig(Device, BlackWall());
        rig.Scene.AmbientSky = rig.Scene.AmbientGround = Vector3.Zero;
        rig.Scene.SunColor = Vector3.One;
        rig.Scene.SunDirection = Vector3.UnitX;
        Fog fog = s_even with { SunGlow = 0.6f };
        Vector3 toward = Middle(rig.Render(From(new Double3(0, 0, 100), new Double3(100, 0, 100)), fog));
        Vector3 away = Middle(rig.Render(From(new Double3(0, 0, 100), new Double3(-100, 0, 100)), fog));
        Near(new Vector3(FogMath.Phase(1f, 0.6f)), toward, "toward the sun");
        Near(new Vector3(FogMath.Phase(-1f, 0.6f)), away, "away from it");

        // A high sun lights the whole fog, which is white; a dark smoke stays dark.
        rig.Scene.SunDirection = Vector3.UnitY;
        Camera level = From(new Double3(0, 0, 100), new Double3(-100, 0, 100));
        Near(new Vector3(FogMath.Phase(0f, 0.6f) + (1f / (2f * MathF.PI))), Middle(rig.Render(level, fog)), "under a high sun");
        Near(new Vector3(0.1f * (FogMath.Phase(0f, 0.6f) + (0.1f / (2f * MathF.PI)))), Middle(rig.Render(level, fog with { Color = new Vector3(0.1f) })), "a smoke under a high sun");
    }

    [Fact]
    public void TheHazeIsBlueOverWhatIsFarAndLeavesTheSkyAlone()
    {
        var model = new TestScene();
        model.AddWall(Vector3.Zero, 5000f, 1000f, model.AddMaterial(new MaterialData { BaseColorFactor = new Vector4(0f, 0f, 0f, 1f), Unlit = true }));
        using var rig = new Rig(Device, model.ToModel());
        Camera camera = From(new Double3(0, 500, 20_000), new Double3(0, 500, 0));
        byte[] clear = rig.Render(camera, null);
        byte[] hazy = rig.Render(camera, new Fog { Haze = 1f });
        Vector3 hill = Middle(hazy);
        Assert.True(hill.Z > hill.X + 20f && hill.Z > hill.Y, $"a dark hill 20 km away is blue: {hill}");
        Assert.Equal(Corner(clear), Corner(hazy));

        Vector3 near = Middle(rig.Render(From(new Double3(0, 0, 30), Double3.Zero), new Fog { Haze = 1f }));
        Assert.True(near.Z <= 6f, $"nothing of it shows at 30 m: {near}");
    }

    [Fact]
    public void ALitSurfaceIsFoggedLikeAnUnlitOne()
    {
        var model = new TestScene();
        model.AddWall(Vector3.Zero, 20f, 20f, model.AddMaterial(new MaterialData { BaseColorFactor = new Vector4(0f, 0f, 0f, 1f), MetallicFactor = 0f, RoughnessFactor = 1f, SpecularFactor = 0f }));
        using var rig = new Rig(Device, model.ToModel());
        byte[] image = rig.Render(From(new Double3(0, 0, 80), Double3.Zero), s_even);
        Near(new Vector3(0.5f * (1f - FogMath.Transmittance(s_even, 0, 0f, 80f))), Middle(image), "a lit black wall");
    }
}
