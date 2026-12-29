using Weft.Core.Graphics;
using System;
using System.IO;
using System.Linq;
using System.Numerics;
using Weft.Content;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Graphics;
using Weft.Graphics.Tests;
using Weft.Native.Tests;
using Weft.Reflection;
using Xunit;
using Flecs = Weft.Native.Flecs.Ecs;

namespace Weft.Rendering.Tests;

/// <summary>Entities drawn through <see cref="RenderWorld"/>: the same pictures as a <see cref="RenderScene"/> where they should be the same.</summary>
public class RenderWorldTests(GpuFixture gpu) : GpuTest(gpu)
{
    private const uint Width = 192;
    private const uint Height = 108;

    private static readonly string s_shaderCache = GpuFixture.ShaderCacheFolder;

    private static string RepositoryRoot
    {
        get
        {
            string? directory = AppContext.BaseDirectory;
            while (directory is not null && !File.Exists(Path.Combine(directory, "Weft.slnx")))
            {
                directory = Path.GetDirectoryName(directory);
            }

            return directory ?? ".";
        }
    }

    /// <summary>A renderer, a world and a model library on the test device, with an offscreen target to draw into.</summary>
    private sealed class Rig : IDisposable
    {
        private readonly GraphicsDevice _device;
        private readonly GpuImage _target;
        private readonly FrameLoop _loop;

        public Rig(GraphicsDevice device)
        {
            NativeRequirements.Require(typeof(Flecs).Assembly, "flecs");
            _device = device;
            Renderer = new SceneRenderer(device, cacheDirectory: s_shaderCache);
            Files = new VirtualFileSystem();
            Models = new ModelLibrary(Files, new ContentLoader(Files));
            Models.Attach(Renderer, new TextureCaps(device.SupportsBc, device.SupportsAstc));
            Ecs = new World();
            View = new RenderWorld(Ecs, Models) { WaitForModels = true };
            _target = device.CreateImage(new ImageDescription(PixelFormat.R8G8B8A8Unorm, Width, Height, ImageUsage.ColorAttachment), "RenderWorld target");
            _loop = device.CreateFrameLoop();
        }

        public SceneRenderer Renderer { get; }

        public VirtualFileSystem Files { get; }

        public ModelLibrary Models { get; }

        public World Ecs { get; }

        public RenderWorld View { get; }

        public Entity Spawn(Transform transform)
        {
            Entity entity = Ecs.CreateEntity();
            Ecs.Set(entity, transform);
            return entity;
        }

        public Entity SpawnModel(uint model, Transform transform)
        {
            Entity entity = Spawn(transform);
            Ecs.Set(entity, new ModelRenderer { Model = model });
            return entity;
        }

        /// <summary>Lets the transform system place the entities, then draws the world.</summary>
        public byte[] Render(Camera camera, RenderSettings? settings = null)
        {
            Ecs.Progress(1f / 60f);
            Frame frame = _loop.BeginFrame()!;
            Renderer.Render(frame, View, camera, RenderTarget.Offscreen(_target), settings ?? Legacy.Settings());
            _loop.EndFrame(frame);
            _loop.WaitIdle();
            return _device.ReadImage(_target, ImageState.TransferSource);
        }

        public void Dispose()
        {
            _loop.WaitIdle();
            View.Dispose();
            Models.Dispose();
            Ecs.Dispose();
            _loop.Dispose();
            _target.Dispose();
            Renderer.Dispose();
        }
    }

    private static Camera LookingAtTheOrigin(float distance = 9f)
    {
        var camera = new Camera { Position = new Double3(-0.5, 4.2, distance) };
        camera.LookAt(new Double3(0, 0.8, 0));
        return camera;
    }

    private static int PixelsDifferent(byte[] a, byte[] b)
    {
        int count = 0;
        for (int i = 0; i < a.Length; i += 4)
        {
            if (a[i] != b[i] || a[i + 1] != b[i + 1] || a[i + 2] != b[i + 2])
            {
                count++;
            }
        }

        return count;
    }

    [Fact]
    public void ALightNearTheCameraIsLitHoweverManyOthersThereAre()
    {
        using var rig = new Rig(Device);
        var model = new TestScene();
        model.AddGround(10f, model.AddMaterial(new MaterialData { BaseColorFactor = Vector4.One, MetallicFactor = 0f, RoughnessFactor = 0.8f }));
        rig.SpawnModel(rig.Models.Add(model.ToModel()), Transform.Identity);
        byte[] dark = rig.Render(LookingAtTheOrigin());

        // More lights than a frame has room for, a kilometre behind the camera, and gathered first.
        for (int i = 0; i < SceneRenderer.MaxLights + 76; i++)
        {
            rig.Ecs.Set(rig.Spawn(Transform.At(new Double3(i % 40, 2, 1000 + (i / 40)))), Light.Point(Vector3.One, 1000f, 5f));
        }

        Assert.Equal(dark, rig.Render(LookingAtTheOrigin()));
        Assert.Equal(SceneRenderer.MaxLights, rig.Renderer.LastStats!.Lights);
        rig.Ecs.Set(rig.Spawn(Transform.At(new Double3(0, 2, 0))), Light.Point(Vector3.One, 1000f, 8f));
        long lit = Brightness(rig.Render(LookingAtTheOrigin()));
        Assert.True(lit > Brightness(dark) * 1.3, $"{lit} with the light, {Brightness(dark)} without");
    }

    [Fact]
    public void ARendererDrawsAFrameOnce()
    {
        using var rig = new Rig(Device);
        using FrameLoop loop = Device.CreateFrameLoop();
        using GpuImage target = Device.CreateImage(new ImageDescription(PixelFormat.R8G8B8A8Unorm, Width, Height, ImageUsage.ColorAttachment), "Twice");
        Frame frame = loop.BeginFrame()!;
        rig.Renderer.Render(frame, rig.View, LookingAtTheOrigin(), RenderTarget.Offscreen(target));
        Assert.Throws<InvalidOperationException>(() => rig.Renderer.Render(frame, rig.View, LookingAtTheOrigin(), RenderTarget.Offscreen(target)));
        loop.EndFrame(frame);
        loop.WaitIdle();
    }

    private static long Brightness(byte[] image)
    {
        long sum = 0;
        for (int i = 0; i < image.Length; i += 4)
        {
            sum += image[i] + image[i + 1] + image[i + 2];
        }

        return sum;
    }

    [Fact]
    public void AnEntityDrawsWhatASceneOfTheSameModelDraws()
    {
        using var rig = new Rig(Device);
        using RenderScene scene = rig.Renderer.CreateScene(GoldenScene.Build());
        rig.Spawn(Transform.Identity); // an entity without a model draws nothing
        rig.SpawnModel(rig.Models.Add(GoldenScene.Build()), Transform.Identity);
        Camera camera = LookingAtTheOrigin();

        byte[] fromEntities = rig.Render(camera);

        using var loop = Device.CreateFrameLoop();
        using GpuImage target = Device.CreateImage(new ImageDescription(PixelFormat.R8G8B8A8Unorm, Width, Height, ImageUsage.ColorAttachment), "scene target");
        Frame frame = loop.BeginFrame()!;
        rig.Renderer.Render(frame, scene, camera, RenderTarget.Offscreen(target), Legacy.Settings());
        loop.EndFrame(frame);
        loop.WaitIdle();
        byte[] fromScene = Device.ReadImage(target, ImageState.TransferSource);

        // The scene carries its own sun and lights as defaults; the world has none, so compare the shapes: the same pixels are sky and the same are not.
        Assert.True(fromEntities.Distinct().Count() > 20, "the picture is not blank");
        using var empty = new Rig(Device);
        byte[] sky = empty.Render(camera);
        int coveredByEntities = PixelsDifferent(fromEntities, sky);
        int coveredByScene = PixelsDifferent(fromScene, sky);
        Assert.True(coveredByEntities > 1000);
        Assert.InRange(coveredByEntities, coveredByScene * 0.9, coveredByScene * 1.1);
    }

    [Fact]
    public void ManyEntitiesShareOneModelAndEachDrawsItsMeshes()
    {
        using var rig = new Rig(Device);
        var model = new TestScene();
        int white = model.AddMaterial(new MaterialData());
        model.AddBox(Vector3.Zero, new Vector3(1, 1, 1), white).AddBox(new Vector3(0, 1, 0), new Vector3(0.5f), white);
        uint id = rig.Models.Add(model.ToModel());
        Assert.Equal(2, rig.Models.FindBlocking(id)!.MeshCount);

        for (int i = 0; i < 5; i++)
        {
            rig.SpawnModel(id, Transform.At(new Double3((i - 2) * 1.5, 0, 0)));
        }

        var camera = new Camera { Position = new Double3(0, 1, 8) };
        camera.LookAt(new Double3(0, 0.5, 0));
        rig.Render(camera, new RenderSettings { Tonemapper = Tonemapper.PbrNeutral, ExposureMode = ExposureMode.Fixed, Ev100 = Legacy.Ev100, CullDraws = false });

        Assert.Equal(5 * 2 * 2, rig.Renderer.ReadExactStats()!.Draws); // two passes (depth and forward) of ten meshes
        Assert.Equal(1, rig.Models.Count);
    }

    [Fact]
    public void RotationAndScaleOfTheEntityPlaceTheModel()
    {
        using var rig = new Rig(Device);
        var model = new TestScene();
        int white = model.AddMaterial(new MaterialData());
        model.AddWall(Vector3.Zero, 1f, 1f, white); // faces +Z; a single-sided face is not drawn from behind
        uint id = rig.Models.Add(model.ToModel());
        var camera = new Camera { Position = new Double3(0, 0, 6) };
        camera.LookAt(Double3.Zero);

        using var emptyRig = new Rig(Device);
        byte[] sky = emptyRig.Render(camera);

        Entity wall = rig.SpawnModel(id, Transform.Identity);
        int normal = PixelsDifferent(rig.Render(camera), sky);
        Assert.True(normal > 500, $"the wall covers {normal} pixels");

        rig.Ecs.Set(wall, new Transform(Double3.Zero, Quaternion.Identity, new Vector3(2f)));
        int doubled = PixelsDifferent(rig.Render(camera), sky);
        Assert.InRange(doubled, normal * 3.2, normal * 4.8); // twice as wide and as high: about four times the pixels

        rig.Ecs.Set(wall, new Transform(Double3.Zero, Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI), Vector3.One));
        int turnedAway = PixelsDifferent(rig.Render(camera), sky);
        Assert.Equal(0, turnedAway); // its back is culled

        rig.Ecs.Set(wall, new Transform(new Double3(-1000, 0, 0), Quaternion.Identity, Vector3.One));
        Assert.Equal(0, PixelsDifferent(rig.Render(camera), sky)); // moved out of view
    }

    [Fact]
    public void TheFirstFogOfTheWorldIsTheFog()
    {
        using var rig = new Rig(Device);
        byte[] clear = rig.Render(LookingAtTheOrigin());
        Entity fog = rig.Ecs.CreateEntity();
        rig.Ecs.Set(fog, new Fog { Visibility = 10f, Color = new Vector3(1f, 0.2f, 0.2f) });
        byte[] foggy = rig.Render(LookingAtTheOrigin());
        Assert.True(foggy[0] > foggy[1], "the fog's colour");
        Assert.NotEqual(clear, foggy);

        rig.Ecs.Destroy(fog);
        Assert.Equal(clear, rig.Render(LookingAtTheOrigin()));
    }

    [Fact]
    public void ALightEntityLightsTheWorld()
    {
        using var rig = new Rig(Device);
        var model = new TestScene();
        int white = model.AddMaterial(new MaterialData());
        model.AddGround(10, white);
        rig.SpawnModel(rig.Models.Add(model.ToModel()), Transform.Identity);
        var camera = new Camera { Position = new Double3(0, 4, 8) };
        camera.LookAt(Double3.Zero);

        long dark = Brightness(rig.Render(camera));

        Entity lamp = rig.Spawn(Transform.At(new Double3(0, 2, 0)));
        rig.Ecs.Set(lamp, Light.Point(Vector3.One, 80f, range: 12f));
        long lit = Brightness(rig.Render(camera));
        Assert.Equal(1, rig.Renderer.LastStats!.Lights);
        Assert.True(lit > dark * 1.05, $"{lit} lit against {dark} dark");

        // A directional light is the sun: it is not one of the cluster lights.
        Entity sun = rig.Spawn(new Transform(Double3.Zero, Quaternion.CreateFromAxisAngle(Vector3.UnitX, -MathF.PI / 3f), Vector3.One));
        rig.Ecs.Set(sun, Light.Sun(Vector3.One, 3f));
        long sunlit = Brightness(rig.Render(camera));
        Assert.Equal(1, rig.Renderer.LastStats!.Lights);
        Assert.True(sunlit > lit, $"{sunlit} in the sun against {lit}");
    }

    [Fact]
    public void ANeverUsedIdAndARemovedModelDrawNothing()
    {
        using var rig = new Rig(Device);
        var model = new TestScene();
        int white = model.AddMaterial(new MaterialData());
        model.AddBox(Vector3.Zero, Vector3.One, white);
        uint id = rig.Models.Add(model.ToModel());
        rig.SpawnModel(id, Transform.Identity);
        rig.SpawnModel(9999, Transform.Identity);
        rig.SpawnModel(0, Transform.Identity);
        var camera = new Camera { Position = new Double3(0, 0, 5) };
        camera.LookAt(Double3.Zero);

        rig.Render(camera);
        Assert.Equal(2, rig.Renderer.ReadExactStats()!.Draws); // the box, in two passes

        Assert.True(rig.Models.Remove(id));
        Assert.False(rig.Models.Remove(id));
        Assert.Null(rig.Models.FindBlocking(id));
        rig.Render(camera);
        Assert.Equal(0, rig.Renderer.ReadExactStats()!.Draws);
    }

    [Fact]
    public void AModelFarFromTheOriginLooksTheSameAsAtIt()
    {
        using var rig = new Rig(Device);
        uint id = rig.Models.Add(GoldenScene.Build());
        Entity entity = rig.SpawnModel(id, Transform.Identity);
        byte[] near = rig.Render(LookingAtTheOrigin());

        var far = new Double3(2_000_000, 40, -3_000_000);
        rig.Ecs.Set(entity, Transform.At(far));
        var camera = new Camera { Position = far + new Double3(-0.5, 4.2, 9) };
        camera.LookAt(far + new Double3(0, 0.8, 0));
        byte[] shifted = rig.Render(camera);

        int different = PixelsDifferent(near, shifted);
        Assert.True(different < Width * Height * 0.01, $"{different} pixels differ");
    }

    [Fact]
    public void TheMainCameraEntityDrivesTheCamera()
    {
        NativeRequirements.Require(typeof(Flecs).Assembly, "flecs");
        using var rig = new Rig(Device);
        var camera = new Camera();
        Assert.False(rig.View.TryGetMainCamera(camera));

        Entity eye = rig.Spawn(new Transform(new Double3(1, 2, 3), Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2f), Vector3.One));
        rig.Ecs.Set(eye, new CameraComponent { FovDegrees = 90f, Near = 0.5f, ClusterFar = 80f });
        rig.Ecs.Progress(1f / 60f);
        Assert.False(rig.View.TryGetMainCamera(camera)); // a lens alone is not the main camera

        rig.Ecs.Add<MainCamera>(eye);
        Assert.True(rig.View.TryGetMainCamera(camera));
        Assert.Equal(new Double3(1, 2, 3), camera.Position);
        Assert.Equal(MathF.PI / 2f, camera.Yaw, 1e-4f);
        Assert.Equal(0f, camera.Pitch, 1e-4f);
        Assert.Equal(MathF.PI / 2f, camera.VerticalFov, 1e-4f);
        Assert.Equal(0.5f, camera.Near);
        Assert.Equal(80f, camera.ClusterFar);
    }

    private static string FixtureModel => Path.Combine(RepositoryRoot, "Tests", "Weft.Rendering.Tests", "Fixtures", "models", "NormalTangentTest.glb");

    /// <summary>A glTF with one triangle, as text: a second, different model for the reload test.</summary>
    private static string Triangle()
    {
        byte[] buffer = new byte[36];
        float[] positions = [0, 0, 0, 1, 0, 0, 0, 1, 0];
        Buffer.BlockCopy(positions, 0, buffer, 0, 36);
        return "{\"asset\":{\"version\":\"2.0\"},\"scene\":0,\"scenes\":[{\"nodes\":[0]}],\"nodes\":[{\"mesh\":0}],"
            + "\"meshes\":[{\"primitives\":[{\"attributes\":{\"POSITION\":0}}]}],"
            + "\"accessors\":[{\"bufferView\":0,\"componentType\":5126,\"count\":3,\"type\":\"VEC3\",\"min\":[0,0,0],\"max\":[1,1,0]}],"
            + "\"bufferViews\":[{\"buffer\":0,\"byteLength\":36}],"
            + "\"buffers\":[{\"byteLength\":36,\"uri\":\"data:application/octet-stream;base64," + Convert.ToBase64String(buffer) + "\"}]}";
    }

    [Fact]
    public void ModelsLoadOncePerPathAndReloadInPlace()
    {
        string folder = Directory.CreateTempSubdirectory("weft-models").FullName;
        try
        {
            File.Copy(FixtureModel, Path.Combine(folder, "thing.glb"));
            using var rig = new Rig(Device);
            rig.Files.Mount("res://", new DirectorySource(folder));

            uint id = rig.Models.Load("res://thing.glb");
            Assert.NotEqual(0u, id);
            Assert.Equal(id, rig.Models.Load("res://thing.glb"));
            Assert.Equal(id, rig.Models.IdOf("res://./thing.glb"));
            Assert.Equal(1, rig.Models.Count);
            int meshes = rig.Models.FindBlocking(id)!.MeshCount;
            Assert.True(meshes >= 1);

            Entity entity = rig.SpawnModel(id, Transform.Identity);
            Assert.False(rig.Models.Reload("res://missing.glb"));

            // The file changes on disk: the same id shows the new model.
            File.Delete(Path.Combine(folder, "thing.glb"));
            File.WriteAllText(Path.Combine(folder, "thing.gltf"), Triangle());
            Assert.Throws<System.IO.FileNotFoundException>(() => rig.Models.Load("res://thing.gltf2")); // a path with no file has no id
            uint other = rig.Models.Load("res://thing.gltf");
            Assert.Equal(1, rig.Models.FindBlocking(other)!.MeshCount);
            File.WriteAllText(Path.Combine(folder, "thing.gltf"), Triangle().Replace("\"nodes\":[{\"mesh\":0}]", "\"nodes\":[{\"mesh\":0},{\"mesh\":0}]").Replace("\"nodes\":[0]", "\"nodes\":[0,1]"));
            Assert.True(rig.Models.Reload("res://thing.gltf"));
            Assert.Equal(2, rig.Models.FindBlocking(other)!.MeshCount); // the same id, the new content
            Assert.Equal(id, rig.Ecs.Get<ModelRenderer>(entity).Model);

            // A file that no longer loads keeps the model that works.
            File.WriteAllText(Path.Combine(folder, "thing.gltf"), "not a gltf");
            Assert.True(rig.Models.Reload("res://thing.gltf")); // read in the background: the error is logged, and nothing changes
            Assert.Equal(2, rig.Models.FindBlocking(other)!.MeshCount);
            Assert.Equal(ModelState.Ready, rig.Models.StateOf(other));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void AnImportedModelFindsItsTexturesInTheirFilesAndReachesTheGpuAsTheSourceDoes()
    {
        string folder = Directory.CreateTempSubdirectory("weft-imported-model").FullName;
        try
        {
            File.Copy(FixtureModel, Path.Combine(folder, "thing.glb"));
            var files = new VirtualFileSystem();
            files.Mount("res://", new DirectorySource(folder, writable: true));
            var content = new ContentLoader(files);
            using var library = new ModelLibrary(files, content);
            using var rig = new Rig(Device);
            var caps = new TextureCaps(Device.SupportsBc, Device.SupportsAstc);
            library.Attach(rig.Renderer, caps);
            uint id = library.Load("res://thing.glb");
            GpuModel fromSource = library.FindBlocking(id)!;
            int meshes = fromSource.MeshCount;
            ModelData source = content.LoadModel("res://thing.glb", new ContentOptions { TextureCaps = caps });

            Assert.True(new AssetImporter(files).Run().Success);
            content.Refresh();
            Assert.True(Directory.EnumerateFiles(Path.Combine(folder, "imported", "thing.glb"), "*.wtex").Any(), "the textures are files of their own");
            Assert.True(library.Reload("res://thing.glb")); // the model is its artifact now: the same id, the textures from their files
            ModelData imported = content.LoadModel("res://thing.glb", new ContentOptions { TextureCaps = caps });

            Assert.NotSame(fromSource, library.FindBlocking(id));
            Assert.Equal(meshes, library.FindBlocking(id)!.MeshCount);
            Assert.Equal(source.Textures.Count, imported.Textures.Count);
            for (int i = 0; i < source.Textures.Count; i++)
            {
                Assert.Equal((source.Textures[i].Width, source.Textures[i].Height, source.Textures[i].Srgb, source.Textures[i].Sampler), (imported.Textures[i].Width, imported.Textures[i].Height, imported.Textures[i].Srgb, imported.Textures[i].Sampler));
                Assert.Equal(source.Textures[i].Mips.Count, imported.Textures[i].Mips.Count);
            }

            Assert.Equal(source.Meshes.Select(m => m.Vertices.Length), imported.Meshes.Select(m => m.Vertices.Length));
            Assert.Equal(source.Materials.Select(m => (m.BaseColorTexture, m.NormalTexture, m.MetallicRoughnessTexture)), imported.Materials.Select(m => (m.BaseColorTexture, m.NormalTexture, m.MetallicRoughnessTexture)));
            if (Device.SupportsBc)
            {
                Assert.All(imported.Textures, t => Assert.True(t.Format is PixelFormat.Bc7SrgbBlock or PixelFormat.Bc7UnormBlock or PixelFormat.Bc5UnormBlock));
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void IdsComeBeforeTheGpuAndTheModelFollowsOnceARendererIsAttached()
    {
        string small = FixtureModel;

        var files = new VirtualFileSystem();
        files.Mount("res://", new DirectorySource(Path.GetDirectoryName(small)!));
        using var library = new ModelLibrary(files, new ContentLoader(files));
        Assert.False(library.IsAttached);

        // A script runs before there is a renderer: it gets its id, and a path that names no file is an error it can see.
        uint id = library.Load("res://NormalTangentTest.glb");
        Assert.NotEqual(0u, id);
        Assert.Throws<FileNotFoundException>(() => library.Load("res://nothing.glb"));
        Assert.Null(library.FindBlocking(id));
        Assert.Throws<InvalidOperationException>(() => library.Add(GoldenScene.Build()));

        using var rig = new Rig(Device);
        library.Attach(rig.Renderer, new TextureCaps(Device.SupportsBc, Device.SupportsAstc));
        GpuModel model = library.FindBlocking(id)!;
        Assert.True(model.MeshCount > 0);
        Assert.Same(model, library.FindBlocking(id));

        // The device going away frees the models; the ids survive and the models come back.
        library.Detach();
        Assert.Null(library.FindBlocking(id));
        library.Attach(rig.Renderer, new TextureCaps(Device.SupportsBc, Device.SupportsAstc));
        Assert.NotNull(library.FindBlocking(id));
    }

    [Fact]
    public void PostProcessComponentAppliesToRenderSettingsAndRoundTripsXmlScene()
    {
        using var rig = new Rig(Device);
        var settings = new RenderSettings();
        Assert.False(rig.View.ApplyPostProcess(settings));

        Entity root = rig.Ecs.CreateEntity("post");
        rig.Ecs.Set(root, new PostProcess
        {
            Gtao = true,
            GtaoRadius = 1.25f,
            GtaoStrength = 1.5f,
            Taa = false,
            TaaBlendFactor = 0.2f,
            Bloom = true,
            BloomIntensity = 0.08f,
            BloomThreshold = 1.2f,
            BloomSoftKnee = 0.4f,
        });

        Assert.True(rig.View.TryGetPostProcess(out PostProcess read));
        Assert.Equal(1.25f, read.GtaoRadius);
        Assert.True(rig.View.ApplyPostProcess(settings));
        Assert.True(settings.Gtao);
        Assert.Equal(1.25f, settings.GtaoRadius);
        Assert.Equal(1.5f, settings.GtaoStrength);
        Assert.False(settings.Taa);
        Assert.Equal(0.2f, settings.TaaBlendFactor);
        Assert.True(settings.Bloom);
        Assert.Equal(0.08f, settings.BloomIntensity);
        Assert.Equal(1.2f, settings.BloomThreshold);
        Assert.Equal(0.4f, settings.BloomSoftKnee);

        string xml = rig.Ecs.SaveScene();
        using var restored = new World();
        restored.LoadScene(xml);
        using var restoredView = new RenderWorld(restored, rig.Models) { WaitForModels = true };
        Assert.True(restoredView.TryGetPostProcess(out PostProcess roundTripped));
        Assert.Equal(read, roundTripped);
    }

    [Theory]
    [InlineData((byte)ExposureMode.Auto)]
    [InlineData((byte)ExposureMode.Fixed)]
    [InlineData((byte)ExposureMode.Camera)]
    public void PostProcessExposureAndToneMapperReachRenderSettingsInEveryMode(byte mode)
    {
        using var rig = new Rig(Device);
        Entity root = rig.Ecs.CreateEntity("post");
        rig.Ecs.Set(root, new PostProcess
        {
            ExposureMode = mode,
            ExposureCompensation = 1.5f,
            Ev100 = 4.5f,
            Aperture = 2f,
            ShutterSeconds = 0.02f,
            Iso = 400f,
            MinEv100 = -3f,
            MaxEv100 = 9f,
            AdaptationSpeedBright = 5f,
            AdaptationSpeedDark = 0.25f,
            Tonemapper = (byte)Tonemapper.PbrNeutral,
        });

        var settings = new RenderSettings();
        Assert.True(rig.View.ApplyPostProcess(settings));
        Assert.Equal((ExposureMode)mode, settings.ExposureMode);
        Assert.Equal(Tonemapper.PbrNeutral, settings.Tonemapper);
        Assert.Equal(MathF.Pow(2f, 1.5f), settings.Exposure, 1e-5f);                       // stops in the scene, a factor in the renderer
        Assert.Equal(mode == (byte)ExposureMode.Fixed ? 4.5f : new RenderSettings().Ev100, settings.Ev100);   // only the fixed mode has an EV100 of its own
        Assert.Equal(2f, settings.Aperture);
        Assert.Equal(0.02f, settings.ShutterSeconds);
        Assert.Equal(400f, settings.Iso);
        Assert.Equal(-3f, settings.MinEv100);
        Assert.Equal(9f, settings.MaxEv100);
        Assert.Equal(5f, settings.AdaptationSpeedBright);
        Assert.Equal(0.25f, settings.AdaptationSpeedDark);
        Assert.Equal(ExposureMath.Ev100(2f, 0.02f, 400f), mode == (byte)ExposureMode.Camera ? settings.ManualEv100 : ExposureMath.Ev100(2f, 0.02f, 400f), 1e-5f);

        // The dev overlay's own compensation is not the scene's: applying the scene does not touch it.
        settings.DevExposure = 3f;
        Assert.True(rig.View.ApplyPostProcess(settings));
        Assert.Equal(3f, settings.DevExposure);
    }

    [Fact]
    public void ASceneWithoutTheExposureFieldsGetsAutomaticExposureAndTheEnginesDefaults()
    {
        using var rig = new Rig(Device);
        // A PostProcess as the scenes written before the exposure fields hold it: a field the element does not name is 0.
        const string xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <Scene version="1">
              <Entity id="1" name="post">
                <PostProcess Gtao="true" GtaoRadius="1" GtaoStrength="1" Taa="false" TaaBlendFactor="0.1" Bloom="true" BloomIntensity="0.04" BloomThreshold="1" BloomSoftKnee="0.5"/>
              </Entity>
            </Scene>
            """;
        using var world = new World();
        world.LoadScene(xml);
        using var view = new RenderWorld(world, rig.Models) { WaitForModels = true };
        var settings = new RenderSettings { ExposureMode = ExposureMode.Fixed, Tonemapper = Tonemapper.PbrNeutral, Exposure = 4f, Ev100 = 1f, MinEv100 = 3f };
        Assert.True(view.ApplyPostProcess(settings));

        var defaults = new RenderSettings();
        Assert.Equal(ExposureMode.Auto, settings.ExposureMode);
        Assert.Equal(Tonemapper.Gt7, settings.Tonemapper);
        Assert.Equal(1f, settings.Exposure);
        Assert.Equal(defaults.Ev100, settings.Ev100);
        Assert.Equal(defaults.Aperture, settings.Aperture);
        Assert.Equal(defaults.ShutterSeconds, settings.ShutterSeconds);
        Assert.Equal(defaults.Iso, settings.Iso);
        Assert.Equal(-6f, settings.MinEv100);
        Assert.Equal(20f, settings.MaxEv100);
        Assert.Equal(defaults.AdaptationSpeedBright, settings.AdaptationSpeedBright);
        Assert.Equal(defaults.AdaptationSpeedDark, settings.AdaptationSpeedDark);
    }

    [Fact]
    public void ExposureFieldsRoundTripInTheSceneXmlByName()
    {
        using var rig = new Rig(Device);
        using var world = new World();
        Entity root = world.CreateEntity("post");
        world.Set(root, new PostProcess { ExposureMode = (byte)ExposureMode.Fixed, Ev100 = 3.5f, ExposureCompensation = -1f, Tonemapper = (byte)Tonemapper.PbrNeutral, MinEv100 = -2f });
        string xml = world.SaveScene();
        Assert.Contains("ExposureMode=\"1\"", xml, StringComparison.Ordinal);
        Assert.Contains("Ev100=\"3.5\"", xml, StringComparison.Ordinal);
        Assert.Contains("ExposureCompensation=\"-1\"", xml, StringComparison.Ordinal);
        Assert.Contains("Tonemapper=\"1\"", xml, StringComparison.Ordinal);
        Assert.Contains("Aperture=\"0\"", xml, StringComparison.Ordinal);       // 0 is written as it is: for the camera it means the engine's default

        using var restored = new World();
        restored.LoadScene(xml);
        using var view = new RenderWorld(restored, rig.Models) { WaitForModels = true };
        Assert.True(view.TryGetPostProcess(out PostProcess read));
        Assert.Equal((byte)ExposureMode.Fixed, read.ExposureMode);
        Assert.Equal(3.5f, read.Ev100);
        Assert.Equal(-1f, read.ExposureCompensation);
        Assert.Equal((byte)Tonemapper.PbrNeutral, read.Tonemapper);
        Assert.Equal(-2f, read.MinEv100);
        Assert.Equal(0f, read.Aperture);
    }

    [Fact]
    public void ABadExposureModeOrNumberFallsBackToTheDefaultAndALeftScenePutsTheDefaultsBack()
    {
        using var rig = new Rig(Device);
        using var world = new World();
        Entity root = world.CreateEntity("post");
        world.Set(root, new PostProcess { ExposureMode = 9, Tonemapper = 7, ExposureCompensation = float.NaN, Aperture = -3f, MaxEv100 = float.PositiveInfinity });
        using var view = new RenderWorld(world, rig.Models) { WaitForModels = true };
        var settings = new RenderSettings();
        Assert.True(view.ApplyPostProcess(settings));
        Assert.Equal(ExposureMode.Auto, settings.ExposureMode);
        Assert.Equal(Tonemapper.Gt7, settings.Tonemapper);
        Assert.Equal(1f, settings.Exposure);
        Assert.Equal(8f, settings.Aperture);
        Assert.Equal(20f, settings.MaxEv100);

        // The scene is gone: the renderer's defaults come back, and what a tool put on top stays.
        settings.ExposureMode = ExposureMode.Camera;
        settings.Tonemapper = Tonemapper.PbrNeutral;
        settings.Exposure = 8f;
        settings.MinEv100 = 1f;
        settings.DevExposure = 2f;
        RenderWorld.ResetPostProcess(settings);
        var defaults = new RenderSettings();
        Assert.Equal(defaults.ExposureMode, settings.ExposureMode);
        Assert.Equal(defaults.Tonemapper, settings.Tonemapper);
        Assert.Equal(1f, settings.Exposure);
        Assert.Equal(defaults.MinEv100, settings.MinEv100);
        Assert.Equal(2f, settings.DevExposure);
    }

    [Fact]
    public void AnExtremeExposureValueInASceneIsHeldToAFewStops()
    {
        using var rig = new Rig(Device);
        using var world = new World();
        Entity root = world.CreateEntity("post");
        world.Set(root, new PostProcess { ExposureMode = (byte)ExposureMode.Fixed, Ev100 = 1e30f, MinEv100 = -1e30f, MaxEv100 = 1e30f });
        using var view = new RenderWorld(world, rig.Models) { WaitForModels = true };
        var settings = new RenderSettings();
        Assert.True(view.ApplyPostProcess(settings));
        Assert.Equal(40f, settings.Ev100);
        Assert.Equal(-40f, settings.MinEv100);
        Assert.Equal(40f, settings.MaxEv100);
    }

    [Fact]
    public void ColorGradingFieldsApplyClampRefuseNonFiniteAndReset()
    {
        using var rig = new Rig(Device);
        var files = new VirtualFileSystem();
        using var textures = new TextureLibrary(files, new ContentLoader(files));
        var lut = new ColorLutData("Test LUT", 16, new byte[256 * 16 * 4]);
        uint lutId = textures.AddLut(lut);

        using var world = new World();
        Entity root = world.CreateEntity("post");
        world.Set(root, new PostProcess
        {
            Temperature = 3f,
            Tint = -2f,
            Contrast = 0.5f,
            Lift = new Vector3(0.2f, -3f, float.NaN),
            Gamma = new Vector3(-0.3f, float.PositiveInfinity, 0.4f),
            Gain = new Vector3(5f, 0.1f, -5f),
            Saturation = -0.75f,
            Vignette = 2f,
            VignetteSoftness = 0f,
            Lut = lutId,
            LutFade = 0.3f,
            Grain = 0.4f,
        });

        using var view = new RenderWorld(world, rig.Models, textures: textures) { WaitForModels = true };
        var settings = new RenderSettings();
        Assert.True(view.ApplyPostProcess(settings));
        Assert.Equal(1f, settings.Temperature);
        Assert.Equal(-1f, settings.Tint);
        Assert.Equal(0.5f, settings.Contrast);
        Assert.Equal(new Vector3(0.2f, -1f, 0f), settings.Lift);
        Assert.Equal(new Vector3(-0.3f, 0f, 0.4f), settings.Gamma);
        Assert.Equal(new Vector3(1f, 0.1f, -1f), settings.Gain);
        Assert.Equal(-0.75f, settings.Saturation);
        Assert.Equal(1f, settings.Vignette);
        Assert.Equal(0.5f, settings.VignetteSoftness);      // 0 means the default 0.5
        Assert.Same(lut, settings.Lut);
        Assert.Equal(0.3f, settings.LutFade);
        Assert.Equal(0.4f, settings.Grain);

        // ResetPostProcess puts every grading field back to neutral defaults.
        RenderWorld.ResetPostProcess(settings);
        var defaults = new RenderSettings();
        Assert.Equal(defaults.Temperature, settings.Temperature);
        Assert.Equal(defaults.Tint, settings.Tint);
        Assert.Equal(defaults.Contrast, settings.Contrast);
        Assert.Equal(defaults.Lift, settings.Lift);
        Assert.Equal(defaults.Gamma, settings.Gamma);
        Assert.Equal(defaults.Gain, settings.Gain);
        Assert.Equal(defaults.Saturation, settings.Saturation);
        Assert.Equal(defaults.Vignette, settings.Vignette);
        Assert.Equal(defaults.VignetteSoftness, settings.VignetteSoftness);
        Assert.Null(settings.Lut);
        Assert.Equal(defaults.LutFade, settings.LutFade);
        Assert.Equal(defaults.Grain, settings.Grain);
    }

    [Fact]
    public void ColorGradingFieldsRoundTripInSceneXml()
    {
        using var rig = new Rig(Device);
        string folder = Directory.CreateTempSubdirectory("weft-grading-scene-xml").FullName;
        try
        {
            File.WriteAllBytes(Path.Combine(folder, "grade.png"), Png.Encode(256, 16, new byte[256 * 16 * 4]));
            var files = new VirtualFileSystem();
            files.Mount("res://", new DirectorySource(folder));
            var content = new ContentLoader(files);
            using var textures = new TextureLibrary(files, content);

            using var world = new World { Files = files, Assets = content.Assets };
            world.RegisterAssetType("texture", id => textures.PathOf(id) is { } p ? content.Assets.RefOf(p) : null, r => content.Assets.Resolve(r) is { } p ? textures.Load(p) : 0);

            uint lutId = textures.Load("res://grade.png");
            var authored = new PostProcess
            {
                Temperature = 0.25f,
                Tint = -0.15f,
                Contrast = 0.3f,
                Lift = new Vector3(0.05f, -0.02f, 0.01f),
                Gamma = new Vector3(0.1f, 0.2f, -0.1f),
                Gain = new Vector3(-0.05f, 0.15f, 0.2f),
                Saturation = -0.4f,
                Vignette = 0.7f,
                VignetteSoftness = 0.35f,
                Lut = lutId,
                LutFade = 0.25f,
                Grain = 0.15f,
            };

            Entity root = world.CreateEntity("post");
            world.Set(root, authored);

            string xml = world.SaveScene();
            Assert.Contains("Temperature=\"0.25\"", xml, StringComparison.Ordinal);
            Assert.Contains("Tint=\"-0.15\"", xml, StringComparison.Ordinal);
            Assert.Contains("Contrast=\"0.3\"", xml, StringComparison.Ordinal);
            Assert.Contains("Saturation=\"-0.4\"", xml, StringComparison.Ordinal);
            Assert.Contains("Vignette=\"0.7\"", xml, StringComparison.Ordinal);
            Assert.Contains("VignetteSoftness=\"0.35\"", xml, StringComparison.Ordinal);
            Assert.Contains("res://grade.png", xml, StringComparison.Ordinal);
            Assert.Contains("LutFade=\"0.25\"", xml, StringComparison.Ordinal);
            Assert.Contains("Grain=\"0.15\"", xml, StringComparison.Ordinal);

            using var restored = new World { Files = files, Assets = content.Assets };
            restored.RegisterAssetType("texture", id => textures.PathOf(id) is { } p ? content.Assets.RefOf(p) : null, r => content.Assets.Resolve(r) is { } p ? textures.Load(p) : 0);
            restored.LoadScene(xml);
            using var view = new RenderWorld(restored, rig.Models, textures: textures) { WaitForModels = true };
            Assert.True(view.TryGetPostProcess(out PostProcess read));
            Assert.Equal(authored, read);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void FilterHidesModelsAndLightsAndShowsThemAgain()
    {
        using var rig = new Rig(Device);
        var model = new TestScene();
        int white = model.AddMaterial(new MaterialData { BaseColorFactor = Vector4.One, MetallicFactor = 0f, RoughnessFactor = 0.8f });
        model.AddGround(10f, white);
        uint groundId = rig.Models.Add(model.ToModel());
        var boxModel = new TestScene();
        boxModel.AddBox(new Vector3(0, 1, 0), Vector3.One, boxModel.AddMaterial(new MaterialData { BaseColorFactor = Vector4.One }));
        uint boxId = rig.Models.Add(boxModel.ToModel());

        Camera camera = LookingAtTheOrigin();
        byte[] empty = rig.Render(camera);
        Entity ground = rig.SpawnModel(groundId, Transform.Identity);
        Entity box = rig.SpawnModel(boxId, Transform.Identity);
        Entity lamp = rig.Spawn(Transform.At(new Double3(0, 2.5, 0)));
        rig.Ecs.Set(lamp, Light.Point(Vector3.One, 1000f, range: 12f));

        byte[] shown = rig.Render(camera);
        long shownBrightness = Brightness(shown);
        Assert.Equal(1, rig.Renderer.LastStats!.Lights);

        // Hide the box model: the picture matches the ground and light alone.
        rig.View.Filter = e => e != box;
        byte[] withoutBox = rig.Render(camera);
        Assert.NotEqual(shown, withoutBox);
        Assert.Equal(1, rig.Renderer.LastStats!.Lights);

        // Hide the light too: the picture is darker and no point light is gathered.
        rig.View.Filter = e => e != box && e != lamp;
        byte[] withoutBoxAndLamp = rig.Render(camera);
        Assert.Equal(0, rig.Renderer.LastStats!.Lights);
        Assert.True(Brightness(withoutBoxAndLamp) < shownBrightness, $"{Brightness(withoutBoxAndLamp)} without lamp against {shownBrightness} shown");

        // Hide the ground too: the picture matches the empty world.
        rig.View.Filter = e => e != ground && e != box && e != lamp;
        Assert.Equal(empty, rig.Render(camera));

        // Clear the filter: both the box and the light are drawn again.
        rig.View.Filter = null;
        Assert.Equal(shown, rig.Render(camera));
        Assert.Equal(1, rig.Renderer.LastStats!.Lights);
    }
}
