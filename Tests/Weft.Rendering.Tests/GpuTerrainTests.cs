using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Weft.Content;
using Weft.Content.Terrain;
using Weft.Core.Assets;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Graphics;
using Weft.Graphics.Tests;
using Xunit;

namespace Weft.Rendering.Tests;

/// <summary>
/// The terrain's passes (<c>terrain.slang</c>, <c>SceneRendererTerrain.cs</c>): what a picture of ground shows (its layers and their blend, the holes, a hill's shadow), that the ground is in the depth the occlusion test reads, that it
/// does not shake far from the origin, and that an edit of the heights uploads its rectangle and nothing else. The patches the selection chooses are tested without a device in <c>TerrainSelectorTests</c>.
/// </summary>
public class GpuTerrainTests(GpuFixture gpu) : GpuTest(gpu)
{
    private const uint Width = 160;
    private const uint Height = 120;

    private static readonly string s_shaderCache = GpuFixture.ShaderCacheFolder;

    private sealed class Source : IRenderSource
    {
        public List<Placement> Placements { get; } = [];

        public TerrainData? Ground { get; set; }

        public Double3 GroundAt { get; set; }

        public GpuMaterialResource?[] Layers { get; set; } = [];

        public bool CastsShadows { get; set; } = true;

        public Vector3 ToSun { get; set; } = Vector3.Normalize(new Vector3(0.5f, 0.6f, 0.3f));

        public bool Sun { get; set; } = true;

        public void Gather(SceneGather into, Double3 camera)
        {
            into.Placements.AddRange(Placements);
            if (Ground is { } ground)
            {
                into.Terrains.Add(new TerrainPlacement(1, GroundAt, ground, CastsShadows, into.TerrainLayers.Count));
                into.TerrainLayers.AddRange(Layers);
            }

            into.AmbientSky = new Vector3(0.15f);
            into.AmbientGround = new Vector3(0.1f);
            into.SunDirection = ToSun;
            into.SunColor = Sun ? new Vector3(8f) : Vector3.Zero;
            into.SunCastsShadows = Sun;
        }
    }

    private sealed class Rig : IDisposable
    {
        private readonly GraphicsDevice _device;
        private readonly GpuImage _target;
        private readonly FrameLoop _loop;

        public Rig(GraphicsDevice device, uint width = Width, uint height = Height)
        {
            _device = device;
            Renderer = new SceneRenderer(device, cacheDirectory: s_shaderCache);
            _loop = device.CreateFrameLoop();
            _target = device.CreateImage(new ImageDescription(PixelFormat.R8G8B8A8Unorm, width, height, ImageUsage.ColorAttachment), "Terrain target");
        }

        public SceneRenderer Renderer { get; }

        public byte[] Render(IRenderSource source, Camera camera, RenderSettings settings)
        {
            Frame frame = _loop.BeginFrame()!;
            Renderer.RenderSource(frame, source, camera, RenderTarget.Offscreen(_target), settings, null);
            _loop.EndFrame(frame);
            _loop.WaitIdle();
            return _device.ReadImage(_target, ImageState.TransferSource);
        }

        public void Dispose()
        {
            _loop.Dispose();
            _target.Dispose();
            Renderer.Dispose();
        }
    }

    private static RenderSettings Settings(bool shadows = true, bool occlusion = false) => new()
    {
        ExposureMode = ExposureMode.Fixed,
        Ev100 = 2f,
        Tonemapper = Tonemapper.PbrNeutral,
        Shadows = shadows,
        ShadowDistance = 200f,
        Taa = false,
        Gtao = false,
        OcclusionCulling = occlusion,
    };

    /// <summary>A square of ground 128 m a side (129 heights: one metre between two), from 0 to 40 metres, with <paramref name="layers"/> layers.</summary>
    private static TerrainAsset Asset(int layers = 1) => new()
    {
        HeightsFile = "ground.heights.png",
        Size = 128f,
        Samples = 129,
        MinHeight = 0f,
        MaxHeight = 40f,
        Layers = [.. Enumerable.Range(0, layers).Select(i => new TerrainLayer(AssetRef.FromPath($"res://layer{i}.wmat"), 8f))],
    };

    private static TerrainData Ground(Func<int, int, float> height, int layers = 1, IReadOnlyList<TerrainMap>? splats = null, TerrainMap? holes = null)
    {
        TerrainAsset asset = Asset(layers);
        var heights = new ushort[asset.Samples * asset.Samples];
        for (int z = 0; z < asset.Samples; z++)
        {
            for (int x = 0; x < asset.Samples; x++)
            {
                heights[(z * asset.Samples) + x] = TerrainData.ToRaw(asset, height(x, z));
            }
        }

        return new TerrainData(asset, heights, splats, holes);
    }

    private static TerrainMap Splat(byte r, byte g, byte b, byte a, int size = 64)
    {
        var pixels = new byte[size * size * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = r;
            pixels[i + 1] = g;
            pixels[i + 2] = b;
            pixels[i + 3] = a;
        }

        return new TerrainMap(size, size, 4, pixels);
    }

    private static GpuMaterialResource Layer(SceneRenderer renderer, Vector3 color) =>
        renderer.CreateMaterial(new MaterialData { BaseColorFactor = new Vector4(color, 1f), MetallicFactor = 0f, RoughnessFactor = 0.9f });

    /// <summary>The camera 60 m above the ground's middle looking straight down, so that every pixel is ground.</summary>
    private static Camera LookingDown(double x = 64, double z = 64, double height = 70)
    {
        var camera = new Camera { Position = new Double3(x, height, z), VerticalFov = 0.6f };
        camera.LookAt(new Double3(x, 0, z - 0.01));
        return camera;
    }

    private static (int R, int G, int B) Pixel(byte[] rgba, int x, int y)
    {
        int i = ((y * (int)Width) + x) * 4;
        return (rgba[i], rgba[i + 1], rgba[i + 2]);
    }

    [Fact]
    public void ALayerAtWeightOneShowsItsColourAndTwoAtHalfAreBlended()
    {
        using var rig = new Rig(Device);
        GpuMaterialResource red = Layer(rig.Renderer, new Vector3(1f, 0.02f, 0.02f));
        GpuMaterialResource green = Layer(rig.Renderer, new Vector3(0.02f, 1f, 0.02f));
        try
        {
            Camera camera = LookingDown();
            byte[] Draw(byte weightRed, byte weightGreen)
            {
                var source = new Source { Ground = Ground((_, _) => 0f, 2, [Splat(weightRed, weightGreen, 0, 0)]), Layers = [red, green], Sun = true };
                return rig.Render(source, camera, Settings(shadows: false));
            }

            (int r0, int g0, int b0) = Pixel(Draw(255, 0), (int)Width / 2, (int)Height / 2);
            (int r1, int g1, int b1) = Pixel(Draw(0, 255), (int)Width / 2, (int)Height / 2);
            (int rm, int gm, int bm) = Pixel(Draw(128, 128), (int)Width / 2, (int)Height / 2);
            Assert.True(r0 > 100 && g0 < 60 && b0 < 60, $"layer 0 at weight 1 is red: {r0},{g0},{b0}");
            Assert.True(g1 > 100 && r1 < 60 && b1 < 60, $"layer 1 at weight 1 is green: {r1},{g1},{b1}");
            Assert.True(rm > 40 && gm > 40 && Math.Abs(rm - gm) <= 12 && bm < 60, $"layers 0 and 1 at half and half give both colours alike: {rm},{gm},{bm}");
        }
        finally
        {
            red.Dispose();
            green.Dispose();
        }
    }

    [Fact]
    public void AHoleShowsWhatIsUnderTheGround()
    {
        using var rig = new Rig(Device);
        GpuMaterialResource gray = Layer(rig.Renderer, new Vector3(0.5f));
        try
        {
            // A red unlit box under the middle of the ground; a hole of 16 x 16 metres above it.
            var scene = new TestScene();
            int redMaterial = scene.AddMaterial(new MaterialData { BaseColorFactor = new Vector4(1, 0, 0, 1), Unlit = true });
            scene.AddBox(new Vector3(0, 0, 0), new Vector3(60f, 1f, 60f), redMaterial);
            using RenderScene box = rig.Renderer.CreateScene(scene.ToModel());
            var holes = new byte[64 * 64];
            Array.Fill(holes, (byte)255);
            for (int z = 24; z < 40; z++)
            {
                for (int x = 24; x < 40; x++)
                {
                    holes[(z * 64) + x] = 0;
                }
            }

            Camera camera = LookingDown();
            byte[] Draw(TerrainMap? map)
            {
                var source = new Source { Ground = Ground((_, _) => 20f, 1, null, map), Layers = [gray] };
                source.Placements.Add(new Placement(box.Model, new Double3(64, 5, 64), Quaternion.Identity, Vector3.One));
                return rig.Render(source, camera, Settings(shadows: false));
            }

            (int r, int g, int b) = Pixel(Draw(new TerrainMap(64, 64, 1, holes)), (int)Width / 2, (int)Height / 2);
            (int rg, int gg, int bg) = Pixel(Draw(null), (int)Width / 2, (int)Height / 2);
            Assert.True(r > 200 && g < 40 && b < 40, $"through the hole the box is seen: {r},{g},{b}");
            Assert.True(Math.Abs(rg - gg) < 30 && Math.Abs(gg - bg) < 30, $"without the hole the ground is grey: {rg},{gg},{bg}");
        }
        finally
        {
            gray.Dispose();
        }
    }

    [Fact]
    public void AHillCastsASunShadowOnTheGround()
    {
        using var rig = new Rig(Device);
        GpuMaterialResource gray = Layer(rig.Renderer, new Vector3(0.6f));
        try
        {
            // A cone of 30 m in the middle; the sun low in the +x side, so the shadow falls toward -x.
            TerrainData ground = Ground((x, z) => Math.Max(2f, 36f - (MathF.Sqrt(((x - 64) * (x - 64)) + ((z - 64) * (z - 64))) * 1.8f)));
            Camera camera = LookingDown(64, 64, 120);
            byte[] Draw(bool castsShadows) => rig.Render(new Source { Ground = ground, Layers = [gray], CastsShadows = castsShadows, ToSun = Vector3.Normalize(new Vector3(1f, 0.5f, 0f)) }, camera, Settings());

            byte[] lit = Draw(false);
            byte[] shadowed = Draw(true);
            int darker = 0;
            int different = 0;
            for (int i = 0; i < lit.Length; i += 4)
            {
                int before = lit[i] + lit[i + 1] + lit[i + 2];
                int after = shadowed[i] + shadowed[i + 1] + shadowed[i + 2];
                if (after < before - 60)
                {
                    darker++;
                }

                if (after != before)
                {
                    different++;
                }
            }

            Assert.True(darker > 200, $"the hill's shadow darkens {darker} pixels of the ground");
            Assert.True(darker < (Width * Height) / 2, $"and only a part of the ground ({darker} pixels)");
            Assert.True(different >= darker);

            // The side the sun is on is the same either way, far from the shadow (the ground's +x edge), and the shadow is on the -x side of the hill.
            int y = (int)Height / 2;
            Assert.Equal(Pixel(lit, (int)Width - 6, y), Pixel(shadowed, (int)Width - 6, y));
            (int rl, _, _) = Pixel(lit, (int)Width / 2 - 60, y);
            (int rs, _, _) = Pixel(shadowed, (int)Width / 2 - 60, y);
            Assert.True(rs < rl - 40, $"the ground on the far side of the hill is dark ({rs}) where it would be lit ({rl})");
        }
        finally
        {
            gray.Dispose();
        }
    }

    [Fact]
    public void ABoxBehindAHillIsCountedAsHiddenByTheDepthOfTheFrame()
    {
        using var rig = new Rig(Device);
        GpuMaterialResource gray = Layer(rig.Renderer, new Vector3(0.5f));
        try
        {
            var scene = new TestScene();
            int redMaterial = scene.AddMaterial(new MaterialData { BaseColorFactor = new Vector4(1, 0, 0, 1), Unlit = true });
            scene.AddBox(new Vector3(0, 0, 0), new Vector3(2f), redMaterial);
            using RenderScene box = rig.Renderer.CreateScene(scene.ToModel());

            // A wall of ground (a ridge across the middle, 38 m high) between the camera, low at the +z side, and a box on the -z side below its top.
            TerrainData ground = Ground((x, z) => z is >= 60 and <= 68 ? 38f : 2f);
            var camera = new Camera { Position = new Double3(64, 8, 120) };
            camera.LookAt(new Double3(64, 6, 20));
            int Occluded(bool withGround)
            {
                var source = new Source { Ground = withGround ? ground : null, Layers = [gray], Sun = false };
                source.Placements.Add(new Placement(box.Model, new Double3(64, 8, 30), Quaternion.Identity, Vector3.One));
                rig.Render(source, camera, Settings(shadows: false, occlusion: true));
                rig.Render(source, camera, Settings(shadows: false, occlusion: true));
                return rig.Renderer.ReadExactStats()!.Occluded;
            }

            Assert.Equal(0, Occluded(withGround: false));
            Assert.Equal(1, Occluded(withGround: true));
        }
        finally
        {
            gray.Dispose();
        }
    }

    [Fact]
    public void GroundTenThousandKilometresFromTheOriginIsTheSamePictureAsAtTheOrigin()
    {
        TerrainData ground = Ground((x, z) => 6f + (8f * MathF.Sin(x * 0.15f) * MathF.Cos(z * 0.11f)));
        byte[] Draw(double offset, bool shadows)
        {
            using var rig = new Rig(Device);
            GpuMaterialResource gray = Layer(rig.Renderer, new Vector3(0.5f));
            try
            {
                var camera = new Camera { Position = new Double3(64 + offset, 40, 64 + offset), VerticalFov = 0.6f };
                camera.LookAt(new Double3(64 + offset, 0, 20 + offset));
                return rig.Render(new Source { Ground = ground, GroundAt = new Double3(offset, 0, offset), Layers = [gray] }, camera, Settings(shadows));
            }
            finally
            {
                gray.Dispose();
            }
        }

        // The patches, the heights and the lighting come out the same to the bit.
        Assert.Equal(Draw(0, shadows: false), Draw(1e7, shadows: false));

        // The sun's shadow maps are anchored to the world (their texels do not swim when the camera moves), so where the camera is moves their edges by a sub-texel: the pictures are the same but for a few pixels, a level off.
        byte[] origin = Draw(0, shadows: true);
        byte[] far = Draw(1e7, shadows: true);
        int worst = 0;
        int differing = 0;
        for (int i = 0; i < origin.Length; i++)
        {
            int difference = Math.Abs(origin[i] - far[i]);
            worst = Math.Max(worst, difference);
            differing += difference > 0 ? 1 : 0;
        }

        Assert.True(worst <= 4 && differing < origin.Length / 50, $"{differing} values differ, the worst by {worst}");
    }

    [Fact]
    public void ARectEditUploadsOnlyThatRectAndChangesThePicture()
    {
        using var rig = new Rig(Device);
        GpuMaterialResource gray = Layer(rig.Renderer, new Vector3(0.5f));
        try
        {
            TerrainData ground = Ground((_, _) => 4f);
            Camera camera = LookingDown(64, 64, 60);
            var source = new Source { Ground = ground, Layers = [gray] };
            byte[] before = rig.Render(source, camera, Settings());
            GpuTerrain maps = rig.Renderer.TerrainMapsOf(ground)!;
            Assert.Equal(129 * 129, maps.LastHeightSamplesUploaded);

            byte[] again = rig.Render(source, camera, Settings());
            Assert.Equal(0, maps.LastHeightSamplesUploaded);
            Assert.Equal(before, again);

            var raised = new ushort[10 * 10];
            Array.Fill(raised, TerrainData.ToRaw(ground.Asset, 30f));
            ground.SetHeights(new TerrainRect(60, 60, 10, 10), raised);
            byte[] after = rig.Render(source, camera, Settings());
            Assert.Equal(Device.SupportsImageRegionOffsets ? 100 : 129 * 129, maps.LastHeightSamplesUploaded);
            Assert.NotEqual(before, after);

            // The same picture as ground that was made with the edit.
            using var fresh = new Rig(Device);
            GpuMaterialResource freshGray = Layer(fresh.Renderer, new Vector3(0.5f));
            try
            {
                var made = Ground((x, z) => x is >= 60 and < 70 && z is >= 60 and < 70 ? 30f : 4f);
                Assert.Equal(after, fresh.Render(new Source { Ground = made, Layers = [freshGray] }, camera, Settings()));
            }
            finally
            {
                freshGray.Dispose();
            }
        }
        finally
        {
            gray.Dispose();
        }
    }

    [Fact]
    public void TheMapsOfGroundNoTerrainHasAreLetGo()
    {
        using var rig = new Rig(Device);
        GpuMaterialResource gray = Layer(rig.Renderer, new Vector3(0.5f));
        try
        {
            TerrainData ground = Ground((_, _) => 4f);
            rig.Render(new Source { Ground = ground, Layers = [gray] }, LookingDown(), Settings());
            Assert.Equal(1, rig.Renderer.TerrainMapSets);
            rig.Render(new Source(), LookingDown(), Settings());
            Assert.Equal(0, rig.Renderer.TerrainMapSets);
            Assert.Null(rig.Renderer.TerrainMapsOf(ground));
        }
        finally
        {
            gray.Dispose();
        }
    }

    [Fact]
    public void ThePatchesAreCountedAndTheClustersViewColoursThemByLevel()
    {
        using var rig = new Rig(Device);
        GpuMaterialResource gray = Layer(rig.Renderer, new Vector3(0.5f));
        try
        {
            TerrainData ground = Ground((x, z) => 6f + (8f * MathF.Sin(x * 0.15f) * MathF.Cos(z * 0.11f)));
            var camera = new Camera { Position = new Double3(10, 12, 120) };
            camera.LookAt(new Double3(64, 4, 40));
            var source = new Source { Ground = ground, Layers = [gray] };
            RenderSettings normal = Settings();
            byte[] plain = rig.Render(source, camera, normal);
            Assert.True(rig.Renderer.LastStats!.TerrainPatches >= 4, $"{rig.Renderer.LastStats.TerrainPatches} patches");
            Assert.False(rig.Renderer.LastStats.TerrainCapped);

            RenderSettings debug = Settings();
            debug.Debug = DebugView.Clusters;
            byte[] levels = rig.Render(source, camera, debug);
            Assert.NotEqual(plain, levels);
            var colours = new HashSet<(byte, byte, byte)>();
            for (int i = 0; i < levels.Length; i += 4)
            {
                colours.Add(((byte)(levels[i] / 32), (byte)(levels[i + 1] / 32), (byte)(levels[i + 2] / 32)));
            }

            Assert.True(colours.Count > 3, $"{colours.Count} colours");

            // The views that draw the geometry, and those of its cost: the ground is in each, unlike the others (Docs/engine/graphics/debug-views.md).
            byte[]? last = null;
            foreach (DebugView view in new[] { DebugView.LodLevels, DebugView.Wireframe, DebugView.Overdraw, DebugView.TextureDensity, DebugView.WorldNormals })
            {
                debug.Debug = view;
                byte[] image = rig.Render(source, camera, debug);
                (byte R, byte G, byte B) corner = (image[0], image[1], image[2]);
                int covered = 0;
                for (int i = 0; i < image.Length; i += 4)
                {
                    covered += Math.Abs(image[i] - corner.R) + Math.Abs(image[i + 1] - corner.G) + Math.Abs(image[i + 2] - corner.B) > 20 ? 1 : 0;
                }

                Assert.True(covered > image.Length / 4 / 20, $"{view}: {covered} pixels are not the background");
                Assert.NotEqual(last, image);
                last = image;
            }
        }
        finally
        {
            gray.Dispose();
        }
    }
}
