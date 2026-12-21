using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Weft.Content;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Content.Packs;
using Weft.Content.Graphs;
using Weft.Content.Materials;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Graphics;
using Weft.Graphics.Shaders;
using Weft.Graphics.Tests;
using Weft.Native.Tests;
using Weft.Reflection;
using Weft.Rendering.Shaders;
using Xunit;
using Flecs = Weft.Native.Flecs.Ecs;

namespace Weft.Rendering.Tests;

/// <summary>
/// Materials with a custom shader (<c>Docs/manual/graphics/custom-material-shaders.md</c>): how the shader is put together with the engine's passes, that it shades the surface once its pipelines are built, that
/// a broken one leaves the material as it was, that the depth prepass and the shadows agree with it, that the tangent frame it is drawn with is valid, how long its pipelines live, and that they follow an edit
/// of the shaders (of the material's own file, and of an engine shader it is made with).
/// </summary>
public sealed partial class CustomMaterialShaderTests : GpuTest, IDisposable
{
    private const uint Width = 192;
    private const uint Height = 108;

    private static readonly string s_shaderCache = Path.Combine(Path.GetTempPath(), "weft-test-shader-cache");

    private readonly string _folder = Directory.CreateTempSubdirectory("weft-custom-material").FullName;

    public CustomMaterialShaderTests(GpuFixture gpu)
        : base(gpu)
    {
        NativeRequirements.Require(typeof(Weft.Native.Slang.Slang).Assembly, "slang_c");
    }

    void IDisposable.Dispose()
    {
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        finally
        {
            Dispose(); // checks the validation layer
            GC.SuppressFinalize(this);
        }
    }

    /// <summary>A material shader that gives one flat color and the geometric normal; <paramref name="alpha"/> is a Slang expression (it can read <c>uv0</c>).</summary>
    private static string FlatShader(string color, string alpha = "1.0") => $$"""
        #include "common.slang"

        MaterialGraphOutput evaluateMaterialGraph(Material material, float3 worldPos, float3 worldNormal, float3 viewDir, float2 uv0, float2 uv1)
        {
            MaterialGraphOutput o;
            o.baseColor = float3({{color}});
            o.alpha = {{alpha}};
            o.metallic = 0.0;
            o.roughness = 0.5;
            o.normal = worldNormal;
            o.occlusion = 1.0;
            o.emissive = float3(0.0, 0.0, 0.0);
            return o;
        }
        """;

    private static MaterialShader ShaderOf(string source, string path = "res://shaders/test.slang") => new(path, source, [], [path], []);

    private static ModelData Quad(MaterialData material)
    {
        var vertices = new Vertex[]
        {
            new() { Position = new(-1f, -1f, 0f), Normal = Vector3.UnitZ, Tangent = new(1f, 0f, 0f, 1f), Uv0 = new(0f, 0f) },
            new() { Position = new(1f, -1f, 0f), Normal = Vector3.UnitZ, Tangent = new(1f, 0f, 0f, 1f), Uv0 = new(1f, 0f) },
            new() { Position = new(1f, 1f, 0f), Normal = Vector3.UnitZ, Tangent = new(1f, 0f, 0f, 1f), Uv0 = new(1f, 1f) },
            new() { Position = new(-1f, 1f, 0f), Normal = Vector3.UnitZ, Tangent = new(1f, 0f, 0f, 1f), Uv0 = new(0f, 1f) },
        };
        var mesh = new MeshData("Quad", vertices, [0, 1, 2, 0, 2, 3], 0, new(-1f, -1f, 0f), new(1f, 1f, 0f));
        return new ModelData
        {
            Name = "Quad",
            Meshes = [mesh],
            Instances = [new MeshInstance(0, Matrix4x4.Identity)],
            Materials = [material],
            Textures = [],
            Lights = [],
            BoundsMin = mesh.BoundsMin,
            BoundsMax = mesh.BoundsMax,
        };
    }

    private static RenderSettings Settings() => new()
    {
        ExposureMode = ExposureMode.Fixed,
        Ev100 = Legacy.Ev100,
        Tonemapper = Tonemapper.PbrNeutral,
        Gtao = false,
        Taa = false,
        Bloom = false,
        ShadowMapSize = 512,
        LocalShadowAtlasSize = 1024,
        LocalShadowTileSize = 256,
    };

    /// <summary>A renderer on a library of shaders, and an offscreen target to draw into.</summary>
    private sealed class Rig : IDisposable
    {
        private readonly GraphicsDevice _device;
        private readonly GpuImage _target;
        private readonly FrameLoop _loop;

        public Rig(GraphicsDevice device, ShaderLibrary? shaders = null)
        {
            _device = device;
            Renderer = new SceneRenderer(device, shaders, s_shaderCache);
            _target = device.CreateImage(new ImageDescription(PixelFormat.R8G8B8A8Unorm, Width, Height, ImageUsage.ColorAttachment), "Custom material target");
            _loop = device.CreateFrameLoop(framesInFlight: 1);
        }

        public SceneRenderer Renderer { get; }

        public byte[] Render(IRenderSource source, Camera camera, RenderSettings? settings = null)
        {
            Frame frame = _loop.BeginFrame()!;
            if (source is RenderScene scene)
            {
                Renderer.Render(frame, scene, camera, RenderTarget.Offscreen(_target), settings ?? Settings());
            }
            else
            {
                Renderer.Render(frame, (RenderWorld)source, camera, RenderTarget.Offscreen(_target), settings ?? Settings());
            }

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

    private static (byte R, byte G, byte B) PixelAt(byte[] rgba, int x, int y)
    {
        int i = ((y * (int)Width) + x) * 4;
        return (rgba[i], rgba[i + 1], rgba[i + 2]);
    }

    private static (int X, int Y) Project(Camera camera, Double3 point)
    {
        Vector3 relative = point.RelativeTo(camera.Position);
        Vector4 clip = Vector4.Transform(new Vector4(relative, 1f), camera.View * camera.Projection(Width / (float)Height));
        return (Math.Clamp((int)(((clip.X / clip.W) * 0.5f + 0.5f) * Width), 2, (int)Width - 3), Math.Clamp((int)(((clip.Y / clip.W) * 0.5f + 0.5f) * Height), 2, (int)Height - 3));
    }

    private static float Luma(byte[] rgba, (int X, int Y) pixel, int radius = 1)
    {
        float sum = 0f;
        int count = 0;
        for (int y = pixel.Y - radius; y <= pixel.Y + radius; y++)
        {
            for (int x = pixel.X - radius; x <= pixel.X + radius; x++)
            {
                (byte r, byte g, byte b) = PixelAt(rgba, x, y);
                sum += (r + g + b) / 3f;
                count++;
            }
        }

        return sum / count;
    }

    private static Camera FacingTheQuad()
    {
        var camera = new Camera { Position = new Double3(0, 0, 2.5) };
        camera.LookAt(Double3.Zero);
        return camera;
    }

    // ---- How the shader is put together ---------------------------------------------------------------------------------------------------------

    [Fact]
    public void TheMaterialsSourceComesFirstThenTheDefineThenThePassesOwnFile()
    {
        string source = "#include \"common.slang\"\n// the material";

        Assert.Equal("#include \"common.slang\"\n// the material\n#define USE_MATERIAL_GRAPH 1\n#include \"forward.slang\"\n", MaterialShaderCompiler.Compose(source, MaterialShaderPass.Forward));
        Assert.EndsWith("#include \"depth.slang\"\n", MaterialShaderCompiler.Compose(source, MaterialShaderPass.Depth), StringComparison.Ordinal);
        Assert.EndsWith("#include \"shadow.slang\"\n", MaterialShaderCompiler.Compose(source, MaterialShaderPass.Shadow), StringComparison.Ordinal);
        Assert.NotEqual(MaterialShaderCompiler.ModuleName("a", MaterialShaderPass.Forward), MaterialShaderCompiler.ModuleName("a", MaterialShaderPass.Depth));
    }

    [Fact]
    public void ACompiledGraphIsAValidMaterialShaderForEveryPass()
    {
        GraphDocument graph = MaterialGraphRegistry.CreateDefaultGraph(Weft.Core.Assets.AssetUid.New());
        string source = MaterialGraphCompiler.Compile(graph).SlangSource;
        using var rig = new Rig(Device);
        ShaderLibrary shaders = rig.Renderer.Shaders;

        foreach (ShaderBackend backend in new[] { ShaderBackend.Spirv, ShaderBackend.Msl })       // Metal's code is made on every machine, and has not been run
        {
            foreach (MaterialShaderPass pass in Enum.GetValues<MaterialShaderPass>())
            {
                CompiledShader compiled = MaterialShaderCompiler.Compile(shaders, backend, "test", new MaterialShaderSource("res://shaders/test.slang", source), pass);
                Assert.NotEmpty(compiled.EntryPoints);
            }
        }
    }

    // ---- Drawing with it ----------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void ACustomShaderShadesTheMaterialOnceItsPipelinesAreBuiltAndTheMaterialIsPlainUntilThen()
    {
        using var rig = new Rig(Device);
        var material = new MaterialData { Name = "Red", BaseColorFactor = new Vector4(1f, 0f, 0f, 1f), Unlit = true };
        using RenderScene scene = rig.Renderer.CreateScene(Quad(material));
        using GpuMaterialResource custom = rig.Renderer.CreateMaterial(material, null, ShaderOf(FlatShader("0.0, 1.0, 0.0")));
        scene.MaterialOverride = custom;

        (byte r, byte g, byte b) = PixelAt(rig.Render(scene, FacingTheQuad()), (int)Width / 2, (int)Height / 2);
        Assert.True(g < 50 && r < 50 && b < 50 || r > 200, $"before the pipelines are applied the material is drawn as it is: ({r},{g},{b})");

        rig.Renderer.WaitForShaderRebuilds();
        (r, g, b) = PixelAt(rig.Render(scene, FacingTheQuad()), (int)Width / 2, (int)Height / 2);
        Assert.True(g > 200 && r < 50 && b < 50, $"the shader's green: ({r},{g},{b})");
        Assert.Empty(rig.Renderer.Shaders.Errors);
    }

    [Theory]
    [InlineData("// a shader without evaluateMaterialGraph")]
    [InlineData("#include \"common.slang\"\nMaterialGraphOutput evaluateMaterialGraph(Material material) { this does not compile }")]
    public void AShaderThatDoesNotCompileLeavesTheMaterialAsItWasAndSaysSo(string source)
    {
        using var rig = new Rig(Device);
        var material = new MaterialData { Name = "Red", BaseColorFactor = new Vector4(1f, 0f, 0f, 1f), Unlit = true };
        using RenderScene scene = rig.Renderer.CreateScene(Quad(material));
        using GpuMaterialResource custom = rig.Renderer.CreateMaterial(material, null, ShaderOf(source));
        scene.MaterialOverride = custom;

        rig.Renderer.WaitForShaderRebuilds();
        (byte r, byte g, byte b) = PixelAt(rig.Render(scene, FacingTheQuad()), (int)Width / 2, (int)Height / 2);

        Assert.True(r > 200 && g < 50 && b < 50, $"the material is shaded without its shader: ({r},{g},{b})");
        Assert.Single(rig.Renderer.Shaders.Errors);
        Assert.Contains("did not compile", rig.Renderer.Shaders.Errors[0], StringComparison.Ordinal);
    }

    // ---- The depth prepass and the shadows ----------------------------------------------------------------------------------------------------

    /// <summary>A world with its own materials: the project folder, the libraries of models and materials, and the renderer on them.</summary>
    private sealed class WorldRig : IDisposable
    {
        private readonly string _root;

        public WorldRig(GraphicsDevice device, string root, ShaderLibrary? shaders = null, IFileSource? source = null)
        {
            NativeRequirements.Require(typeof(Flecs).Assembly, "flecs");
            _root = root;
            Files = new VirtualFileSystem();
            Files.Mount("res://", source ?? new DirectorySource(root, writable: true));
            Content = new ContentLoader(Files);
            Rig = new Rig(device, shaders);
            Models = new ModelLibrary(Files, Content);
            Materials = new MaterialLibrary(Files, Content);
            var caps = new TextureCaps(device.SupportsBc, device.SupportsAstc);
            Models.Attach(Rig.Renderer, caps);
            Materials.Attach(Rig.Renderer, caps);
            Ecs = new World();
            View = new RenderWorld(Ecs, Models, materials: Materials) { WaitForModels = true };
        }

        public VirtualFileSystem Files { get; }

        public ContentLoader Content { get; }

        public Rig Rig { get; }

        public ModelLibrary Models { get; }

        public MaterialLibrary Materials { get; }

        public World Ecs { get; }

        public RenderWorld View { get; }

        public void Write(string relative, string text)
        {
            string full = Path.Combine(_root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text);
        }

        public Entity Spawn(uint model, uint material = 0)
        {
            Entity entity = Ecs.CreateEntity();
            Ecs.Set(entity, Transform.Identity);
            Ecs.Set(entity, new ModelRenderer { Model = model, Material = material });
            return entity;
        }

        public byte[] Render(Camera camera, RenderSettings? settings = null)
        {
            Ecs.Progress(1f / 60f);
            return Rig.Render(View, camera, settings);
        }

        public void Dispose()
        {
            View.Dispose();
            Materials.Dispose();
            Models.Dispose();
            Ecs.Dispose();
            Rig.Dispose();
        }
    }

    /// <summary>A mask material whose shader cuts away the top half of a wall (a texture would keep it), through a <c>.wmat</c> as a game would have it.</summary>
    private static uint LoadMaskedWallMaterial(WorldRig world)
    {
        world.Write("shaders/hole.slang", FlatShader("0.2, 0.9, 0.2", "uv0.y >= 0.5 ? 1.0 : 0.0"));
        world.Write("materials/hole.wmat", "<Material version=\"1\" shader=\"res://shaders/hole.slang\" alphaMode=\"mask\" alphaCutoff=\"0.5\" doubleSided=\"true\"/>");
        return world.Materials.Load("res://materials/hole.wmat");
    }

    [Fact]
    public void TheDepthPrepassCutsAMaskedMaterialWhereItsShaderDoesSoThatWhatIsBehindShowsThroughTheHole()
    {
        using var world = new WorldRig(Device, _folder);
        uint hole = LoadMaskedWallMaterial(world);

        // The wall is at z = 0 and spans y 0 to 3, its top half cut away by the shader (uv.y is 0 at the top); a bigger red wall that does not light stands behind it.
        var wall = new TestScene();
        wall.AddWall(new Vector3(0f, 1.5f, 0f), 2f, 1.5f, wall.AddMaterial(new MaterialData { DoubleSided = true }));
        var red = new TestScene();
        red.AddWall(new Vector3(0f, 1.5f, 1f), 6f, 4f, red.AddMaterial(new MaterialData { BaseColorFactor = new Vector4(1f, 0f, 0f, 1f), Unlit = true, DoubleSided = true }));
        world.Spawn(world.Models.Add(wall.ToModel()), hole);
        world.Spawn(world.Models.Add(red.ToModel()));

        var camera = new Camera { Position = new Double3(0, 1.5, -6) };
        camera.LookAt(new Double3(0, 1.5, 0));
        var settings = Settings();
        settings.Shadows = false;

        // Before the pipelines are applied the material has no shader, and its mask (white texture, alpha 1) covers the whole wall.
        world.Render(camera, settings);
        world.Rig.Renderer.WaitForShaderRebuilds();
        byte[] after = world.Render(camera, settings);

        CustomPipelines built = Assert.IsType<CustomPipelines>(world.Materials.Find(hole)!.Shader!.Current);
        Assert.NotNull(built.Depth);
        Assert.NotNull(built.Shadow);

        (byte rt, byte gt, byte bt) = PixelAt(after, Project(camera, new Double3(0, 2.4, 0)).X, Project(camera, new Double3(0, 2.4, 0)).Y);
        Assert.True(rt > 200 && gt < 60 && bt < 60, $"through the hole the red wall is seen: ({rt},{gt},{bt})");
        (byte rb, byte gb, byte bb) = PixelAt(after, Project(camera, new Double3(0, 0.6, 0)).X, Project(camera, new Double3(0, 0.6, 0)).Y);
        Assert.True(gb > rb && gb > bb, $"the lower half of the wall is the shader's green: ({rb},{gb},{bb})");
    }

    [Fact]
    public void TheShadowPassCutsAMaskedMaterialWhereItsShaderDoesSo()
    {
        using var world = new WorldRig(Device, _folder);
        uint hole = LoadMaskedWallMaterial(world);
        var ground = new TestScene();
        ground.AddGround(12f, ground.AddMaterial(new MaterialData { BaseColorFactor = new Vector4(0.8f, 0.8f, 0.8f, 1f), RoughnessFactor = 0.85f }));
        var wall = new TestScene();
        wall.AddWall(new Vector3(0f, 1.5f, 0f), 2f, 1.5f, wall.AddMaterial(new MaterialData { DoubleSided = true }));
        world.Spawn(world.Models.Add(ground.ToModel()));
        world.Spawn(world.Models.Add(wall.ToModel()), hole);

        // The sun is 63 degrees up and shines toward -Z: the lower half of the wall (opaque, by the shader) shadows the ground from z = -0.75 to 0, the upper half (cut away) would from -1.5 to -0.75.
        Vector3 shines = Vector3.Normalize(new Vector3(0f, -1f, -0.5f));
        Entity sun = world.Ecs.CreateEntity();
        world.Ecs.Set(sun, new Transform(Double3.Zero, Quaternion.CreateFromRotationMatrix(Matrix4x4.CreateWorld(Vector3.Zero, shines, Vector3.UnitX)), Vector3.One));
        world.Ecs.Set(sun, Light.Sun(Vector3.One, 4f));
        world.View.AmbientSky = new Vector3(0.05f);
        world.View.AmbientGround = new Vector3(0.03f);
        var camera = new Camera { Position = new Double3(0, 6, -5) };
        camera.LookAt(new Double3(0, 0, -0.7));

        world.Render(camera);
        world.Rig.Renderer.WaitForShaderRebuilds();
        byte[] picture = world.Render(camera);

        float underOpaque = Luma(picture, Project(camera, new Double3(0, 0, -0.35)));
        float underHole = Luma(picture, Project(camera, new Double3(0, 0, -1.2)));
        Assert.True(underHole > underOpaque * 1.8f, $"lit under the cut-away part {underHole}, in the shadow of the opaque part {underOpaque}");
    }

    [Fact]
    public void OnlyAMaskedMaterialGetsDepthAndShadowPipelines()
    {
        using var rig = new Rig(Device);
        MaterialShader shader = ShaderOf(FlatShader("1.0, 1.0, 1.0"));
        using RenderScene scene = rig.Renderer.CreateScene(Quad(new MaterialData()));
        using GpuMaterialResource opaque = rig.Renderer.CreateMaterial(new MaterialData(), null, shader);
        using GpuMaterialResource mask = rig.Renderer.CreateMaterial(new MaterialData { AlphaMode = AlphaMode.Mask }, null, shader);
        scene.MaterialOverride = opaque;
        rig.Renderer.WaitForShaderRebuilds();
        rig.Render(scene, FacingTheQuad());       // the finished builds become current at the start of a frame

        Assert.Equal(2, rig.Renderer.CustomShaders.Count);
        Assert.Null(opaque.Shader!.Current!.Depth);
        Assert.Null(opaque.Shader.Current.Shadow);
        Assert.NotNull(mask.Shader!.Current!.Depth);
        Assert.NotNull(mask.Shader.Current.Shadow);
    }

    // ---- The tangent frame ---------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void AnAnisotropicMaterialWithACustomShaderIsDrawnAsTheSameMaterialWithoutOneIs()
    {
        using var rig = new Rig(Device);
        var material = new MaterialData
        {
            Name = "Brushed",
            BaseColorFactor = new Vector4(0.8f, 0.3f, 0.2f, 1f),
            MetallicFactor = 1f,
            RoughnessFactor = 0.4f,
            AnisotropyStrength = 0.8f,
            AnisotropyRotation = 0.5f,
        };
        var model = new TestScene();
        model.AddSphere(Vector3.Zero, 1f, model.AddMaterial(material));
        using RenderScene scene = rig.Renderer.CreateScene(model.ToModel());
        scene.SunDirection = Vector3.Normalize(new Vector3(0.5f, 0.8f, 0.6f));
        scene.SunColor = new Vector3(4f, 4f, 4f);
        scene.SunCastsShadows = false;
        scene.AmbientSky = new Vector3(0.1f, 0.12f, 0.15f);
        scene.AmbientGround = new Vector3(0.04f);
        var camera = new Camera { Position = new Double3(0, 0, 3.5) };
        camera.LookAt(Double3.Zero);

        // The shader gives what the material's own factors do: the picture has to be the same, which it is only if the anisotropy's direction comes from the vertex tangents.
        string shader = FlatShader("0.8, 0.3, 0.2").Replace("o.metallic = 0.0;", "o.metallic = 1.0;", StringComparison.Ordinal).Replace("o.roughness = 0.5;", "o.roughness = 0.4;", StringComparison.Ordinal);
        using GpuMaterialResource plain = rig.Renderer.CreateMaterial(material);
        using GpuMaterialResource custom = rig.Renderer.CreateMaterial(material, null, ShaderOf(shader));
        scene.MaterialOverride = plain;
        byte[] expected = rig.Render(scene, camera);
        scene.MaterialOverride = custom;
        rig.Renderer.WaitForShaderRebuilds();
        rig.Render(scene, camera);
        byte[] actual = rig.Render(scene, camera);

        Assert.True(Luma(expected, ((int)Width / 2, (int)Height / 2), radius: 3) > 20f, "the sphere is lit");
        int worst = 0;
        for (int i = 0; i < expected.Length; i++)
        {
            worst = Math.Max(worst, Math.Abs(expected[i] - actual[i]));
        }

        Assert.True(worst <= 2, $"the largest difference between the two pictures is {worst} of 255");
    }

    // ---- How long the pipelines live -----------------------------------------------------------------------------------------------------------

    [Fact]
    public void MaterialsWithTheSameShaderShareItsPipelinesAndTheLastOneToLetGoFreesThemThroughAFrame()
    {
        using var rig = new Rig(Device);
        MaterialShader shader = ShaderOf(FlatShader("0.0, 1.0, 0.0"));
        MaterialShader other = ShaderOf(FlatShader("0.0, 0.0, 1.0"));
        using RenderScene scene = rig.Renderer.CreateScene(Quad(new MaterialData()));
        CustomShaderCache cache = rig.Renderer.CustomShaders;

        GpuMaterialResource first = rig.Renderer.CreateMaterial(new MaterialData(), null, shader);
        GpuMaterialResource second = rig.Renderer.CreateMaterial(new MaterialData { BaseColorFactor = new Vector4(1f, 0f, 0f, 1f) }, null, shader);
        GpuMaterialResource third = rig.Renderer.CreateMaterial(new MaterialData(), null, other);
        Assert.Equal(2, cache.Count);                        // the same source is one build
        Assert.Same(first.Shader, second.Shader);

        first.Dispose();
        Assert.Equal(2, cache.Count);                        // the second still holds it
        second.Dispose();
        Assert.Equal(1, cache.Count);
        Assert.Equal(1, cache.Retired);                      // nothing holds it, but a frame in flight might still draw with it

        scene.MaterialOverride = third;
        rig.Renderer.WaitForShaderRebuilds();
        rig.Render(scene, FacingTheQuad());                  // the start of this frame frees it
        Assert.Equal(0, cache.Retired);
        Assert.Equal(1, cache.Count);
        third.Dispose();
        Assert.Equal(0, cache.Count);
    }

    [Fact]
    public void AMaterialsShaderIsFreedWhenTheMaterialIsReloadedWithAnotherOneAndNotWhenOnlyTheMaterialChanged()
    {
        using var world = new WorldRig(Device, _folder);
        world.Write("shaders/a.slang", FlatShader("1.0, 0.0, 0.0"));
        world.Write("materials/m.wmat", "<Material version=\"1\" shader=\"res://shaders/a.slang\"><Float name=\"roughness\" value=\"0.2\"/></Material>");
        uint id = world.Materials.Load("res://materials/m.wmat");
        GpuMaterialResource first = world.Materials.Find(id)!;
        CustomShaderCache cache = world.Rig.Renderer.CustomShaders;
        Assert.Equal(1, cache.Count);

        // A change that leaves the shader as it is: the new material takes the shader of the old one, it is not built again.
        world.Write("materials/m.wmat", "<Material version=\"1\" shader=\"res://shaders/a.slang\"><Float name=\"roughness\" value=\"0.7\"/></Material>");
        Assert.True(world.Materials.Reload("res://materials/m.wmat"));
        Assert.NotSame(first, world.Materials.Find(id));
        Assert.Equal(1, cache.Count);
        Assert.Equal(0, cache.Retired);

        // A change of the shader: the old one is let go of, and freed by the next frame.
        world.Write("shaders/a.slang", FlatShader("0.0, 1.0, 0.0"));
        Assert.True(world.Materials.Reload("res://shaders/a.slang"));
        Assert.Equal(1, cache.Count);
        Assert.Equal(1, cache.Retired);
        world.Rig.Renderer.WaitForShaderRebuilds();
        var scene = new TestScene();
        scene.AddWall(Vector3.Zero, 1f, 1f, scene.AddMaterial(new MaterialData()));
        world.Spawn(world.Models.Add(scene.ToModel()), id);
        var camera = new Camera { Position = new Double3(0, 0, 4) };
        camera.LookAt(Double3.Zero);
        world.Render(camera);
        Assert.Equal(0, cache.Retired);
    }

    // ---- Reloading ------------------------------------------------------------------------------------------------------------------------------

    private static (byte R, byte G, byte B) CenterOf(WorldRig world, uint material)
    {
        var scene = new TestScene();
        scene.AddWall(Vector3.Zero, 1f, 1f, scene.AddMaterial(new MaterialData()));
        world.Spawn(world.Models.Add(scene.ToModel()), material);
        var camera = new Camera { Position = new Double3(0, 0, 3) };
        camera.LookAt(Double3.Zero);
        world.Render(camera);                                // the pipelines that are ready become current at the start of a frame
        world.Rig.Renderer.WaitForShaderRebuilds();
        return PixelAt(world.Render(camera), (int)Width / 2, (int)Height / 2);
    }

    [Fact]
    public void ReloadingTheShaderFileMakesTheMaterialsThatUseItFollowItWhetherItIsASlangFileOrAGraph()
    {
        using var world = new WorldRig(Device, _folder);
        world.Write("shaders/a.slang", FlatShader("1.0, 0.0, 0.0"));
        world.Write("materials/slang.wmat", "<Material version=\"1\" shader=\"res://shaders/a.slang\"><Bool name=\"unlit\" value=\"true\"/></Material>");
        uint id = world.Materials.Load("res://materials/slang.wmat");
        (byte r, byte g, byte b) = CenterOf(world, id);
        Assert.True(r > 200 && g < 50 && b < 50, $"the shader's red: ({r},{g},{b})");

        world.Write("shaders/a.slang", FlatShader("0.0, 0.0, 1.0"));
        Assert.True(world.Materials.Reload("res://shaders/a.slang"));
        world.Rig.Renderer.WaitForShaderRebuilds();
        (r, g, b) = PixelAt(world.Render(CameraAtTheWall()), (int)Width / 2, (int)Height / 2);
        Assert.True(b > 200 && r < 50 && g < 50, $"the edited shader's blue: ({r},{g},{b})");

        // A graph: the constant color node is the base color.
        GraphDocument graph = MaterialGraphRegistry.CreateDefaultGraph(Weft.Core.Assets.AssetUid.New());
        world.Write("graphs/g.vshd", graph.ToXml());
        world.Write("materials/graph.wmat", "<Material version=\"1\" shader=\"res://graphs/g.vshd\"><Bool name=\"unlit\" value=\"true\"/></Material>");
        uint graphId = world.Materials.Load("res://materials/graph.wmat");
        world.Spawn(world.Models.Add(Quad(new MaterialData()) is var quad ? quad : null!), graphId);
        world.Render(CameraAtTheWall());
        world.Rig.Renderer.WaitForShaderRebuilds();
        Assert.NotNull(world.Materials.Find(graphId)!.Shader);
        GpuMaterialResource before = world.Materials.Find(graphId)!;
        Assert.True(world.Materials.Reload("res://graphs/g.vshd"));
        Assert.NotSame(before, world.Materials.Find(graphId));
        Assert.False(world.Materials.Reload("res://graphs/unrelated.vshd"));
    }

    private static Camera CameraAtTheWall()
    {
        var camera = new Camera { Position = new Double3(0, 0, 3) };
        camera.LookAt(Double3.Zero);
        return camera;
    }

    [Fact]
    public void AChangeOfTheShaderFileThatTheHotReloaderReportsReloadsTheMaterialsThatUseIt()
    {
        using var world = new WorldRig(Device, _folder);
        world.Write("shaders/a.slang", FlatShader("1.0, 0.0, 0.0"));
        world.Write("materials/m.wmat", "<Material version=\"1\" shader=\"res://shaders/a.slang\"><Bool name=\"unlit\" value=\"true\"/></Material>");
        uint id = world.Materials.Load("res://materials/m.wmat");
        GpuMaterialResource before = world.Materials.Find(id)!;

        world.Write("shaders/a.slang", FlatShader("0.0, 0.0, 1.0"));
        world.Rig.Renderer.Shaders.NotifyChanged(["res://shaders/a.slang"]);       // what HotReloader.ShadersChanged raises for a .slang file

        Assert.NotSame(before, world.Materials.Find(id));
    }

    /// <summary>
    /// A shipped game: the engine's shaders and the project's material shader imported (<see cref="ShaderImporter"/>), the compiler not there. Draws <paramref name="material"/> with the shader in <paramref name="shader"/>
    /// on a renderer whose library has the artifacts only, and returns the picture and the shader's pipelines.
    /// </summary>
    private (byte[] Picture, CustomPipelines? Pipelines, IReadOnlyList<string> Errors, string? Problem) DrawWithNoCompiler(string engine, MaterialData material, MaterialShader shader)
    {
        var game = new VirtualFileSystem();
        game.Mount("shaders://", new DirectorySource(engine));
        game.Mount("res://", new DirectorySource(_folder));
        var library = new ShaderLibrary(game, canCompile: false);
        using var rig = new Rig(Device, library);
        using RenderScene scene = rig.Renderer.CreateScene(Quad(material));
        using GpuMaterialResource custom = rig.Renderer.CreateMaterial(material, null, shader);
        scene.MaterialOverride = custom;
        rig.Renderer.WaitForShaderRebuilds();
        rig.Render(scene, FacingTheQuad());
        return (rig.Render(scene, FacingTheQuad()), custom.Shader?.Current, library.Errors, rig.Renderer.CustomShaderProblem(shader));
    }

    private byte[] DrawCompiled(MaterialData material, MaterialShader shader)
    {
        using var rig = new Rig(Device);
        using RenderScene scene = rig.Renderer.CreateScene(Quad(material));
        using GpuMaterialResource custom = rig.Renderer.CreateMaterial(material, null, shader);
        scene.MaterialOverride = custom;
        rig.Renderer.WaitForShaderRebuilds();
        rig.Render(scene, FacingTheQuad());
        Assert.NotNull(custom.Shader!.Current);
        return rig.Render(scene, FacingTheQuad());
    }

    [Fact]
    public void AGameWithNoShaderCompilerDrawsACustomMaterialFromItsImportedArtifactAsTheCompiledShaderIsDrawn()
    {
        string engine = Directory.CreateTempSubdirectory("weft-custom-material-engine").FullName;
        try
        {
            foreach (string file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Shaders"), "*.slang"))
            {
                File.Copy(file, Path.Combine(engine, Path.GetFileName(file)));
            }

            // The engine's own shaders, as ./build.sh aot imports them, and the project's material shaders (importing needs the compiler: it is what an export does before it ships a game without one).
            var engineFiles = new VirtualFileSystem();
            engineFiles.Mount("res://", new DirectorySource(engine, writable: true));
            Assert.True(new AssetImporter(engineFiles, [new ShaderImporter(engineShaders: engine)]).Run().Success);
            string flat = FlatShader("0.0, 1.0, 0.0");
            string masked = FlatShader("0.2, 0.9, 0.2", "uv0.y >= 0.5 ? 1.0 : 0.0");
            Directory.CreateDirectory(Path.Combine(_folder, "shaders"));
            File.WriteAllText(Path.Combine(_folder, "shaders", "flat.slang"), flat);
            File.WriteAllText(Path.Combine(_folder, "shaders", "masked.slang"), masked);
            var projectFiles = new VirtualFileSystem();
            projectFiles.Mount("res://", new DirectorySource(_folder, writable: true));
            ImportReport imported = new AssetImporter(projectFiles, [new ShaderImporter(engineShaders: engine)]).Run();
            Assert.True(imported.Success, string.Join("\n", imported.Failed));

            var plain = new MaterialData { Name = "Red", BaseColorFactor = new Vector4(1f, 0f, 0f, 1f), Unlit = true };
            var cutout = new MaterialData { Name = "Cutout", BaseColorFactor = new Vector4(1f, 0f, 0f, 1f), Unlit = true, AlphaMode = AlphaMode.Mask, AlphaCutoff = 0.5f };
            MaterialShader flatShader = ShaderOf(flat, "res://shaders/flat.slang");
            MaterialShader maskedShader = ShaderOf(masked, "res://shaders/masked.slang");

            // As the editor draws them: compiled.
            byte[] flatExpected = DrawCompiled(plain, flatShader);
            byte[] maskedExpected = DrawCompiled(cutout, maskedShader);

            // As a shipped game does: from the artifacts, and the same pictures. The game has the source of a graph, and only the artifact of a Slang file that was replaced by it.
            (byte[] picture, CustomPipelines? pipelines, IReadOnlyList<string> errors, string? problem) = DrawWithNoCompiler(engine, plain, flatShader);
            Assert.Null(problem);
            Assert.Empty(errors);
            Assert.NotNull(pipelines);
            Assert.Equal(flatExpected, picture);
            (byte r, byte g, byte b) = PixelAt(picture, (int)Width / 2, (int)Height / 2);
            Assert.True(g > 200 && r < 50 && b < 50, $"the shader's green: ({r},{g},{b})");

            (picture, pipelines, errors, problem) = DrawWithNoCompiler(engine, cutout, maskedShader);
            Assert.Null(problem);
            Assert.Empty(errors);
            Assert.NotNull(pipelines!.Depth);
            Assert.NotNull(pipelines.Shadow);
            Assert.Equal(maskedExpected, picture);

            (picture, pipelines, errors, problem) = DrawWithNoCompiler(engine, plain, new MaterialShader("res://shaders/flat.slang", null, [], ["res://shaders/flat.slang"], []) { Precompiled = true });
            Assert.Null(problem);
            Assert.Equal(flatExpected, picture);

            // A shader whose artifact is missing, or is of another source: standard shading, and one message that names the shader.
            MaterialShader never = ShaderOf(flat, "res://shaders/never.slang");
            (picture, pipelines, errors, problem) = DrawWithNoCompiler(engine, plain, never);
            Assert.Null(pipelines);
            Assert.Contains("no compiled artifact", problem, StringComparison.Ordinal);
            Assert.Single(errors);
            Assert.Contains("res://shaders/never.slang", errors[0], StringComparison.Ordinal);
            (r, g, b) = PixelAt(picture, (int)Width / 2, (int)Height / 2);
            Assert.True(r > 200 && g < 50 && b < 50, $"the material is shaded without its shader: ({r},{g},{b})");

            (_, pipelines, _, problem) = DrawWithNoCompiler(engine, plain, ShaderOf(FlatShader("1.0, 1.0, 0.0"), "res://shaders/flat.slang"));
            Assert.Null(pipelines);
            Assert.Contains("another version", problem, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(engine, recursive: true);
        }
    }

    [Fact]
    public void TheMaterialLibraryOfAGameWithNoCompilerLoadsAShaderThatIsOnlyItsArtifactAndDrawsAMaterialWhoseShaderHasNoneAsPlain()
    {
        string engine = Directory.CreateTempSubdirectory("weft-custom-material-engine").FullName;
        try
        {
            foreach (string file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Shaders"), "*.slang"))
            {
                File.Copy(file, Path.Combine(engine, Path.GetFileName(file)));
            }

            var engineFiles = new VirtualFileSystem();
            engineFiles.Mount("res://", new DirectorySource(engine, writable: true));
            Assert.True(new AssetImporter(engineFiles, [new ShaderImporter(engineShaders: engine)]).Run().Success);
            Directory.CreateDirectory(Path.Combine(_folder, "shaders"));
            File.WriteAllText(Path.Combine(_folder, "shaders", "red.slang"), FlatShader("1.0, 0.0, 0.0"));
            GraphDocument graph = MaterialGraphRegistry.CreateDefaultGraph(Weft.Core.Assets.AssetUid.New());
            Directory.CreateDirectory(Path.Combine(_folder, "graphs"));
            File.WriteAllText(Path.Combine(_folder, "graphs", "g.vshd"), graph.ToXml());
            Directory.CreateDirectory(Path.Combine(_folder, "materials"));
            File.WriteAllText(Path.Combine(_folder, "materials", "red.wmat"), "<Material version=\"1\" shader=\"res://shaders/red.slang\"><Bool name=\"unlit\" value=\"true\"/></Material>");
            File.WriteAllText(Path.Combine(_folder, "materials", "graph.wmat"), "<Material version=\"1\" shader=\"res://graphs/g.vshd\"><Bool name=\"unlit\" value=\"true\"/></Material>");
            var projectFiles = new VirtualFileSystem();
            projectFiles.Mount("res://", new DirectorySource(_folder, writable: true));
            var importers = new IAssetImporter[] { new ShaderImporter(engineShaders: engine) };
            Assert.True(new AssetImporter(projectFiles, importers).Run().Success);

            // A shader that was not imported, written after it, and a cooked pack of the game: the Slang file of the first is replaced by its artifact.
            File.WriteAllText(Path.Combine(_folder, "shaders", "never.slang"), FlatShader("0.0, 0.0, 1.0"));
            File.WriteAllText(Path.Combine(_folder, "materials", "never.wmat"), "<Material version=\"1\" shader=\"res://shaders/never.slang\"><Color name=\"baseColor\" value=\"0 0 1 1\"/><Bool name=\"unlit\" value=\"true\"/></Material>");
            string pack = Path.Combine(engine, "game.wpak");
            GamePacker.Pack(new PackRequest { Folder = _folder, Output = pack, Cooked = true });
            using PackSource packed = PackSource.Open(pack);
            var game = new VirtualFileSystem();
            game.Mount("shaders://", new DirectorySource(engine));
            game.Mount("res://", packed);
            Assert.False(game.FileExists("res://shaders/red.slang"));
            using var world = new WorldRig(Device, _folder, new ShaderLibrary(game, canCompile: false), packed);
            uint red = world.Materials.Load("res://materials/red.wmat");
            uint graphMaterial = world.Materials.Load("res://materials/graph.wmat");
            uint never = world.Materials.Load("res://materials/never.wmat");

            Assert.NotNull(world.Materials.Find(red)!.Shader);
            Assert.NotNull(world.Materials.Find(graphMaterial)!.Shader);
            Assert.Null(world.Materials.Find(never)!.Shader);
            (byte r, byte g, byte b) = CenterOf(world, red);
            Assert.True(r > 200 && g < 50 && b < 50, $"the artifact's red: ({r},{g},{b})");
            (r, g, b) = CenterOf(world, never);
            Assert.True(b > 200 && r < 50 && g < 50, $"the material's own blue, as for a material with no shader: ({r},{g},{b})");
        }
        finally
        {
            Directory.Delete(engine, recursive: true);
        }
    }

    [Fact]
    public void ACustomShaderWhoseFirstBuildFailedBecauseAnEngineShaderIsBrokenIsBuiltWhenThatShaderIsFixed()
    {
        string shaders = Directory.CreateTempSubdirectory("weft-custom-material-shaders").FullName;
        try
        {
            foreach (string file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Shaders"), "*.slang"))
            {
                File.Copy(file, Path.Combine(shaders, Path.GetFileName(file)));
            }

            string depth = Path.Combine(shaders, "depth.slang");
            string good = File.ReadAllText(depth);
            File.WriteAllText(depth, good + "\n#ifdef USE_MATERIAL_GRAPH\nthis does not compile\n#endif\n"); // only a custom shader's depth pass sees it
            var files = new VirtualFileSystem();
            files.Mount("shaders://", new DirectorySource(shaders));
            var library = new ShaderLibrary(files);
            using var rig = new Rig(Device, library);
            var material = new MaterialData { Name = "Masked", BaseColorFactor = new Vector4(1f, 0f, 0f, 1f), Unlit = true, AlphaMode = AlphaMode.Mask, AlphaCutoff = 0.5f };
            using RenderScene scene = rig.Renderer.CreateScene(Quad(material));
            using GpuMaterialResource custom = rig.Renderer.CreateMaterial(material, null, ShaderOf(FlatShader("0.0, 1.0, 0.0")));
            scene.MaterialOverride = custom;
            rig.Renderer.WaitForShaderRebuilds();
            rig.Render(scene, FacingTheQuad());
            Assert.Null(custom.Shader!.Current);
            Assert.NotEmpty(library.Errors);

            File.WriteAllText(depth, good);
            library.NotifyChanged(["shaders://depth.slang"]);
            rig.Renderer.WaitForShaderRebuilds();
            rig.Render(scene, FacingTheQuad());

            Assert.NotNull(custom.Shader.Current);
            Assert.Empty(library.Errors);
            (byte r, byte g, byte b) = PixelAt(rig.Render(scene, FacingTheQuad()), (int)Width / 2, (int)Height / 2);
            Assert.True(g > 200 && r < 50 && b < 50, $"the shader's green: ({r},{g},{b})");
        }
        finally
        {
            Directory.Delete(shaders, recursive: true);
        }
    }

    [Fact]
    public void AnEditToAnEngineShaderTheMaterialIsMadeWithRebuildsItsPipelines()
    {
        string shaders = Directory.CreateTempSubdirectory("weft-custom-material-shaders").FullName;
        try
        {
            foreach (string file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Shaders"), "*.slang"))
            {
                File.Copy(file, Path.Combine(shaders, Path.GetFileName(file)));
            }

            var files = new VirtualFileSystem();
            files.Mount("shaders://", new DirectorySource(shaders));
            var library = new ShaderLibrary(files);
            using var rig = new Rig(Device, library);
            var material = new MaterialData { Name = "Red", BaseColorFactor = new Vector4(1f, 0f, 0f, 1f), Unlit = true };
            using RenderScene scene = rig.Renderer.CreateScene(Quad(material));
            using GpuMaterialResource custom = rig.Renderer.CreateMaterial(material, null, ShaderOf(FlatShader("0.0, 1.0, 0.0")));
            scene.MaterialOverride = custom;
            rig.Renderer.WaitForShaderRebuilds();
            rig.Render(scene, FacingTheQuad());
            CustomPipelines built = custom.Shader!.Current!;
            (byte r, byte g, byte b) = PixelAt(rig.Render(scene, FacingTheQuad()), (int)Width / 2, (int)Height / 2);
            Assert.True(g > 200 && r < 50 && b < 50, $"green: ({r},{g},{b})");

            // forward.slang is what the material's shader is put in front of: editing it (the unlit color is halved) rebuilds the material's pipelines, on another thread, and the next frames use them.
            string path = Path.Combine(shaders, "forward.slang");
            string text = File.ReadAllText(path);
            string edited = text.Replace("return float4(baseColor.rgb, (flags & FLAG_ALPHA_BLEND) != 0 ? alpha : 0.0);", "return float4(baseColor.rgb * 0.5, (flags & FLAG_ALPHA_BLEND) != 0 ? alpha : 0.0);", StringComparison.Ordinal);
            Assert.NotEqual(text, edited);
            File.WriteAllText(path, edited);
            library.NotifyChanged(["shaders://forward.slang"]);
            rig.Renderer.WaitForShaderRebuilds();
            rig.Render(scene, FacingTheQuad());
            byte[] after = rig.Render(scene, FacingTheQuad());

            Assert.NotSame(built, custom.Shader.Current);
            (r, g, b) = PixelAt(after, (int)Width / 2, (int)Height / 2);
            Assert.True(g is > 120 and < 200 && r < 50 && b < 50, $"the edited forward.slang halves the shader's green: ({r},{g},{b})");
        }
        finally
        {
            Directory.Delete(shaders, recursive: true);
        }
    }
}
