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
/// Ray tracing over terrains (<c>TerrainRayTracing.cs</c>): the sun's shadow of a hill falls where the shadow maps have it, the path tracer and the probes of global illumination see the ground and its colour, a
/// hole lets a ray through, and an edit builds again only the tiles it touched. GPU tests, which skip on a device that cannot trace rays.
/// </summary>
public class TerrainRayTracingTests(GpuFixture gpu) : GpuTest(gpu)
{
    private const uint Width = 160;
    private const uint Height = 120;

    private static readonly string s_shaderCache = GpuFixture.ShaderCacheFolder;

    private void RequireRayQuery()
    {
        if (!Device.SupportsRayQuery)
        {
            Assert.Skip($"{Device.Name} cannot trace rays (acceleration structures and ray queries).");
        }
    }

    private sealed class Source : IRenderSource
    {
        public List<Placement> Placements { get; } = [];

        public List<GpuLight> Lights { get; } = [];

        public List<GiVolumeSource> Volumes { get; } = [];

        public TerrainData? Ground { get; set; }

        public GpuMaterialResource?[] Layers { get; set; } = [];

        public bool CastsShadows { get; set; } = true;

        public Vector3 ToSun { get; set; } = Vector3.Normalize(new Vector3(1f, 0.5f, 0f));

        public float Sun { get; set; } = 8f;

        public Vector3 Ambient { get; set; } = new(0.12f);

        public void Gather(SceneGather into, Double3 camera)
        {
            into.Placements.AddRange(Placements);
            into.GiVolumes.AddRange(Volumes);
            foreach (GpuLight light in Lights)
            {
                into.Lights.Add(light);
                into.LightCastsShadows.Add(true);
            }
            if (Ground is { } ground)
            {
                into.Terrains.Add(new TerrainPlacement(1, default, ground, CastsShadows, into.TerrainLayers.Count));
                into.TerrainLayers.AddRange(Layers);
            }

            into.AmbientSky = Ambient;
            into.AmbientGround = Ambient;
            into.SunDirection = ToSun;
            into.SunColor = new Vector3(Sun);
            into.SunCastsShadows = Sun > 0f;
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
            _loop = device.CreateFrameLoop();
            _target = device.CreateImage(new ImageDescription(PixelFormat.R8G8B8A8Unorm, Width, Height, ImageUsage.ColorAttachment), "Terrain ray tracing target");
        }

        public SceneRenderer Renderer { get; }

        public GpuMaterialResource Layer(Vector3 color) => Renderer.CreateMaterial(new MaterialData { BaseColorFactor = new Vector4(color, 1f), MetallicFactor = 0f, RoughnessFactor = 0.9f });

        public byte[] Render(IRenderSource source, Camera camera, RenderSettings settings, int frames = 1)
        {
            for (int i = 0; i < frames; i++)
            {
                Frame frame = _loop.BeginFrame()!;
                Renderer.RenderSource(frame, source, camera, RenderTarget.Offscreen(_target), settings, null);
                _loop.EndFrame(frame);
            }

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

    private static RenderSettings Settings(bool rayShadows = false, bool pathTracing = false, bool rayTracing = false) => new()
    {
        ExposureMode = ExposureMode.Fixed,
        Ev100 = 2f,
        Tonemapper = Tonemapper.PbrNeutral,
        ShadowDistance = 250f,
        Taa = false,
        Gtao = false,
        OcclusionCulling = false,
        RayTracedShadows = rayShadows,
        SunAngularDiameter = 0f,
        PathTracing = pathTracing,
        RayTracing = rayTracing ? RayTracingMode.On : RayTracingMode.Off,
    };

    private static TerrainData Ground(Func<int, int, float> height, int samples = 129, float size = 128f, TerrainMap? holes = null)
    {
        var asset = new TerrainAsset
        {
            HeightsFile = "ground.heights.png",
            Size = size,
            Samples = samples,
            MinHeight = 0f,
            MaxHeight = 40f,
            Layers = [new TerrainLayer(AssetRef.FromPath("res://layer0.wmat"), 8f)],
        };
        var heights = new ushort[samples * samples];
        for (int z = 0; z < samples; z++)
        {
            for (int x = 0; x < samples; x++)
            {
                heights[(z * samples) + x] = TerrainData.ToRaw(asset, height(x, z));
            }
        }

        return new TerrainData(asset, heights, null, holes);
    }

    private static Camera LookingDown(double x = 64, double z = 64, double height = 120)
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

    private static bool[] Darkened(byte[] lit, byte[] shadowed)
    {
        var darker = new bool[lit.Length / 4];
        for (int i = 0; i < darker.Length; i++)
        {
            darker[i] = shadowed[i * 4] + shadowed[(i * 4) + 1] + shadowed[(i * 4) + 2] < lit[i * 4] + lit[(i * 4) + 1] + lit[(i * 4) + 2] - 60;
        }

        return darker;
    }

    [Fact]
    public void TheRayTracedSunShadowOfAHillFallsWhereTheShadowMapsHaveIt()
    {
        RequireRayQuery();
        using var rig = new Rig(Device);
        using GpuMaterialResource gray = rig.Layer(new Vector3(0.6f));
        TerrainData ground = Ground((x, z) => Math.Max(2f, 36f - (MathF.Sqrt(((x - 64) * (x - 64)) + ((z - 64) * (z - 64))) * 1.8f)));
        Camera camera = LookingDown();
        byte[] Draw(bool casts, bool traced) => rig.Render(new Source { Ground = ground, Layers = [gray], CastsShadows = casts }, camera, Settings(rayShadows: traced));

        bool[] raster = Darkened(Draw(false, false), Draw(true, false));
        byte[] lit = Draw(false, true);
        bool[] traced = Darkened(lit, Draw(true, true));
        Assert.True(rig.Renderer.RayTracingStats.TerrainTiles > 0);

        int both = raster.Zip(traced).Count(p => p.First && p.Second);
        int either = raster.Zip(traced).Count(p => p.First || p.Second);
        Assert.True(raster.Count(b => b) > 200, $"the shadow maps darken {raster.Count(b => b)} pixels");
        Assert.True(both > either * 0.75, $"the two shadows overlap: {both} of {either} pixels (maps {raster.Count(b => b)}, rays {traced.Count(b => b)})");

        // A terrain that casts no shadows is passed by the shadow rays: the far side of the hill is as bright as the near one's open ground.
        Assert.True(Pixel(lit, (int)Width / 2 - 45, (int)Height / 2).R > 60, "without casting, the ground behind the hill is lit");
    }

    [Fact]
    public void AHoleLetsAShadowRayThrough()
    {
        RequireRayQuery();
        using var rig = new Rig(Device);
        using GpuMaterialResource gray = rig.Layer(new Vector3(0.5f));
        var scene = new TestScene();
        int white = scene.AddMaterial(new MaterialData { BaseColorFactor = new Vector4(0.8f, 0.8f, 0.8f, 1f), MetallicFactor = 0f, RoughnessFactor = 1f });
        scene.AddBox(new Vector3(0, 0, 0), new Vector3(100f, 1f, 100f), white);
        using RenderScene floor = rig.Renderer.CreateScene(scene.ToModel());

        // A roof of ground 20 m up with a hole of 32 m in the middle, the floor at 0 under it, the sun straight above and the camera between.
        var holes = new byte[64 * 64];
        Array.Fill(holes, (byte)255);
        for (int z = 24; z < 40; z++)
        {
            holes.AsSpan((z * 64) + 24, 16).Clear();
        }

        var camera = new Camera { Position = new Double3(64, 16, 64), VerticalFov = 1.6f };
        camera.LookAt(new Double3(64, 0, 63.99));
        byte[] Draw(TerrainMap? map)
        {
            var source = new Source { Ground = Ground((_, _) => 20f, holes: map), Layers = [gray], ToSun = Vector3.Normalize(new Vector3(0.001f, 1f, 0f)) };
            source.Placements.Add(new Placement(floor.Model, new Double3(64, -0.5, 64), Quaternion.Identity, Vector3.One));
            return rig.Render(source, camera, Settings(rayShadows: true));
        }

        int open = Pixel(Draw(new TerrainMap(64, 64, 1, holes)), (int)Width / 2, (int)Height / 2).R;
        int closed = Pixel(Draw(null), (int)Width / 2, (int)Height / 2).R;
        Assert.True(open > closed + 60, $"the floor under the hole is sunlit ({open}) and under the whole ground it is not ({closed})");
    }

    [Fact]
    public void ThePathTracerSeesTheGroundAndItsColour()
    {
        RequireRayQuery();
        using var rig = new Rig(Device);
        using GpuMaterialResource red = rig.Layer(new Vector3(0.8f, 0.05f, 0.05f));
        var source = new Source { Ground = Ground((_, _) => 2f), Layers = [red], ToSun = Vector3.Normalize(new Vector3(0.3f, 1f, 0.2f)), Ambient = new Vector3(0.5f) };
        byte[] image = rig.Render(source, LookingDown(), Settings(pathTracing: true), frames: 16);
        (int r, int g, int b) = Pixel(image, (int)Width / 2, (int)Height / 2);
        Assert.True(r > 80 && g < r / 2 && b < r / 2, $"the ground is red, not sky: {r},{g},{b}");
        Assert.True(rig.Renderer.RayTracingStats.TerrainTiles > 0);
    }

    /// <summary>Ground that casts no shadows is there all the same for the rays that look for a surface.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AProbeAboveColouredGroundPicksUpItsColour(bool castsShadows)
    {
        RequireRayQuery();
        using var rig = new Rig(Device);
        using GpuMaterialResource red = rig.Layer(new Vector3(0.9f, 0.05f, 0.05f));
        using GpuMaterialResource green = rig.Layer(new Vector3(0.05f, 0.9f, 0.05f));
        var scene = new TestScene();
        int white = scene.AddMaterial(new MaterialData { BaseColorFactor = new Vector4(0.8f, 0.8f, 0.8f, 1f), MetallicFactor = 0f, RoughnessFactor = 1f });
        scene.AddBox(new Vector3(0, 0, 0), new Vector3(4f, 4f, 4f), white);
        using RenderScene box = rig.Renderer.CreateScene(scene.ToModel());

        // A white box above the ground, seen from the side: its side and what the sun does not reach are lit by what comes up from the ground.
        var camera = new Camera { Position = new Double3(64, 5, 76), VerticalFov = 0.6f };
        camera.LookAt(new Double3(64, 5, 64));
        (int R, int G, int B) Side(GpuMaterialResource layer)
        {
            var source = new Source { Ground = Ground((_, _) => 1f), Layers = [layer], ToSun = Vector3.UnitY, Ambient = Vector3.Zero, CastsShadows = castsShadows };
            source.Volumes.Add(new GiVolumeSource(1, new Double3(64, 5, 64), new GiVolume { Size = new Vector3(16f, 10f, 16f), ProbeSpacing = 2f }));
            source.Placements.Add(new Placement(box.Model, new Double3(64, 5, 64), Quaternion.Identity, Vector3.One));
            return Pixel(rig.Render(source, camera, Settings(), frames: 48), (int)Width / 2, (int)Height / 2);
        }

        (int r0, int g0, _) = Side(red);
        (int r1, int g1, _) = Side(green);
        Assert.True(r0 > g0 + 10, $"above red ground the box's side is reddish: {r0},{g0}");
        Assert.True(g1 > r1 + 10, $"above green ground it is greenish: {r1},{g1}");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AReflectionShowsTheGroundWhetherOrNotItCastsShadows(bool castsShadows)
    {
        RequireRayQuery();
        using var rig = new Rig(Device);
        using GpuMaterialResource red = rig.Layer(new Vector3(0.9f, 0.05f, 0.05f));
        var scene = new TestScene();
        int mirror = scene.AddMaterial(new MaterialData { BaseColorFactor = Vector4.One, MetallicFactor = 1f, RoughnessFactor = 0.05f });
        scene.AddBox(new Vector3(0, 0, 0), new Vector3(4f, 4f, 4f), mirror);
        using RenderScene box = rig.Renderer.CreateScene(scene.ToModel());

        // A mirror box above the ground, seen from above: the lower part of its side shows the ground before it.
        var camera = new Camera { Position = new Double3(64, 9, 76), VerticalFov = 0.6f };
        camera.LookAt(new Double3(64, 5, 66));
        var source = new Source { Ground = Ground((_, _) => 1f), Layers = [red], ToSun = Vector3.UnitY, CastsShadows = castsShadows };
        source.Placements.Add(new Placement(box.Model, new Double3(64, 5, 64), Quaternion.Identity, Vector3.One));
        RenderSettings settings = Settings();
        settings.RayTracedReflections = true;

        (int r, int g, int b) = Pixel(rig.Render(source, camera, settings), (int)Width / 2, (int)Height / 2);

        Assert.True(r > g + 40 && r > b + 40, $"{r},{g},{b}");
    }

    [Fact]
    public void AnEditBuildsOnlyTheTilesItTouched()
    {
        RequireRayQuery();
        using var rig = new Rig(Device);
        using GpuMaterialResource gray = rig.Layer(new Vector3(0.5f));
        TerrainData ground = Ground((_, _) => 4f, samples: 513, size: 512f);   // a quad every 2 samples: 256 quads, 4 x 4 tiles of 128 samples
        var source = new Source { Ground = ground, Layers = [gray] };
        Camera camera = LookingDown(256, 256, 200);
        RenderSettings settings = Settings(rayTracing: true);
        RayTracingStats Draw()
        {
            rig.Render(source, camera, settings);
            return rig.Renderer.RayTracingStats;
        }

        RayTracingStats first = Draw();
        Assert.Equal((16, 16), (first.TerrainBlasBuilt, first.TerrainTiles));
        Assert.Equal(0, Draw().TerrainBlasBuilt);

        var values = new ushort[10 * 10];
        Array.Fill(values, TerrainData.ToRaw(ground.Asset, 20f));
        ground.SetHeights(new TerrainRect(60, 60, 10, 10), values);
        RayTracingStats inside = Draw();
        Assert.Equal((1, 16), (inside.TerrainBlasBuilt, inside.TerrainTiles));

        ground.SetHeights(new TerrainRect(123, 123, 10, 10), values);   // over the corner four tiles share
        Assert.Equal(4, Draw().TerrainBlasBuilt);
        Assert.Equal(0, Draw().TerrainBlasBuilt);

        var holes = new byte[512 * 512];
        Array.Fill(holes, (byte)255);
        TerrainData holed = Ground((_, _) => 4f, samples: 513, size: 512f, holes: new TerrainMap(512, 512, 1, holes));
        source.Ground = holed;
        Assert.Equal(16, Draw().TerrainBlasBuilt);
        var cut = new byte[20 * 20];
        holed.SetHoles(new TerrainRect(300, 40, 20, 20), cut);
        Assert.Equal(1, Draw().TerrainBlasBuilt);
    }

    [Fact]
    public void AHillCastsIntoTheShadowTileOfASpotLight()
    {
        using var rig = new Rig(Device);
        using GpuMaterialResource gray = rig.Layer(new Vector3(0.6f));
        TerrainData ground = Ground((x, z) => Math.Max(2f, 20f - (MathF.Sqrt(((x - 64) * (x - 64)) + ((z - 64) * (z - 64))) * 1.8f)));
        Camera camera = LookingDown();
        byte[] Draw(bool casts)
        {
            var source = new Source { Ground = ground, Layers = [gray], CastsShadows = casts, Sun = 0f, Ambient = new Vector3(0.02f) };
            source.Lights.Add(new GpuLight
            {
                PositionRadius = new Vector4(new Vector3(94, 18, 64) - camera.Position.RelativeTo(default), 70f),
                ColorType = new Vector4(30000f, 30000f, 30000f, 1f),
                DirectionCone = new Vector4(Vector3.Normalize(new Vector3(-1f, -0.45f, 0f)), MathF.Cos(0.7f)),
                Spot = new Vector4(1f / (MathF.Cos(0.5f) - MathF.Cos(0.7f)), -MathF.Cos(0.7f) / (MathF.Cos(0.5f) - MathF.Cos(0.7f)), -1f, 0f),
            });
            return rig.Render(source, camera, Settings(), frames: 2);
        }

        int darker = Darkened(Draw(false), Draw(true)).Count(b => b);
        Assert.True(darker > 100, $"the hill's shadow from the spot light darkens {darker} pixels");
    }
}
