using System;
using System.IO;
using System.Numerics;
using System.Threading;
using Weft.Content;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Core.Graphics;
using Weft.Ecs;
using Weft.Graphics;
using Weft.Graphics.Tests;
using Weft.Reflection;
using Xunit;

namespace Weft.Rendering.Tests;

public class MaterialRenderingTests(GpuFixture gpu) : GpuTest(gpu)
{
    private const int Width = 64;
    private const int Height = 64;

    private sealed class TempProject : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "weft-mat-render-" + Guid.NewGuid().ToString("N"));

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

        /// <summary>An image of one color with the UID its <c>.wimp</c> gives it.</summary>
        public void WriteImage(string relativePath, byte r, byte g, byte b, string uid, int size = 4)
        {
            byte[] pixels = new byte[size * size * 4];
            for (int i = 0; i < pixels.Length; i += 4)
            {
                (pixels[i], pixels[i + 1], pixels[i + 2], pixels[i + 3]) = (r, g, b, 255);
            }

            Write(relativePath + ".wimp", $"<Import uid=\"uid://{uid}\"/>");
            File.WriteAllBytes(Path.Combine(_root, relativePath), Png.Encode(size, size, pixels));
        }

        public void Dispose()
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
    }

    private static ModelData SingleQuadModel()
    {
        var vertices = new Vertex[]
        {
            new() { Position = new(-1f, -1f, 0f), Normal = Vector3.UnitZ, Tangent = new(1f, 0f, 0f, 1f), Uv0 = new(0f, 0f) },
            new() { Position = new(1f, -1f, 0f), Normal = Vector3.UnitZ, Tangent = new(1f, 0f, 0f, 1f), Uv0 = new(1f, 0f) },
            new() { Position = new(1f, 1f, 0f), Normal = Vector3.UnitZ, Tangent = new(1f, 0f, 0f, 1f), Uv0 = new(1f, 1f) },
            new() { Position = new(-1f, 1f, 0f), Normal = Vector3.UnitZ, Tangent = new(1f, 0f, 0f, 1f), Uv0 = new(0f, 1f) },
        };
        var mesh = new MeshData(
            "Quad",
            vertices,
            [0, 1, 2, 0, 2, 3],
            0,
            new(-1f, -1f, 0f),
            new(1f, 1f, 0f));
        return new ModelData
        {
            Name = "QuadModel",
            Meshes = [mesh],
            Instances = [new MeshInstance(0, Matrix4x4.Identity)],
            Materials = [new MaterialData { Name = "DefaultWhite", BaseColorFactor = Vector4.One }],
            Textures = [],
            Lights = [],
            BoundsMin = mesh.BoundsMin,
            BoundsMax = mesh.BoundsMax,
        };
    }

    private static (byte R, byte G, byte B) RenderCenterPixel(GraphicsDevice device, SceneRenderer renderer, IRenderSource source)
    {
        using GpuImage target = device.CreateImage(new ImageDescription(PixelFormat.R8G8B8A8Unorm, Width, Height, ImageUsage.ColorAttachment | ImageUsage.TransferSource), "MatOut");
        using FrameLoop loop = device.CreateFrameLoop(framesInFlight: 1);
        var camera = new Camera { Position = new(0, 0, 2.5), Pitch = 0f, Yaw = 0f };
        var settings = new RenderSettings
        {
            ExposureMode = ExposureMode.Fixed,
            Ev100 = 0f,
            Tonemapper = Tonemapper.PbrNeutral,
            Shadows = false,
            Gtao = false,
            Taa = false,
            Bloom = false,
        };

        Frame frame = loop.BeginFrame()!;
        if (source is RenderScene scene)
        {
            renderer.Render(frame, scene, camera, RenderTarget.Offscreen(target), settings);
        }
        else if (source is RenderWorld world)
        {
            renderer.Render(frame, world, camera, RenderTarget.Offscreen(target), settings);
        }

        loop.EndFrame(frame);
        device.WaitIdle();
        byte[] pixels = device.ReadImage(target, ImageState.TransferSource);
        int center = ((Height / 2) * Width + (Width / 2)) * 4;
        return (pixels[center], pixels[center + 1], pixels[center + 2]);
    }

    /// <summary>A texture has a wrap mode for each of its axes (glTF's <c>wrapS</c> and <c>wrapT</c>): one that repeats across is not repeated up and down for it.</summary>
    [Theory]
    [InlineData(TextureWrap.Repeat, TextureWrap.ClampToEdge, false)]
    [InlineData(TextureWrap.ClampToEdge, TextureWrap.Repeat, true)]
    public void ATextureWrapsItsOwnWayAcrossItsHeight(TextureWrap u, TextureWrap v, bool top)
    {
        // Red above, green below, read a quarter past the bottom: repeated that is red, clamped it is the last row.
        byte[] texels = [255, 0, 0, 255, 255, 0, 0, 255, 0, 255, 0, 255, 0, 255, 0, 255];
        var texture = new TextureData("halves", PixelFormat.R8G8B8A8Unorm, 2, 2, [texels], srgb: false, new SamplerData(TextureFilter.Nearest, false, u, v));
        ModelData quad = SingleQuadModel();
        MeshData mesh = quad.Meshes[0];
        for (int i = 0; i < mesh.Vertices.Length; i++)
        {
            mesh.Vertices[i].Uv0 = new Vector2(0.25f, 1.25f);
        }

        var model = new ModelData
        {
            Name = "wrap",
            Meshes = quad.Meshes,
            Instances = quad.Instances,
            Materials = [new MaterialData { Name = "m", Unlit = true, BaseColorTexture = new TextureRef(0, 0, Vector2.Zero, Vector2.One, 0f) }],
            Textures = [texture],
            Lights = [],
            BoundsMin = quad.BoundsMin,
            BoundsMax = quad.BoundsMax,
        };
        using var renderer = new SceneRenderer(Device, cacheDirectory: GpuFixture.ShaderCacheFolder);
        using RenderScene scene = renderer.CreateScene(model);

        (byte r, byte g, _) = RenderCenterPixel(Device, renderer, scene);

        Assert.True(top ? r > 200 && g < 50 : r < 50 && g > 200, $"({r},{g})");
    }

    [Fact]
    public void MaterialOverrideChangesRenderedColor()
    {
        using (var renderer = new SceneRenderer(Device, cacheDirectory: GpuFixture.ShaderCacheFolder))
        using (RenderScene scene = renderer.CreateScene(SingleQuadModel()))
        {
            (byte r0, byte g0, byte b0) = RenderCenterPixel(Device, renderer, scene);
            Assert.True(r0 > 30 && g0 > 30 && b0 > 30, $"Expected ambient-lit default, got ({r0},{g0},{b0})");

            using GpuMaterialResource redMat = renderer.CreateMaterial(new MaterialData
            {
                Name = "RedUnlit",
                BaseColorFactor = new Vector4(1f, 0f, 0f, 1f),
                Unlit = true,
            });
            scene.MaterialOverride = redMat;

            (byte r1, byte g1, byte b1) = RenderCenterPixel(Device, renderer, scene);
            Assert.True(r1 > 200 && g1 < 50 && b1 < 50, $"Expected red override, got ({r1},{g1},{b1})");
        }
    }

    [Fact]
    public void MaterialLibraryResolvesInheritanceAndHotReloadsChildrenInRenderWorld()
    {
        using var project = new TempProject();
        project.Write("shaders/lit.slang", "// dummy shader");
        project.Write("materials/base.wmat", """
            <Material version="1" shader="res://shaders/lit.slang">
              <Color name="baseColor" value="0 1 0 1"/>
              <Bool name="unlit" value="true"/>
            </Material>
            """);
        project.Write("materials/child.wmat", """
            <Material version="1" parent="res://materials/base.wmat"/>
            """);

        using (var renderer = new SceneRenderer(Device, cacheDirectory: GpuFixture.ShaderCacheFolder))
        using (var models = new ModelLibrary(project.Files, project.Content))
        using (var materials = new MaterialLibrary(project.Files, project.Content))
        using (var world = new World())
        using (var renderWorld = new RenderWorld(world, models, materials: materials) { WaitForModels = true })
        {
            var caps = new TextureCaps(Device.SupportsBc, Device.SupportsAstc);
            models.Attach(renderer, caps);
            materials.Attach(renderer, caps);

            uint modelId = models.Add(SingleQuadModel());
            uint matId = materials.Load("res://materials/child.wmat");
            var entity = world.CreateEntity("Quad");
            world.Set(entity, Transform.Identity);
            world.Set(entity, new ModelRenderer { Model = modelId, Material = matId });
            world.Progress(0f);

            (byte r0, byte g0, byte b0) = RenderCenterPixel(Device, renderer, renderWorld);
            Assert.True(g0 > 200 && r0 < 50 && b0 < 50, $"Expected green inherited material, got ({r0},{g0},{b0})");

            // Edit parent material to blue and reload via MaterialLibrary
            project.Write("materials/base.wmat", """
                <Material version="1" shader="res://shaders/lit.slang">
                  <Color name="baseColor" value="0 0 1 1"/>
                  <Bool name="unlit" value="true"/>
                </Material>
                """);
            Assert.True(materials.Reload("res://materials/base.wmat"));

            (byte r1, byte g1, byte b1) = RenderCenterPixel(Device, renderer, renderWorld);
            Assert.True(b1 > 200 && r1 < 50 && g1 < 50, $"Expected blue after parent reload, got ({r1},{g1},{b1})");
        }
    }

    /// <summary>A material library on a renderer, and a quad that one of its materials is drawn on.</summary>
    private sealed class Rig : IDisposable
    {
        private readonly GraphicsDevice _device;
        private readonly ModelLibrary _models;
        private readonly World _world = new();
        private readonly RenderWorld _view;
        private readonly Entity _quad;

        public Rig(GraphicsDevice device, TempProject project, bool wait = true)
        {
            _device = device;
            Renderer = new SceneRenderer(device, cacheDirectory: GpuFixture.ShaderCacheFolder);
            _models = new ModelLibrary(project.Files, project.Content);
            Materials = new MaterialLibrary(project.Files, project.Content);
            _view = new RenderWorld(_world, _models, materials: Materials) { WaitForModels = wait };
            var caps = new TextureCaps(device.SupportsBc, device.SupportsAstc);
            _models.Attach(Renderer, caps);
            Materials.Attach(Renderer, caps);
            Model = _models.Add(SingleQuadModel());
            _quad = _world.CreateEntity("Quad");
            _world.Set(_quad, Transform.Identity);
        }

        public SceneRenderer Renderer { get; }

        public MaterialLibrary Materials { get; }

        public uint Model { get; }

        public (byte R, byte G, byte B) Draw(uint material)
        {
            _world.Set(_quad, new ModelRenderer { Model = Model, Material = material });
            _world.Progress(0f);
            return RenderCenterPixel(_device, Renderer, _view);
        }

        public void Dispose()
        {
            _view.Dispose();
            _world.Dispose();
            Materials.Dispose();
            _models.Dispose();
            Renderer.Dispose();
        }
    }

    private static string Unlit(string color) => $"""
        <Material version="1">
          <Color name="baseColor" value="{color}"/>
          <Bool name="unlit" value="true"/>
        </Material>
        """;

    [Theory]
    [InlineData(null)]
    [InlineData("<Material version=")]
    public void AMaterialWhoseParentWasMissingOrBrokenComesBackWhenTheParentIsFixed(string? before)
    {
        using var project = new TempProject();
        project.Write("materials/child.wmat", """<Material version="1" parent="res://materials/base.wmat"/>""");
        if (before is not null)
        {
            project.Write("materials/base.wmat", before);
        }

        using var rig = new Rig(Device, project);
        uint child = rig.Materials.Load("res://materials/child.wmat");
        rig.Draw(child);
        Assert.Null(rig.Materials.FindBlocking(child));

        project.Write("materials/base.wmat", Unlit("0 1 0 1"));
        Assert.True(rig.Materials.Reload("res://materials/base.wmat"));

        (byte r, byte g, byte b) = rig.Draw(child);
        Assert.True(g > 200 && r < 50 && b < 50, $"({r},{g},{b})");
    }

    [Fact]
    public void AMaterialGivenAParentThatIsBrokenKeepsWhatItHadAndFollowsTheNewParentToo()
    {
        using var project = new TempProject();
        project.Write("materials/m.wmat", Unlit("1 0 0 1"));
        project.Write("materials/base.wmat", "<Material");
        using var rig = new Rig(Device, project);
        uint id = rig.Materials.Load("res://materials/m.wmat");
        Assert.True(rig.Draw(id) is { R: > 200, G: < 50 });

        project.Write("materials/m.wmat", """<Material version="1" parent="res://materials/base.wmat"/>""");
        Assert.False(rig.Materials.Reload("res://materials/m.wmat"));
        Assert.True(rig.Draw(id) is { R: > 200, G: < 50 });

        project.Write("materials/base.wmat", Unlit("0 1 0 1"));
        Assert.True(rig.Materials.Reload("res://materials/base.wmat"));
        Assert.True(rig.Draw(id) is { R: < 50, G: > 200 });
    }

    [Fact]
    public void OneBrokenChildDoesNotKeepTheOthersFromBeingReloaded()
    {
        using var project = new TempProject();
        project.Write("materials/base.wmat", Unlit("1 0 0 1"));
        string child = """<Material version="1" parent="res://materials/base.wmat"/>""";
        var ids = new uint[3];
        using var rig = new Rig(Device, project);
        for (int i = 0; i < ids.Length; i++)
        {
            project.Write($"materials/c{i}.wmat", child);
            ids[i] = rig.Materials.Load($"res://materials/c{i}.wmat");
            Assert.True(rig.Draw(ids[i]) is { R: > 200, G: < 50 });
        }

        project.Write("materials/c0.wmat", "<Material");
        project.Write("materials/base.wmat", Unlit("0 1 0 1"));
        Assert.True(rig.Materials.Reload("res://materials/base.wmat"));

        Assert.True(rig.Draw(ids[0]) is { R: > 200, G: < 50 });
        Assert.True(rig.Draw(ids[1]) is { R: < 50, G: > 200 });
        Assert.True(rig.Draw(ids[2]) is { R: < 50, G: > 200 });
    }

    /// <summary>A file that was not there when the material was read, named by its path, or by its UID alone (then only the file itself says it is the one).</summary>
    [Theory]
    [InlineData("res://textures/green.png")]
    [InlineData("uid://4k2m9x7q1w3ze")]
    public void AMaterialWhoseTextureAppearsLaterIsDrawnWithIt(string reference)
    {
        using var project = new TempProject();
        project.Write("materials/m.wmat", $"""
            <Material version="1">
              <Bool name="unlit" value="true"/>
              <Texture name="baseColor" ref="{reference}"/>
            </Material>
            """);
        using var rig = new Rig(Device, project);
        uint id = rig.Materials.Load("res://materials/m.wmat");
        Assert.True(rig.Draw(id) is { R: > 200, G: > 200, B: > 200 });

        project.WriteImage("textures/green.png", 0, 255, 0, "4k2m9x7q1w3ze");
        project.Content.Refresh();
        Assert.Equal(1, rig.Materials.ReloadByTexture("res://textures/green.png"));
        Assert.True(rig.Draw(id) is { R: < 50, G: > 200, B: < 50 });
    }

    /// <summary>The variants of a parent have its texture and not a copy each: one image on the GPU, streamed for all of them, that stays as long as one of them does.</summary>
    [Fact]
    public void MaterialsThatNameTheSameTextureShareIt()
    {
        using var project = new TempProject();
        project.WriteImage("textures/t.png", 0, 255, 0, "4k2m9x7q1w3ze", size: 512);
        project.Write("materials/base.wmat", """
            <Material version="1">
              <Bool name="unlit" value="true"/>
              <Texture name="baseColor" ref="res://textures/t.png"/>
            </Material>
            """);
        using var rig = new Rig(Device, project);
        rig.Draw(0);
        int before = Device.Bindless.SampledImageCount;
        var ids = new uint[6];
        for (int i = 0; i < ids.Length; i++)
        {
            project.Write($"materials/c{i}.wmat", """<Material version="1" parent="res://materials/base.wmat"/>""");
            ids[i] = rig.Materials.Load($"res://materials/c{i}.wmat");
            Assert.True(rig.Draw(ids[i]) is { R: < 50, G: > 200 });
        }

        Assert.Equal(1, rig.Materials.Textures!.Count);
        Assert.Equal(before + 1, Device.Bindless.SampledImageCount);
        StreamedTexture streamed = Assert.Single(rig.Renderer.Textures.Textures, t => t.Name.Contains("t.png", StringComparison.Ordinal));
        Assert.Equal(ids.Length, streamed.References.Count);

        // The first one goes, and the texture still streams in for the others.
        rig.Materials.Remove(ids[0]);
        Assert.Equal(ids.Length - 1, streamed.References.Count);
        for (int i = 0; i < 200 && streamed.ResidentTop > 0; i++)
        {
            streamed.Request(0);
            Assert.True(rig.Draw(ids[1]) is { R: < 50, G: > 200 });
            Assert.True(rig.Renderer.Textures.WaitForWorkers(TimeSpan.FromMinutes(1)));
        }

        Assert.Equal(0, streamed.ResidentTop);
        Assert.True(rig.Draw(ids[5]) is { R: < 50, G: > 200 });

        // The file changes: all of them have the new one, and it is one again.
        project.WriteImage("textures/t.png", 0, 0, 255, "4k2m9x7q1w3ze", size: 512);
        Assert.Equal(ids.Length - 1, rig.Materials.ReloadByTexture("res://textures/t.png"));
        Assert.Equal(1, rig.Materials.Textures.Count);
        for (int i = 1; i < ids.Length; i++)
        {
            Assert.True(rig.Draw(ids[i]) is { G: < 50, B: > 200 });
            rig.Materials.Remove(ids[i]);
        }

        Assert.Equal(0, rig.Materials.Textures.Count);
        Device.WaitIdle();
        Assert.Equal(before, Device.Bindless.SampledImageCount);
    }

    /// <summary>A material is read on a worker thread: the frames go on, with the model's own material, and none of them waits.</summary>
    [Fact]
    public void AMaterialThatIsNotLoadedYetLeavesTheModelWithItsOwnWhileAWorkerReadsIt()
    {
        using var project = new TempProject();
        project.Write("materials/green.wmat", Unlit("0 1 0 1"));
        using var rig = new Rig(Device, project, wait: false);
        uint id = rig.Materials.Load("res://materials/green.wmat");
        using var release = new ManualResetEventSlim();
        int readerThread = 0;
        rig.Materials.WorkerHook = _ =>
        {
            readerThread = Environment.CurrentManagedThreadId;
            release.Wait(TimeSpan.FromMinutes(1));
        };

        (byte, byte, byte) own = rig.Draw(0);
        Assert.Equal(own, rig.Draw(id));
        Assert.Equal(own, rig.Draw(id));
        Assert.False(rig.Materials.WaitForLoads(TimeSpan.Zero));

        release.Set();
        Assert.True(rig.Materials.WaitForLoads(TimeSpan.FromMinutes(1)));
        Assert.True(rig.Draw(id) is { R: < 50, G: > 200, B: < 50 });
        Assert.NotEqual(Environment.CurrentManagedThreadId, readerThread);
    }

    [Fact]
    public void AFileThatChangesWhileItsMaterialIsReadIsReadAgain()
    {
        using var project = new TempProject();
        project.WriteImage("textures/t.png", 255, 0, 0, "4k2m9x7q1w3ze");
        project.Write("materials/base.wmat", """
            <Material version="1">
              <Bool name="unlit" value="true"/>
              <Texture name="baseColor" ref="res://textures/t.png"/>
            </Material>
            """);
        project.Write("materials/m.wmat", """<Material version="1" parent="res://materials/base.wmat"/>""");
        using var rig = new Rig(Device, project, wait: false);
        uint id = rig.Materials.Load("res://materials/m.wmat");
        rig.Draw(id);
        SpinWait.SpinUntil(() => rig.Materials.IsRead(id), TimeSpan.FromMinutes(1));

        // It was read, and is not on the GPU yet.
        project.WriteImage("textures/t.png", 0, 255, 0, "4k2m9x7q1w3ze");
        rig.Materials.ReloadByTexture("res://textures/t.png");
        for (int i = 0; i < 3; i++)
        {
            rig.Draw(id);
            Assert.True(rig.Materials.WaitForLoads(TimeSpan.FromMinutes(1)));
        }

        Assert.True(rig.Draw(id) is { R: < 50, G: > 200, B: < 50 });
        Assert.Equal(1, rig.Materials.Textures!.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AMaterialThatIsRemovedOrWhoseLibraryIsDetachedWhileItIsReadLeavesNothing(bool detach)
    {
        using var project = new TempProject();
        project.WriteImage("textures/t.png", 255, 0, 0, "4k2m9x7q1w3ze");
        project.Write("materials/m.wmat", """
            <Material version="1">
              <Texture name="baseColor" ref="res://textures/t.png"/>
            </Material>
            """);
        using var rig = new Rig(Device, project, wait: false);
        rig.Draw(0);
        int images = Device.Bindless.SampledImageCount;
        uint id = rig.Materials.Load("res://materials/m.wmat");
        MaterialTextures textures = rig.Materials.Textures!;
        using var release = new ManualResetEventSlim();
        rig.Materials.WorkerHook = _ => release.Wait(TimeSpan.FromMinutes(1));
        rig.Draw(id);
        if (detach)
        {
            release.Set();
            rig.Materials.Detach();
        }
        else
        {
            rig.Materials.Remove(id);
            release.Set();
            Assert.True(rig.Materials.WaitForLoads(TimeSpan.FromMinutes(1)));
        }

        Assert.Null(rig.Materials.Find(id));
        Assert.Equal(0, textures.Count);
        Assert.Equal(images, Device.Bindless.SampledImageCount);
    }
}
