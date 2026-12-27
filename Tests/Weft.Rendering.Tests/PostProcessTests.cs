using System;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using Weft.Content;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Graphics;
using Weft.Graphics.Shaders;
using Weft.Graphics.Tests;
using Xunit;

namespace Weft.Rendering.Tests;

/// <summary>GPU tests for GTAO, TAA, and Bloom post-processing passes.</summary>
public class PostProcessTests(GpuFixture gpu) : GpuTest(gpu)
{
    private const uint Width = 192;
    private const uint Height = 108;

    private static readonly string s_shaderCache = GpuFixture.ShaderCacheFolder;

    private sealed class Rig : IDisposable
    {
        private readonly GraphicsDevice _device;
        private GpuImage _target;
        private readonly FrameLoop _loop;

        public Rig(GraphicsDevice device, uint width = PostProcessTests.Width, uint height = PostProcessTests.Height)
        {
            _device = device;
            Width = width;
            Height = height;
            Renderer = new SceneRenderer(device, cacheDirectory: s_shaderCache);
            _target = CreateTarget(width, height);
            _loop = device.CreateFrameLoop();
        }

        public uint Width { get; private set; }

        public uint Height { get; private set; }

        public SceneRenderer Renderer { get; }

        private GpuImage CreateTarget(uint width, uint height) =>
            _device.CreateImage(new ImageDescription(PixelFormat.R8G8B8A8Unorm, width, height, ImageUsage.ColorAttachment), "Post-process target");

        public void Resize(uint width, uint height)
        {
            _loop.WaitIdle();
            _target.Dispose();
            Width = width;
            Height = height;
            _target = CreateTarget(width, height);
        }

        public byte[] Render(RenderScene scene, Camera camera, RenderSettings settings, int frames = 1)
        {
            for (int i = 0; i < frames; i++)
            {
                Frame frame = _loop.BeginFrame()!;
                Renderer.Render(frame, scene, camera, RenderTarget.Offscreen(_target), settings);
                _loop.EndFrame(frame);
                _loop.WaitIdle();
            }

            return _device.ReadImage(_target, ImageState.TransferSource);
        }

        public void Dispose()
        {
            _loop.Dispose();
            _target.Dispose();
            Renderer.Dispose();
        }
    }

    private static RenderSettings BaseSettings() => new()
    {
        Tonemapper = Tonemapper.PbrNeutral,
        ExposureMode = ExposureMode.Fixed,
        Ev100 = Legacy.Ev100,
    };

    private static Vector3 Pixel(byte[] rgba, uint width, int x, int y)
    {
        int i = ((y * (int)width) + x) * 4;
        return new Vector3(rgba[i], rgba[i + 1], rgba[i + 2]);
    }

    private static float Luma(Vector3 rgb) => (0.2126f * rgb.X) + (0.7152f * rgb.Y) + (0.0722f * rgb.Z);

    private static (int X, int Y) ProjectPixel(Camera camera, Double3 worldPoint, uint width, uint height)
    {
        Vector3 rel = worldPoint.RelativeTo(camera.Position);
        Matrix4x4 vp = camera.View * camera.Projection(width / (float)height);
        Vector4 clip = Vector4.Transform(new Vector4(rel, 1f), vp);
        float ndcX = clip.X / clip.W;
        float ndcY = clip.Y / clip.W;
        int px = Math.Clamp((int)(((ndcX * 0.5f) + 0.5f) * width), 2, (int)width - 3);
        int py = Math.Clamp((int)(((ndcY * 0.5f) + 0.5f) * height), 2, (int)height - 3);
        return (px, py);
    }

    [Fact]
    public void PostProcessingPassesAreOmittedWhenDisabled()
    {
        using var rig = new Rig(Device);
        var model = new TestScene();
        model.AddGround(6, model.AddMaterial(new MaterialData { BaseColorFactor = new Vector4(0.8f, 0.8f, 0.8f, 1f), RoughnessFactor = 0.8f }));
        using RenderScene scene = rig.Renderer.CreateScene(model.ToModel());
        var camera = new Camera { Position = new Double3(0, 3, 6) };
        camera.LookAt(Double3.Zero);

        rig.Render(scene, camera, BaseSettings());
        string[] passNames = [.. rig.Renderer.LastPlan!.Passes.Select(p => p.Name)];

        Assert.DoesNotContain("GTAO", passNames);
        Assert.DoesNotContain("GTAO denoise", passNames);
        Assert.DoesNotContain("TAA", passNames);
        Assert.DoesNotContain(passNames, n => n.StartsWith("Bloom", StringComparison.Ordinal));
    }

    [Fact]
    public void GtaoDarkensInteriorCornerMoreThanOpenSurface()
    {
        using var rig = new Rig(Device);
        var model = new TestScene();
        int mat = model.AddMaterial(new MaterialData { BaseColorFactor = new Vector4(0.9f, 0.9f, 0.9f, 1f), RoughnessFactor = 1f, MetallicFactor = 0f });
        model.AddGround(8, mat);
        model.AddBox(new Vector3(0, 1.5f, -0.5f), new Vector3(8f, 3f, 1f), mat);

        using RenderScene scene = rig.Renderer.CreateScene(model.ToModel());
        scene.SunColor = Vector3.Zero;
        scene.AmbientSky = new Vector3(0.45f, 0.45f, 0.45f);
        scene.AmbientGround = new Vector3(0.45f, 0.45f, 0.45f);

        var camera = new Camera { Position = new Double3(0, 2.5, 6.5) };
        camera.LookAt(new Double3(0, 0.25, 0.5));

        (int cx, int cy) = ProjectPixel(camera, new Double3(0, 0.02, 0.22), Width, Height);
        (int ox, int oy) = ProjectPixel(camera, new Double3(0, 0.02, 3.8), Width, Height);

        RenderSettings withoutGtao = BaseSettings();
        byte[] offPixels = rig.Render(scene, camera, withoutGtao);

        RenderSettings withGtao = BaseSettings();
        withGtao.Gtao = true;
        withGtao.GtaoRadius = 1.6f;
        withGtao.GtaoStrength = 1.5f;
        byte[] onPixels = rig.Render(scene, camera, withGtao);

        float cornerOff = Luma(Pixel(offPixels, Width, cx, cy));
        float cornerOn = Luma(Pixel(onPixels, Width, cx, cy));
        float openOff = Luma(Pixel(offPixels, Width, ox, oy));
        float openOn = Luma(Pixel(onPixels, Width, ox, oy));

        Assert.True(cornerOff - cornerOn > 8f, $"expected GTAO to darken corner ({cornerOff:F1} -> {cornerOn:F1})");
        Assert.True(cornerOff - cornerOn > (openOff - openOn) + 6f, $"expected corner darkening ({cornerOff - cornerOn:F1}) to exceed open floor ({openOff - openOn:F1})");

        withGtao.Debug = DebugView.AmbientOcclusion;
        byte[] aoDebug = rig.Render(scene, camera, withGtao);
        float aoCorner = Luma(Pixel(aoDebug, Width, cx, cy));
        float aoOpen = Luma(Pixel(aoDebug, Width, ox, oy));
        Assert.True(aoOpen > aoCorner + 20f, $"AO debug view should show bright open surface ({aoOpen:F1}) vs darker crevice ({aoCorner:F1})");
    }

    [Fact]
    public void BloomCreatesSoftHaloAroundBrightEmissiveWithoutNaN()
    {
        using var rig = new Rig(Device);
        var model = new TestScene();
        int emissive = model.AddMaterial(new MaterialData { BaseColorFactor = new Vector4(0.1f, 0.1f, 0.1f, 1f), EmissiveFactor = new Vector3(45f, 22f, 6f), Unlit = false });
        model.AddBox(Vector3.Zero, new Vector3(0.6f, 0.6f, 0.6f), emissive);
        using RenderScene scene = rig.Renderer.CreateScene(model.ToModel());
        scene.SunColor = Vector3.Zero;
        scene.AmbientSky = Vector3.Zero;
        scene.AmbientGround = Vector3.Zero;

        var camera = new Camera { Position = new Double3(0, 0, 6) };
        camera.LookAt(Double3.Zero);

        RenderSettings noBloom = BaseSettings();
        noBloom.SkyColor = Vector3.Zero;
        byte[] off = rig.Render(scene, camera, noBloom);

        RenderSettings withBloom = BaseSettings();
        withBloom.SkyColor = Vector3.Zero;
        withBloom.Bloom = true;
        withBloom.BloomIntensity = 0.25f;
        withBloom.BloomThreshold = 1f;
        withBloom.BloomSoftKnee = 0.5f;
        byte[] on = rig.Render(scene, camera, withBloom);

        int centerX = (int)Width / 2;
        int centerY = (int)Height / 2;
        Assert.True(Luma(Pixel(on, Width, centerX, centerY)) > 200f, "emissive core should remain bright and free of NaN blackouts");

        float ringOff = 0f;
        float ringOn = 0f;
        int ringCount = 0;
        for (int dy = -22; dy <= 22; dy++)
        {
            for (int dx = -22; dx <= 22; dx++)
            {
                int r2 = (dx * dx) + (dy * dy);
                if (r2 < 14 * 14 || r2 > 22 * 22)
                {
                    continue;
                }

                ringOff += Luma(Pixel(off, Width, centerX + dx, centerY + dy));
                ringOn += Luma(Pixel(on, Width, centerX + dx, centerY + dy));
                ringCount++;
            }
        }

        ringOff /= ringCount;
        ringOn /= ringCount;
        Assert.True(ringOff < 0.5f, $"dark background without bloom had luma {ringOff:F2}");
        Assert.True(ringOn > ringOff + 4f, $"expected bloom halo around bright source ({ringOff:F2} -> {ringOn:F2})");
    }

    [Fact]
    public void TaaSmoothsAliasedEdgeAndSurvivesResizeAndFarOrigin()
    {
        static ModelData SlantedEdgeModel()
        {
            var scene = new TestScene();
            int white = scene.AddMaterial(new MaterialData { BaseColorFactor = Vector4.One, Unlit = true });
            scene.AddBox(Vector3.Zero, new Vector3(4f, 4f, 0.5f), white);
            return scene.ToModel();
        }

        using var rig = new Rig(Device);
        using RenderScene scene = rig.Renderer.CreateScene(SlantedEdgeModel());
        var camera = new Camera { Position = new Double3(0.4, 0.3, 4.5) };
        camera.LookAt(new Double3(-0.3, 0.0, 0.0));

        // Tilted roll simulated by aiming sideways: count intermediate edge gray levels (between 15 and 240).
        camera.Yaw = 0.35f;
        camera.Pitch = 0.25f;

        RenderSettings noTaa = BaseSettings();
        noTaa.SkyColor = Vector3.Zero;
        byte[] aliased = rig.Render(scene, camera, noTaa);

        RenderSettings withTaa = BaseSettings();
        withTaa.SkyColor = Vector3.Zero;
        withTaa.Taa = true;
        withTaa.TaaBlendFactor = 0.15f;
        byte[] antiAliased = rig.Render(scene, camera, withTaa, frames: 10);

        Assert.Contains(rig.Renderer.LastPlan!.Passes, p => !p.Culled && p.Name == "TAA");

        static int MidtoneCount(byte[] pixels)
        {
            int count = 0;
            for (int i = 0; i < pixels.Length; i += 4)
            {
                if (pixels[i] >= 15 && pixels[i] <= 240)
                {
                    count++;
                }
            }

            return count;
        }

        int aliasedMid = MidtoneCount(aliased);
        int taaMid = MidtoneCount(antiAliased);
        Assert.True(taaMid > aliasedMid + 20, $"expected TAA to introduce sub-pixel intermediate edge shades ({aliasedMid} -> {taaMid})");

        // Double-precision camera-relative reprojection: panning at 100 km must match panning at the origin.
        static byte[] RenderMovingCamera(GraphicsDevice device, ModelData modelData, Double3 shift)
        {
            using var movingRig = new Rig(device);
            using RenderScene shiftedScene = movingRig.Renderer.CreateScene(modelData, shift);
            RenderSettings s = BaseSettings();
            s.SkyColor = Vector3.Zero;
            s.Taa = true;
            s.TaaBlendFactor = 0.2f;

            byte[] last = [];
            for (int f = 0; f < 4; f++)
            {
                var cam = new Camera { Position = shift + new Double3(-0.3 + (f * 0.2), 0.2, 5.0) };
                cam.LookAt(shift);
                last = movingRig.Render(shiftedScene, cam, s);
            }

            return last;
        }

        ModelData boxModel = SlantedEdgeModel();
        byte[] nearMoving = RenderMovingCamera(Device, boxModel, Double3.Zero);
        byte[] farMoving = RenderMovingCamera(Device, boxModel, new Double3(100_000, 0, -100_000));
        double sumDiff = 0;
        for (int i = 0; i < nearMoving.Length; i += 4)
        {
            sumDiff += Math.Abs(nearMoving[i] - farMoving[i]) + Math.Abs(nearMoving[i + 1] - farMoving[i + 1]) + Math.Abs(nearMoving[i + 2] - farMoving[i + 2]);
        }

        double meanDiff = sumDiff / ((nearMoving.Length / 4) * 3);
        Assert.True(meanDiff < 0.25, $"TAA camera motion 100 km from origin differed by {meanDiff:F3}");

        // Viewport resize during TAA resets history without errors and renders at the new size.
        rig.Resize(256, 144);
        byte[] resized = rig.Render(scene, camera, withTaa, frames: 3);
        Assert.Equal(256 * 144 * 4, resized.Length);
        Assert.Contains(resized, v => v > 200);
    }

    [Fact]
    public void AllPostProcessingEffectsComposeCleanlyTogether()
    {
        using var rig = new Rig(Device);
        using RenderScene scene = rig.Renderer.CreateScene(GoldenScene.Build());
        scene.AmbientSky = new Vector3(0.2f, 0.25f, 0.35f);
        scene.AmbientGround = new Vector3(0.08f, 0.07f, 0.06f);
        var camera = new Camera { Position = new Double3(-0.5, 4.2, 9.0) };
        camera.LookAt(new Double3(0, 0.8, 0));

        var debug = new Weft.Core.Graphics.DebugDraw();
        debug.Line(new Double3(-2, 0.5, 0), new Double3(2, 2.5, 0), DebugColor.Green);

        var settings = new RenderSettings
        {
            Tonemapper = Tonemapper.Gt7,
            ExposureMode = ExposureMode.Auto,
            DeltaTime = 1f / 60f,
            Shadows = true,
            ShadowMapSize = 512,
            LocalShadowAtlasSize = 512,
            LocalShadowTileSize = 256,
            Gtao = true,
            Taa = true,
            Bloom = true,
            BloomIntensity = 0.06f,
            DebugDraw = debug,
        };

        byte[] output = rig.Render(scene, camera, settings, frames: 4);
        string[] livePasses = [.. rig.Renderer.LastPlan!.Passes.Where(p => !p.Culled).Select(p => p.Name)];

        Assert.Contains("GTAO", livePasses);
        Assert.Contains("GTAO denoise", livePasses);
        Assert.Contains("TAA", livePasses);
        Assert.Contains("Bloom downsample 0", livePasses);
        Assert.Contains("Bloom upsample 0", livePasses);
        Assert.Contains("Debug draw", livePasses);
        Assert.Contains("Tonemap", livePasses);
        Assert.True(output.Distinct().Count() > 30, "combined post-processed frame should have rich variation");
    }

    [Fact]
    public void GtaoEdgePixelsDoNotSelfOccludeOnTiltedPlane()
    {
        using var rig = new Rig(Device);
        var model = new TestScene();
        int mat = model.AddMaterial(new MaterialData { BaseColorFactor = Vector4.One, RoughnessFactor = 1f });
        model.AddWall(Vector3.Zero, 30f, 30f, mat);
        using RenderScene scene = rig.Renderer.CreateScene(model.ToModel());

        // View the flat wall at an oblique angle while keeping the entire viewport on the wall.
        var camera = new Camera { Position = new Double3(2.2, 0, 4.0) };
        camera.LookAt(Double3.Zero);

        var settings = new RenderSettings
        {
            Tonemapper = Tonemapper.PbrNeutral,
            ExposureMode = ExposureMode.Fixed,
            Ev100 = Legacy.Ev100,
            SkyColor = Vector3.Zero,
            Gtao = true,
            GtaoRadius = 2f,
            GtaoStrength = 2f,
            Debug = DebugView.AmbientOcclusion,
        };

        byte[] ao = rig.Render(scene, camera, settings);
        int midY = (int)Height / 2;
        float leftEdge = Luma(Pixel(ao, Width, 0, midY));
        float rightEdge = Luma(Pixel(ao, Width, (int)Width - 1, midY));
        float topEdge = Luma(Pixel(ao, Width, (int)Width / 2, 0));
        float bottomEdge = Luma(Pixel(ao, Width, (int)Width / 2, (int)Height - 1));
        float interior = Luma(Pixel(ao, Width, (int)Width / 2, midY));

        Assert.True(leftEdge >= interior - 5f, $"left viewport edge had false self-occlusion: {leftEdge:F1} (interior {interior:F1})");
        Assert.True(rightEdge >= interior - 5f, $"right viewport edge had false self-occlusion: {rightEdge:F1} (interior {interior:F1})");
        Assert.True(topEdge >= interior - 5f, $"top viewport edge had false self-occlusion: {topEdge:F1} (interior {interior:F1})");
        Assert.True(bottomEdge >= interior - 5f, $"bottom viewport edge had false self-occlusion: {bottomEdge:F1} (interior {interior:F1})");
    }

    [Fact]
    public void NonFinitePostProcessSettingsDoNotProduceBlackouts()
    {
        using var rig = new Rig(Device);
        var model = new TestScene();
        int mat = model.AddMaterial(new MaterialData { BaseColorFactor = new Vector4(0.5f, 0.5f, 0.5f, 1f), EmissiveFactor = new Vector3(2f, 2f, 2f), RoughnessFactor = 0.8f });
        model.AddGround(10, mat);
        using RenderScene scene = rig.Renderer.CreateScene(model.ToModel());
        scene.AmbientSky = new Vector3(0.4f, 0.4f, 0.4f);

        var camera = new Camera { Position = new Double3(0, 3, 5) };
        camera.LookAt(Double3.Zero);

        var settings = new RenderSettings
        {
            Tonemapper = Tonemapper.PbrNeutral,
            ExposureMode = ExposureMode.Fixed,
            Ev100 = Legacy.Ev100,
            Gtao = true,
            GtaoRadius = float.NaN,
            GtaoStrength = float.NaN,
            Bloom = true,
            BloomIntensity = float.PositiveInfinity,
            BloomThreshold = float.NaN,
            BloomSoftKnee = float.NaN,
        };

        byte[] pixels = rig.Render(scene, camera, settings);
        float center = Luma(Pixel(pixels, Width, (int)Width / 2, (int)Height / 2));
        Assert.True(center > 100f, $"expected bright lit ground instead of NaN blackout, got luma {center:F1}");
    }

    [Fact]
    public void TaaHandlesFramesInFlightAndToggleTransitionsWithoutWaitingBetweenFrames()
    {
        using var renderer = new SceneRenderer(Device, cacheDirectory: s_shaderCache);
        using GpuImage target = Device.CreateImage(new ImageDescription(PixelFormat.R8G8B8A8Unorm, Width, Height, ImageUsage.ColorAttachment), "In-flight TAA target");
        using var loop = Device.CreateFrameLoop();
        using RenderScene scene = renderer.CreateScene(GoldenScene.Build());
        var camera = new Camera { Position = new Double3(-0.5, 4.2, 9.0) };
        camera.LookAt(new Double3(0, 0.8, 0));

        bool[] sequence = [true, true, false, true, true, true];
        foreach (bool taaEnabled in sequence)
        {
            Frame frame = loop.BeginFrame()!;
            RenderSettings settings = BaseSettings();
            settings.Taa = taaEnabled;
            renderer.Render(frame, scene, camera, RenderTarget.Offscreen(target), settings);
            loop.EndFrame(frame);
        }

        loop.WaitIdle();
        byte[] pixels = Device.ReadImage(target, ImageState.TransferSource);
        Assert.Contains(pixels, v => v > 150);
    }

    /// <summary>The color math of the TAA and bloom shaders gives what its CPU twins in <see cref="PostProcessMath"/> give (which the unit tests check).</summary>
    [Fact]
    public unsafe void TheColorMathOfTheShadersIsThatOfItsCpuTwins()
    {
        Vector3[] colors = [Vector3.Zero, new(1f, 0.5f, 0.25f), new(4.5f, 1.2f, 8.8f), new(0.12f, 0.94f, 0.31f), new(-0.5f, 0.7f, 0.9f), new(0.8f, 0.2f, 0.1f), new(1.2f, 1.1f, 1.3f), new(300f, 20f, 1f)];
        const float Threshold = 1f;
        const float SoftKnee = 0.5f;
        CompiledShader shader = new ShaderCompiler(new ShaderCompilerOptions { Backend = Device.ShaderBackend, SearchPaths = [ShaderFiles.Directory()] }).CompileSource("colormath", """
            #define push taaPush
            #include "taa.slang"
            #undef push
            #define push bloomPush
            #include "bloom.slang"
            #undef push

            struct ColorMathPush { float4* colors; float4* results; float threshold; float softKnee; };
            [[vk::push_constant]] ConstantBuffer<ColorMathPush> push PUSH_SLOT;

            [shader("compute")]
            [numthreads(8, 1, 1)]
            void colorMath(uint3 id : SV_DispatchThreadID)
            {
                float3 color = push.colors[id.x].xyz;
                push.results[id.x * 3] = float4(rgbToYCoCg(color), 0.0);
                push.results[id.x * 3 + 1] = float4(yCoCgToRgb(color), 0.0);
                push.results[id.x * 3 + 2] = float4(softKneePrefilter(color, push.threshold, push.softKnee), 0.0);
            }
            """);
        using Pipeline pipeline = Device.CreateComputePipeline(shader.Code("colorMath"), "Color math");
        using GpuBuffer input = Device.CreateBuffer((ulong)(colors.Length * sizeof(Vector4)), BufferUsage.Storage, MemoryKind.Upload, "Colors");
        using GpuBuffer results = Device.CreateBuffer((ulong)(colors.Length * 3 * sizeof(Vector4)), BufferUsage.Storage, MemoryKind.DeviceLocal, "Color math");
        colors.Select(c => new Vector4(c, 0f)).ToArray().CopyTo(new Span<Vector4>(input.Mapped, colors.Length));
        Device.Immediate.Submit(recorder =>
        {
            recorder.BindPipeline(pipeline);
            recorder.PushConstants(new ColorMathPush { Colors = input.Address, Results = results.Address, Threshold = Threshold, SoftKnee = SoftKnee });
            recorder.Dispatch(1);
        });
        Vector4[] gpu = MemoryMarshal.Cast<byte, Vector4>(Device.ReadBuffer(results, 0, (int)results.Size)).ToArray();

        for (int i = 0; i < colors.Length; i++)
        {
            Near(PostProcessMath.RgbToYCoCg(colors[i]), gpu[i * 3], $"YCoCg of {colors[i]}");
            Near(PostProcessMath.YCoCgToRgb(colors[i]), gpu[(i * 3) + 1], $"RGB of {colors[i]}");
            Near(PostProcessMath.SoftKneePrefilter(colors[i], Threshold, SoftKnee), gpu[(i * 3) + 2], $"soft knee of {colors[i]}");
        }

        static void Near(Vector3 expected, Vector4 actual, string what) =>
            Assert.True(Vector3.Distance(expected, actual.AsVector3()) <= 1e-5f * (1f + expected.Length()), $"{what}: {expected} on the CPU, {actual} on the GPU");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ColorMathPush
    {
        public ulong Colors;
        public ulong Results;
        public float Threshold;
        public float SoftKnee;
    }
}
