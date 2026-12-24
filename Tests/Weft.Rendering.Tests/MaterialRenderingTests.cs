using System;
using System.IO;
using System.Numerics;
using Weft.Content;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Core.Graphics;
using Weft.Ecs;
using Weft.Graphics;
using Weft.Graphics.Tests;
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
}
