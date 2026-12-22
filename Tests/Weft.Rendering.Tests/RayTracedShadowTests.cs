using System;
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
/// Ray-traced shadows (Docs/engine/graphics/ray-tracing.md): the sun's and the local lights' visibility from ray queries in the forward pass. GPU tests, which skip on a device that cannot trace rays
/// (<see cref="GraphicsDevice.SupportsRayQuery"/>), except the ones of the device that cannot, which turn ray queries off to try that path on any GPU. They read the picture back and compare luminances at
/// points of the world whose lit or shadowed state is worked out from the geometry; there are no reference images.
/// </summary>
public class RayTracedShadowTests(GpuFixture gpu) : GpuTest(gpu)
{
    private const uint Width = 256;
    private const uint Height = 144;

    private static readonly string s_shaderCache = Path.Combine(Path.GetTempPath(), "weft-test-shader-cache");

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
            _target = device.CreateImage(new ImageDescription(PixelFormat.R8G8B8A8Unorm, Width, Height, ImageUsage.ColorAttachment), "Ray-traced shadow test target");
            _loop = device.CreateFrameLoop();
        }

        public SceneRenderer Renderer { get; }

        public static RenderSettings Settings(bool rayTraced, float sunDiameter = 0f, int samples = 1) => new()
        {
            Tonemapper = Tonemapper.PbrNeutral,
            ExposureMode = ExposureMode.Fixed,
            Ev100 = Legacy.Ev100,
            ShadowMapSize = 1024,
            LocalShadowAtlasSize = 1024,
            LocalShadowTileSize = 256,
            OcclusionCulling = false,
            RayTracedShadows = rayTraced,
            SunAngularDiameter = sunDiameter,
            RayTracedShadowSamples = samples,
        };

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

    private static float LumaAt(byte[] rgba, (int X, int Y) pixel, int radius = 1)
    {
        float sum = 0f;
        int count = 0;
        for (int y = pixel.Y - radius; y <= pixel.Y + radius; y++)
        {
            for (int x = pixel.X - radius; x <= pixel.X + radius; x++)
            {
                int i = ((y * (int)Width) + x) * 4;
                sum += (rgba[i] + rgba[i + 1] + rgba[i + 2]) / 3f;
                count++;
            }
        }

        return sum / count;
    }

    private static float LumaAtPoint(byte[] rgba, Camera camera, double x, double y, double z, int radius = 1) => LumaAt(rgba, Project(camera, new Double3(x, y, z)), radius);

    private static int Gray(TestScene scene, float albedo = 0.8f) =>
        scene.AddMaterial(new MaterialData { BaseColorFactor = new Vector4(albedo, albedo, albedo, 1f), MetallicFactor = 0f, RoughnessFactor = 0.85f });

    private static Camera TopDown(double height = 18)
    {
        var camera = new Camera { Position = new Double3(0, height, 0.01) };
        camera.LookAt(new Double3(0, 0, 0));
        return camera;
    }

    private static RenderScene SunScene(SceneRenderer renderer, TestScene model, Vector3 toSun, float lux = 4f)
    {
        RenderScene scene = renderer.CreateScene(model.ToModel());
        scene.SunDirection = Vector3.Normalize(toSun);
        scene.SunColor = new Vector3(lux);
        scene.AmbientSky = new Vector3(0.05f);
        scene.AmbientGround = new Vector3(0.03f);
        scene.SunCastsShadows = true;
        return scene;
    }

    // ---- The analytic footprint of a box's shadow ------------------------------------------------------------------------------

    /// <summary>The convex hull of points on the ground plane (x, z), counter-clockwise.</summary>
    private static List<(double X, double Z)> Hull(IEnumerable<(double X, double Z)> points)
    {
        var sorted = points.Distinct().OrderBy(p => p.X).ThenBy(p => p.Z).ToList();
        static double Cross((double X, double Z) o, (double X, double Z) a, (double X, double Z) b) => ((a.X - o.X) * (b.Z - o.Z)) - ((a.Z - o.Z) * (b.X - o.X));
        var hull = new List<(double X, double Z)>();
        foreach (var p in sorted)
        {
            while (hull.Count >= 2 && Cross(hull[^2], hull[^1], p) <= 0)
            {
                hull.RemoveAt(hull.Count - 1);
            }

            hull.Add(p);
        }

        int lower = hull.Count + 1;
        for (int i = sorted.Count - 2; i >= 0; i--)
        {
            while (hull.Count >= lower && Cross(hull[^2], hull[^1], sorted[i]) <= 0)
            {
                hull.RemoveAt(hull.Count - 1);
            }

            hull.Add(sorted[i]);
        }

        hull.RemoveAt(hull.Count - 1);
        return hull;
    }

    /// <summary>The distance from (x, z) to the hull's edge: negative inside.</summary>
    private static double SignedDistance(List<(double X, double Z)> hull, double x, double z)
    {
        double inside = double.MaxValue;
        double outside = double.MaxValue;
        for (int i = 0; i < hull.Count; i++)
        {
            (double ax, double az) = hull[i];
            (double bx, double bz) = hull[(i + 1) % hull.Count];
            double ex = bx - ax;
            double ez = bz - az;
            double t = Math.Clamp((((x - ax) * ex) + ((z - az) * ez)) / ((ex * ex) + (ez * ez)), 0, 1);
            outside = Math.Min(outside, Math.Sqrt(Math.Pow(x - (ax + (t * ex)), 2) + Math.Pow(z - (az + (t * ez)), 2)));
            inside = Math.Min(inside, (ex * (z - az)) - (ez * (x - ax)));   // the left side of every edge of a counter-clockwise hull
        }

        return inside >= 0 ? -outside : outside;
    }

    /// <summary>The ground footprint of a box's shadow of the sun at <paramref name="toSun"/>: its corners carried along the light to y = 0.</summary>
    private static List<(double X, double Z)> Footprint(Vector3 center, Vector3 size, Vector3 toSun)
    {
        var corners = new List<(double X, double Z)>();
        for (int i = 0; i < 8; i++)
        {
            Vector3 p = center + new Vector3(((i & 1) != 0 ? 0.5f : -0.5f) * size.X, ((i & 2) != 0 ? 0.5f : -0.5f) * size.Y, ((i & 4) != 0 ? 0.5f : -0.5f) * size.Z);
            double t = p.Y / toSun.Y;
            corners.Add((p.X - (toSun.X * t), p.Z - (toSun.Z * t)));
        }

        return Hull(corners);
    }

    // ---- Tests -----------------------------------------------------------------------------------------------------------------

    [Fact]
    public void ARayTracedSunShadowIsDarkWhereTheBoxCastsItAndLitElsewhereAndAgreesWithTheShadowMapsAwayFromTheEdges()
    {
        RequireRayQuery();
        using var rig = new Rig(Device);
        var model = new TestScene();
        int mat = Gray(model);
        var boxCenter = new Vector3(0f, 1.5f, 0f);
        var boxSize = new Vector3(2f, 2f, 2f);
        model.AddGround(12f, mat).AddBox(boxCenter, boxSize, mat);
        var toSun = Vector3.Normalize(new Vector3(1.4f, 1f, 0.5f));
        using RenderScene scene = SunScene(rig.Renderer, model, toSun);
        Camera camera = TopDown();

        byte[] rays = rig.Render(scene, camera, Rig.Settings(rayTraced: true));
        Assert.DoesNotContain(rig.Passes, p => p.StartsWith("Shadow cascade", StringComparison.Ordinal));
        Assert.Contains("Build TLAS", rig.Passes);
        Assert.Equal(0, rig.Renderer.ReadExactStats()!.ShadowDraws);

        byte[] maps = rig.Render(scene, camera, Rig.Settings(rayTraced: false));
        Assert.Contains("Shadow cascade 0", rig.Passes);

        scene.SunCastsShadows = false;
        byte[] lit = rig.Render(scene, camera, Rig.Settings(rayTraced: false));

        List<(double X, double Z)> footprint = Footprint(boxCenter, boxSize, toSun);
        int dark = 0;
        int bright = 0;
        for (double x = -7; x <= 7; x += 0.25)
        {
            for (double z = -4; z <= 4; z += 0.25)
            {
                if (Math.Abs(x) < 1.7 && Math.Abs(z) < 1.7)
                {
                    continue;   // under the box, which hides the ground from a camera above it
                }

                double distance = SignedDistance(footprint, x, z);
                float ray = LumaAtPoint(rays, camera, x, 0, z);
                float map = LumaAtPoint(maps, camera, x, 0, z);
                float unshadowed = LumaAtPoint(lit, camera, x, 0, z);
                if (distance < -0.4)
                {
                    // Inside the footprint: only the ambient light is left, in both.
                    Assert.True(ray < unshadowed * 0.4f, $"({x}, {z}) is in the shadow but is {ray} of {unshadowed}");
                    Assert.True(Math.Abs(ray - map) < 12f, $"({x}, {z}): rays {ray}, maps {map}");
                    dark++;
                }
                else if (distance > 0.4)
                {
                    Assert.True(ray > unshadowed * 0.93f, $"({x}, {z}) is lit but is {ray} of {unshadowed}");
                    Assert.True(Math.Abs(ray - map) < 12f, $"({x}, {z}): rays {ray}, maps {map}");
                    bright++;
                }
            }
        }

        Assert.True(dark > 8 && bright > 100, $"{dark} points in the shadow, {bright} outside it");
    }

    [Fact]
    public void TheSunsShadowOnAPlaneAtAGrazingAngleHasNoAcneAndTheBiasIsSmallAtADistanceToo()
    {
        RequireRayQuery();
        using var rig = new Rig(Device);
        var model = new TestScene();
        model.AddGround(60f, Gray(model));
        // A sun 4 degrees above the horizon: the ground is lit at a grazing angle, and nothing is in the way.
        using RenderScene scene = SunScene(rig.Renderer, model, new Vector3(0.995f, 0.07f, 0.1f), 30f);
        var camera = new Camera { Position = new Double3(0, 25, 40) };
        camera.LookAt(new Double3(0, 0, -8));

        byte[] rays = rig.Render(scene, camera, Rig.Settings(rayTraced: true, sunDiameter: 0.53f));
        scene.SunCastsShadows = false;
        byte[] lit = rig.Render(scene, camera, Rig.Settings(rayTraced: false));

        // The ground fills the lower part of the picture, near and far: every pixel of it is lit as it is without shadows (no speckles of acne), within the noise of one 8-bit step or two.
        int differing = 0;
        int total = 0;
        for (int y = (int)Height / 2; y < (int)Height - 2; y++)
        {
            for (int x = 2; x < (int)Width - 2; x++)
            {
                int i = ((y * (int)Width) + x) * 4;
                total++;
                if (Math.Abs(rays[i + 1] - lit[i + 1]) > 3)
                {
                    differing++;
                }
            }
        }

        Assert.True(differing < total / 200, $"{differing} of {total} pixels of a lit plane are shadowed by the plane itself");
    }

    private static List<int> PenumbraWidths(byte[] image, Camera camera, double x0, double x1, double z0, double z1)
    {
        // The count of pixels in the region whose luminance is between a fifth and four fifths of the way from the shadow to the light: a wider penumbra has more of them.
        float low = float.MaxValue;
        float high = float.MinValue;
        (int X, int Y) a = Project(camera, new Double3(x0, 0, z0));
        (int X, int Y) b = Project(camera, new Double3(x1, 0, z1));
        int xMin = Math.Min(a.X, b.X);
        int xMax = Math.Max(a.X, b.X);
        int yMin = Math.Min(a.Y, b.Y);
        int yMax = Math.Max(a.Y, b.Y);
        for (int y = yMin; y <= yMax; y++)
        {
            for (int x = xMin; x <= xMax; x++)
            {
                float v = LumaAt(image, (x, y), 0);
                low = Math.Min(low, v);
                high = Math.Max(high, v);
            }
        }

        int partial = 0;
        int inRegion = 0;
        for (int y = yMin; y <= yMax; y++)
        {
            for (int x = xMin; x <= xMax; x++)
            {
                float t = (LumaAt(image, (x, y), 0) - low) / Math.Max(high - low, 1f);
                inRegion++;
                if (t > 0.2f && t < 0.8f)
                {
                    partial++;
                }
            }
        }

        return [partial, inRegion];
    }

    [Fact]
    public void ThePenumbraWidensWithTheSunsDiameterAndWithTheDistanceFromTheOccluder()
    {
        RequireRayQuery();
        using var rig = new Rig(Device);
        var model = new TestScene();
        int mat = Gray(model);
        // Two identical slabs high above the ground, one low and one high: the sun is straight overhead, so each slab's shadow is right under it (the camera, a little to the side, sees the ground there).
        model.AddGround(20f, mat)
            .AddBox(new Vector3(-6f, 2.0f, 0f), new Vector3(3f, 0.1f, 3f), mat)
            .AddBox(new Vector3(6f, 6.0f, 0f), new Vector3(3f, 0.1f, 3f), mat);
        using RenderScene scene = SunScene(rig.Renderer, model, new Vector3(0.0f, 1f, 0.0f), 3f);
        var camera = new Camera { Position = new Double3(0, 13, 7) };
        camera.LookAt(new Double3(0, 0, 0));

        // The region around the +z edge of each shadow, on the ground (the slabs are above it and a little in front: the camera sees the ground past their near edge).
        int Partial(byte[] image, double centerX) => PenumbraWidths(image, camera, centerX - 2.5, centerX + 2.5, 0.9, 2.4)[0];

        int[] lowSlab = new int[3];
        int[] highSlab = new int[3];
        float[] diameters = [2f, 8f, 16f];
        for (int i = 0; i < diameters.Length; i++)
        {
            byte[] image = rig.Render(scene, camera, Rig.Settings(rayTraced: true, sunDiameter: diameters[i], samples: 8));
            lowSlab[i] = Partial(image, -6);
            highSlab[i] = Partial(image, 6);
        }

        // Wider with the sun's size, for both slabs; and wider for the one that is farther above the ground.
        Assert.True(lowSlab[0] < lowSlab[1] && lowSlab[1] < lowSlab[2], $"low slab: {string.Join(", ", lowSlab)}");
        Assert.True(highSlab[0] < highSlab[1] && highSlab[1] < highSlab[2], $"high slab: {string.Join(", ", highSlab)}");
        Assert.True(highSlab[1] > lowSlab[1] && highSlab[2] > lowSlab[2], $"low {string.Join(", ", lowSlab)}, high {string.Join(", ", highSlab)}");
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
    public void AMaskedCasterCastsTheShadowOfItsOpaqueTexelsAndAnOpaqueCopyCastsASolidOne()
    {
        RequireRayQuery();
        using var rig = new Rig(Device);
        // A wall facing +z (x from -2 to 2, y from 0 to 3) in front of the ground it shades: the texture's 4 x 2 texels are 1 m wide and 1.5 m high, and the sun is 45 degrees up from +z, so the ground
        // z = -y is behind the wall's row at height y. Texel (column c, row r) is opaque when c + r is even; the top row of the texture is the top of the wall.
        TestScene Build(AlphaMode mode)
        {
            var model = new TestScene();
            int ground = Gray(model);
            int tex = model.AddTexture(CheckerAlpha());
            int wallMaterial = model.AddMaterial(new MaterialData
            {
                BaseColorFactor = Vector4.One,
                BaseColorTexture = new TextureRef(tex, 0, Vector2.Zero, Vector2.One, 0f),
                AlphaMode = mode,
                AlphaCutoff = 0.5f,
                DoubleSided = true,
            });
            model.AddGround(12f, ground).AddWall(new Vector3(0f, 1.5f, 0f), 2f, 1.5f, wallMaterial);
            return model;
        }

        var camera = new Camera { Position = new Double3(0, 9, -4.5) };
        camera.LookAt(new Double3(0, 0, -1.2));
        Vector3 toSun = Vector3.Normalize(new Vector3(0f, 1f, 1f));

        byte[] Render(AlphaMode mode)
        {
            using RenderScene scene = SunScene(rig.Renderer, Build(mode), toSun);
            return rig.Render(scene, camera, Rig.Settings(rayTraced: true));
        }

        byte[] masked = Render(AlphaMode.Mask);
        byte[] solid = Render(AlphaMode.Opaque);

        // The wall's lower row (y from 0 to 1.5, texture row 1, the lower texels of columns 0..3 from the left when seen from +z, i.e. x from -2 to 2 when the texture's u grows with x) casts onto z from 0 to -1.5.
        // Texel (c, 1) is opaque for odd c: x from -1 to 0 and from 1 to 2. The upper row (y from 1.5 to 3) casts onto z from -1.5 to -3, opaque for even c: x from -2 to -1 and from 0 to 1.
        (double X, double Z, bool Opaque)[] cells =
        [
            (-1.5, -0.75, true), (-0.5, -0.75, false), (0.5, -0.75, true), (1.5, -0.75, false),
            (-1.5, -2.25, false), (-0.5, -2.25, true), (0.5, -2.25, false), (1.5, -2.25, true),
        ];
        // Which texels are opaque follows the texture's layout: find out from the solid copy that these points are dark, then check the masked one against the checker.
        float lit = LumaAtPoint(masked, camera, 4.5, 0, -1.0, radius: 1);
        foreach ((double x, double z, _) in cells)
        {
            Assert.True(LumaAtPoint(solid, camera, x, 0, z) < lit * 0.45f, $"an opaque wall shades ({x}, {z}): {LumaAtPoint(solid, camera, x, 0, z)} against {lit}");
        }

        int dark = cells.Count(c => LumaAtPoint(masked, camera, c.X, 0, c.Z) < lit * 0.45f);
        int bright = cells.Count(c => LumaAtPoint(masked, camera, c.X, 0, c.Z) > lit * 0.8f);
        Assert.Equal(4, dark);
        Assert.Equal(4, bright);
        // Neighbours in a row and in a column alternate.
        for (int i = 0; i < 3; i++)
        {
            Assert.NotEqual(LumaAtPoint(masked, camera, cells[i].X, 0, cells[i].Z) < lit * 0.45f, LumaAtPoint(masked, camera, cells[i + 1].X, 0, cells[i + 1].Z) < lit * 0.45f);
        }

        Assert.NotEqual(LumaAtPoint(masked, camera, cells[0].X, 0, cells[0].Z) < lit * 0.45f, LumaAtPoint(masked, camera, cells[4].X, 0, cells[4].Z) < lit * 0.45f);
    }

    [Fact]
    public void ABlendedSurfaceCastsNoShadowAsItDoesNotInTheShadowMaps()
    {
        RequireRayQuery();
        using var rig = new Rig(Device);
        var model = new TestScene();
        int ground = Gray(model);
        int glass = model.AddMaterial(new MaterialData { BaseColorFactor = new Vector4(1f, 1f, 1f, 0.5f), AlphaMode = AlphaMode.Blend, DoubleSided = true });
        model.AddGround(12f, ground).AddBox(new Vector3(0f, 2f, 0f), new Vector3(2f, 0.2f, 2f), glass);
        using RenderScene scene = SunScene(rig.Renderer, model, new Vector3(0.0f, 1f, 0.3f));
        Camera camera = TopDown();

        byte[] rays = rig.Render(scene, camera, Rig.Settings(rayTraced: true));
        byte[] maps = rig.Render(scene, camera, Rig.Settings(rayTraced: false));
        scene.SunCastsShadows = false;
        byte[] none = rig.Render(scene, camera, Rig.Settings(rayTraced: false));

        // The ground beside the glass (seen past its edge; the shadow would fall at z from -0.6 down) is lit as it is without a sun shadow, in both.
        float rayLuma = LumaAtPoint(rays, camera, 0, 0, -1.8);
        Assert.True(Math.Abs(rayLuma - LumaAtPoint(none, camera, 0, 0, -1.8)) < 4f, $"ray-traced {rayLuma}");
        Assert.True(Math.Abs(LumaAtPoint(maps, camera, 0, 0, -1.8) - LumaAtPoint(none, camera, 0, 0, -1.8)) < 4f);
    }

    [Fact]
    public void ALightThatCastsAShadowCastsItWhateverTheShadowAtlasHoldsAndALightThatDoesNotCastsNone()
    {
        RequireRayQuery();
        using var rig = new Rig(Device);
        var model = new TestScene();
        int mat = Gray(model, 0.9f);
        model.AddGround(40f, mat);
        const int Lights = 5;   // the atlas below holds 16 tiles of 256 texels: a point light needs six of them, so the raster path shadows two of these
        for (int i = 0; i < Lights; i++)
        {
            float x = (i * 10f) - 20f;
            model.AddBox(new Vector3(x, 1f, 0f), new Vector3(1f, 1f, 1f), mat);
            model.AddLight(TestScene.Point(new Vector3(x - 1.5f, 3f, 0f), Vector3.One, 100f, range: 5.5f));
        }

        using RenderScene scene = rig.Renderer.CreateScene(model.ToModel());
        scene.SunColor = Vector3.Zero;
        scene.AmbientSky = new Vector3(0.02f);
        scene.AmbientGround = new Vector3(0.01f);
        var camera = new Camera { Position = new Double3(0, 40, 0.01) };
        camera.LookAt(new Double3(0, 0, 0));
        RenderSettings Settings(bool rayTraced)
        {
            RenderSettings s = Rig.Settings(rayTraced);
            s.LocalShadowAtlasSize = 1024;
            s.LocalShadowTileSize = 256;
            return s;
        }

        scene.LocalLightsCastShadows = false;
        byte[] none = rig.Render(scene, camera, Settings(rayTraced: true));
        Assert.DoesNotContain("Local shadows", rig.Passes);

        scene.LocalLightsCastShadows = true;
        byte[] rays = rig.Render(scene, camera, Settings(rayTraced: true));
        Assert.DoesNotContain("Local shadows", rig.Passes);
        byte[] maps = rig.Render(scene, camera, Settings(rayTraced: false));
        Assert.Contains("Local shadows", rig.Passes);

        int shadowedByRays = 0;
        int shadowedByMaps = 0;
        for (int i = 0; i < Lights; i++)
        {
            float x = (i * 10f) - 20f;
            // Behind the box as the light sees it: the light's ray to this point goes through the box.
            double px = x + 1.3;
            float unshadowed = LumaAtPoint(none, camera, px, 0, 0);
            Assert.True(unshadowed > 6f, $"light {i} lights the point: {unshadowed}");
            if (LumaAtPoint(rays, camera, px, 0, 0) < unshadowed * 0.5f)
            {
                shadowedByRays++;
            }

            if (LumaAtPoint(maps, camera, px, 0, 0) < unshadowed * 0.5f)
            {
                shadowedByMaps++;
            }

            // Beside the box, away from the shadow, the light is the same with or without it.
            Assert.True(Math.Abs(LumaAtPoint(rays, camera, x - 2.0, 0, 2.0) - LumaAtPoint(none, camera, x - 2.0, 0, 2.0)) < 5f, $"light {i} beside the box");
        }

        Assert.Equal(Lights, shadowedByRays);
        Assert.True(shadowedByMaps < Lights, $"the shadow atlas holds {shadowedByMaps} of {Lights} lights: the limit RayTracedShadows takes away");
    }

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
        int mat = Gray(scene, 0.9f);
        scene.AddGround(12f, mat).AddBox(new Vector3(0f, 2.0f, 0f), new Vector3(2f, 0.2f, 2f), mat);
        uint id = models.Add(scene.ToModel());
        Entity mesh = world.CreateEntity();
        world.Set(mesh, Transform.Identity);
        world.Set(mesh, new ModelRenderer { Model = id });
        Entity light = world.CreateEntity();
        world.Set(light, new Transform(new Double3(-3, 6, 0), Quaternion.Identity, Vector3.One));
        world.Set(light, Light.Point(Vector3.One, 900f, 30f, castsShadows: true));
        world.Progress(1f / 60f);
        Camera camera = TopDown(14);

        RenderSettings Settings()
        {
            RenderSettings s = Rig.Settings(rayTraced: true, samples: 8);
            s.ShadowMapSize = 256;
            return s;
        }

        int Partial(byte[] image) => PenumbraWidths(image, camera, 1.2, 4.6, -2.2, 2.2)[0];

        byte[] hard = rig.Render(renderWorld, camera, Settings());
        Light radius = Light.Point(Vector3.One, 900f, 30f, castsShadows: true);
        radius.SourceRadius = 1.2f;
        world.Set(light, radius);
        world.Progress(1f / 60f);
        byte[] soft = rig.Render(renderWorld, camera, Settings());

        int hardPartial = Partial(hard);
        int softPartial = Partial(soft);
        Assert.True(softPartial > hardPartial * 1.5f + 6, $"a point of light has {hardPartial} pixels of penumbra, a light of radius 1.2 m has {softPartial}");
    }

    private static ModelData SkinnedCaster(out Matrix4x4 rest)
    {
        // A horizontal 2 x 2 m quad at 3 m above the ground, skinned to a joint that slides it along x.
        Vertex[] quad =
        [
            new() { Position = new(-1f, 3f, 1f), Normal = Vector3.UnitY, Tangent = new(1f, 0f, 0f, 1f), Uv0 = new(0f, 0f) },
            new() { Position = new(1f, 3f, 1f), Normal = Vector3.UnitY, Tangent = new(1f, 0f, 0f, 1f), Uv0 = new(1f, 0f) },
            new() { Position = new(1f, 3f, -1f), Normal = Vector3.UnitY, Tangent = new(1f, 0f, 0f, 1f), Uv0 = new(1f, 1f) },
            new() { Position = new(-1f, 3f, -1f), Normal = Vector3.UnitY, Tangent = new(1f, 0f, 0f, 1f), Uv0 = new(0f, 1f) },
        ];
        SkinVertex[] skin = [.. Enumerable.Range(0, 4).Select(_ => new SkinVertex(1, 0, 0, 0, Vector4.UnitX))];
        var skinnedMesh = new MeshData("caster", quad, [0, 1, 2, 0, 2, 3], 0, new(-1f, 3f, -1f), new(1f, 3f, 1f)) { SkinVertices = skin };

        var ground = new TestScene();
        int mat = Gray(ground);
        ground.AddGround(14f, mat);
        ModelData baseModel = ground.ToModel();
        rest = Matrix4x4.Identity;
        return new ModelData
        {
            Name = "skinned shadow caster",
            Meshes = [.. baseModel.Meshes, skinnedMesh],
            Instances = [.. baseModel.Instances, new MeshInstance(baseModel.Meshes.Count, Matrix4x4.Identity, SkinIndex: 0)],
            Materials = baseModel.Materials,
            Textures = [],
            Lights = [],
            Skins =
            [
                new SkinData("rig",
                [
                    new SkeletonJoint("Root", -1, Matrix4x4.Identity, Vector3.Zero, Quaternion.Identity, Vector3.One),
                    new SkeletonJoint("Bone", 0, Matrix4x4.Identity, Vector3.Zero, Quaternion.Identity, Vector3.One),
                ]),
            ],
            BoundsMin = new Vector3(-14, 0, -14),
            BoundsMax = new Vector3(14, 4, 14),
        };
    }

    [Fact]
    public void ASkinnedCastersShadowFollowsItsJointsAndItsStructureIsRefittedNotMadeAgain()
    {
        RequireRayQuery();
        using var rig = new Rig(Device);
        using RenderScene scene = SunScene(rig.Renderer, new TestScene(), new Vector3(0.5f, 1f, 0f));
        scene.Dispose();
        using RenderScene skinned = rig.Renderer.CreateScene(SkinnedCaster(out _));
        skinned.SunDirection = Vector3.Normalize(new Vector3(0.5f, 1f, 0f));   // the shadow of the quad is 1.5 m toward -x of it
        skinned.SunColor = new Vector3(4f);
        skinned.AmbientSky = new Vector3(0.05f);
        skinned.AmbientGround = new Vector3(0.03f);
        skinned.SunCastsShadows = true;
        Camera camera = TopDown(20);

        int count = Device.AccelerationStructureCount;
        float DarknessAt(byte[] image, double x) => LumaAtPoint(image, camera, x, 0, 0);

        // Frame 1: the quad is where it was modelled (x from -1 to 1): its shadow is x from -2.5 to -0.5, visible left of the quad's footprint.
        skinned.JointMatrices = new Matrix4x4[] { Matrix4x4.Identity, Matrix4x4.Identity };
        byte[] first = rig.Render(skinned, camera, Rig.Settings(rayTraced: true));
        RayTracingStats firstStats = rig.Renderer.RayTracingStats;
        Assert.Equal(1, firstStats.SkinnedBlas);
        Assert.Equal(0, firstStats.BlasUpdated);
        Assert.Contains("Update skinned BLAS", rig.Passes);
        float litGround = DarknessAt(first, 6.0);
        Assert.True(DarknessAt(first, -2.0) < litGround * 0.45f, $"x = -2 is in the quad's shadow: {DarknessAt(first, -2.0)} of {litGround}");
        Assert.True(DarknessAt(first, 3.0) > litGround * 0.9f);

        // The joint moves the quad 4 m to +x: the shadow is at x from 1.5 to 3.5, and x = -2 is lit. The same structure is refitted (it is not made again).
        skinned.JointMatrices = new Matrix4x4[] { Matrix4x4.Identity, Matrix4x4.CreateTranslation(4f, 0f, 0f) };
        byte[] moved = rig.Render(skinned, camera, Rig.Settings(rayTraced: true));
        RayTracingStats movedStats = rig.Renderer.RayTracingStats;
        Assert.Equal(1, movedStats.BlasUpdated);
        Assert.Equal(0, movedStats.BlasBuilt);   // not the ground's: it was built the first frame
        Assert.True(DarknessAt(moved, -2.0) > litGround * 0.9f, $"x = -2 is lit now: {DarknessAt(moved, -2.0)} of {litGround}");
        Assert.True(DarknessAt(moved, 2.0) < litGround * 0.45f, $"x = 2 is in the moved shadow: {DarknessAt(moved, 2.0)} of {litGround}");

        // Many frames and many poses later no structure was made: the count of the device is what the second frame left it at (the top-level structure of each frame in flight is made in the first two).
        int structuresAfterTwoFrames = Device.AccelerationStructureCount;
        for (int i = 0; i < 6; i++)
        {
            skinned.JointMatrices = new Matrix4x4[] { Matrix4x4.Identity, Matrix4x4.CreateTranslation(i % 2 == 0 ? 0f : 4f, 0f, 0f) };
            byte[] image = rig.Render(skinned, camera, Rig.Settings(rayTraced: true));
            Assert.Equal(1, rig.Renderer.RayTracingStats.BlasUpdated);
            Assert.True((DarknessAt(image, -2.0) < litGround * 0.45f) == (i % 2 == 0), $"frame {i}: {DarknessAt(image, -2.0)}");
        }

        Assert.Equal(structuresAfterTwoFrames, Device.AccelerationStructureCount);
        Assert.True(structuresAfterTwoFrames >= count + 2);
    }

    [Fact]
    public void WhenTheMeshChangesTheSkinnedStructureIsMadeAgainAndWhenItIsNotDrawnItIsFreed()
    {
        RequireRayQuery();
        using var rig = new Rig(Device);
        int baseline = Device.AccelerationStructureCount;
        using (RenderScene skinned = rig.Renderer.CreateScene(SkinnedCaster(out _)))
        {
            skinned.SunDirection = Vector3.Normalize(new Vector3(0.5f, 1f, 0f));
            skinned.SunColor = new Vector3(4f);
            skinned.SunCastsShadows = true;
            skinned.JointMatrices = new Matrix4x4[] { Matrix4x4.Identity, Matrix4x4.Identity };
            Camera camera = TopDown(20);
            for (int i = 0; i < RayTracingScene.SkinnedRebuildInterval + 2; i++)
            {
                rig.Render(skinned, camera, Rig.Settings(rayTraced: true));
                RayTracingStats stats = rig.Renderer.RayTracingStats;
                // Built the first frame, refitted after it, and built from scratch again every SkinnedRebuildInterval frames (the same structure).
                Assert.Equal((i == 0 ? 1 : 0) + (i == 0 || i == RayTracingScene.SkinnedRebuildInterval ? 1 : 0), stats.BlasBuilt);   // the ground's, once, and the skinned mesh's
                Assert.Equal(i == 0 || i == RayTracingScene.SkinnedRebuildInterval ? 0 : 1, stats.BlasUpdated);
            }
        }

        // The scene is gone; a frame of something else drops the structure of the skinned mesh that is not drawn any more, and the frames in flight let go of it.
        using RenderScene other = rig.Renderer.CreateScene(new TestScene().AddGround(4f, 0).ToModel());
        for (int i = 0; i < 4; i++)
        {
            rig.Render(other, TopDown(), Rig.Settings(rayTraced: true));
        }

        Assert.Equal(0, rig.Renderer.RayTracingStats.SkinnedBlas);
        Assert.True(Device.AccelerationStructureCount <= baseline + 4, $"{Device.AccelerationStructureCount} structures, {baseline} before");
    }

    [Fact]
    public void WithTheSettingOffOnADeviceThatCanTraceRaysNoRayPassRunsAndTheShadowMapsAreDrawn()
    {
        RequireRayQuery();
        using var rig = new Rig(Device);
        var model = new TestScene();
        int mat = Gray(model);
        model.AddGround(12f, mat).AddBox(new Vector3(0f, 1.5f, 0f), new Vector3(2f, 2f, 2f), mat);
        using RenderScene scene = SunScene(rig.Renderer, model, new Vector3(0.7f, 1f, 0.3f));
        Camera camera = TopDown();

        byte[] off = rig.Render(scene, camera, Rig.Settings(rayTraced: false), frames: 2);
        Assert.Contains("Shadow cascade 0", rig.Passes);
        Assert.DoesNotContain("Build TLAS", rig.Passes);
        Assert.DoesNotContain("TLAS instances", rig.Passes);
        Assert.Equal(default(RayTracingStats), rig.Renderer.RayTracingStats);
        Assert.Null(rig.Renderer.RayTracingStructure(0));

        // With Shadows off the rays do not run either: that switch is the master one.
        RenderSettings noShadows = Rig.Settings(rayTraced: true);
        noShadows.Shadows = false;
        rig.Render(scene, camera, noShadows);
        Assert.DoesNotContain(rig.Passes, p => p.StartsWith("Shadow cascade", StringComparison.Ordinal));
        byte[] on = rig.Render(scene, camera, Rig.Settings(rayTraced: true));
        Assert.DoesNotContain(rig.Passes, p => p.StartsWith("Shadow cascade", StringComparison.Ordinal));
        Assert.Contains("Build TLAS", rig.Passes);
        Assert.NotEqual(off, on);
    }

    private sealed class RayTracingLog : ILogSink
    {
        public List<string> Lines { get; } = [];

        public void Write(in LogEntry entry)
        {
            if (entry.Message.Contains("ay tracing", StringComparison.Ordinal))
            {
                lock (Lines)
                {
                    Lines.Add($"{entry.Level}: {entry.Message}");
                }
            }
        }
    }

    [Fact]
    public void ADeviceThatCannotTraceRaysIgnoresTheSettingWithOneLogLineAndDrawsTheShadowMapsExactlyAsWithoutIt()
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
                int mat = Gray(model);
                model.AddGround(12f, mat).AddBox(new Vector3(0f, 1.5f, 0f), new Vector3(2f, 2f, 2f), mat);
                using RenderScene scene = SunScene(rig.Renderer, model, new Vector3(0.7f, 1f, 0.3f));
                Camera camera = TopDown();

                byte[] withSetting = rig.Render(scene, camera, Rig.Settings(rayTraced: true), frames: 3);
                Assert.Contains("Shadow cascade 0", rig.Passes);
                Assert.DoesNotContain("Build TLAS", rig.Passes);
                byte[] without = rig.Render(scene, camera, Rig.Settings(rayTraced: false), frames: 3);

                Assert.Equal(without, withSetting);
                Assert.Equal(0, device.AccelerationStructureCount);
                Assert.Single(log.Lines, line => line.StartsWith("Warning:", StringComparison.Ordinal) && line.Contains("RayTracedShadows", StringComparison.Ordinal) && line.Contains("setting is ignored", StringComparison.Ordinal));
                Assert.Empty(device.TakeValidationErrors());
            }
        }
        finally
        {
            Log.RemoveSink(log);
        }
    }
}
