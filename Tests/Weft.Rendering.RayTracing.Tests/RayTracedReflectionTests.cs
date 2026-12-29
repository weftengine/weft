using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Weft.Content;
using Weft.Core.Graphics;
using Weft.Core.Logging;
using Weft.Core.Numerics;
using Weft.Graphics;
using Weft.Graphics.Tests;
using Xunit;

namespace Weft.Rendering.Tests;

/// <summary>
/// Ray-traced reflections and ambient occlusion (Docs/engine/graphics/ray-tracing.md): the forward pass's specular light from a reflected ray, and the AO image from rays. GPU tests, which skip on a device that cannot trace
/// rays (<see cref="GraphicsDevice.SupportsRayQuery"/>), except the ones of the device that cannot, which turn ray queries off to try that path on any GPU. They read the picture back and compare colors at points of the
/// world whose content is worked out from the geometry; there are no reference images.
/// </summary>
public class RayTracedReflectionTests(GpuFixture gpu) : GpuTest(gpu)
{
    private const uint Width = 256;
    private const uint Height = 144;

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
            Renderer = new SceneRenderer(device, cacheDirectory: GpuFixture.ShaderCacheFolder);
            _target = device.CreateImage(new ImageDescription(PixelFormat.R8G8B8A8Unorm, Width, Height, ImageUsage.ColorAttachment), "Ray-traced reflection test target");
            _loop = device.CreateFrameLoop();
        }

        public SceneRenderer Renderer { get; }

        public static RenderSettings Settings(bool reflections = false, bool ao = false, bool shadows = false, bool gtao = false, float maxRoughness = 0.5f, int aoRays = 8, float aoStrength = 1f) => new()
        {
            Tonemapper = Tonemapper.PbrNeutral,
            ExposureMode = ExposureMode.Fixed,
            Ev100 = Legacy.Ev100,
            ShadowMapSize = 1024,
            LocalShadowAtlasSize = 1024,
            LocalShadowTileSize = 256,
            OcclusionCulling = false,
            RayTracedReflections = reflections,
            RayTracedReflectionsMaxRoughness = maxRoughness,
            RayTracedAo = ao,
            RayTracedAoRays = aoRays,
            RayTracedShadows = shadows,
            SunAngularDiameter = 0f,
            Gtao = gtao,
            GtaoRadius = 1.5f,
            GtaoStrength = aoStrength,
        };

        public byte[] Render(RenderScene scene, Camera camera, RenderSettings settings, int frames = 1)
        {
            byte[] pixels = [];
            for (int i = 0; i < frames; i++)
            {
                Frame frame = _loop.BeginFrame()!;
                Renderer.Render(frame, scene, camera, RenderTarget.Offscreen(_target), settings);
                _loop.EndFrame(frame);
                _loop.WaitIdle();
                pixels = _device.ReadImage(_target, ImageState.TransferSource);
            }

            return pixels;
        }

        public IReadOnlyList<string> Passes => Renderer.LastPlan!.Passes.Where(p => !p.Culled).Select(p => p.Name).ToList();

        public void Dispose()
        {
            _loop.Dispose();
            _target.Dispose();
            Renderer.Dispose();
        }
    }

    // ---- Reading the picture ---------------------------------------------------------------------------------------------------

    private static (int X, int Y) Project(Camera camera, Double3 worldPoint)
    {
        Vector3 rel = worldPoint.RelativeTo(camera.Position);
        Matrix4x4 vp = camera.View * camera.Projection(Width / (float)Height);
        Vector4 clip = Vector4.Transform(new Vector4(rel, 1f), vp);
        int px = Math.Clamp((int)((((clip.X / clip.W) * 0.5f) + 0.5f) * Width), 1, (int)Width - 2);
        int py = Math.Clamp((int)((((clip.Y / clip.W) * 0.5f) + 0.5f) * Height), 1, (int)Height - 2);
        return (px, py);
    }

    /// <summary>The mean color of the pixels within <paramref name="radius"/> of a pixel.</summary>
    private static Vector3 ColorAt(byte[] rgba, (int X, int Y) pixel, int radius = 1)
    {
        Vector3 sum = Vector3.Zero;
        int count = 0;
        for (int y = pixel.Y - radius; y <= pixel.Y + radius; y++)
        {
            for (int x = pixel.X - radius; x <= pixel.X + radius; x++)
            {
                int i = ((y * (int)Width) + x) * 4;
                sum += new Vector3(rgba[i], rgba[i + 1], rgba[i + 2]);
                count++;
            }
        }

        return sum / count;
    }

    private static Vector3 ColorAtPoint(byte[] rgba, Camera camera, double x, double y, double z, int radius = 1) => ColorAt(rgba, Project(camera, new Double3(x, y, z)), radius);

    private static bool IsRed(Vector3 color) => color.X > color.Y + 80f && color.X > color.Z + 80f;

    private static int Mirror(TestScene scene, float roughness = 0f) =>
        scene.AddMaterial(new MaterialData { BaseColorFactor = Vector4.One, MetallicFactor = 1f, RoughnessFactor = roughness });

    private static int Matte(TestScene scene, Vector4 color) =>
        scene.AddMaterial(new MaterialData { BaseColorFactor = color, MetallicFactor = 0f, RoughnessFactor = 0.9f });

    /// <summary>A scene lit by a sun that shines on the -z faces, with a little ambient light and no shadows (the reflections are what is tested).</summary>
    private static RenderScene Lit(SceneRenderer renderer, TestScene model)
    {
        RenderScene scene = renderer.CreateScene(model.ToModel());
        scene.SunDirection = Vector3.Normalize(new Vector3(0f, 0.5f, -1f));
        scene.SunColor = new Vector3(4f);
        scene.AmbientSky = new Vector3(0.05f);
        scene.AmbientGround = new Vector3(0.03f);
        scene.SunCastsShadows = false;
        return scene;
    }

    /// <summary>The camera of the mirror scenes: 1.5 m up at the origin, looking along -z at a wall 5 m away.</summary>
    private static Camera MirrorCamera()
    {
        var camera = new Camera { Position = new Double3(0, 1.5, 0) };
        camera.LookAt(new Double3(0, 1.5, -5));
        return camera;
    }

    // ---- The mirror ------------------------------------------------------------------------------------------------------------

    [Fact]
    public void AMirrorShowsABoxBehindTheCameraThatNoScreenSpaceReflectionCouldSee()
    {
        RequireRayQuery();
        using var rig = new Rig(Device);
        var model = new TestScene();
        // The mirror wall is at z = -5 (it faces +z); the red box is at z = 6, behind the camera, with its -z face (which the sun lights) toward the mirror.
        model.AddWall(new Vector3(0f, 3f, -5f), 6f, 3f, Mirror(model))
            .AddBox(new Vector3(0f, 1.5f, 6f), new Vector3(2f, 2f, 2f), Matte(model, new Vector4(0.8f, 0.05f, 0.05f, 1f)));
        using RenderScene scene = Lit(rig.Renderer, model);
        Camera camera = MirrorCamera();

        byte[] off = rig.Render(scene, camera, Rig.Settings());
        byte[] on = rig.Render(scene, camera, Rig.Settings(reflections: true));

        // The box's image is as far behind the mirror as the box is in front of it: its center at z = -16, on the camera's axis.
        Vector3 withoutRays = ColorAtPoint(off, camera, 0, 1.5, -16);
        Vector3 withRays = ColorAtPoint(on, camera, 0, 1.5, -16);
        Assert.False(IsRed(withoutRays), $"the environment is reflected without rays: {withoutRays}");
        Assert.True(IsRed(withRays), $"the box is in the mirror: {withRays} (the environment's: {withoutRays})");
        Assert.True(withRays.X > 150f, $"the sun lights the box's face: {withRays}");

        // Away from the box's image the mirror shows the empty environment, as it does without rays.
        Vector3 aside = ColorAtPoint(on, camera, 5, 1.5, -16);
        Assert.False(IsRed(aside), $"beside the image of the box: {aside}");
        Assert.True(Vector3.Distance(aside, ColorAtPoint(off, camera, 5, 1.5, -16)) < 12f);
    }

    [Fact]
    public void AFogIsAsThickInAMirrorAsOnTheSameWayWithoutOne()
    {
        RequireRayQuery();
        using var rig = new Rig(Device);
        var fog = new Fog { Visibility = 40f, StartDistance = 8f, Color = Vector3.One };
        byte[] Picture(bool mirror, Camera camera, Fog? with)
        {
            var model = new TestScene();
            model.AddBox(new Vector3(0f, 1.5f, 6f), new Vector3(2f, 2f, 2f), Matte(model, new Vector4(0.8f, 0.05f, 0.05f, 1f)));
            if (mirror)
            {
                model.AddWall(new Vector3(0f, 3f, -5f), 6f, 3f, Mirror(model));
            }

            using RenderScene scene = Lit(rig.Renderer, model);
            scene.AmbientSky = scene.AmbientGround = new Vector3(0.3f);
            scene.Fog = with;
            return rig.Render(scene, camera, Rig.Settings(reflections: mirror));
        }

        // The camera as the mirror shows it: behind the wall, as far from the box as the light goes.
        var behind = new Camera { Position = new Double3(0, 1.5, -10) };
        behind.LookAt(new Double3(0, 1.5, 0));
        Camera front = MirrorCamera();
        byte[] reflected = Picture(true, front, fog), direct = Picture(false, behind, fog);
        Vector3 box = ColorAtPoint(reflected, front, 0, 1.5, -16);
        Vector3 same = ColorAtPoint(direct, behind, 0, 1.5, 6);
        Assert.True(Vector3.Distance(box, same) < 8f, $"the box in the mirror {box}, and seen from as far {same}");
        Assert.True(Vector3.Distance(same, ColorAtPoint(Picture(false, behind, null), behind, 0, 1.5, 6)) > 25f, "the fog shows");

        // Past the box there is only the fog, which hides everything in the end.
        Vector3 aside = ColorAtPoint(reflected, front, 5, 1.5, -16);
        Vector3 asideDirect = ColorAtPoint(direct, behind, 5, 1.5, 6);
        Assert.True(Vector3.Distance(aside, asideDirect) < 8f, $"beside the box in the mirror {aside}, and seen from as far {asideDirect}");
    }

    [Fact]
    public void ASurfaceRougherThanTheLimitKeepsTheEnvironmentExactlyAndOneJustUnderItIsTraced()
    {
        RequireRayQuery();
        using var rig = new Rig(Device);
        Camera camera = MirrorCamera();

        byte[] Picture(float roughness, bool traced, float maxRoughness = 0.5f)
        {
            var model = new TestScene();
            model.AddWall(new Vector3(0f, 3f, -5f), 6f, 3f, Mirror(model, roughness))
                .AddBox(new Vector3(0f, 1.5f, 6f), new Vector3(2f, 2f, 2f), Matte(model, new Vector4(0.8f, 0.05f, 0.05f, 1f)));
            using RenderScene scene = Lit(rig.Renderer, model);
            return rig.Render(scene, camera, Rig.Settings(reflections: traced, maxRoughness: maxRoughness));
        }

        // Above the limit the traced light has no share: the picture is the one without rays, bit for bit.
        Assert.Equal(Picture(0.6f, traced: false), Picture(0.6f, traced: true));

        // Just under it, the traced light has a share (a third of it at 0.45 of a limit of 0.5), and the picture differs.
        byte[] under = Picture(0.45f, traced: true);
        byte[] without = Picture(0.45f, traced: false);
        Assert.NotEqual(without, under);

        // Raising the limit over the roughness traces the surface that was above it.
        Assert.NotEqual(Picture(0.6f, traced: false), Picture(0.6f, traced: true, maxRoughness: 0.9f));

        // A limit of 0 traces nothing.
        Assert.Equal(Picture(0.1f, traced: false), Picture(0.1f, traced: true, maxRoughness: 0f));
    }

    private static TextureData CheckerAlpha()
    {
        // 4 x 2 texels: the alpha alternates (opaque where x + y is even).
        byte[] pixels = new byte[4 * 2 * 4];
        for (int y = 0; y < 2; y++)
        {
            for (int x = 0; x < 4; x++)
            {
                int i = ((y * 4) + x) * 4;
                pixels[i] = pixels[i + 1] = pixels[i + 2] = 255;
                pixels[i + 3] = ((x + y) & 1) == 0 ? (byte)255 : (byte)0;
            }
        }

        return new TextureData("checker", PixelFormat.R8G8B8A8Unorm, 4, 2, [pixels], false, new SamplerData(TextureFilter.Nearest, false, TextureWrap.ClampToEdge, TextureWrap.ClampToEdge));
    }

    [Fact]
    public void AMaskedSurfaceInTheMirrorShowsItsHolesAndAnOpaqueCopyDoesNot()
    {
        RequireRayQuery();
        using var rig = new Rig(Device);
        Camera camera = MirrorCamera();

        TestScene Build(AlphaMode mode)
        {
            var model = new TestScene();
            int tex = model.AddTexture(CheckerAlpha());
            int quad = model.AddMaterial(new MaterialData
            {
                BaseColorFactor = Vector4.One,
                BaseColorTexture = new TextureRef(tex, 0, Vector2.Zero, Vector2.One, 0f),
                MetallicFactor = 0f,
                RoughnessFactor = 1f,
                AlphaMode = mode,
                AlphaCutoff = 0.5f,
                DoubleSided = true,
            });
            int red = model.AddMaterial(new MaterialData { BaseColorFactor = new Vector4(0f, 0f, 0f, 1f), MetallicFactor = 0f, RoughnessFactor = 1f, EmissiveFactor = new Vector3(0.8f, 0f, 0f), DoubleSided = true });
            // The checker quad (4 m by 3 m, its texels 1 m by 1.5 m) hangs behind the camera at z = 4 with a red wall behind it at z = 8: the holes of the quad show the wall.
            model.AddWall(new Vector3(0f, 3f, -5f), 6f, 3f, Mirror(model))
                .AddWall(new Vector3(0f, 2f, 4f), 2f, 1.5f, quad)
                .AddWall(new Vector3(0f, 2f, 8f), 8f, 6f, red);
            return model;
        }

        byte[] Render(AlphaMode mode)
        {
            using RenderScene scene = Lit(rig.Renderer, Build(mode));
            return rig.Render(scene, camera, Rig.Settings(reflections: true));
        }

        byte[] masked = Render(AlphaMode.Mask);
        byte[] solid = Render(AlphaMode.Opaque);

        // The images of the texels' centers, in the mirror (z' = -10 - z): columns at x = -1.5 .. 1.5, the top row at y = 2.75 and the lower at y = 1.25.
        var cells = new List<(double X, double Y)>();
        foreach (double y in new[] { 2.75, 1.25 })
        {
            foreach (double x in new[] { -1.5, -0.5, 0.5, 1.5 })
            {
                cells.Add((x, y));
            }
        }

        bool[] redInMasked = [.. cells.Select(c => IsRed(ColorAtPoint(masked, camera, c.X, c.Y, -14)))];
        bool[] redInSolid = [.. cells.Select(c => IsRed(ColorAtPoint(solid, camera, c.X, c.Y, -14)))];
        Assert.DoesNotContain(true, redInSolid);
        Assert.Equal(4, redInMasked.Count(r => r));
        for (int i = 0; i < 3; i++)
        {
            Assert.NotEqual(redInMasked[i], redInMasked[i + 1]);        // neighbours in a row alternate
            Assert.NotEqual(redInMasked[4 + i], redInMasked[5 + i]);
        }

        Assert.NotEqual(redInMasked[0], redInMasked[4]);                // and in a column
    }

    [Fact]
    public void AMirrorThatSeesNothingShowsTheEnvironmentAsWithoutRays()
    {
        RequireRayQuery();
        using var rig = new Rig(Device);
        var model = new TestScene();
        model.AddWall(new Vector3(0f, 3f, -5f), 6f, 3f, Mirror(model));
        using RenderScene scene = Lit(rig.Renderer, model);
        scene.AmbientSky = new Vector3(0.6f, 0.5f, 0.4f);
        scene.AmbientGround = new Vector3(0.1f, 0.15f, 0.2f);
        Camera camera = MirrorCamera();

        byte[] off = rig.Render(scene, camera, Rig.Settings());
        byte[] on = rig.Render(scene, camera, Rig.Settings(reflections: true));

        // Over the wall (the middle of the picture) the rays go to the environment: the mean differs from the environment's lookup by the noise of a lobe of roughness 0.045, which is none to speak of.
        float worst = 0f;
        float mean = 0f;
        int count = 0;
        for (int y = 40; y < 100; y += 4)
        {
            for (int x = 60; x < 200; x += 4)
            {
                float d = Vector3.Distance(ColorAt(off, (x, y), 0), ColorAt(on, (x, y), 0));
                worst = MathF.Max(worst, d);
                mean += d;
                count++;
            }
        }

        mean /= count;
        Assert.True(mean < 2f, $"mean difference {mean}");
        Assert.True(worst < 12f, $"worst difference {worst}");
        Assert.True(ColorAt(on, (128, 72)).X > 40f, "the environment's light is in the mirror");
    }

    // ---- Ambient occlusion -----------------------------------------------------------------------------------------------------

    private static Camera TopDown()
    {
        var camera = new Camera { Position = new Double3(0, 4.5, 5.5) };
        camera.LookAt(new Double3(0, 0, 0.5));
        return camera;
    }

    private static RenderSettings AoView(RenderSettings settings)
    {
        settings.Debug = DebugView.AmbientOcclusion;
        return settings;
    }

    [Fact]
    public void RayTracedAoDarkensTheGroundAtTheFootOfABoxAndLeavesTheOpenGroundBright()
    {
        RequireRayQuery();
        using var rig = new Rig(Device);
        Camera camera = TopDown();

        byte[] Picture(bool box)
        {
            var model = new TestScene();
            int gray = Matte(model, new Vector4(0.7f, 0.7f, 0.7f, 1f));
            model.AddGround(12f, gray);
            if (box)
            {
                model.AddBox(new Vector3(0f, 1f, 0f), new Vector3(2f, 2f, 2f), gray);
            }

            using RenderScene scene = Lit(rig.Renderer, model);
            return rig.Render(scene, camera, AoView(Rig.Settings(ao: true, aoStrength: 2f)), frames: 2);
        }

        byte[] withBox = Picture(box: true);
        byte[] without = Picture(box: false);
        Assert.Contains("RT AO", rig.Passes);
        Assert.DoesNotContain("GTAO", rig.Passes);
        Assert.Contains("GTAO denoise", rig.Passes);

        // 0.25 m from the box's front face on the ground, and 4 m away from it.
        Vector3 near = ColorAtPoint(withBox, camera, 0, 0, 1.25, radius: 0);
        Vector3 far = ColorAtPoint(withBox, camera, -4, 0, 3, radius: 0);
        Assert.True(far.X > 235f, $"open ground: {far}");
        Assert.True(near.X < far.X - 50f, $"the foot of the box: {near} against {far}");

        // With no box nothing is near the ground: it is bright at both points.
        Assert.True(ColorAtPoint(without, camera, 0, 0, 1.25, radius: 0).X > 235f);
        Assert.True(ColorAtPoint(without, camera, -4, 0, 3, radius: 0).X > 235f);
    }

    [Fact]
    public void MoreAoRaysGiveASmootherResultAroundTheSameMean()
    {
        RequireRayQuery();
        using var rig = new Rig(Device);
        var model = new TestScene();
        int gray = Matte(model, new Vector4(0.7f, 0.7f, 0.7f, 1f));
        model.AddGround(12f, gray).AddBox(new Vector3(0f, 1f, 0f), new Vector3(2f, 2f, 2f), gray);
        using RenderScene scene = Lit(rig.Renderer, model);
        Camera camera = TopDown();

        // The noise of the picture around the box's foot: the mean of the differences between a pixel and its right neighbour, over a strip of ground along the front face.
        float Roughness(int rays)
        {
            byte[] picture = rig.Render(scene, camera, AoView(Rig.Settings(ao: true, aoRays: rays)), frames: 2);
            (int x0, int y0) = Project(camera, new Double3(-0.8, 0, 1.2));
            (int x1, _) = Project(camera, new Double3(0.8, 0, 1.2));
            float sum = 0f;
            int count = 0;
            for (int x = x0; x < x1; x++)
            {
                sum += MathF.Abs(ColorAt(picture, (x, y0), 0).X - ColorAt(picture, (x + 1, y0), 0).X);
                count++;
            }

            return sum / count;
        }

        float one = Roughness(1);
        float eight = Roughness(8);
        Assert.True(eight < one, $"one ray: {one}, eight rays: {eight}");
    }

    // ---- Devices and settings --------------------------------------------------------------------------------------------------

    [Fact]
    public void TheForwardVariantThatTracesRaysIsUsedForReflectionsAloneForShadowsAloneAndForBothAndForNothingElse()
    {
        RequireRayQuery();
        using var rig = new Rig(Device);
        var model = new TestScene();
        model.AddGround(12f, Matte(model, new Vector4(0.7f, 0.7f, 0.7f, 1f))).AddBox(new Vector3(0f, 1f, 0f), new Vector3(2f, 2f, 2f), Matte(model, new Vector4(0.7f, 0.7f, 0.7f, 1f)));
        using RenderScene scene = Lit(rig.Renderer, model);
        scene.SunCastsShadows = true;
        Camera camera = TopDown();

        // Everything off: no structures, no variant (it is not even made), no AO pass.
        rig.Render(scene, camera, Rig.Settings());
        Assert.False(rig.Renderer.LastFrameUsedRayForward);
        Assert.False(rig.Renderer.RayForwardBuilt);
        Assert.DoesNotContain("Build TLAS", rig.Passes);
        Assert.DoesNotContain("RT AO", rig.Passes);

        // AO alone traces rays in its own pass: the forward pass keeps the plain shader.
        rig.Render(scene, camera, Rig.Settings(ao: true));
        Assert.Contains("Build TLAS", rig.Passes);
        Assert.Contains("RT AO", rig.Passes);
        Assert.False(rig.Renderer.LastFrameUsedRayForward);
        Assert.False(rig.Renderer.RayForwardBuilt);

        // Reflections alone: the variant, with the shadow maps (their cascades are drawn).
        rig.Render(scene, camera, Rig.Settings(reflections: true));
        Assert.True(rig.Renderer.LastFrameUsedRayForward);
        Assert.Contains("Build TLAS", rig.Passes);
        Assert.Contains("Shadow cascade 0", rig.Passes);
        Assert.DoesNotContain("RT AO", rig.Passes);

        // Shadows alone: the variant, and no cascades.
        rig.Render(scene, camera, Rig.Settings(shadows: true));
        Assert.True(rig.Renderer.LastFrameUsedRayForward);
        Assert.DoesNotContain("Shadow cascade 0", rig.Passes);

        // Both.
        rig.Render(scene, camera, Rig.Settings(shadows: true, reflections: true));
        Assert.True(rig.Renderer.LastFrameUsedRayForward);
        Assert.DoesNotContain("Shadow cascade 0", rig.Passes);

        // And back to nothing: the plain shader, and the structures go.
        rig.Render(scene, camera, Rig.Settings());
        Assert.False(rig.Renderer.LastFrameUsedRayForward);
        Assert.DoesNotContain("Build TLAS", rig.Passes);
        Assert.Empty(Device.TakeValidationErrors());
    }

    [Fact]
    public void RayTracedAoReplacesGtaosHorizonPassWhateverGtaoSaysAndGtaosDenoiseFollows()
    {
        RequireRayQuery();
        using var rig = new Rig(Device);
        var model = new TestScene();
        model.AddGround(12f, Matte(model, new Vector4(0.7f, 0.7f, 0.7f, 1f)));
        using RenderScene scene = Lit(rig.Renderer, model);
        Camera camera = TopDown();

        foreach (bool gtao in new[] { false, true })
        {
            rig.Render(scene, camera, Rig.Settings(ao: true, gtao: gtao));
            IReadOnlyList<string> passes = rig.Passes;
            Assert.Contains("RT AO", passes);
            Assert.DoesNotContain("GTAO", passes);
            Assert.Contains("GTAO denoise", passes);

            // After the structure is built and the depth is drawn.
            Assert.True(passes.ToList().IndexOf("Build TLAS") < passes.ToList().IndexOf("RT AO"));
            Assert.True(passes.ToList().IndexOf("Depth prepass") < passes.ToList().IndexOf("RT AO"));
            Assert.True(passes.ToList().IndexOf("RT AO") < passes.ToList().IndexOf("GTAO denoise"));
        }

        // Without it, GTAO runs when it is on, and nothing does when it is not.
        rig.Render(scene, camera, Rig.Settings(gtao: true));
        Assert.Contains("GTAO", rig.Passes);
        Assert.DoesNotContain("RT AO", rig.Passes);
        rig.Render(scene, camera, Rig.Settings());
        Assert.DoesNotContain("GTAO", rig.Passes);
        Assert.DoesNotContain("GTAO denoise", rig.Passes);
        Assert.Empty(Device.TakeValidationErrors());
    }

    private sealed class RayTracingLog : ILogSink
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
    public void ADeviceThatCannotTraceRaysIgnoresBothSettingsWithOneLogLineAndDrawsTheFrameExactlyAsWithoutThem()
    {
        var log = new RayTracingLog();
        Log.AddSink(log);
        try
        {
            Assert.True(GraphicsDevice.TryCreate(new GraphicsDeviceOptions { ApplicationName = "Weft tests (no ray queries)", AllowRayQuery = false }, out GraphicsDevice? device, out string? error), error);
            using (device)
            {
                Assert.False(device!.SupportsRayQuery);
                using var rig = new Rig(device);
                var model = new TestScene();
                int gray = Matte(model, new Vector4(0.7f, 0.7f, 0.7f, 1f));
                model.AddGround(12f, gray).AddBox(new Vector3(0f, 1f, 0f), new Vector3(2f, 2f, 2f), Mirror(model, 0.1f));
                using RenderScene scene = Lit(rig.Renderer, model);
                Camera camera = TopDown();

                byte[] with = rig.Render(scene, camera, Rig.Settings(reflections: true, ao: true, gtao: true), frames: 3);
                Assert.DoesNotContain("RT AO", rig.Passes);
                Assert.Contains("GTAO", rig.Passes);       // GTAO is on, so GTAO runs
                Assert.DoesNotContain("Build TLAS", rig.Passes);
                Assert.False(rig.Renderer.LastFrameUsedRayForward);
                Assert.False(rig.Renderer.RayForwardBuilt);
                byte[] without = rig.Render(scene, camera, Rig.Settings(gtao: true), frames: 3);

                Assert.Equal(without, with);
                Assert.Equal(0, device.AccelerationStructureCount);
                Assert.Single(log.Lines, line => line.StartsWith("Warning:", StringComparison.Ordinal) && line.Contains("RayTracedReflections", StringComparison.Ordinal) && line.Contains("RayTracedAo", StringComparison.Ordinal)
                    && line.Contains("setting is ignored", StringComparison.Ordinal));

                // The AO view of GTAO with the setting on is GTAO's own.
                byte[] aoWith = rig.Render(scene, camera, AoView(Rig.Settings(ao: true, gtao: true)));
                byte[] aoWithout = rig.Render(scene, camera, AoView(Rig.Settings(gtao: true)));
                Assert.Equal(aoWithout, aoWith);
                Assert.Empty(device.TakeValidationErrors());
            }
        }
        finally
        {
            Log.RemoveSink(log);
        }
    }
}
