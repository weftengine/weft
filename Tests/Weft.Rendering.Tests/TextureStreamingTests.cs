using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Weft.Content;
using Weft.Content.Textures;
using Weft.Core.Graphics;
using Weft.Graphics;
using Weft.Graphics.Tests;
using Xunit;

namespace Weft.Rendering.Tests;

/// <summary>
/// The texture streamer on the GPU: a texture starts as its tail and ends as the whole texture, its images and slots are freed when the frames in flight are done, the budget and the per-frame cap hold, and an
/// image drawn after the streaming is the one a texture uploaded whole gives. Every level of a test texture holds other texels, so a missing level shows in the pixels.
/// </summary>
public class TextureStreamingTests(GpuFixture gpu) : GpuTest(gpu)
{
    private const int Size = 256;
    private static readonly TimeSpan s_patience = TimeSpan.FromMinutes(2);

    // A square texture whose every level is other noise (the bytes come from the level and the seed), RGBA8 with the full chain.
    internal static TextureData NoiseTexture(string name, int size, int seed, int firstLevel = 0)
    {
        int levels = (32 - int.LeadingZeroCount(size)) - firstLevel;
        var mips = new List<byte[]>();
        for (int i = 0; i < levels; i++)
        {
            int level = firstLevel + i;
            int side = Math.Max(1, size >> level);
            byte[] texels = new byte[side * side * 4];
            new Random(seed + (level * 7919)).NextBytes(texels);
            for (int p = 3; p < texels.Length; p += 4)
            {
                texels[p] = 255;
            }

            mips.Add(texels);
        }

        return new TextureData(name, PixelFormat.R8G8B8A8Unorm, Math.Max(1, size >> firstLevel), Math.Max(1, size >> firstLevel), mips, srgb: false, SamplerData.Default);
    }

    // A wall of the given half size with one unlit material per texture, side by side along x when there is more than one.
    private static ModelData Wall(params TextureData[] textures)
    {
        var meshes = new List<MeshData>();
        var instances = new List<MeshInstance>();
        var materials = new List<MaterialData>();
        for (int i = 0; i < textures.Length; i++)
        {
            float x = (i - ((textures.Length - 1) / 2f)) * 2.2f;
            Vertex V(float px, float py, float u, float v) => new() { Position = new Vector3(px, py, 0), Normal = Vector3.UnitZ, Tangent = new Vector4(1, 0, 0, 1), Uv0 = new Vector2(u, v), Uv1 = new Vector2(u, v) };
            meshes.Add(new MeshData($"wall {i}", [V(-1, -1, 0, 1), V(1, -1, 1, 1), V(1, 1, 1, 0), V(-1, 1, 0, 0)], [0, 1, 2, 0, 2, 3], i, new Vector3(-1, -1, 0), new Vector3(1, 1, 0)));
            instances.Add(new MeshInstance(i, Matrix4x4.CreateTranslation(x, 0, 0)));
            materials.Add(new MaterialData { Name = $"m{i}", Unlit = true, BaseColorTexture = new TextureRef(i, 0, Vector2.Zero, Vector2.One, 0f) });
        }

        return new ModelData
        {
            Name = "streamed wall",
            Meshes = meshes,
            Instances = instances,
            Materials = materials,
            Textures = [.. textures],
            Lights = [],
            BoundsMin = new Vector3(-1, -1, 0),
            BoundsMax = new Vector3(1, 1, 0),
        };
    }

    private static RenderSettings Settings() => new()
    {
        ExposureMode = ExposureMode.Fixed,
        Ev100 = 0f,
        Tonemapper = Tonemapper.PbrNeutral,
        Shadows = false,
        Gtao = false,
        Taa = false,
        Bloom = false,
    };

    // The camera at the distance where a wall of half size 1 fills the view.
    private static Camera Facing(double distance = 1.0 / 0.5773502691896257) => new() { Position = new(0, 0, distance), Yaw = 0f, Pitch = 0f };

    private GpuImage Target() => Device.CreateImage(new ImageDescription(PixelFormat.R8G8B8A8Unorm, Size, Size, ImageUsage.ColorAttachment | ImageUsage.TransferSource), "Streaming target");

    private byte[] Draw(SceneRenderer renderer, RenderScene scene, FrameLoop loop, Camera camera)
    {
        using GpuImage target = Target();
        Frame frame = loop.BeginFrame()!;
        renderer.Render(frame, scene, camera, RenderTarget.Offscreen(target), Settings());
        loop.EndFrame(frame);
        Device.WaitIdle();
        return Device.ReadImage(target, ImageState.TransferSource);
    }

    private static StreamedTexture Only(SceneRenderer renderer) => Assert.Single(renderer.Textures.Textures);

    // Draws until the GPU's feedback has made the streamer load what the camera sees and the frame after has sent it (the feedback of a frame reaches the streamer when the frame loop reuses the slot, and the levels are read
    // by the workers in between); returns the bytes the frames sent and the last image.
    private (byte[] Image, ulong Uploaded) DrawUntilStreamed(SceneRenderer renderer, RenderScene scene, FrameLoop loop, Camera camera, int frames = 6)
    {
        byte[] image = [];
        ulong uploaded = 0;
        for (int i = 0; i < frames; i++)
        {
            image = Draw(renderer, scene, loop, camera);
            uploaded += renderer.TextureStats.UploadedLastFrame;
            Assert.True(renderer.Textures.WaitForWorkers(s_patience));
        }

        return (image, uploaded);
    }

    [Fact]
    public void AStreamedTextureStartsAsItsTailAndEndsAsTheWholeTexture()
    {
        TextureData full = NoiseTexture("noise", 512, seed: 1);
        TextureData tailOnly = NoiseTexture("noise tail", 512, seed: 1, firstLevel: 2); // what the tail is, as a texture of its own
        using var renderer = new SceneRenderer(Device, cacheDirectory: GpuFixture.ShaderCacheFolder);
        using var reference = new SceneRenderer(Device, cacheDirectory: GpuFixture.ShaderCacheFolder) { TextureStreaming = false };
        using FrameLoop loop = Device.CreateFrameLoop();
        using RenderScene streamed = renderer.CreateScene(Wall(full));
        using RenderScene wholeScene = reference.CreateScene(Wall(full));
        using RenderScene tailScene = reference.CreateScene(Wall(tailOnly));
        StreamedTexture texture = Only(renderer);
        Assert.Equal(2, texture.Tail);
        Assert.Equal(2, texture.ResidentTop);

        byte[] whole = Draw(reference, wholeScene, loop, Facing());
        byte[] tail = Draw(reference, tailScene, loop, Facing());
        Assert.NotEqual(whole, tail); // the test texture shows its levels

        // The first frame draws the tail: nothing has seen the wall yet, and the estimate only prefetches (two levels coarser than it thinks: the tail).
        byte[] first = Draw(renderer, streamed, loop, Facing());
        Assert.Equal(tail, first);
        Assert.Equal(2, texture.TargetTop);

        // The GPU saw the wall at level 1 (two texels a pixel), and the target is the level one finer; the levels are read, and the next frame sends them before its passes draw.
        (byte[] last, ulong uploaded) = DrawUntilStreamed(renderer, streamed, loop, Facing());
        Assert.Equal(whole, last);
        Assert.Equal(0, texture.TargetTop);
        Assert.Equal(0, texture.ResidentTop);
        Assert.Equal(texture.ResidentBytes, renderer.TextureStats.ResidentBytes);
        Assert.Equal(texture.LevelBytes[0] + texture.LevelBytes[1], uploaded);
        Assert.Empty(Device.TakeValidationErrors());
    }

    [Fact]
    public void FlushingMakesTheImageTheOneOfATextureUploadedWhole()
    {
        TextureData full = NoiseTexture("noise", 512, seed: 2);
        using var renderer = new SceneRenderer(Device, cacheDirectory: GpuFixture.ShaderCacheFolder);
        using var reference = new SceneRenderer(Device, cacheDirectory: GpuFixture.ShaderCacheFolder) { TextureStreaming = false };
        using FrameLoop loop = Device.CreateFrameLoop();
        using RenderScene streamed = renderer.CreateScene(Wall(full));
        using RenderScene wholeScene = reference.CreateScene(Wall(full));

        renderer.FlushTextures();

        Assert.Equal(0, Only(renderer).ResidentTop);
        Assert.Equal(Draw(reference, wholeScene, loop, Facing()), Draw(renderer, streamed, loop, Facing()));
        Assert.Empty(Device.TakeValidationErrors());
    }

    [Fact]
    public void ATextureThatIsAllTailIsNotStreamed()
    {
        using var renderer = new SceneRenderer(Device, cacheDirectory: GpuFixture.ShaderCacheFolder);
        using RenderScene small = renderer.CreateScene(Wall(NoiseTexture("small", 128, seed: 3)));

        Assert.Empty(renderer.Textures.Textures);
    }

    [Fact]
    public void AUserInterfaceTextureAChosenSamplerAndTheDevSwitchAreNotStreamed()
    {
        TextureData ui = NoiseTexture("ui", 512, seed: 4);
        var uiTexture = new TextureData("ui", ui.Format, ui.Width, ui.Height, ui.Mips, srgb: false, SamplerData.Default) { Group = WtexGroup.Ui };
        var unmipped = new TextureData("unmipped", ui.Format, ui.Width, ui.Height, ui.Mips, srgb: false, SamplerData.Default with { Mipmaps = false });
        var nearest = new TextureData("nearest", ui.Format, ui.Width, ui.Height, ui.Mips, srgb: false, SamplerData.Default with { Filter = TextureFilter.Nearest });
        using var renderer = new SceneRenderer(Device, cacheDirectory: GpuFixture.ShaderCacheFolder);
        using var off = new SceneRenderer(Device, cacheDirectory: GpuFixture.ShaderCacheFolder) { TextureStreaming = false };

        using RenderScene a = renderer.CreateScene(Wall(uiTexture, unmipped, nearest));
        using RenderScene b = off.CreateScene(Wall(ui, ui));

        Assert.Empty(renderer.Textures.Textures);
    }

    [Fact]
    public void TheQualityCapIsTheFinestLevelAStreamedTextureReaches()
    {
        using var renderer = new SceneRenderer(Device, cacheDirectory: GpuFixture.ShaderCacheFolder) { TextureQuality = TextureQuality.Medium };
        using RenderScene scene = renderer.CreateScene(Wall(NoiseTexture("noise", 1024, seed: 5)));
        StreamedTexture texture = Only(renderer);

        renderer.FlushTextures();

        Assert.Equal(1, texture.Cap);
        Assert.Equal(1, texture.ResidentTop);
        Assert.Equal(512u, texture.Image.Width);
    }

    [Fact]
    public void NoFrameSendsMoreTexelsThanTheCapAndEveryTextureArrivesInTheEnd()
    {
        const int count = 6;
        TextureData[] textures = [.. Enumerable.Range(0, count).Select(i => NoiseTexture($"noise {i}", 256, seed: 10 + i))];
        using var renderer = new SceneRenderer(Device, cacheDirectory: GpuFixture.ShaderCacheFolder);
        using FrameLoop loop = Device.CreateFrameLoop();
        using RenderScene scene = renderer.CreateScene(Wall(textures));
        TextureStreamer streamer = renderer.Textures;
        Assert.Equal(count, streamer.Textures.Count);
        ulong levelBytes = 256 * 256 * 4;
        streamer.MaxUploadBytesPerFrame = (levelBytes * 2) + 1000; // two levels a frame

        var uploads = new List<ulong>();
        for (int frame = 0; frame < 30 && streamer.Textures.Any(t => t.ResidentTop != 0); frame++)
        {
            foreach (StreamedTexture texture in streamer.Textures)
            {
                streamer.Request(texture, 0);
            }

            Assert.True(streamer.WaitForWorkers(s_patience));
            Draw(renderer, scene, loop, Facing(60));
            uploads.Add(renderer.TextureStats.UploadedLastFrame);
        }

        Assert.All(uploads, bytes => Assert.True(bytes <= streamer.MaxUploadBytesPerFrame, $"{bytes} bytes in a frame"));
        Assert.All(streamer.Textures, texture => Assert.Equal(0, texture.ResidentTop));
        Assert.Equal(count * levelBytes, uploads.Aggregate(0UL, (sum, bytes) => sum + bytes));
        Assert.True(uploads.Count(bytes => bytes > 0) >= 3, "the levels came over several frames");
        Assert.Empty(Device.TakeValidationErrors());
    }

    [Fact]
    public void ALevelBiggerThanTheCapIsSentAloneInAFrame()
    {
        using var renderer = new SceneRenderer(Device, cacheDirectory: GpuFixture.ShaderCacheFolder);
        using FrameLoop loop = Device.CreateFrameLoop();
        using RenderScene scene = renderer.CreateScene(Wall(NoiseTexture("noise", 512, seed: 6)));
        TextureStreamer streamer = renderer.Textures;
        streamer.MaxUploadBytesPerFrame = 1000;
        StreamedTexture texture = Only(renderer);

        for (int frame = 0; frame < 6 && texture.ResidentTop != 0; frame++)
        {
            streamer.Request(texture, 0);
            Assert.True(streamer.WaitForWorkers(s_patience));
            Draw(renderer, scene, loop, Facing());
        }

        Assert.Equal(0, texture.ResidentTop);
        Assert.Empty(Device.TakeValidationErrors());
    }

    [Fact]
    public void ATinyBudgetKeepsTheTailsAndAnImageIsStillDrawnWithoutErrors()
    {
        TextureData a = NoiseTexture("a", 512, seed: 20);
        TextureData b = NoiseTexture("b", 512, seed: 21);
        using var renderer = new SceneRenderer(Device, cacheDirectory: GpuFixture.ShaderCacheFolder);
        using var reference = new SceneRenderer(Device, cacheDirectory: GpuFixture.ShaderCacheFolder) { TextureStreaming = false };
        using FrameLoop loop = Device.CreateFrameLoop();
        using RenderScene scene = renderer.CreateScene(Wall(a, b));
        using RenderScene tailScene = reference.CreateScene(Wall(NoiseTexture("a tail", 512, seed: 20, firstLevel: 2), NoiseTexture("b tail", 512, seed: 21, firstLevel: 2)));
        TextureStreamer streamer = renderer.Textures;
        StreamedTexture[] textures = [.. streamer.Textures];
        ulong tails = textures.Aggregate(0UL, (sum, t) => sum + t.Suffix[t.Tail]);
        ulong fullEach = textures[0].Suffix[0];
        Camera camera = Facing(2.8);   // both walls in view
        byte[] tailImage = Draw(reference, tailScene, loop, camera);

        // No room for more than the tails: nothing is loaded, and the budget says it is over.
        renderer.TextureBudgetBytes = 1;
        renderer.FlushTextures();
        Assert.All(textures, t => Assert.Equal(t.Tail, t.ResidentTop));
        Assert.True(renderer.TextureStats.OverBudget);
        Assert.Equal(tails, renderer.TextureStats.ResidentBytes);
        Assert.Equal(tailImage, Draw(renderer, scene, loop, camera));

        // Room for one texture in full and the tail of the other: both want everything, so the biggest top level goes first, from one and then the other (they keep the same detail).
        renderer.TextureBudgetBytes = fullEach + textures[0].Suffix[textures[0].Tail] + 10;
        renderer.FlushTextures();
        Assert.All(textures, t => Assert.Equal(1, t.ResidentTop));
        Assert.True(renderer.TextureStats.ResidentBytes <= renderer.TextureBudgetBytes);
        Assert.False(renderer.TextureStats.OverBudget);

        // Room for both: both are in full.
        renderer.TextureBudgetBytes = (2 * fullEach) + 10;
        renderer.FlushTextures();
        Assert.All(textures, t => Assert.Equal(0, t.ResidentTop));

        // The budget shrinks to nothing again: the next frame takes the top levels away (a copy on the GPU) and draws the tails.
        renderer.TextureBudgetBytes = 1;
        Assert.Equal(tailImage, Draw(renderer, scene, loop, camera));
        Assert.All(textures, t => Assert.Equal(t.Tail, t.ResidentTop));
        Assert.Equal(tails, renderer.TextureStats.ResidentBytes);
        Assert.Empty(Device.TakeValidationErrors());
    }

    [Fact]
    public void TheImagesAndSlotsOfReplacedLevelsAreFreedOnceTheFramesInFlightAreDone()
    {
        using var renderer = new SceneRenderer(Device, cacheDirectory: GpuFixture.ShaderCacheFolder);
        using FrameLoop loop = Device.CreateFrameLoop();
        RenderScene scene = renderer.CreateScene(Wall(NoiseTexture("noise", 512, seed: 30)));
        StreamedTexture texture = Only(renderer);
        uint tailSlot = texture.Slot;

        // The renderer makes its own images in its first frames (one set for each frame in flight); the texture is far, so that it only asks for its tail.
        Draw(renderer, scene, loop, Facing(60));
        Draw(renderer, scene, loop, Facing(60));
        int withTail = Device.Bindless.SampledImageCount;
        renderer.Textures.Request(texture, 0);
        Draw(renderer, scene, loop, Facing());
        Assert.True(renderer.Textures.WaitForWorkers(s_patience));
        renderer.Textures.Request(texture, 0);
        Draw(renderer, scene, loop, Facing());
        Assert.Equal(0, texture.ResidentTop);
        Assert.NotEqual(tailSlot, texture.Slot); // a new image has a new slot: a frame in flight keeps reading the old one
        Assert.Equal(withTail + 1, Device.Bindless.SampledImageCount);

        // The frame that replaced it is done after two more frames on this loop, and the old slot goes with its image.
        Draw(renderer, scene, loop, Facing());
        Draw(renderer, scene, loop, Facing());
        Assert.Equal(withTail, Device.Bindless.SampledImageCount);

        scene.Dispose();
        Assert.Equal(withTail - 1, Device.Bindless.SampledImageCount);
        Assert.Empty(renderer.Textures.Textures);
        Assert.Equal(0UL, renderer.TextureStats.ResidentBytes);
        Assert.Empty(Device.TakeValidationErrors());
    }

    [Fact]
    public void AFrameThatWasSubmittedBeforeTheSlotChangedStillReadsTheOldImageAndTheNextFrameTheNew()
    {
        TextureData full = NoiseTexture("noise", 512, seed: 40);
        using var renderer = new SceneRenderer(Device, cacheDirectory: GpuFixture.ShaderCacheFolder);
        using var reference = new SceneRenderer(Device, cacheDirectory: GpuFixture.ShaderCacheFolder) { TextureStreaming = false };
        using FrameLoop referenceLoop = Device.CreateFrameLoop();
        using FrameLoop loop = Device.CreateFrameLoop(framesInFlight: 2);
        using RenderScene scene = renderer.CreateScene(Wall(full));
        using RenderScene wholeScene = reference.CreateScene(Wall(full));
        using RenderScene tailScene = reference.CreateScene(Wall(NoiseTexture("tail", 512, seed: 40, firstLevel: 2)));
        byte[] whole = Draw(reference, wholeScene, referenceLoop, Facing());
        byte[] tail = Draw(reference, tailScene, referenceLoop, Facing());

        using GpuImage targetA = Target();
        using GpuImage targetB = Target();
        renderer.Textures.Request(Only(renderer), 0);
        Frame a = loop.BeginFrame()!;
        renderer.Render(a, scene, Facing(), RenderTarget.Offscreen(targetA), Settings());
        loop.EndFrame(a);   // submitted, and not waited for
        Assert.True(renderer.Textures.WaitForWorkers(s_patience));
        Frame b = loop.BeginFrame()!;
        renderer.Render(b, scene, Facing(), RenderTarget.Offscreen(targetB), Settings());   // replaces the image while frame a may still run
        loop.EndFrame(b);
        Device.WaitIdle();

        Assert.Equal(tail, Device.ReadImage(targetA, ImageState.TransferSource));
        Assert.Equal(whole, Device.ReadImage(targetB, ImageState.TransferSource));
        Assert.Empty(Device.TakeValidationErrors());
    }

    [Fact]
    public void ACameraThatComesCloseAsksForTheFinestLevelAndOneThatMovesAwayGivesDetailUpOnlyAfterTheDelay()
    {
        using var renderer = new SceneRenderer(Device, cacheDirectory: GpuFixture.ShaderCacheFolder);
        using FrameLoop loop = Device.CreateFrameLoop();
        using RenderScene scene = renderer.CreateScene(Wall(NoiseTexture("noise", 512, seed: 50)));
        StreamedTexture texture = Only(renderer);
        renderer.Textures.DropDelayFrames = 3;
        renderer.Textures.FeedbackGraceFrames = 2;

        Draw(renderer, scene, loop, Facing(40)); // far: the tail is all that is wanted
        Assert.Equal(texture.Tail, texture.TargetTop);

        DrawUntilStreamed(renderer, scene, loop, Facing()); // the wall fills the view: the GPU saw it at level 1 (two texels a pixel), and the target is one finer: 0
        Assert.Equal(0, texture.TargetTop);

        // Away again: the target does not drop at once (the feedback of the frames before still arrives, and the delay holds the target).
        Draw(renderer, scene, loop, Facing(40));
        Assert.Equal(0, texture.TargetTop);
        for (int i = 0; i < 10; i++)
        {
            Draw(renderer, scene, loop, Facing(40));
        }

        Assert.True(texture.TargetTop > 0);
        Assert.Empty(Device.TakeValidationErrors());
    }

    [Fact]
    public void AModelThatIsNotDrawnAnyMoreIsTheFirstToLoseItsDetailWhenTheMemoryIsFull()
    {
        using var renderer = new SceneRenderer(Device, cacheDirectory: GpuFixture.ShaderCacheFolder);
        using FrameLoop loop = Device.CreateFrameLoop();
        using RenderScene kept = renderer.CreateScene(Wall(NoiseTexture("kept", 512, seed: 60)));
        using RenderScene gone = renderer.CreateScene(Wall(NoiseTexture("gone", 512, seed: 61)));
        TextureStreamer streamer = renderer.Textures;
        streamer.GraceFrames = 2;
        renderer.FlushTextures();
        StreamedTexture[] textures = [.. streamer.Textures];
        Assert.All(textures, t => Assert.Equal(0, t.ResidentTop));

        // Room for one in full and the tail of the other; only the first model is drawn, for longer than the grace period.
        renderer.TextureBudgetBytes = textures[0].Suffix[0] + textures[0].Suffix[textures[0].Tail] + 10;
        for (int i = 0; i < 12; i++)
        {
            Assert.True(streamer.WaitForWorkers(s_patience));
            Draw(renderer, kept, loop, Facing());
        }

        Assert.Equal(0, textures.First(t => t.Name == "kept").ResidentTop);
        Assert.Equal(textures[0].Tail, textures.First(t => t.Name == "gone").ResidentTop);
        Assert.Empty(Device.TakeValidationErrors());
    }

    private sealed class FailingSource : ITextureSource
    {
        public ReadOnlyMemory<byte> ReadLevel(int level) => throw new InvalidOperationException("the file is gone");
    }

    [Fact]
    public void ALevelThatCannotBeReadLeavesTheTextureAsItIsAndStopsTryingForIt()
    {
        using var streamer = new TextureStreamer(Device, workerCount: 1);
        StreamedTexture texture = streamer.TryCreate(NoiseTexture("broken", 512, seed: 70), TextureQuality.High, new FailingSource())!;
        Assert.NotNull(texture);

        streamer.FlushAll(s_patience);

        Assert.True(texture.Failed);
        Assert.Equal(texture.Tail, texture.ResidentTop);
        Assert.Equal(1, streamer.Count);
        streamer.Release(texture);
        Assert.Equal(0, streamer.Count);
        Assert.Empty(Device.TakeValidationErrors());
    }

    [Fact]
    public void TheDeviceDefaultBudgetIsHalfOfTheMemoryTheGpuHas()
    {
        using var streamer = new TextureStreamer(Device, workerCount: 1);

        Assert.Equal(Device.DeviceLocalBytes / 2, streamer.EffectiveBudgetBytes);
        streamer.BudgetBytes = 123456;
        Assert.Equal(123456UL, streamer.EffectiveBudgetBytes);
        streamer.BudgetBytes = 0;
        Assert.Equal(Device.DeviceLocalBytes / 2, streamer.EffectiveBudgetBytes);
    }

    [Fact]
    public void TheStatsSayWhatIsResident()
    {
        using var renderer = new SceneRenderer(Device, cacheDirectory: GpuFixture.ShaderCacheFolder);
        using FrameLoop loop = Device.CreateFrameLoop();
        using RenderScene scene = renderer.CreateScene(Wall(NoiseTexture("noise", 512, seed: 80)));
        renderer.FlushTextures();

        Draw(renderer, scene, loop, Facing());
        Draw(renderer, scene, loop, Facing());
        TextureStreamStats stats = renderer.LastStats!.Textures;

        Assert.Equal(1, stats.Textures);
        Assert.Equal(0, stats.BelowTarget);
        Assert.Equal(Only(renderer).ResidentBytes, stats.ResidentBytes);
        Assert.Equal(0UL, stats.UploadedLastFrame);
    }
}
