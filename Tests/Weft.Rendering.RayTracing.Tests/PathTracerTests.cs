using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Weft.Content;
using Weft.Content.Animation;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Core.Graphics;
using Weft.Core.Logging;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Graphics;
using Weft.Graphics.Tests;
using Weft.Native.Tests;
using Xunit;
using Entity = Weft.Reflection.Entity;
using Flecs = Weft.Native.Flecs.Ecs;

namespace Weft.Rendering.Tests;

/// <summary>
/// The reference path tracer (Docs/engine/graphics/path-tracer.md). GPU tests, which skip on a device that cannot trace rays (<see cref="GraphicsDevice.SupportsRayQuery"/>), except the ones of the device that cannot, which
/// turn ray queries off to try that path on any GPU. They read the path tracer's sum back (the average radiance of every pixel, in cd/m2, before the exposure) and compare it with what the scene's light has to give: a
/// white furnace, a plane under the sun, a shadow, and the like. Every path is the same on every run: the random numbers are a hash of the pixel and the sample's number.
/// </summary>
public class PathTracerTests(GpuFixture gpu) : GpuTest(gpu)
{
    private const uint Width = 96;
    private const uint Height = 54;

    private static readonly string s_shaderCache = GpuFixture.ShaderCacheFolder;

    private void RequireRayQuery()
    {
        if (!Device.SupportsRayQuery)
        {
            Assert.Skip($"{Device.Name} cannot trace rays (acceleration structures and ray queries).");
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
            _target = device.CreateImage(new ImageDescription(PixelFormat.R8G8B8A8Unorm, Width, Height, ImageUsage.ColorAttachment), "Path tracer test target");
            _loop = device.CreateFrameLoop();
        }

        public SceneRenderer Renderer { get; }

        public static RenderSettings Settings(int samples, int bounces = 8, bool pathTracing = true) => new()
        {
            Tonemapper = Tonemapper.PbrNeutral,
            ExposureMode = ExposureMode.Fixed,
            Ev100 = Legacy.Ev100,
            OcclusionCulling = false,
            ShadowMapSize = 1024,
            LocalShadowAtlasSize = 1024,
            LocalShadowTileSize = 256,
            PathTracing = pathTracing,
            PathTracerSamples = samples,
            PathTracerMaxBounces = bounces,
            DeltaTime = 1f / 60f,
        };

        /// <summary>Renders <paramref name="frames"/> frames and returns the last one's picture (the tone-mapped bytes).</summary>
        public byte[] Render(IRenderSource source, Camera camera, RenderSettings settings, int frames = 1)
        {
            byte[] pixels = [];
            for (int i = 0; i < frames; i++)
            {
                Frame frame = _loop.BeginFrame()!;
                switch (source)
                {
                    case RenderScene scene:
                        Renderer.Render(frame, scene, camera, RenderTarget.Offscreen(_target), settings);
                        break;
                    case RenderWorld world:
                        Renderer.Render(frame, world, camera, RenderTarget.Offscreen(_target), settings);
                        break;
                }

                _loop.EndFrame(frame);
                _loop.WaitIdle();
                pixels = _device.ReadImage(_target, ImageState.TransferSource);
            }

            return pixels;
        }

        /// <summary>Renders until the sum has <paramref name="samples"/> samples and returns the average radiance of every pixel.</summary>
        public Vector3[] Converge(IRenderSource scene, Camera camera, RenderSettings settings, int samples)
        {
            settings.PathTracerSamples = samples;
            for (int i = 0; i < samples; i++)
            {
                Render(scene, camera, settings);
            }

            Assert.Equal(samples, Renderer.PathTracerSamples);
            return Renderer.ReadPathTracerAverage()!;
        }

        public IReadOnlyList<string> Passes => Renderer.LastPlan!.Passes.Where(p => !p.Culled).Select(p => p.Name).ToList();

        public void Dispose()
        {
            _loop.Dispose();
            _target.Dispose();
            Renderer.Dispose();
        }
    }

    // ---- Reading the picture --------------------------------------------------------------------------------------------------

    private static (int X, int Y) Project(Camera camera, Vector3 point)
    {
        Vector4 clip = Vector4.Transform(new Vector4(point - (Vector3)camera.Position, 1f), camera.View * camera.Projection(Width / (float)Height));
        int px = Math.Clamp((int)((((clip.X / clip.W) * 0.5f) + 0.5f) * Width), 1, (int)Width - 2);
        int py = Math.Clamp((int)((((clip.Y / clip.W) * 0.5f) + 0.5f) * Height), 1, (int)Height - 2);
        return (px, py);
    }

    /// <summary>The mean of a square of pixels around a pixel, per channel.</summary>
    private static Vector3 Mean(Vector3[] image, (int X, int Y) center, int radius)
    {
        Vector3 sum = Vector3.Zero;
        int count = 0;
        for (int y = center.Y - radius; y <= center.Y + radius; y++)
        {
            for (int x = center.X - radius; x <= center.X + radius; x++)
            {
                sum += image[(y * (int)Width) + x];
                count++;
            }
        }

        return sum / count;
    }

    private static float Luma(Vector3 c) => (0.2126f * c.X) + (0.7152f * c.Y) + (0.0722f * c.Z);

    private static int Material(TestScene scene, Vector3 color, float metallic, float roughness, float specular = 1f, Vector3 emissive = default) =>
        scene.AddMaterial(new MaterialData { BaseColorFactor = new Vector4(color, 1f), MetallicFactor = metallic, RoughnessFactor = roughness, SpecularFactor = specular, EmissiveFactor = emissive });

    private static RenderScene Dark(SceneRenderer renderer, TestScene model)
    {
        RenderScene scene = renderer.CreateScene(model.ToModel());
        scene.SunColor = Vector3.Zero;
        scene.AmbientSky = Vector3.Zero;
        scene.AmbientGround = Vector3.Zero;
        scene.SunCastsShadows = true;
        scene.LocalLightsCastShadows = true;
        return scene;
    }

    private static Camera LookingAt(Double3 position, Double3 target)
    {
        var camera = new Camera { Position = position };
        camera.LookAt(target);
        return camera;
    }

    // ---- The furnace ---------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(1f, 0f, 0.5f)]    // white and rough: the diffuse lobe and the specular lobe under it
    [InlineData(1f, 0f, 1f)]
    [InlineData(1f, 1f, 0.7f)]    // a white metal: the specular lobe alone, with its multiple-scattering compensation, reflects what arrives
    [InlineData(1f, 1f, 0.35f)]
    public void AWhiteSurfaceInAWhiteFurnaceIsAsBrightAsTheFurnace(float color, float metallic, float roughness)
    {
        RequireRayQuery();
        using var rig = new Rig(Device);
        var model = new TestScene();
        model.AddSphere(Vector3.Zero, 1f, Material(model, new Vector3(color), metallic, roughness), rings: 32, segments: 64);
        using RenderScene scene = Dark(rig.Renderer, model);
        scene.AmbientSky = scene.AmbientGround = Vector3.One;
        Camera camera = LookingAt(new Double3(0, 0, 4.5), Double3.Zero);

        Vector3[] image = rig.Converge(scene, camera, Rig.Settings(256), 256);

        // The middle of the sphere's disc (it spans about 20 pixels): every pixel of it is the furnace's radiance, to the lookup's precision and a statistical error that is small after 256 samples.
        (int X, int Y) center = Project(camera, Vector3.Zero);
        float sum = 0f;
        int count = 0;
        for (int y = center.Y - 5; y <= center.Y + 5; y++)
        {
            for (int x = center.X - 5; x <= center.X + 5; x++)
            {
                sum += Luma(image[(y * (int)Width) + x]);
                count++;
            }
        }

        float mean = sum / count;
        Assert.InRange(mean, 0.97f, 1.03f);

        // Outside the sphere a ray sees the furnace itself.
        Assert.Equal(1f, Luma(image[(2 * (int)Width) + 2]), 3);
    }

    // ---- A plane under the sun -----------------------------------------------------------------------------------------------------

    [Fact]
    public void ADiffusePlaneUnderTheSunHasTheRadianceTheLambertianFormulaGivesAndTheForwardPassAgrees()
    {
        RequireRayQuery();
        using var rig = new Rig(Device);
        var model = new TestScene();
        const float albedo = 0.8f;
        const float lux = 3f;
        // KHR_materials_specular's factor 0 leaves a pure Lambertian lobe: the radiance is albedo * E * sin(elevation) / pi.
        model.AddGround(30f, Material(model, new Vector3(albedo), 0f, 1f, specular: 0f));
        using RenderScene scene = Dark(rig.Renderer, model);
        Vector3 toSun = Vector3.Normalize(new Vector3(MathF.Cos(MathF.PI / 6f), MathF.Sin(MathF.PI / 6f), 0.2f));   // 30 degrees up, then a little to the side
        scene.SunDirection = toSun;
        scene.SunColor = new Vector3(lux);
        Camera camera = LookingAt(new Double3(0, 40, 0.01), Double3.Zero);

        Vector3[] image = rig.Converge(scene, camera, Rig.Settings(16, bounces: 1), 16);
        float expected = albedo * lux * toSun.Y / MathF.PI;
        Vector3 measured = Mean(image, (X: (int)Width / 2, Y: (int)Height / 2), 6);
        Assert.InRange(measured.X / expected, 0.99f, 1.01f);
        Assert.InRange(measured.Y / expected, 0.99f, 1.01f);
        Assert.InRange(measured.Z / expected, 0.99f, 1.01f);

        // The picture the forward pass makes of the same scene (the same material, light and exposure) is the one the path tracer made, to a few of the 8 bit steps.
        byte[] traced = rig.Render(scene, camera, Rig.Settings(16, bounces: 1));
        byte[] raster = rig.Render(scene, camera, Rig.Settings(16, bounces: 1, pathTracing: false));
        int center = ((((int)Height / 2) * (int)Width) + ((int)Width / 2)) * 4;
        Assert.InRange(Math.Abs(traced[center + 1] - raster[center + 1]), 0, 4);
        Assert.True(traced[center + 1] > 100, "the plane is lit");
    }

    [Fact]
    public void TheFogOfThePathTracerIsTheForwardPasss()
    {
        RequireRayQuery();
        using var rig = new Rig(Device);
        var model = new TestScene();
        model.AddWall(Vector3.Zero, 10f, 10f, Material(model, new Vector3(0.8f, 0.2f, 0.1f), 0f, 1f, specular: 0f));
        using RenderScene scene = Dark(rig.Renderer, model);
        scene.SunDirection = Vector3.Normalize(new Vector3(0.3f, 0.4f, 1f));
        scene.SunColor = new Vector3(4f);
        scene.Fog = new Fog { Visibility = 100f, Height = 2f, Thickness = 20f, Color = new Vector3(0.9f), SunGlow = 0.5f, Haze = 20f };
        Camera camera = LookingAt(new Double3(0, 1, 40), Double3.Zero);

        RenderSettings settings = Rig.Settings(16, bounces: 1);
        settings.SkyColor = Vector3.Zero;
        byte[] traced = rig.Render(scene, camera, settings, frames: 16);
        settings.PathTracing = false;
        byte[] raster = rig.Render(scene, camera, settings);
        foreach (int pixel in new[] { (((int)Height / 2) * (int)Width) + ((int)Width / 2), (3 * (int)Width) + 3 })    // the wall, and the fog beside it
        {
            for (int c = 0; c < 3; c++)
            {
                Assert.InRange(Math.Abs(traced[(pixel * 4) + c] - raster[(pixel * 4) + c]), 0, 4);
            }

            Assert.True(raster[pixel * 4] > 40, $"there is light in the fog: {raster[pixel * 4]}");
        }

        // Another fog is another picture: the sum starts again.
        settings.PathTracing = true;
        scene.Fog = null;
        rig.Render(scene, camera, settings);
        Assert.Equal(1, rig.Renderer.PathTracerSamples);
    }

    // ---- A point light and what stands in its way ------------------------------------------------------------------------------

    [Fact]
    public void APointLightGivesTheInverseSquareRadianceAndASlabBetweenItAndTheGroundShadesIt()
    {
        RequireRayQuery();
        using var rig = new Rig(Device);
        var model = new TestScene();
        const float albedo = 0.6f;
        const float candela = 40f;
        const float height = 4f;
        int mat = Material(model, new Vector3(albedo), 0f, 1f, specular: 0f);
        // Two lights over the ground: one with nothing under it, one with a slab 2 m under it (the slab's shadow on the ground is twice its size: 2 m of half width, 1 m of it hidden from above by the slab itself).
        model.AddGround(30f, mat)
            .AddBox(new Vector3(10f, 2f, 0f), new Vector3(2f, 0.2f, 2f), mat)
            .AddLight(TestScene.Point(new Vector3(-10f, height, 0f), Vector3.One, candela, range: 1000f))
            .AddLight(TestScene.Point(new Vector3(10f, height, 0f), Vector3.One, candela, range: 1000f));
        using RenderScene scene = Dark(rig.Renderer, model);
        Camera camera = LookingAt(new Double3(0, 14, 0.01), Double3.Zero);

        RenderSettings settings = Rig.Settings(32, bounces: 1);
        Vector3[] image = rig.Converge(scene, camera, settings, 32);

        // The ground at a distance r from the nadir of a light: albedo * I * cos / d^2 / pi, with d^2 = h^2 + r^2 and cos = h / d.
        static float Expected(float r, float above = height) => albedo * candela * above / MathF.Pow((above * above) + (r * r), 1.5f) / MathF.PI;
        Assert.InRange(Mean(image, Project(camera, new Vector3(-10f, 0f, 0f)), 0).Y / Expected(0f), 0.97f, 1.03f);
        Assert.InRange(Mean(image, Project(camera, new Vector3(-10f, 0f, 3f)), 0).Y / Expected(3f), 0.93f, 1.07f);

        // Past the slab's shadow (2 m from the slab's centre) the other light's ground is lit as the first one's, and 1.5 m from the centre (outside the slab, inside its shadow) only the far light, 20 m away, is seen.
        Assert.InRange(Mean(image, Project(camera, new Vector3(10f, 0f, 2.8f)), 0).Y / Expected(2.8f), 0.93f, 1.07f);
        Assert.True(Mean(image, Project(camera, new Vector3(10f, 0f, 1.5f)), 0).Y < 0.1f * Expected(1.5f), $"the slab's shadow is dark: {Mean(image, Project(camera, new Vector3(10f, 0f, 1.5f)), 0).Y} against {Expected(1.5f)}");
        // The slab's top, 1.9 m under the light, is lit by it.
        Assert.InRange(Mean(image, Project(camera, new Vector3(10f, 2.1f, 0.5f)), 0).Y / Expected(0.5f, above: height - 2.1f), 0.93f, 1.07f);
    }

    // ---- The size of a light ---------------------------------------------------------------------------------------------------

    [Fact]
    public void ALightsSourceRadiusSoftensItsShadowAndAPointLightsIsHard()
    {
        RequireRayQuery();
        NativeRequirements.Require(typeof(Flecs).Assembly, "flecs");
        using var rig = new Rig(Device);
        var files = new VirtualFileSystem();
        using var world = new World();
        using var models = new ModelLibrary(files, new ContentLoader(files));
        models.Attach(rig.Renderer, new TextureCaps(Device.SupportsBc, Device.SupportsAstc));
        using var renderWorld = new RenderWorld(world, models) { WaitForModels = true };

        var scene = new TestScene();
        int mat = Material(scene, new Vector3(0.9f), 0f, 1f, specular: 0f);
        scene.AddGround(12f, mat).AddBox(new Vector3(0f, 2.0f, 0f), new Vector3(2f, 0.2f, 2f), mat);
        uint id = models.Add(scene.ToModel());
        Entity mesh = world.CreateEntity();
        world.Set(mesh, Transform.Identity);
        world.Set(mesh, new ModelRenderer { Model = id });
        Entity light = world.CreateEntity();
        world.Set(light, new Transform(new Double3(-3, 6, 0), Quaternion.Identity, Vector3.One));
        world.Set(light, Light.Point(Vector3.One, 900f, 100f, castsShadows: true));
        world.Progress(1f / 60f);
        Camera camera = LookingAt(new Double3(0, 9, 0.01), Double3.Zero);

        // The pixels of the row along the slab's shadow edge (the light is at x = -3, the slab's right edge at x = 1, the shadow's at x = 3 or so) that are neither lit nor dark.
        int Partial(Vector3[] image)
        {
            int row = Project(camera, Vector3.Zero).Y;
            int first = Project(camera, new Vector3(1.2f, 0f, 0f)).X;
            int last = Project(camera, new Vector3(5.2f, 0f, 0f)).X;
            float lit = image[(row * (int)Width) + last].Y;
            int between = 0;
            for (int x = first; x <= last; x++)
            {
                float value = image[(row * (int)Width) + x].Y;
                if (value > 0.1f * lit && value < 0.9f * lit)
                {
                    between++;
                }
            }

            Assert.True(lit > 0.5f, $"the ground is lit past the shadow: {lit}");
            return between;
        }

        Vector3[] hard = rig.Converge(renderWorld, camera, Rig.Settings(64, bounces: 1), 64);
        Light radius = Light.Point(Vector3.One, 900f, 100f, castsShadows: true);
        radius.SourceRadius = 2f;
        world.Set(light, radius);
        world.Progress(1f / 60f);
        Vector3[] soft = rig.Converge(renderWorld, camera, Rig.Settings(64, bounces: 1), 64);

        int hardPartial = Partial(hard);
        int softPartial = Partial(soft);
        Assert.True(softPartial >= hardPartial + 4, $"a point of light has {hardPartial} pixels of penumbra, a light of radius 2 m has {softPartial}");
    }

    // ---- What lets light through -----------------------------------------------------------------------------------------------

    private static TextureData CheckerAlpha()
    {
        // 4 x 2 texels: the alpha alternates (opaque where x + y is even).
        byte[] pixels = new byte[4 * 2 * 4];
        for (int y = 0; y < 2; y++)
        {
            for (int x = 0; x < 4; x++)
            {
                int i = ((y * 4) + x) * 4;
                pixels[i] = pixels[i + 1] = pixels[i + 2] = 0;
                pixels[i + 3] = ((x + y) & 1) == 0 ? (byte)255 : (byte)0;
            }
        }

        return new TextureData("checker", PixelFormat.R8G8B8A8Unorm, 4, 2, [pixels], false, new SamplerData(TextureFilter.Nearest, false, TextureWrap.ClampToEdge, TextureWrap.ClampToEdge));
    }

    /// <summary>A glowing wall (a big one, at z = 0) with a black sheet in front of it (at z = 0.5), seen from +z.</summary>
    private static TestScene Glow(MaterialData sheet, bool withSheet, TextureData? texture = null)
    {
        var model = new TestScene();
        int wall = model.AddMaterial(new MaterialData { BaseColorFactor = new Vector4(0f, 0f, 0f, 1f), EmissiveFactor = new Vector3(2f), RoughnessFactor = 1f, SpecularFactor = 0f });
        model.AddWall(new Vector3(0f, 1.5f, 0f), 6f, 4f, wall);
        if (withSheet)
        {
            int tex = texture is null ? -1 : model.AddTexture(texture);
            int sheetMaterial = model.AddMaterial(new MaterialData
            {
                BaseColorFactor = sheet.BaseColorFactor,
                BaseColorTexture = tex < 0 ? null : new TextureRef(tex, 0, Vector2.Zero, Vector2.One, 0f),
                AlphaMode = sheet.AlphaMode,
                AlphaCutoff = 0.5f,
                DoubleSided = true,
            });
            model.AddWall(new Vector3(0f, 1.5f, 0.5f), 2f, 1.5f, sheetMaterial);
        }

        return model;
    }

    [Fact]
    public void ABlendedSheetLetsThroughAsMuchLightAsItsAlphaLeavesAndAMaskedOneLetsThroughTheTexelsItCutsOut()
    {
        RequireRayQuery();
        using var rig = new Rig(Device);
        Camera camera = LookingAt(new Double3(0, 1.5, 6), new Double3(0, 1.5, 0));
        Vector3[] Look(TestScene model)
        {
            using RenderScene scene = Dark(rig.Renderer, model);
            return rig.Converge(scene, camera, Rig.Settings(128, bounces: 2), 128);
        }

        var none = new MaterialData();
        float open = Mean(Look(Glow(none, withSheet: false)), Project(camera, new Vector3(0f, 1.5f, 0f)), 4).Y;
        Assert.True(open > 0.5f, $"the wall glows: {open}");

        // A black sheet that is half transparent keeps half of the glow (alpha 0.5: each ray goes through with the probability 1 - alpha), and a transparent one none of it.
        float half = Mean(Look(Glow(new MaterialData { BaseColorFactor = new Vector4(0f, 0f, 0f, 0.5f), AlphaMode = AlphaMode.Blend }, withSheet: true)), Project(camera, new Vector3(0f, 1.5f, 0.5f)), 4).Y;
        Assert.InRange(half / open, 0.46f, 0.54f);
        float clear = Mean(Look(Glow(new MaterialData { BaseColorFactor = new Vector4(0f, 0f, 0f, 0f), AlphaMode = AlphaMode.Blend }, withSheet: true)), Project(camera, new Vector3(0f, 1.5f, 0.5f)), 4).Y;
        Assert.InRange(clear / open, 0.98f, 1.02f);

        // The masked checker: a texel is a wall of black or a hole, in every sample.
        Vector3[] masked = Look(Glow(new MaterialData { BaseColorFactor = new Vector4(1f), AlphaMode = AlphaMode.Mask }, withSheet: true, CheckerAlpha()));
        int dark = 0;
        int bright = 0;
        float[] row = new float[4];
        for (int c = 0; c < 4; c++)
        {
            row[c] = Mean(masked, Project(camera, new Vector3(-1.5f + c, 0.75f, 0.5f)), 0).Y / open;
            dark += row[c] < 0.02f ? 1 : 0;
            bright += row[c] > 0.98f ? 1 : 0;
        }

        Assert.True(dark == 2 && bright == 2, $"a row of the checker: {string.Join(", ", row)}");
        Assert.NotEqual(row[0] < 0.5f, row[1] < 0.5f);
        Assert.Equal(row[0] < 0.5f, row[2] < 0.5f);
    }

    // ---- The sum ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public void TheSumGainsASamplePerFrameStopsAtTheTargetAndStartsAgainWhenAnythingInThePictureChanges()
    {
        RequireRayQuery();
        using var rig = new Rig(Device);
        var model = new TestScene();
        int mat = Material(model, new Vector3(0.5f), 0f, 0.6f);
        model.AddGround(20f, mat).AddBox(new Vector3(0f, 1f, 0f), new Vector3(2f, 2f, 2f), mat).AddLight(TestScene.Point(new Vector3(2f, 3f, 2f), Vector3.One, 20f, range: 50f));
        using RenderScene scene = Dark(rig.Renderer, model);
        scene.SunColor = new Vector3(2f);
        scene.AmbientSky = new Vector3(0.2f);
        Camera camera = LookingAt(new Double3(5, 4, 6), new Double3(0, 1, 0));
        RenderSettings settings = Rig.Settings(6, bounces: 3);

        for (int i = 1; i <= 6; i++)
        {
            rig.Render(scene, camera, settings);
            Assert.Equal(i, rig.Renderer.PathTracerSamples);
            Assert.Equal(i, rig.Renderer.LastStats!.PathTracerSamples);
        }

        // At the target the frame is drawn from the sum as it is: the same picture, the same count.
        byte[] at = rig.Render(scene, camera, settings);
        Assert.Equal(6, rig.Renderer.PathTracerSamples);
        Assert.Equal(at, rig.Render(scene, camera, settings));
        Assert.Equal(6, rig.Renderer.PathTracerSamples);

        // A higher target goes on from the same sum.
        settings.PathTracerSamples = 8;
        rig.Render(scene, camera, settings);
        Assert.Equal(7, rig.Renderer.PathTracerSamples);

        void Changes(string what, Action change)
        {
            rig.Render(scene, camera, settings);
            int before = rig.Renderer.PathTracerSamples;
            Assert.True(before >= 2, what);
            change();
            rig.Render(scene, camera, settings);
            Assert.True(rig.Renderer.PathTracerSamples == 1, $"{what} starts the sum again (it held {before} samples)");
            rig.Render(scene, camera, settings);
            Assert.Equal(2, rig.Renderer.PathTracerSamples);
        }

        Changes("the camera", () => camera.Position += new Double3(0.01, 0, 0));
        Changes("the sun's direction", () => scene.SunDirection = Vector3.Normalize(new Vector3(0.3f, 1f, 0.2f)));
        Changes("the sun's color", () => scene.SunColor = new Vector3(1.5f));
        Changes("the sky's light", () => scene.AmbientSky = new Vector3(0.25f));
        Changes("a light", () => scene.Lights[0] = scene.Lights[0] with { Intensity = 25f });
        Changes("the number of bounces", () => settings.PathTracerMaxBounces = 4);
        Changes("the clamp", () => settings.PathTracerClamp = 50f);
        Changes("the sun's size", () => settings.SunAngularDiameter = 1f);
    }

    [Fact]
    public void ADisabledSettingDrawsTheForwardPictureAndKeepsNoSum()
    {
        RequireRayQuery();
        using var rig = new Rig(Device);
        var model = new TestScene();
        model.AddGround(20f, Material(model, new Vector3(0.5f), 0f, 0.6f));
        using RenderScene scene = Dark(rig.Renderer, model);
        scene.SunColor = new Vector3(2f);
        Camera camera = LookingAt(new Double3(0, 5, 6), Double3.Zero);

        rig.Render(scene, camera, Rig.Settings(8, pathTracing: false), frames: 2);
        Assert.DoesNotContain("Path tracer", rig.Passes);
        Assert.Contains("Forward", rig.Passes);
        Assert.False(rig.Renderer.HasPathTracerSum);
        Assert.Equal(0, rig.Renderer.PathTracerSamples);
        Assert.Equal(0, rig.Renderer.LastStats!.PathTracerSamples);

        rig.Render(scene, camera, Rig.Settings(8));
        Assert.Contains("Path tracer", rig.Passes);
        Assert.DoesNotContain("Forward", rig.Passes);
        Assert.DoesNotContain(rig.Passes, p => p.StartsWith("Shadow cascade", StringComparison.Ordinal));
        Assert.True(rig.Renderer.HasPathTracerSum);

        // Back to the forward pass: the sum is let go.
        rig.Render(scene, camera, Rig.Settings(8, pathTracing: false), frames: 2);
        Assert.False(rig.Renderer.HasPathTracerSum);
        Assert.Equal(0, rig.Renderer.PathTracerSamples);
    }

    // ---- Next event estimation and the BSDF's own samples ----------------------------------------------------------------------

    [Fact]
    public void ALightSampledOnItsOwnAndByTheBsdfAgreeOnTheMeanOfAPicture()
    {
        RequireRayQuery();
        using var rig = new Rig(Device);
        var model = new TestScene();
        int rough = Material(model, new Vector3(0.7f, 0.5f, 0.3f), 0f, 0.5f);
        int shiny = Material(model, new Vector3(0.9f), 1f, 0.45f);
        model.AddGround(20f, rough).AddSphere(new Vector3(-1.2f, 1f, 0f), 1f, shiny).AddBox(new Vector3(1.6f, 0.8f, 0f), new Vector3(1.6f, 1.6f, 1.6f), rough);
        using RenderScene scene = Dark(rig.Renderer, model);
        scene.SunDirection = Vector3.Normalize(new Vector3(0.5f, 0.8f, 0.4f));
        scene.SunColor = new Vector3(3f);
        scene.AmbientSky = new Vector3(0.1f);
        scene.AmbientGround = new Vector3(0.02f);
        Camera camera = LookingAt(new Double3(0, 4, 8), new Double3(0, 0.8, 0));

        // A big sun (the largest the setting takes), so that the BSDF's samples find it often.
        RenderSettings sampled = Rig.Settings(512, bounces: 3);
        sampled.SunAngularDiameter = 20f;
        RenderSettings bsdfOnly = Rig.Settings(512, bounces: 3);
        bsdfOnly.SunAngularDiameter = 20f;
        bsdfOnly.PathTracerBsdfOnly = true;

        Vector3[] a = rig.Converge(scene, camera, sampled, 512);
        Vector3[] b = rig.Converge(scene, camera, bsdfOnly, 512);

        // Regions of the ground in the light, the sphere and the box: the means agree to the noise of the BSDF's samples alone.
        foreach ((float x, float y, float z) in new[] { (-4f, 0f, 2f), (-1.2f, 1.6f, 0.6f), (1.6f, 1.6f, 0f), (3f, 0f, 0f) })
        {
            (int X, int Y) pixel = Project(camera, new Vector3(x, y, z));
            Vector3 ma = Mean(a, pixel, 3);
            Vector3 mb = Mean(b, pixel, 3);
            Assert.InRange(Luma(mb) / Luma(ma), 0.9f, 1.1f);
        }

        Assert.True(Mean(a, ((int)Width / 2, (int)Height / 2), 20).Y > 0.05f);
    }

    [Fact]
    public void MoreBouncesBringMoreLightToAWallThatOnlyTheGroundLights()
    {
        RequireRayQuery();
        using var rig = new Rig(Device);
        var model = new TestScene();
        int mat = Material(model, new Vector3(0.8f), 0f, 1f, specular: 0f);
        // The sun shines along the wall's plane (x), so only the ground in front of it is lit directly.
        model.AddGround(30f, mat).AddWall(new Vector3(0f, 3f, -2f), 8f, 3f, mat);
        using RenderScene scene = Dark(rig.Renderer, model);
        scene.SunDirection = Vector3.Normalize(new Vector3(1f, 0.6f, 0f));
        scene.SunColor = new Vector3(3f);
        Camera camera = LookingAt(new Double3(0, 1.5, 8), new Double3(0, 1.2, -2));
        (int X, int Y) wall = Project(camera, new Vector3(0f, 1.2f, -2f));

        var values = new float[5];
        for (int bounces = 1; bounces <= 4; bounces++)
        {
            Vector3[] image = rig.Converge(scene, camera, Rig.Settings(256, bounces: bounces), 256);
            values[bounces] = Luma(Mean(image, wall, 2));
        }

        // One bounce is the light from the lights alone: the sun's disc, half of which is over the wall's plane, gives it a little. The ground's light on the wall is the second bounce; the third ends on the wall (which no light reaches, so it gives nothing new); the fourth ends on the ground again, lit by the wall's light.
        Assert.True(values[1] < 0.02f * values[2], $"direct light alone leaves the wall nearly dark: {string.Join(", ", values)}");
        Assert.True(values[3] >= values[2] * 0.995f && values[4] > values[3] * 1.02f, $"{string.Join(", ", values)}");
    }

    // ---- A device that cannot trace rays ---------------------------------------------------------------------------------------

    private sealed class PathTracingLog : ILogSink
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public void Write(in LogEntry entry)
        {
            if (entry.Message.Contains("ay tracing", StringComparison.Ordinal))
            {
                Lines.Enqueue($"{entry.Level}: {entry.Message}");
            }
        }
    }

    [Fact]
    public void ADeviceThatCannotTraceRaysIgnoresTheSettingWithOneLogLineAndDrawsTheForwardPictureAsWithoutIt()
    {
        var log = new PathTracingLog();
        Log.AddSink(log);
        try
        {
            Assert.True(GraphicsDevice.TryCreate(new GraphicsDeviceOptions { ApplicationName = "Weft tests (no ray queries)", AllowRayQuery = false }, out GraphicsDevice? device, out string? error), error);
            using (device)
            {
                Assert.False(device!.SupportsRayQuery);
                using var rig = new Rig(device);
                var model = new TestScene();
                int mat = Material(model, new Vector3(0.6f), 0f, 0.7f);
                model.AddGround(12f, mat).AddBox(new Vector3(0f, 1f, 0f), new Vector3(2f, 2f, 2f), mat);
                using RenderScene scene = Dark(rig.Renderer, model);
                scene.SunColor = new Vector3(3f);
                scene.AmbientSky = new Vector3(0.1f);
                Camera camera = LookingAt(new Double3(4, 5, 6), new Double3(0, 1, 0));

                byte[] withSetting = rig.Render(scene, camera, Rig.Settings(16), frames: 3);
                Assert.Contains("Forward", rig.Passes);
                Assert.DoesNotContain("Path tracer", rig.Passes);
                Assert.False(rig.Renderer.HasPathTracerSum);
                byte[] without = rig.Render(scene, camera, Rig.Settings(16, pathTracing: false), frames: 3);

                Assert.Equal(without, withSetting);
                Assert.Single(log.Lines, line => line.StartsWith("Warning:", StringComparison.Ordinal) && line.Contains("PathTracing", StringComparison.Ordinal) && line.Contains("setting is ignored", StringComparison.Ordinal));
                Assert.Empty(device.TakeValidationErrors());
            }
        }
        finally
        {
            Log.RemoveSink(log);
        }
    }

    /// <summary>A mesh that is mirrored, by its node or by the joints it is skinned to, is the mesh made mirrored to the rays too: its outside is its front, and its normal map leans the same way.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AMirroredMeshLooksLikeOneMadeMirrored(bool byJoints)
    {
        RequireRayQuery();
        using var rig = new Rig(Device);
        Matrix4x4 mirror = Matrix4x4.CreateScale(-1.3f, 1f, 0.8f);
        MeshData sphere = new TestScene().AddSphere(Vector3.Zero, 0.9f, 0).ToModel().Meshes[0];
        byte[] leaning = [.. Enumerable.Repeat(new byte[] { 150, 210, 220, 255 }, 16).SelectMany(p => p)];

        byte[] Picture(MeshData? mesh, Matrix4x4 node, Matrix4x4? joint)
        {
            using RenderScene scene = rig.Renderer.CreateScene(new ModelData
            {
                Name = "mirrored",
                Meshes = mesh is null ? [] : [joint is null ? mesh : new MeshData(mesh.Name, mesh.Vertices, mesh.Indices, 0, mesh.BoundsMin, mesh.BoundsMax) { SkinVertices = [.. Enumerable.Repeat(new SkinVertex(0, 0, 0, 0, Vector4.UnitX), mesh.Vertices.Length)] }],
                Instances = mesh is null ? [] : [new MeshInstance(0, node, SkinIndex: joint is null ? -1 : 0)],
                Materials = [new MaterialData { BaseColorFactor = new Vector4(0.8f, 0.4f, 0.3f, 1f), RoughnessFactor = 0.6f, MetallicFactor = 0f, NormalTexture = new TextureRef(0, 0, Vector2.Zero, Vector2.One, 0f) }],
                Textures = [new TextureData("leaning", PixelFormat.R8G8B8A8Unorm, 4, 4, [leaning], false, new SamplerData(TextureFilter.Nearest, false, TextureWrap.ClampToEdge, TextureWrap.ClampToEdge))],
                Lights = [],
                Skins = joint is null ? [] : [new SkinData("Rig", [new SkeletonJoint("Root", -1, Matrix4x4.Identity, Vector3.Zero, Quaternion.Identity, Vector3.One)])],
                BoundsMin = new Vector3(-1.5f),
                BoundsMax = new Vector3(1.5f),
            });
            scene.SunDirection = Vector3.Normalize(new Vector3(0.7f, 1f, 0.9f));
            scene.SunColor = new Vector3(3f);
            scene.JointMatrices = joint is { } matrix ? new[] { matrix } : default;
            var camera = new Camera { Position = new Double3(0.7, 0.8, 2.2) };
            camera.LookAt(Double3.Zero);
            return rig.Render(scene, camera, Rig.Settings(samples: 1, bounces: 1));
        }

        byte[] nothing = Picture(null, Matrix4x4.Identity, null);
        byte[] expected = Picture(TestScene.Baked(sphere, mirror), Matrix4x4.Identity, null);
        byte[] actual = byJoints ? Picture(sphere, Matrix4x4.Identity, mirror) : Picture(sphere, mirror, null);

        Assert.True(Different(nothing, expected) > 600, $"only {Different(nothing, expected)} pixels show the mesh");
        Assert.True(Different(expected, actual) < 30, $"{Different(expected, actual)} pixels differ from the mesh made mirrored");

        static int Different(byte[] a, byte[] b) => Enumerable.Range(0, a.Length / 4).Count(i => Math.Abs(a[i * 4] - b[i * 4]) > 6 || Math.Abs(a[(i * 4) + 1] - b[(i * 4) + 1]) > 6 || Math.Abs(a[(i * 4) + 2] - b[(i * 4) + 2]) > 6);
    }
}
