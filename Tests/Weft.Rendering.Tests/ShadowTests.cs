using System;
using System.IO;
using System.Linq;
using System.Numerics;
using Weft.Content;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Graphics;
using Weft.Graphics.Tests;
using Weft.Native.Tests;
using Weft.Reflection;
using Xunit;
using Flecs = Weft.Native.Flecs.Ecs;

namespace Weft.Rendering.Tests;

/// <summary>GPU tests for cascaded directional sun shadows, alpha-masked cutouts, and local spot/point atlas shadows.</summary>
public class ShadowTests(GpuFixture gpu) : GpuTest(gpu)
{
    private const uint Width = 192;
    private const uint Height = 108;

    private static readonly string s_shaderCache = GpuFixture.ShaderCacheFolder;

    private sealed class Rig : IDisposable
    {
        private readonly GraphicsDevice _device;
        private readonly GpuImage _target;
        private readonly FrameLoop _loop;

        public Rig(GraphicsDevice device)
        {
            _device = device;
            Renderer = new SceneRenderer(device, cacheDirectory: s_shaderCache);
            _target = device.CreateImage(new ImageDescription(PixelFormat.R8G8B8A8Unorm, Width, Height, ImageUsage.ColorAttachment), "Shadow test target");
            _loop = device.CreateFrameLoop();
        }

        public SceneRenderer Renderer { get; }

        public byte[] Render(RenderScene scene, Camera camera, RenderSettings? settings = null)
        {
            Frame frame = _loop.BeginFrame()!;
            Renderer.Render(frame, scene, camera, RenderTarget.Offscreen(_target), settings ?? DefaultShadowSettings());
            _loop.EndFrame(frame);
            _loop.WaitIdle();
            return _device.ReadImage(_target, ImageState.TransferSource);
        }

        public byte[] Render(RenderWorld world, Camera camera, RenderSettings? settings = null)
        {
            Frame frame = _loop.BeginFrame()!;
            Renderer.Render(frame, world, camera, RenderTarget.Offscreen(_target), settings ?? DefaultShadowSettings());
            _loop.EndFrame(frame);
            _loop.WaitIdle();
            return _device.ReadImage(_target, ImageState.TransferSource);
        }

        public static RenderSettings DefaultShadowSettings() => new()
        {
            Tonemapper = Tonemapper.PbrNeutral,
            ExposureMode = ExposureMode.Fixed,
            Ev100 = Legacy.Ev100,
            ShadowMapSize = 512,
            LocalShadowAtlasSize = 1024,
            LocalShadowTileSize = 256,
        };

        public void Dispose()
        {
            _loop.Dispose();
            _target.Dispose();
            Renderer.Dispose();
        }
    }

    private static (int X, int Y) ProjectPixel(Camera camera, Double3 worldPoint)
    {
        Vector3 rel = worldPoint.RelativeTo(camera.Position);
        Matrix4x4 vp = camera.View * camera.Projection(Width / (float)Height);
        Vector4 clip = Vector4.Transform(new Vector4(rel, 1f), vp);
        float ndcX = clip.X / clip.W;
        float ndcY = clip.Y / clip.W;
        int px = Math.Clamp((int)((ndcX * 0.5f + 0.5f) * Width), 2, (int)Width - 3);
        int py = Math.Clamp((int)((ndcY * 0.5f + 0.5f) * Height), 2, (int)Height - 3);
        return (px, py);
    }

    private static float MeanLumaAt(byte[] rgba, (int X, int Y) pixel, int radius = 2) =>
        MeanLuma(rgba, pixel.X - radius, pixel.Y - radius, pixel.X + radius + 1, pixel.Y + radius + 1);
    private static float MeanLuma(byte[] rgba, int x0, int y0, int x1, int y1)
    {
        float sum = 0f;
        int count = 0;
        for (int y = y0; y < y1; y++)
        {
            for (int x = x0; x < x1; x++)
            {
                int i = ((y * (int)Width) + x) * 4;
                sum += (rgba[i] + rgba[i + 1] + rgba[i + 2]) / 3f;
                count++;
            }
        }

        return sum / count;
    }

    private static int GrayMaterial(TestScene scene, float albedo = 0.8f) =>
        scene.AddMaterial(new MaterialData { BaseColorFactor = new Vector4(albedo, albedo, albedo, 1f), MetallicFactor = 0f, RoughnessFactor = 0.85f });

    private static TextureData MakeCutoutTexture()
    {
        // 8x8 RGBA: top half opaque white, bottom half transparent.
        byte[] pixels = new byte[8 * 8 * 4];
        for (int y = 0; y < 8; y++)
        {
            byte alpha = y < 4 ? (byte)255 : (byte)0;
            for (int x = 0; x < 8; x++)
            {
                int i = ((y * 8) + x) * 4;
                pixels[i] = 255;
                pixels[i + 1] = 255;
                pixels[i + 2] = 255;
                pixels[i + 3] = alpha;
            }
        }

        return new TextureData("cutout", PixelFormat.R8G8B8A8Unorm, 8, 8, [pixels], false, new SamplerData(TextureFilter.Nearest, false, TextureWrap.ClampToEdge, TextureWrap.ClampToEdge));
    }

    [Fact]
    public void DirectionalSunShadowDarkensOccludedGroundWithoutSelfShadowAcne()
    {
        using var rig = new Rig(Device);
        var model = new TestScene();
        int mat = GrayMaterial(model);
        model.AddGround(12f, mat)
            .AddBox(new Vector3(0f, 1.5f, 0f), new Vector3(2f, 2f, 2f), mat);

        using RenderScene scene = rig.Renderer.CreateScene(model.ToModel());
        scene.SunDirection = Vector3.Normalize(new Vector3(0.7f, 1f, 0.3f));
        scene.SunColor = new Vector3(4f, 4f, 4f);
        scene.AmbientSky = new Vector3(0.05f, 0.05f, 0.06f);
        scene.AmbientGround = new Vector3(0.03f, 0.03f, 0.03f);

        var camera = new Camera { Position = new Double3(-3.5, 5.5, 7.5) };
        camera.LookAt(new Double3(-0.5, 0.0, -0.5));

        scene.SunCastsShadows = false;
        byte[] unshadowed = rig.Render(scene, camera);

        scene.SunCastsShadows = true;
        byte[] shadowed = rig.Render(scene, camera);
        Assert.Contains("Shadow cascade 0", rig.Renderer.LastPlan!.Passes.Where(p => !p.Culled).Select(p => p.Name));
        Assert.True(rig.Renderer.ReadExactStats()!.ShadowDraws > 0);

        // Box extends y=[0.5, 2.5], x=[-1,1], z=[-1,1]; with toSun=(0.7, 1, 0.3) center top casts shadow near (-1.4, 0, -0.6).
        (int X, int Y) inShadowPixel = ProjectPixel(camera, new Double3(-1.4, 0.0, -0.6));
        float litUnderBox = MeanLumaAt(unshadowed, inShadowPixel);
        float darkUnderBox = MeanLumaAt(shadowed, inShadowPixel);
        Assert.True(darkUnderBox < litUnderBox * 0.45f, $"shadowed {darkUnderBox} vs unshadowed {litUnderBox}");

        // Far right unoccluded ground stays bright and free of shadow acne.
        (int X, int Y) litPixel = ProjectPixel(camera, new Double3(3.0, 0.0, 1.0));
        float farUnshadowed = MeanLumaAt(unshadowed, litPixel);
        float farShadowed = MeanLumaAt(shadowed, litPixel);
        Assert.InRange(MathF.Abs(farUnshadowed - farShadowed), 0f, 2.0f);
    }

    [Fact]
    public void ACasterFarTowardTheSunDoesNotDetachTheShadowsOfTheOthers()
    {
        using var rig = new Rig(Device);
        byte[] RenderWith(bool somethingHigh)
        {
            var model = new TestScene();
            int mat = GrayMaterial(model);
            model.AddGround(12f, mat).AddBox(new Vector3(0f, 0.2f, 0f), new Vector3(2f, 0.4f, 2f), mat);
            if (somethingHigh)
            {
                // Its own shadow falls a kilometre away: all it changes is how far toward the sun the cascades reach.
                model.AddBox(new Vector3(0f, 1500f, 0f), new Vector3(2f, 2f, 2f), mat);
            }

            using RenderScene scene = rig.Renderer.CreateScene(model.ToModel());
            scene.SunDirection = Vector3.Normalize(new Vector3(0.7f, 1f, 0.3f));
            scene.SunColor = new Vector3(4f, 4f, 4f);
            scene.AmbientSky = new Vector3(0.05f, 0.05f, 0.06f);
            scene.AmbientGround = new Vector3(0.03f, 0.03f, 0.03f);
            scene.SunCastsShadows = true;
            var camera = new Camera { Position = new Double3(-2.5, 2.5, 2.5) };
            camera.LookAt(new Double3(-1.1, 0.0, 0.0));
            return rig.Render(scene, camera);
        }

        byte[] alone = RenderWith(false);
        byte[] below = RenderWith(true);
        int different = 0;
        for (int i = 0; i < alone.Length; i += 4)
        {
            different += Math.Abs(alone[i] - below[i]) > 16 ? 1 : 0;
        }

        Assert.True(different < alone.Length / 4 / 1000, $"{different} pixels of {alone.Length / 4} changed");
    }

    [Fact]
    public void AlphaMaskedGeometryCastsOnlyOpaquePartAndWorksFarFromOrigin()
    {
        using var rig = new Rig(Device);
        var model = new TestScene();
        int mat = GrayMaterial(model);
        int tex = model.AddTexture(MakeCutoutTexture());
        int maskMat = model.AddMaterial(new MaterialData
        {
            BaseColorFactor = Vector4.One,
            BaseColorTexture = new TextureRef(tex, 0, Vector2.Zero, Vector2.One, 0f),
            AlphaMode = AlphaMode.Mask,
            AlphaCutoff = 0.5f,
            DoubleSided = true,
        });

        model.AddGround(12f, mat)
            .AddWall(new Vector3(0f, 1.5f, 0f), 2f, 1.5f, maskMat);

        ModelData built = model.ToModel();

        byte[] RenderAt(Double3 shift, out Camera usedCam)
        {
            using RenderScene scene = rig.Renderer.CreateScene(built, shift);
            scene.SunDirection = Vector3.Normalize(new Vector3(0f, 1f, 0.5f)); // shines toward -Z so wall top casts shadow on z < 0
            scene.SunColor = new Vector3(4f, 4f, 4f);
            scene.AmbientSky = new Vector3(0.05f, 0.05f, 0.05f);
            scene.AmbientGround = new Vector3(0.03f, 0.03f, 0.03f);
            scene.SunCastsShadows = true;

            usedCam = new Camera { Position = shift + new Double3(0, 6.0, -5.0) };
            usedCam.LookAt(shift + new Double3(0, 0, -0.7));
            return rig.Render(scene, usedCam);
        }

        byte[] near = RenderAt(Double3.Zero, out Camera cam);
        byte[] far = RenderAt(new Double3(100_000, 0, -100_000), out _);

        // Ground immediately behind the transparent lower half of the wall stays lit, while further back under the opaque top half is dark.
        float throughHole = MeanLumaAt(near, ProjectPixel(cam, new Double3(0, 0, -0.35)), radius: 1);
        float underOpaque = MeanLumaAt(near, ProjectPixel(cam, new Double3(0, 0, -1.20)), radius: 1);
        Assert.True(throughHole > underOpaque * 1.8f, $"through transparent cutout {throughHole} vs opaque shadow {underOpaque}");

        double meanDiff = 0;
        for (int i = 0; i < near.Length; i++)
        {
            if (i % 4 != 3)
            {
                meanDiff += Math.Abs(near[i] - far[i]);
            }
        }

        meanDiff /= near.Length / 4 * 3;
        Assert.True(meanDiff < 1.0, $"far-origin shadow diff {meanDiff}");
    }

    [Fact]
    public void SpotLightShadowBlocksLightBehindOccluder()
    {
        using var rig = new Rig(Device);
        var model = new TestScene();
        int mat = GrayMaterial(model, 0.9f);
        model.AddGround(10f, mat)
            .AddBox(new Vector3(0f, 1.0f, 1.0f), new Vector3(1.4f, 2.0f, 1.4f), mat)
            .AddLight(TestScene.Spot(new Vector3(0f, 4f, 4f), new Vector3(0f, -4f, -6f), new Vector3(1f, 1f, 1f), 400f, 0.25f, 0.85f));

        using RenderScene scene = rig.Renderer.CreateScene(model.ToModel());
        scene.SunColor = Vector3.Zero;
        scene.AmbientSky = new Vector3(0.03f, 0.03f, 0.03f);
        scene.AmbientGround = new Vector3(0.02f, 0.02f, 0.02f);

        var camera = new Camera { Position = new Double3(5, 5, 2) };
        camera.LookAt(new Double3(0, 0, -1.5));

        scene.LocalLightsCastShadows = false;
        byte[] unshadowed = rig.Render(scene, camera);

        scene.LocalLightsCastShadows = true;
        byte[] shadowed = rig.Render(scene, camera);
        Assert.Contains("Local shadows", rig.Renderer.LastPlan!.Passes.Where(p => !p.Culled).Select(p => p.Name));

        (int X, int Y) shadowPixel = ProjectPixel(camera, new Double3(0, 0, -1.5));
        float lit = MeanLumaAt(unshadowed, shadowPixel);
        float dark = MeanLumaAt(shadowed, shadowPixel);
        Assert.True(dark < lit * 0.45f, $"spot shadow {dark} vs unshadowed {lit}");

        (int X, int Y) sidePixel = ProjectPixel(camera, new Double3(2.2, 0, -1.5));
        Assert.InRange(MathF.Abs(MeanLumaAt(unshadowed, sidePixel) - MeanLumaAt(shadowed, sidePixel)), 0f, 2.0f);
    }

    [Fact]
    public void LargeRadiusSpotLightStillCastsCloseShadows()
    {
        using var rig = new Rig(Device);
        var model = new TestScene();
        int mat = GrayMaterial(model, 0.9f);
        // Occluder at ~1.4m from a range=500m spot light; old radius*0.005 near (2.5m) clipped the occluder completely.
        model.AddGround(12f, mat)
            .AddBox(new Vector3(0f, 3.0f, 2.75f), new Vector3(1.2f, 1.2f, 1.2f), mat)
            .AddLight(new LightData("spot", LightKind.Spot, Vector3.One, 800f, 500f, 0.25f, 0.85f, new Vector3(0f, 4f, 4f), Vector3.Normalize(new Vector3(0f, -4f, -5f))));

        using RenderScene scene = rig.Renderer.CreateScene(model.ToModel());
        scene.SunColor = Vector3.Zero;
        scene.AmbientSky = new Vector3(0.03f, 0.03f, 0.03f);
        scene.AmbientGround = new Vector3(0.02f, 0.02f, 0.02f);

        var camera = new Camera { Position = new Double3(5, 5, 2) };
        camera.LookAt(new Double3(0, 0, -1));

        scene.LocalLightsCastShadows = false;
        byte[] unshadowed = rig.Render(scene, camera);

        scene.LocalLightsCastShadows = true;
        byte[] shadowed = rig.Render(scene, camera);

        (int X, int Y) shadowPixel = ProjectPixel(camera, new Double3(0, 0, -1));
        float lit = MeanLumaAt(unshadowed, shadowPixel);
        float dark = MeanLumaAt(shadowed, shadowPixel);
        Assert.True(dark < lit * 0.55f, $"large-radius spot shadow {dark} vs unshadowed {lit}");
    }

    [Fact]
    public void PointLightShadowCastsOmnidirectionallyIntoCubeFaces()
    {
        using var rig = new Rig(Device);
        var model = new TestScene();
        int mat = GrayMaterial(model, 0.9f);
        // Ground, back wall (-Z), and a pillar at (0, 1, -2.5) blocking a point light at (0, 1, 0) from hitting the back wall at z=-5.
        model.AddGround(10f, mat)
            .AddWall(new Vector3(0f, 2.5f, -5f), 6f, 2.5f, mat)
            .AddBox(new Vector3(0f, 1.0f, -2.5f), new Vector3(1.2f, 2.0f, 1.2f), mat)
            .AddBox(new Vector3(-2.5f, 0.6f, 0f), new Vector3(1.2f, 1.2f, 1.2f), mat)
            .AddLight(TestScene.Point(new Vector3(0f, 1.2f, 0f), Vector3.One, 250f, range: 16f));

        using RenderScene scene = rig.Renderer.CreateScene(model.ToModel());
        scene.SunColor = Vector3.Zero;
        scene.AmbientSky = new Vector3(0.02f, 0.02f, 0.02f);
        scene.AmbientGround = new Vector3(0.01f, 0.01f, 0.01f);

        var camera = new Camera { Position = new Double3(-3.5, 4.5, 4.0) };
        camera.LookAt(new Double3(-0.5, 1.2, -3.5));

        scene.LocalLightsCastShadows = false;
        byte[] unshadowed = rig.Render(scene, camera);

        scene.LocalLightsCastShadows = true;
        byte[] shadowed = rig.Render(scene, camera);

        // Center of the back wall directly behind the -Z pillar receives much less light with shadows enabled, while upper corner of wall stays lit.
        float wallCenterUnshadowed = MeanLuma(unshadowed, 92, 42, 110, 56);
        float wallCenterShadowed = MeanLuma(shadowed, 92, 42, 110, 56);
        Assert.True(wallCenterShadowed < wallCenterUnshadowed * 0.55f, $"point wall shadow {wallCenterShadowed} vs unshadowed {wallCenterUnshadowed}");
    }

    [Fact]
    public void RenderWorldCastsShadowsComponentFlagAndSettingsToggleWork()
    {
        NativeRequirements.Require(typeof(Flecs).Assembly, "flecs");
        using var rig = new Rig(Device);
        var files = new VirtualFileSystem();
        using var world = new World();
        using var models = new ModelLibrary(files, new ContentLoader(files));
        models.Attach(rig.Renderer, new TextureCaps(Device.SupportsBc, Device.SupportsAstc));
        using var renderWorld = new RenderWorld(world, models) { WaitForModels = true };

        var model = new TestScene();
        int mat = GrayMaterial(model);
        model.AddGround(10f, mat).AddBox(new Vector3(0f, 1.5f, 0f), new Vector3(2f, 2f, 2f), mat);
        uint id = models.Add(model.ToModel());

        Entity mesh = world.CreateEntity();
        world.Set(mesh, Transform.Identity);
        world.Set(mesh, new ModelRenderer { Model = id });

        Entity sun = world.CreateEntity();
        world.Set(sun, new Transform(Double3.Zero, Quaternion.CreateFromAxisAngle(Vector3.UnitX, -MathF.PI / 3f), Vector3.One));
        world.Set(sun, Light.Sun(Vector3.One, 3f, castsShadows: true));

        world.Progress(1f / 60f);
        var camera = new Camera { Position = new Double3(6, 6, 2) };
        camera.LookAt(new Double3(0, 0, -1.8));

        byte[] enabled = rig.Render(renderWorld, camera, Rig.DefaultShadowSettings());
        Assert.Contains("Shadow cascade 0", rig.Renderer.LastPlan!.Passes.Where(p => !p.Culled).Select(p => p.Name));

        RenderSettings disabledSettings = Rig.DefaultShadowSettings();
        disabledSettings.Shadows = false;
        byte[] disabled = rig.Render(renderWorld, camera, disabledSettings);
        Assert.DoesNotContain(rig.Renderer.LastPlan!.Passes, p => p.Name.StartsWith("Shadow cascade", StringComparison.Ordinal));
        Assert.Equal(0, rig.Renderer.ReadExactStats()!.ShadowDraws);

        (int X, int Y) castPixel = ProjectPixel(camera, new Double3(0, 0, -1.8));
        float shadowLuma = MeanLumaAt(enabled, castPixel);
        float noShadowLuma = MeanLumaAt(disabled, castPixel);
        Assert.True(shadowLuma < noShadowLuma * 0.5f, $"enabled {shadowLuma} vs disabled {noShadowLuma}");

        // Shadow cascades debug view renders without validation issues and tints the scene.
        RenderSettings cascadeDebug = Rig.DefaultShadowSettings();
        cascadeDebug.Debug = DebugView.ShadowCascades;
        byte[] tinted = rig.Render(renderWorld, camera, cascadeDebug);
        int center = (((int)Height / 2) * (int)Width + ((int)Width / 2)) * 4;
        Assert.True(tinted[center] > tinted[center + 1], "near ground lies in cascade 0 (red tint)");
    }
}
