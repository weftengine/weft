using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Weft.Content;
using Weft.Content.Animation;
using Weft.Content.Materials;
using Weft.Core.Assets;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Editor.Assets;
using Weft.Editor.Thumbnails;
using Weft.Graphics;
using Weft.Native.Tests;
using Weft.Graphics.Tests;
using Weft.Rendering;
using Weft.Rendering.Shaders;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>
/// The real thumbnail renderer on a GPU: its own <see cref="SceneRenderer"/> beside another one on the same device, its own frames, its textures and the order things are freed in. Each test skips with no GPU
/// (<c>WEFT_REQUIRE_VULKAN=1</c> makes that a failure, as in CI with lavapipe) and fails when the validation layer reports an error. The pixels are checked for what they must show, never against a stored image.
/// </summary>
[Collection("editor")]
public sealed class ThumbnailGpuTests
{
    private static readonly string s_shaderCache = GpuFixture.ShaderCacheFolder;

    private sealed class Rig : IDisposable
    {
        public Rig()
        {
            if (!GraphicsDevice.TryCreate(new GraphicsDeviceOptions { ApplicationName = "Weft editor thumbnail tests" }, out GraphicsDevice? device, out string? error))
            {
                if (Environment.GetEnvironmentVariable("WEFT_REQUIRE_VULKAN") == "1")
                {
                    Assert.Fail($"A GPU is required here: {error}");
                }

                Assert.Skip(error ?? "no GPU");
            }

            Device = device!;
            Device.TakeValidationErrors();
            Shaders = ShaderLibrary.Standard(s_shaderCache);
        }

        public GraphicsDevice Device { get; }

        public ShaderLibrary Shaders { get; }

        public void Dispose()
        {
            string[] errors = Device.TakeValidationErrors();
            Device.Dispose();
            Assert.True(errors.Length == 0, "The validation layer reported errors:\n" + string.Join("\n", errors));
        }
    }

    private static ModelData Box(Vector4 color, string name = "box")
    {
        var material = new MaterialData { BaseColorFactor = color, MetallicFactor = 0, RoughnessFactor = 0.6f };
        MeshData mesh = ProceduralMeshes.Box(name, new Vector3(1, 1, 1), 0);
        return new ModelData
        {
            Name = name,
            Meshes = [mesh],
            Instances = [new MeshInstance(0, Matrix4x4.Identity)],
            Materials = [material],
            Textures = [],
            Lights = [],
            BoundsMin = mesh.BoundsMin,
            BoundsMax = mesh.BoundsMax,
        };
    }

    private static byte[] Read(GraphicsDevice device, IThumbnailTexture texture) => device.ReadImage(((GpuThumbnail)texture).Image, ImageState.ShaderRead);

    private static (int R, int G, int B) Pixel(byte[] rgba, int size, int x, int y) => (rgba[((y * size) + x) * 4], rgba[((y * size) + x) * 4 + 1], rgba[((y * size) + x) * 4 + 2]);

    private static void Dump(string name, int size, byte[] rgba)
    {
        // For looking at what was drawn by hand: set WEFT_THUMBNAIL_DUMP to a folder.
        if (Environment.GetEnvironmentVariable("WEFT_THUMBNAIL_DUMP") is { Length: > 0 } folder)
        {
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(Path.Combine(folder, name + ".png"), Png.Encode(size, size, rgba));
        }
    }

    /// <summary>How many pixels differ from the corner's (the background) by more than a little.</summary>
    private static int Covered(byte[] rgba, int size)
    {
        (int r, int g, int b) = Pixel(rgba, size, 1, 1);
        int count = 0;
        for (int i = 0; i < size * size; i++)
        {
            if (Math.Abs(rgba[i * 4] - r) + Math.Abs(rgba[(i * 4) + 1] - g) + Math.Abs(rgba[(i * 4) + 2] - b) > 24)
            {
                count++;
            }
        }

        return count;
    }

    [Fact]
    public void AModelIsDrawnIntoAThumbnailThatShowsItInItsColorOnAnOpaqueBackground()
    {
        using var rig = new Rig();
        using var gpu = new ThumbnailGpu(rig.Device, rig.Shaders);

        IThumbnailTexture red = gpu.Render(Box(new Vector4(0.9f, 0.1f, 0.1f, 1f), "red box"));
        gpu.WaitIdle();
        byte[] pixels = Read(rig.Device, red);
        Dump("red-box", gpu.Size, pixels);

        Assert.Equal((gpu.Size, gpu.Size), (red.Width, red.Height));
        Assert.NotEqual(0u, red.Index);
        Assert.Equal(gpu.Size * gpu.Size * 4L, red.Bytes);
        Assert.Equal(255, pixels[3]);                                  // opaque, background included
        int covered = Covered(pixels, gpu.Size);
        Assert.InRange(covered, gpu.Size * gpu.Size / 8, gpu.Size * gpu.Size * 9 / 10);   // the box is in the picture, with a margin around it
        (int r, int g, int b) = Pixel(pixels, gpu.Size, gpu.Size / 2, gpu.Size / 2);
        Assert.True(r > g + 40 && r > b + 40, $"the middle of a red box is red, not ({r}, {g}, {b})");

        // A green one is green: the thumbnail follows the model, and the lighting is the same for both.
        IThumbnailTexture green = gpu.Render(Box(new Vector4(0.1f, 0.8f, 0.1f, 1f), "green box"));
        gpu.WaitIdle();
        (int gr, int gg, int gb) = Pixel(Read(rig.Device, green), gpu.Size, gpu.Size / 2, gpu.Size / 2);
        Assert.True(gg > gr + 40 && gg > gb + 40, $"the middle of a green box is green, not ({gr}, {gg}, {gb})");
        Assert.NotEqual(red.Index, green.Index);

        red.Dispose();
        green.Dispose();
    }

    [Fact]
    public void AMaterialIsDrawnAsALitSphereWithItsColor()
    {
        using var rig = new Rig();
        using var gpu = new ThumbnailGpu(rig.Device, rig.Shaders);
        var material = new ResolvedMaterial(new AssetRef("res://lit.slang", AssetUid.None), AlphaMode.Opaque, 0.5f, false, [MaterialParameter.Color("baseColor", new Vector4(0.1f, 0.3f, 0.9f, 1f)), MaterialParameter.Float("roughness", 0.4f)], [], ["res://m.wmat"]);

        IThumbnailTexture thumbnail = gpu.Render(MaterialPreviewModel.Build(material, "blue.wmat", new Dictionary<string, TextureData>()));
        gpu.WaitIdle();
        byte[] pixels = Read(rig.Device, thumbnail);
        Dump("blue-sphere", gpu.Size, pixels);

        int middle = gpu.Size / 2;
        (int r, int g, int b) = Pixel(pixels, gpu.Size, middle, middle);
        Assert.True(b > r + 30 && b > g, $"a blue sphere is blue in the middle, not ({r}, {g}, {b})");

        // A sphere is round: its corners are the background, and lit from one side it is not the same brightness all over.
        Assert.Equal(Pixel(pixels, gpu.Size, 1, 1), Pixel(pixels, gpu.Size, gpu.Size - 2, gpu.Size - 2));
        int lit = Pixel(pixels, gpu.Size, middle - 20, middle - 20) is var p ? p.R + p.G + p.B : 0;
        int shaded = Pixel(pixels, gpu.Size, middle + 20, middle + 20) is var q ? q.R + q.G + q.B : 0;
        Assert.NotEqual(lit, shaded);
        thumbnail.Dispose();
    }

    [Fact]
    public void AMaterialWithACustomShaderIsDrawnWithItFromTheFirstPictureAndItsPipelinesAreFreedWithTheThumbnailsMaterial()
    {
        using var rig = new Rig();
        using var gpu = new ThumbnailGpu(rig.Device, rig.Shaders);
        var material = new ResolvedMaterial(new AssetRef("res://green.slang", AssetUid.None), AlphaMode.Opaque, 0.5f, false, [MaterialParameter.Color("baseColor", new Vector4(0.1f, 0.3f, 0.9f, 1f))], [], ["res://m.wmat"]);
        const string source = """
            #include "common.slang"

            MaterialGraphOutput evaluateMaterialGraph(Material material, float3 worldPos, float3 worldNormal, float3 viewDir, float2 uv0, float2 uv1)
            {
                MaterialGraphOutput o;
                o.baseColor = float3(0.1, 0.9, 0.1);
                o.alpha = 1.0;
                o.metallic = 0.0;
                o.roughness = 0.5;
                o.normal = worldNormal;
                o.occlusion = 1.0;
                o.emissive = float3(0.0, 0.0, 0.0);
                return o;
            }
            """;
        var shader = new MaterialShader("res://green.slang", source, [], ["res://green.slang"], []);
        ModelData sphere = MaterialPreviewModel.Build(material, "green.wmat", new Dictionary<string, TextureData>());

        // The picture is made once and kept: the shader is already what it shows, with no frame to wait for.
        IThumbnailTexture withShader = gpu.Render(sphere, shader);
        IThumbnailTexture without = gpu.Render(sphere);
        gpu.WaitIdle();
        int middle = gpu.Size / 2;
        (int r, int g, int b) = Pixel(Read(rig.Device, withShader), gpu.Size, middle, middle);
        Assert.True(g > r + 30 && g > b + 30, $"the shader's green, not ({r}, {g}, {b})");
        (r, g, b) = Pixel(Read(rig.Device, without), gpu.Size, middle, middle);
        Assert.True(b > r + 30 && b > g, $"the material's own blue, not ({r}, {g}, {b})");

        withShader.Dispose();
        without.Dispose();
    }

    [Fact]
    public void AnImageIsUploadedPixelForPixel()
    {
        using var rig = new Rig();
        using var gpu = new ThumbnailGpu(rig.Device, rig.Shaders);
        byte[] rgba = new byte[16 * 8 * 4];
        for (int i = 0; i < rgba.Length; i++)
        {
            rgba[i] = (byte)((i * 7) + 3);
        }

        IThumbnailTexture thumbnail = gpu.Upload(new ThumbnailBitmap(16, 8, rgba));
        gpu.WaitIdle();

        Assert.Equal((16, 8), (thumbnail.Width, thumbnail.Height));
        Assert.Equal(rgba, Read(rig.Device, thumbnail));
        thumbnail.Dispose();
        thumbnail.Dispose();                                           // a second time does nothing
    }

    [Fact]
    public void ThereCanBeMoreThumbnailsThanFramesInFlightAndEachKeepsItsOwnPicture()
    {
        using var rig = new Rig();
        using var gpu = new ThumbnailGpu(rig.Device, rig.Shaders);
        var made = new List<IThumbnailTexture>();
        for (int i = 0; i < 8; i++)
        {
            made.Add(i % 2 == 0 ? gpu.Render(Box(new Vector4(i / 8f, 0.2f, 0.2f, 1f), "box " + i)) : gpu.Upload(new ThumbnailBitmap(4, 4, Enumerable.Repeat((byte)(i * 20), 64).ToArray())));
        }

        gpu.WaitIdle();

        Assert.Equal(8, made.Select(t => t.Index).Distinct().Count());
        for (int i = 1; i < 8; i += 2)
        {
            Assert.All(Read(rig.Device, made[i]), b => Assert.Equal((byte)(i * 20), b));
        }

        for (int i = 0; i < 8; i += 2)
        {
            Assert.True(Covered(Read(rig.Device, made[i]), gpu.Size) > 500);
        }

        foreach (IThumbnailTexture texture in made)
        {
            texture.Dispose();
        }
    }

    [Fact]
    public void TheModelsThatWereDrawnAreFreedInBatchesOnceTheirFramesAreFinishedAndAllOfThemWhenTheGpuIsWaitedFor()
    {
        using var rig = new Rig();
        using var gpu = new ThumbnailGpu(rig.Device, rig.Shaders);
        var made = new List<IThumbnailTexture>();
        int mostRetained = 0;
        for (int i = 0; i < 20; i++)
        {
            made.Add(gpu.Render(Box(new Vector4(0.7f, 0.7f, 0.2f, 1f), "box " + i)));
            mostRetained = Math.Max(mostRetained, gpu.RetainedModels);
        }

        Assert.InRange(mostRetained, 1, 9);                            // a few frames in flight and one batch, never all twenty
        gpu.WaitIdle();
        Assert.Equal(0, gpu.RetainedModels);
        Assert.All(made, t => Assert.True(Covered(Read(rig.Device, t), gpu.Size) > 500));       // freeing the models did not touch the images
        made.ForEach(t => t.Dispose());
    }

    [Fact]
    public void ASecondRendererBesideTheViewportsOneRendersInTheSameFramesWithoutDisturbingIt()
    {
        using var rig = new Rig();
        GraphicsDevice device = rig.Device;
        using FrameLoop loop = device.CreateFrameLoop();                 // the editor's own frames
        var viewport = new SceneRenderer(device, rig.Shaders);           // the viewport's renderer
        GpuImage target = device.CreateImage(new ImageDescription(PixelFormat.R8G8B8A8Unorm, 96, 96, ImageUsage.ColorAttachment | ImageUsage.Sampled), "Viewport stand-in");
        uint targetIndex = device.Bindless.AddSampledImage(target);
        RenderScene scene = viewport.CreateScene(Box(new Vector4(0.8f, 0.8f, 0.2f, 1f), "viewport box"));
        scene.SunColor = new Vector3(3f);
        var camera = new Camera { Position = new Double3(1.5, 1.2, 2.5) };
        camera.LookAt(Double3.Zero);

        using var gpu = new ThumbnailGpu(device, rig.Shaders);
        IThumbnailTexture? last = null;
        for (int i = 0; i < 4; i++)
        {
            // Each editor frame: the thumbnails are drawn and submitted first (their own frames), then the viewport records into the editor's frame.
            last?.Dispose();
            last = gpu.Render(Box(new Vector4(0.2f, 0.9f, 0.2f, 1f), "thumbnail " + i));
            Frame frame = loop.BeginFrame()!;
            viewport.Render(frame, scene, camera, RenderTarget.Texture(target, targetIndex), new RenderSettings { Tonemapper = Tonemapper.PbrNeutral, ExposureMode = ExposureMode.Fixed, Ev100 = 0f });
            loop.EndFrame(frame);
            gpu.WaitIdle();                                            // the thumbnail is done (and, the wait being the device's, the viewport's frame too)
            Assert.True(Covered(Read(device, last), gpu.Size) > 500);
        }

        loop.WaitIdle();
        Assert.True(Covered(device.ReadImage(target, ImageState.ShaderRead), 96) > 500);   // the viewport's image is a picture too

        // The viewport's renderer goes first (a project replaced by Play): the thumbnail renderer is not harmed, though they share the BSDF table of the device.
        scene.Dispose();
        viewport.Dispose();
        IThumbnailTexture after = gpu.Render(Box(new Vector4(0.9f, 0.2f, 0.2f, 1f), "after"));
        gpu.WaitIdle();
        Assert.True(Covered(Read(device, after), gpu.Size) > 500);

        last!.Dispose();
        after.Dispose();
        device.Bindless.RemoveSampledImage(targetIndex);
        target.Dispose();
    }

    [Fact]
    public void AModelThatStaysOnTheGpuIsDrawnInThePoseAndFromTheSideThatIsAskedForEachTime()
    {
        using var rig = new Rig();
        using var gpu = new ThumbnailGpu(rig.Device, rig.Shaders);
        ModelData box = Box(new Vector4(0.9f, 0.1f, 0.1f, 1f));
        MeshData mesh = box.Meshes[0];
        var model = new ModelData
        {
            Name = "skinned",
            Meshes = [new MeshData(mesh.Name, mesh.Vertices, mesh.Indices, 0, mesh.BoundsMin, mesh.BoundsMax) { SkinVertices = [.. mesh.Vertices.Select(_ => new SkinVertex(0, 0, 0, 0, Vector4.UnitX))] }],
            Instances = [new MeshInstance(0, Matrix4x4.Identity, 0)],
            Materials = box.Materials,
            Textures = [],
            Lights = [],
            BoundsMin = box.BoundsMin,
            BoundsMax = box.BoundsMax,
            Skins = [new SkinData("rig", [new SkeletonJoint("Root", -1, Matrix4x4.Identity, Vector3.Zero, Quaternion.Identity, Vector3.One)])],
        };
        ThumbnailView front = ThumbnailFraming.For(box.BoundsMin, box.BoundsMax, Vector3.UnitZ);
        ILiveModel live = gpu.Open(model);
        Assert.Equal(0u, live.Picture);

        byte[] Draw(Matrix4x4 joint, ThumbnailView view)
        {
            live.Draw(new[] { joint }, view);
            gpu.WaitIdle();
            return rig.Device.ReadImage(ThumbnailGpu.ImageOf(live), ImageState.ShaderRead);
        }

        int middle = gpu.Size / 2;
        byte[] still = Draw(Matrix4x4.Identity, front);
        (int r, int g, int b) = Pixel(still, gpu.Size, middle, middle);
        Assert.True(r > g + 40 && r > b + 40, $"the box is in the middle, not ({r}, {g}, {b})");
        uint first = live.Picture;

        byte[] moved = Draw(Matrix4x4.CreateTranslation(10f, 0f, 0f), front);
        Assert.Equal(0, Covered(moved, gpu.Size));                     // the joint took it out of the picture
        Assert.NotEqual(first, live.Picture);
        byte[] followed = Draw(Matrix4x4.CreateTranslation(10f, 0f, 0f), ThumbnailFraming.For(box.BoundsMin + (Vector3.UnitX * 10f), box.BoundsMax + (Vector3.UnitX * 10f), Vector3.UnitZ));
        Assert.InRange(Covered(followed, gpu.Size), Covered(still, gpu.Size) - 50, Covered(still, gpu.Size) + 50);
        Assert.NotEqual(Covered(still, gpu.Size), Covered(Draw(Matrix4x4.Identity, ThumbnailFraming.For(box.BoundsMin, box.BoundsMax, Vector3.Normalize(Vector3.One))), gpu.Size));

        // Many frames, with thumbnails between them: the images are used again, and the model is freed with the thumbnails' ones.
        var pictures = new HashSet<uint>();
        for (int i = 0; i < 20; i++)
        {
            live.Draw(new[] { Matrix4x4.CreateRotationY(i * 0.1f) }, front);
            pictures.Add(live.Picture);
            if (i % 7 == 0)
            {
                IThumbnailTexture between = gpu.Render(box);
                gpu.WaitIdle();
                between.Dispose();
            }
        }

        Assert.InRange(pictures.Count, 3, 6);
        gpu.WaitIdle();
        live.Dispose();
        live.Dispose();
        Assert.Throws<ObjectDisposedException>(() => live.Draw(default, front));
        gpu.WaitIdle();
        Assert.Equal(0, gpu.RetainedModels);
        _ = gpu.Open(model);                                           // one that is left open goes with the renderer
    }

    [Fact]
    public void AfterItIsDisposedTheRendererRefusesAndSaysSo()
    {
        using var rig = new Rig();
        var gpu = new ThumbnailGpu(rig.Device, rig.Shaders);
        IThumbnailTexture texture = gpu.Upload(new ThumbnailBitmap(2, 2, new byte[16]));
        Assert.True(gpu.IsUsable);

        gpu.WaitIdle();
        texture.Dispose();                                             // the caller frees its textures once the GPU is done with them, before the renderer goes (the editor's service does)
        gpu.Dispose();

        Assert.False(gpu.IsUsable);
        Assert.Throws<ObjectDisposedException>(() => gpu.Upload(new ThumbnailBitmap(2, 2, new byte[16])));
        Assert.Throws<ObjectDisposedException>(() => gpu.Render(Box(Vector4.One)));
        gpu.WaitIdle();                                                // harmless
        gpu.Dispose();                                                 // a second time too
    }

    [Fact]
    public void AMaterialThatCannotBeDrawnIsFreedWithItsCustomShader()
    {
        NativeRequirements.Require(typeof(Weft.Native.Slang.Slang).Assembly, "slang_c");
        using var rig = new Rig();
        using var gpu = new ThumbnailGpu(rig.Device, rig.Shaders);
        const string source = """
            #include "common.slang"

            MaterialGraphOutput evaluateMaterialGraph(Material material, float3 worldPos, float3 worldNormal, float3 viewDir, float2 uv0, float2 uv1)
            {
                MaterialGraphOutput o;
                o.baseColor = float3(0.0, 1.0, 0.0);
                o.alpha = 1.0;
                o.metallic = 0.0;
                o.roughness = 0.5;
                o.normal = worldNormal;
                o.occlusion = 1.0;
                o.emissive = float3(0.0, 0.0, 0.0);
                return o;
            }
            """;
        var shader = new MaterialShader("res://shaders/t.slang", source, [], ["res://shaders/t.slang"], []);

        // The material and its shader are made, and then the picture fails before it is recorded.
        gpu.BeforeDrawing = _ => throw new InvalidOperationException("the picture failed");
        Assert.Throws<InvalidOperationException>(() => gpu.Render(Box(new Vector4(0.2f, 0.2f, 0.9f, 1f)), shader));

        Assert.Equal(0, gpu.HeldShaders);                              // the material was freed, and let go of the shader
        Assert.True(gpu.IsUsable);
    }

    [Fact]
    public void AModelThatCannotBeDrawnLeavesTheRendererUsableAndFreesWhatItMade()
    {
        using var rig = new Rig();
        using var gpu = new ThumbnailGpu(rig.Device, rig.Shaders);

        // A mesh whose index points outside its vertices is not caught by the upload; a material index outside the model's is: the renderer refuses before it records a frame.
        MeshData mesh = ProceduralMeshes.Box("bad", Vector3.One, 5);
        var bad = new ModelData { Name = "bad", Meshes = [mesh], Instances = [new MeshInstance(7, Matrix4x4.Identity)], Materials = [new MaterialData()], Textures = [], Lights = [], BoundsMin = mesh.BoundsMin, BoundsMax = mesh.BoundsMax };
        Assert.ThrowsAny<Exception>(() => gpu.Render(bad));

        Assert.True(gpu.IsUsable);                                     // it failed before it recorded anything
        IThumbnailTexture good = gpu.Render(Box(new Vector4(0.2f, 0.2f, 0.9f, 1f)));
        gpu.WaitIdle();
        Assert.True(Covered(Read(rig.Device, good), gpu.Size) > 500);
        good.Dispose();
    }

    [Fact]
    public void TheServiceOnARealGpuMakesThumbnailsEvictsThroughTheFrameAndClosesInOrder()
    {
        using var rig = new Rig();
        GraphicsDevice device = rig.Device;
        using FrameLoop loop = device.CreateFrameLoop();
        var content = new FakeThumbnailContent();
        content.Set("res://a.png", "a", () => new ThumbnailPayload { Bitmap = new ThumbnailBitmap(8, 8, Enumerable.Repeat((byte)90, 256).ToArray()) });
        content.Set("res://b.glb", "b", () => new ThumbnailPayload { Model = Box(new Vector4(0.9f, 0.1f, 0.1f, 1f), "b") });
        content.Set("res://c.glb", "c", () => new ThumbnailPayload { Model = Box(new Vector4(0.1f, 0.9f, 0.1f, 1f), "c") });
        content.Set("res://d.glb", "d", () => new ThumbnailPayload { Model = Box(new Vector4(0.1f, 0.1f, 0.9f, 1f), "d") });
        using var source = new ThumbnailGpuSource(device, rig.Shaders);

        // The budget holds two 128 x 128 thumbnails, so the third model evicts the oldest while earlier frames may still be in flight.
        var service = new ThumbnailService(content, source.Get, new ThumbnailOptions { RunWorker = a => { a(); return System.Threading.Tasks.Task.CompletedTask; }, ByteBudget = 128 * 128 * 4 * 2 + 100 });
        string[][] screens = [["res://a.png", "res://b.glb"], ["res://a.png", "res://b.glb", "res://c.glb"], ["res://b.glb", "res://c.glb"], ["res://c.glb", "res://d.glb"], ["res://c.glb", "res://d.glb"], ["res://c.glb", "res://d.glb"]];
        double time = 0;
        foreach (string[] screen in screens.Concat(Enumerable.Repeat(screens[^1], 4)))
        {
            foreach (string path in screen)
            {
                _ = service.PictureOf(path, path.EndsWith(".png", StringComparison.Ordinal) ? ThumbnailKind.Image : ThumbnailKind.Model, BrowserIcon.Model);
            }

            Frame frame = loop.BeginFrame()!;
            service.Update(frame.Defer, time += 0.016, allowWork: true);
            loop.EndFrame(frame);
        }

        Assert.Equal(ThumbnailState.Ready, service.StateOf("res://c.glb"));
        Assert.Equal(ThumbnailState.Ready, service.StateOf("res://d.glb"));
        Assert.Equal(ThumbnailState.Unknown, service.StateOf("res://a.png"));      // the oldest were evicted, and freed by the frames
        Assert.True(service.Bytes <= 128 * 128 * 4 * 2 + 100);
        Assert.False(service.PictureOf("res://c.glb", ThumbnailKind.Model, BrowserIcon.Model).IsPlaceholder);

        // The project closes: the service frees what it has, the renderer goes after it, the device last.
        loop.WaitIdle();
        service.Dispose();
        source.Dispose();
        Assert.True(service.PictureOf("res://c.glb", ThumbnailKind.Model, BrowserIcon.Model).IsPlaceholder);
    }
}
