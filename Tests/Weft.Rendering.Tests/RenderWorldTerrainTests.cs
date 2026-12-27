using System;
using System.IO;
using System.Linq;
using System.Numerics;
using Weft.Content;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Content.Terrain;
using Weft.Core.Assets;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Graphics;
using Weft.Graphics.Tests;
using Xunit;

namespace Weft.Rendering.Tests;

/// <summary>A world's <see cref="Terrain"/> components as the renderer draws them (<see cref="RenderWorld"/> gathers them with the <see cref="TerrainLibrary"/> and the layers' materials of the <see cref="MaterialLibrary"/>).</summary>
public class RenderWorldTerrainTests(GpuFixture gpu) : GpuTest(gpu)
{
    private const uint Width = 96;
    private const uint Height = 64;

    private sealed class TempProject : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "weft-terrain-render-" + Guid.NewGuid().ToString("N"));

        public TempProject()
        {
            Directory.CreateDirectory(_root);
            Files = new VirtualFileSystem();
            Files.Mount("res://", new DirectorySource(_root, writable: true));
            Content = new ContentLoader(Files);
        }

        public VirtualFileSystem Files { get; }

        public ContentLoader Content { get; }

        public void Write(string relativePath, string content)
        {
            string full = Path.Combine(_root, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }

        public void Dispose()
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
    }

    // A flat terrain 64 m square at 10 m, with the document and its heightmap written to the project, whose one layer is `material`.
    private static void WriteGround(TempProject project, string material)
    {
        var asset = new TerrainAsset { HeightsFile = "ground.heights.png", Size = 64f, Samples = 129, MinHeight = 0f, MaxHeight = 40f, Layers = [new TerrainLayer(AssetRef.FromPath(material), 4f)] };
        var heights = new ushort[129 * 129];
        Array.Fill(heights, TerrainData.ToRaw(asset, 10f));
        var data = new TerrainData(asset, heights);
        data.SetHeights(new TerrainRect(0, 0, 129, 129), heights);   // an edit marks the map to be written
        project.Write("ground.wter", $"""<Terrain version="1" size="64" samples="129" minHeight="0" maxHeight="40"><Heights file="ground.heights.png"/><Layer material="{material}" tiling="4"/></Terrain>""");
        data.Save(project.Files, "res://ground.wter");
    }

    private (byte R, byte G, byte B) CenterOf(Action<World, TerrainLibrary, MaterialLibrary> arrange, bool withLibrary = true, string material = "res://materials/red.wmat")
    {
        using var project = new TempProject();
        project.Write("materials/red.wmat", """<Material version="1"><Color name="baseColor" value="1 0.02 0.02 1"/><Float name="metallic" value="0"/><Float name="roughness" value="0.9"/></Material>""");
        WriteGround(project, material);
        using var renderer = new SceneRenderer(Device, cacheDirectory: GpuFixture.ShaderCacheFolder);
        using var models = new ModelLibrary(project.Files, project.Content);
        using var materials = new MaterialLibrary(project.Files, project.Content);
        using var terrains = new TerrainLibrary(project.Files, project.Content);
        using var world = new World();
        terrains.World = world;
        var caps = new TextureCaps(Device.SupportsBc, Device.SupportsAstc);
        models.Attach(renderer, caps);
        materials.Attach(renderer, caps);
        arrange(world, terrains, materials);
        using var view = new RenderWorld(world, models, materials: materials, terrain: withLibrary ? terrains : null) { WaitForModels = true, DefaultSunColor = new Vector3(8f), DefaultSunDirection = Vector3.Normalize(new Vector3(0.3f, 1f, 0.2f)) };
        using GpuImage target = Device.CreateImage(new ImageDescription(PixelFormat.R8G8B8A8Unorm, Width, Height, ImageUsage.ColorAttachment), "Terrain world");
        using FrameLoop loop = Device.CreateFrameLoop(framesInFlight: 1);
        var camera = new Camera { Position = new Double3(32, 30, 32), VerticalFov = 0.8f };
        camera.LookAt(new Double3(32, 10, 31.99));
        var settings = new RenderSettings { ExposureMode = ExposureMode.Fixed, Ev100 = 2f, Tonemapper = Tonemapper.PbrNeutral, Shadows = false, Gtao = false, Taa = false, Bloom = false };
        world.Progress(0f);
        Frame frame = loop.BeginFrame()!;
        renderer.Render(frame, view, camera, RenderTarget.Offscreen(target), settings);
        loop.EndFrame(frame);
        loop.WaitIdle();
        byte[] pixels = Device.ReadImage(target, ImageState.TransferSource);
        int center = ((((int)Height / 2) * (int)Width) + ((int)Width / 2)) * 4;
        return (pixels[center], pixels[center + 1], pixels[center + 2]);
    }

    [Fact]
    public void ADisposedViewLeavesNoQueryInTheWorld()
    {
        using var project = new TempProject();
        using var models = new ModelLibrary(project.Files, project.Content);
        using var materials = new MaterialLibrary(project.Files, project.Content);
        using var terrains = new TerrainLibrary(project.Files, project.Content);
        using var world = new World();
        var view = new RenderWorld(world, models, materials: materials, terrain: terrains);
        Query[] queries = [.. typeof(RenderWorld).GetFields(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).Select(field => field.GetValue(view)).OfType<Query>()];
        Assert.Equal(7, queries.Length);
        view.Dispose();
        Assert.All(queries, query => Assert.True(query.IsDisposed));
    }

    private static void AddGround(World world, TerrainLibrary terrains, bool disabled = false, bool noShadows = false)
    {
        var ground = world.CreateEntity("ground");
        world.Set(ground, Transform.Identity);
        world.Set(ground, new Terrain { Asset = terrains.Load("res://ground.wter"), Disabled = disabled, NoShadows = noShadows });
    }

    [Fact]
    public void ATerrainComponentIsDrawnWithItsLayersMaterial()
    {
        (byte r, byte g, byte b) = CenterOf((world, terrains, _) => AddGround(world, terrains));
        Assert.True(r > 100 && g < 60 && b < 60, $"the ground is red: {r},{g},{b}");
    }

    [Fact]
    public void ADisabledTerrainAndAWorldViewWithoutTheLibraryDrawNothing()
    {
        (byte r, byte g, byte b) = CenterOf((world, terrains, _) => AddGround(world, terrains, disabled: true));
        Assert.False(r > 100 && g < 60 && b < 60, $"a disabled terrain is not drawn: {r},{g},{b}");
        (byte r2, byte g2, byte b2) = CenterOf((world, terrains, _) => AddGround(world, terrains), withLibrary: false);
        Assert.False(r2 > 100 && g2 < 60 && b2 < 60, $"without a library there is no ground: {r2},{g2},{b2}");
    }

    [Fact]
    public void ALayerWhoseMaterialIsMissingIsDrawnGrey()
    {
        (byte r, byte g, byte b) = CenterOf((world, terrains, _) => AddGround(world, terrains), material: "res://materials/gone.wmat");
        Assert.True(Math.Abs(r - g) < 25 && Math.Abs(g - b) < 25 && r > 40, $"grey: {r},{g},{b}");
    }
}
