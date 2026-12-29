using System;
using System.Linq;
using System.Numerics;
using Weft.Content;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Graphics;
using Weft.Graphics.Tests;
using Xunit;

namespace Weft.Rendering.Tests;

/// <summary>
/// The debug views (Docs/engine/graphics/debug-views.md): what a view of data shows is exact, whatever the exposure, the tone mapping and the bloom of the scene; the views of geometry draw the edges and count the surfaces; the
/// culling can be held where it is.
/// </summary>
public class DebugViewTests(GpuFixture gpu) : GpuTest(gpu)
{
    private const int Width = 192;
    private const int Height = 108;

    private sealed class Rig : IDisposable
    {
        private readonly GraphicsDevice _device;
        private readonly GpuImage _target;
        private readonly FrameLoop _loop;
        private readonly RenderScene _scene;

        public Rig(GraphicsDevice device, TestScene scene)
        {
            _device = device;
            Renderer = new SceneRenderer(device, cacheDirectory: GpuFixture.ShaderCacheFolder);
            _scene = Renderer.CreateScene(scene.ToModel());
            _target = device.CreateImage(new ImageDescription(PixelFormat.R8G8B8A8Unorm, Width, Height, ImageUsage.ColorAttachment), "Debug view target");
            _loop = device.CreateFrameLoop();
        }

        public SceneRenderer Renderer { get; }

        public byte[] Render(Camera camera, RenderSettings settings, int frames = 2)
        {
            for (int i = 0; i < frames; i++)
            {
                Frame frame = _loop.BeginFrame()!;
                Renderer.Render(frame, _scene, camera, RenderTarget.Offscreen(_target), settings);
                _loop.EndFrame(frame);
                _loop.WaitIdle();
            }

            return _device.ReadImage(_target, ImageState.TransferSource);
        }

        public byte[] Render(Camera camera, DebugView view) => Render(camera, Settings(view));

        public void Dispose()
        {
            _loop.WaitIdle();
            _loop.Dispose();
            _target.Dispose();
            _scene.Dispose();
            Renderer.Dispose();
        }
    }

    /// <summary>Everything a game may have on: none of it may reach a view of data.</summary>
    private static RenderSettings Settings(DebugView view) => new()
    {
        Tonemapper = Tonemapper.Gt7,
        ExposureMode = ExposureMode.Auto,
        DeltaTime = 1f / 60f,
        Taa = true,
        Bloom = true,
        BloomIntensity = 0.2f,
        Debug = view,
    };

    private static Camera Looking(Double3 from, Double3 at)
    {
        var camera = new Camera { Position = from };
        camera.LookAt(at);
        return camera;
    }

    private static readonly Camera s_front = Looking(new Double3(0, 0, 5), default);

    private static readonly MaterialData s_painted = new() { BaseColorFactor = new Vector4(0.2f, 0.5f, 0.8f, 1f), MetallicFactor = 0.7f, RoughnessFactor = 0.4f };

    /// <summary>A wall one metre each way around the origin, and light on it.</summary>
    private static TestScene Wall(MaterialData material)
    {
        var scene = new TestScene();
        scene.AddWall(Vector3.Zero, 1f, 1f, scene.AddMaterial(material));
        scene.AddLight(TestScene.Sun(Vector3.Normalize(new Vector3(0.2f, -0.3f, -1f)), Vector3.One, 3f));
        return scene;
    }

    private static (int R, int G, int B) At(byte[] image, int x, int y)
    {
        int i = ((y * Width) + x) * 4;
        return (image[i], image[i + 1], image[i + 2]);
    }

    private static (int R, int G, int B) Middle(byte[] image) => At(image, (Width / 2) + 3, (Height / 2) - 7);   // off the wall's diagonal

    private static void Near((int R, int G, int B) expected, (int R, int G, int B) actual, string what) =>
        Assert.True(Math.Abs(expected.R - actual.R) <= 2 && Math.Abs(expected.G - actual.G) <= 2 && Math.Abs(expected.B - actual.B) <= 2, $"{what}: {actual}, not {expected}");

    private static int Differing(byte[] a, byte[] b) => Enumerable.Range(0, Width * Height).Count(p => Enumerable.Range(p * 4, 3).Any(i => Math.Abs(a[i] - b[i]) > 3));

    [Fact]
    public void EveryViewIsListedOnceWithItsOwnNameAndItsGroupTogether()
    {
        Assert.Equal(Enum.GetValues<DebugView>().Order(), DebugViews.All.Select(info => info.View).Order());
        Assert.Equal(DebugViews.All.Count, DebugViews.All.Select(info => info.Id).Distinct().Count());
        Assert.Equal(DebugViews.All.Count, DebugViews.All.Select(info => info.Name).Distinct().Count());
        string[] groups = [.. DebugViews.All.Select(info => info.Group)];
        Assert.Equal(groups.Distinct().Count(), 1 + groups.Zip(groups.Skip(1)).Count(pair => pair.First != pair.Second));
        Assert.Equal(DebugView.Wireframe, DebugViews.Find("wireframe")?.View);
        Assert.Null(DebugViews.Find("Wireframe"));
    }

    [Fact]
    public void AViewOfASurfaceShowsItsValueExactlyWhateverTheScenesPictureIsMadeWith()
    {
        using var rig = new Rig(Device, Wall(s_painted));
        (DebugView View, (int, int, int) Wall, (int, int, int) Around)[] expected =
        [
            (DebugView.Unlit, (124, 188, 231), (23, 26, 31)),
            (DebugView.WorldNormals, (128, 128, 255), (23, 26, 31)),
            (DebugView.Roughness, (102, 102, 102), (23, 26, 31)),
            (DebugView.Metallic, (179, 179, 179), (23, 26, 31)),
            (DebugView.MaterialOcclusion, (255, 255, 255), (23, 26, 31)),
            (DebugView.Emissive, (0, 0, 0), (23, 26, 31)),
            (DebugView.Depth, (51, 51, 51), (255, 255, 255)),            // 5 / (5 + 20)
            (DebugView.LodLevels, (235, 235, 235), (23, 26, 31)),
            (DebugView.TextureDensity, (64, 64, 64), (23, 26, 31)),      // it has no texture
            (DebugView.Overdraw, (26, 10, 4), (0, 0, 0)),
        ];
        foreach ((DebugView view, (int, int, int) wall, (int, int, int) around) in expected)
        {
            byte[] image = rig.Render(s_front, view);
            Near(wall, Middle(image), $"{view}, on the wall");
            Near(around, At(image, 5, 5), $"{view}, beside it");
        }
    }

    [Fact]
    public void TheViewsOfLightLeaveTheColorsOfTheMaterialsOut()
    {
        using var rig = new Rig(Device, Wall(s_painted));
        (int R, int G, int B) = Middle(rig.Render(s_front, DebugView.None));
        Assert.True(B > R + 20, $"the wall is blue in the scene: {R}, {G}, {B}");
        foreach (DebugView view in new[] { DebugView.Lighting, DebugView.DetailLighting })
        {
            (R, G, B) = Middle(rig.Render(s_front, view));
            Assert.True(R > 20 && Math.Abs(R - G) <= 6 && Math.Abs(G - B) <= 6, $"{view}: {R}, {G}, {B}");
        }

        Assert.True(Differing(rig.Render(s_front, DebugView.Lighting), rig.Render(s_front, DebugView.Reflections)) > 100, "a mirror is not a grey wall");
    }

    [Theory]
    [InlineData(64, 0f)]
    [InlineData(512, 0.5f)]
    public void TheTextureDensityIsTheTexelsOnAMetre(int texels, float ramp)
    {
        TestScene scene = Wall(new MaterialData { BaseColorTexture = new TextureRef(0, 0, Vector2.Zero, Vector2.One, 0f) });
        var pixels = new byte[texels * texels * 4];
        Array.Fill(pixels, (byte)200);
        scene.AddTexture(new TextureData("plain", PixelFormat.R8G8B8A8Unorm, texels, texels, [pixels], srgb: true, SamplerData.Default));

        // The texture is on two metres: 32 and 256 texels each.
        using var rig = new Rig(Device, scene);
        var expected = ((int)(255f * Math.Clamp((4f * ramp) - 1.5f, 0f, 1f)), (int)(255f * Math.Clamp(1.5f - MathF.Abs((4f * ramp) - 2f), 0f, 1f)), (int)(255f * Math.Clamp(1.5f - MathF.Abs((4f * ramp) - 1f), 0f, 1f)));
        Near(expected, Middle(rig.Render(s_front, DebugView.TextureDensity)), $"{texels} texels on two metres");
    }

    [Fact]
    public void TheOverdrawCountsTheSurfacesThatAreHiddenToo()
    {
        TestScene scene = Wall(s_painted);
        for (int i = 1; i < 4; i++)
        {
            scene.AddWall(new Vector3(0, 0, -i), 1f, 1f, 0);
        }

        using var rig = new Rig(Device, scene);
        Near((102, 41, 15), Middle(rig.Render(s_front, DebugView.Overdraw)), "four walls");
    }

    [Fact]
    public void TheWireframeIsTheEdgesAloneAndTheShadedOneLaysThemOverThePicture()
    {
        using var rig = new Rig(Device, Wall(s_painted));
        byte[] wire = rig.Render(s_front, DebugView.Wireframe);
        Near((23, 26, 31), Middle(wire), "inside a triangle");
        int edges = Enumerable.Range(0, Width * Height).Count(p => wire[p * 4] + wire[(p * 4) + 1] + wire[(p * 4) + 2] > 150);
        Assert.InRange(edges, 100, 600);

        RenderSettings Lit(DebugView view)
        {
            RenderSettings settings = Settings(view);
            settings.Taa = false;
            settings.ExposureMode = ExposureMode.Fixed;
            settings.Ev100 = Legacy.Ev100;
            settings.Bloom = false;
            return settings;
        }

        byte[] plain = rig.Render(s_front, Lit(DebugView.None));
        byte[] shaded = rig.Render(s_front, Lit(DebugView.ShadedWireframe));
        Assert.Equal(Middle(plain), Middle(shaded));
        Assert.InRange(Differing(plain, shaded), 100, 600);
    }

    [Fact]
    public void TheFrozenCullingStaysWithThePlaceItWasFrozenAtUntilItIsLetGo()
    {
        // One box ahead of the camera, one behind it, which the camera then turns to.
        var scene = new TestScene();
        int painted = scene.AddMaterial(s_painted);
        scene.AddBox(new Vector3(0, 0, -5), Vector3.One, painted);
        scene.AddBox(new Vector3(0, 0, 5), Vector3.One, painted);
        using var rig = new Rig(Device, scene);
        RenderSettings settings = Settings(DebugView.Unlit);
        settings.CullDraws = true;
        Camera ahead = Looking(default, new Double3(0, 0, -5));
        Camera behind = Looking(new Double3(0, 0, 0.5), new Double3(0, 0, 5));
        Camera aside = Looking(new Double3(4, 0, -5), new Double3(0, 0, -5));

        settings.DebugOptions.FreezeCulling = true;
        Near((124, 188, 231), Middle(rig.Render(ahead, settings)), "the box ahead, frozen");
        Near((23, 26, 31), Middle(rig.Render(behind, settings)), "the box behind, which was left out");
        Near((124, 188, 231), Middle(rig.Render(aside, settings)), "the box ahead, from its side");
        Assert.Contains(rig.Renderer.LastPlan!.Passes, p => p.Name == "Culling lines");

        settings.DebugOptions.FreezeCulling = false;
        Near((124, 188, 231), Middle(rig.Render(behind, settings)), "the box behind, let go");
        Assert.DoesNotContain(rig.Renderer.LastPlan!.Passes, p => p.Name == "Culling lines");
    }

    [Fact]
    public void TheBoundsAreABoxAroundEachMesh()
    {
        var scene = new TestScene();
        scene.AddSphere(Vector3.Zero, 1f, scene.AddMaterial(s_painted));
        using var rig = new Rig(Device, scene);
        RenderSettings settings = Settings(DebugView.Unlit);
        byte[] without = rig.Render(s_front, settings);
        settings.DebugOptions.ShowBounds = true;
        byte[] with = rig.Render(s_front, settings);

        // The near face of the box is at 4 metres: its edges are a square around the sphere.
        float half = Height * 0.5f / (4f * MathF.Tan(s_front.VerticalFov * 0.5f));
        (int r, int g, int b) = At(with, Width / 2, (int)((Height * 0.5f) - half));
        Assert.True(r > 120 && r > b + 40, $"the top edge: {r}, {g}, {b}");
        Assert.InRange(Differing(without, with), 100, 1200);
        Assert.Equal(Middle(without), Middle(with));
    }
}
