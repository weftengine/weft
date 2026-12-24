using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Weft.Content;
using Weft.Content.Materials;
using Weft.Core.Numerics;
using Weft.Native.Tests;
using Weft.Core.Graphics;
using Weft.Graphics;
using Weft.Graphics.Tests;
using Weft.Rendering.Shaders;
using Xunit;

namespace Weft.Rendering.Tests;

/// <summary>
/// The GPU's texture feedback: the forward pass writes the level each streamed texture is sampled at, and it equals what a CPU reference of the same formula gives for the same pixels (a quad at several distances,
/// a slanted one), a texture nothing samples is not observed and is the first to lose its detail, a material that replaces a model's carries its textures' ids, a custom material shader does not write feedback and its
/// textures are still streamed by the estimate, several renderers on one device merge into the finest level, and stream ids are reused and bounded.
/// </summary>
public sealed class TextureFeedbackTests : GpuTest, IDisposable
{
    private const int Size = 256;
    private const int TextureSize = 512;
    private static readonly TimeSpan s_patience = TimeSpan.FromMinutes(2);
    private static readonly float s_tanHalf = MathF.Tan(30f * MathF.PI / 180f);
    private static readonly string s_shaderCache = GpuFixture.ShaderCacheFolder;

    public TextureFeedbackTests(GpuFixture gpu)
        : base(gpu)
    {
    }

    void IDisposable.Dispose()
    {
        Dispose();
        GC.SuppressFinalize(this);
    }

    private readonly record struct Quad(TextureData Texture, Matrix4x4 World, float Half = 0.25f);

    // Quads of a half size, each with its own unlit material and texture (uv 0 to 1 across the quad): the camera at the origin looks down -z.
    private static ModelData Quads(params Quad[] quads)
    {
        var meshes = new List<MeshData>();
        var instances = new List<MeshInstance>();
        var materials = new List<MaterialData>();
        for (int i = 0; i < quads.Length; i++)
        {
            float h = quads[i].Half;
            Vertex V(float px, float py) => new() { Position = new Vector3(px, py, 0), Normal = Vector3.UnitZ, Tangent = new Vector4(1, 0, 0, 1), Uv0 = new Vector2((px / h + 1f) / 2f, (1f - (py / h)) / 2f), Uv1 = Vector2.Zero };
            meshes.Add(new MeshData($"quad {i}", [V(-h, -h), V(h, -h), V(h, h), V(-h, h)], [0, 1, 2, 0, 2, 3], i, new Vector3(-h, -h, 0), new Vector3(h, h, 0)));
            instances.Add(new MeshInstance(i, quads[i].World));
            materials.Add(new MaterialData { Name = $"m{i}", Unlit = true, BaseColorTexture = new TextureRef(i, 0, Vector2.Zero, Vector2.One, 0f) });
        }

        return new ModelData
        {
            Name = "quads",
            Meshes = meshes,
            Instances = instances,
            Materials = materials,
            Textures = [.. quads.Select(q => q.Texture)],
            Lights = [],
            BoundsMin = new Vector3(-100, -100, -100),
            BoundsMax = new Vector3(100, 100, 100),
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

    private static Camera AtTheOrigin() => new() { Position = new Double3(0, 0, 0), Yaw = 0f, Pitch = 0f };

    private void Draw(SceneRenderer renderer, IRenderSource scene, FrameLoop loop, Camera camera, GpuImage? target = null)
    {
        GpuImage image = target ?? Device.CreateImage(new ImageDescription(PixelFormat.R8G8B8A8Unorm, Size, Size, ImageUsage.ColorAttachment | ImageUsage.TransferSource), "Feedback target");
        try
        {
            Frame frame = loop.BeginFrame()!;
            if (scene is RenderScene renderScene)
            {
                renderer.Render(frame, renderScene, camera, RenderTarget.Offscreen(image), Settings());
            }

            loop.EndFrame(frame);
            Device.WaitIdle();
        }
        finally
        {
            if (target is null)
            {
                image.Dispose();
            }
        }
    }

    private uint[] FeedbackOfAFrame(SceneRenderer renderer, RenderScene scene, FrameLoop loop, Camera camera)
    {
        Draw(renderer, scene, loop, camera);
        return renderer.ReadExactFeedback() ?? throw new InvalidOperationException("the frame gathered no feedback");
    }

    private static StreamedTexture Named(SceneRenderer renderer, string name) => renderer.Textures.Textures.Single(t => t.Name == name);

    // ---- The values ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public void AQuadAtSeveralDistancesRecordsTheLevelTheReferenceGives()
    {
        using var renderer = new SceneRenderer(Device, cacheDirectory: GpuFixture.ShaderCacheFolder) { FeedbackPixelMask = 0 };
        using FrameLoop loop = Device.CreateFrameLoop();
        float[] distances = [2f, 4f, 8f, 16f];
        float[] ndcX = [-0.75f, -0.25f, 0.25f, 0.75f];
        Quad[] quads = [.. distances.Select((d, i) => new Quad(TextureStreamingTests.NoiseTexture($"far {i}", TextureSize, seed: 100 + i), Matrix4x4.CreateTranslation(ndcX[i] * d * s_tanHalf, 0f, -d)))];
        using RenderScene scene = renderer.CreateScene(Quads(quads));

        uint[] feedback = FeedbackOfAFrame(renderer, scene, loop, AtTheOrigin());

        for (int i = 0; i < quads.Length; i++)
        {
            // A pixel is 2 d tan(fov / 2) / height world units wide at the quad, and the quad's texture coordinates run 0 to 1 over its two half sizes.
            float pixel = 2f * distances[i] * s_tanHalf / Size;
            float uvPerUnit = 1f / (2f * quads[i].Half);
            float level = TextureStreamPolicy.FootprintLevel(new Vector2(pixel * uvPerUnit, 0f), new Vector2(0f, pixel * uvPerUnit), TextureSize, TextureSize);
            Assert.InRange(level - MathF.Floor(level), 0.1f, 0.9f);   // not at the edge of two levels: the hardware's derivatives are not exact to the last bit

            Assert.Equal(TextureStreamPolicy.FeedbackValue(level), feedback[Named(renderer, $"far {i}").StreamId]);
        }

        Assert.Equal(TextureStreamPolicy.NoFeedback, feedback[0]);   // entry 0 is no texture's
        Assert.Empty(Device.TakeValidationErrors());
    }

    [Fact]
    public void ASparseSubsetOfPixelsRecordsTheSameLevelForASurfaceThatIsTheSameEverywhere()
    {
        using var renderer = new SceneRenderer(Device, cacheDirectory: GpuFixture.ShaderCacheFolder);   // the default: one pixel in 16
        using FrameLoop loop = Device.CreateFrameLoop();
        Quad quad = new(TextureStreamingTests.NoiseTexture("sparse", TextureSize, seed: 110), Matrix4x4.CreateTranslation(0f, 0f, -4f), Half: 1f);
        using RenderScene scene = renderer.CreateScene(Quads(quad));

        uint[] feedback = FeedbackOfAFrame(renderer, scene, loop, AtTheOrigin());

        float pixel = 2f * 4f * s_tanHalf / Size;
        float level = TextureStreamPolicy.FootprintLevel(new Vector2(pixel * 0.5f, 0f), new Vector2(0f, pixel * 0.5f), TextureSize, TextureSize);
        Assert.Equal(TextureStreamPolicy.FeedbackValue(level), feedback[Named(renderer, "sparse").StreamId]);
    }

    [Fact]
    public void EveryPixelGetsItsTurnOverTheFramesAndASmallQuadIsSeenEventually()
    {
        // A quad of a few pixels: one frame's one pixel in 16 may miss it, the frames after do not (the hash changes with the frame).
        using var renderer = new SceneRenderer(Device, cacheDirectory: GpuFixture.ShaderCacheFolder);
        using FrameLoop loop = Device.CreateFrameLoop();
        Quad quad = new(TextureStreamingTests.NoiseTexture("small", TextureSize, seed: 111), Matrix4x4.CreateTranslation(0f, 0f, -40f), Half: 0.5f);
        using RenderScene scene = renderer.CreateScene(Quads(quad));
        uint id = Named(renderer, "small").StreamId;

        uint seen = TextureStreamPolicy.NoFeedback;
        for (int frame = 0; frame < 40 && seen == TextureStreamPolicy.NoFeedback; frame++)
        {
            seen = FeedbackOfAFrame(renderer, scene, loop, AtTheOrigin())[id];
        }

        Assert.NotEqual(TextureStreamPolicy.NoFeedback, seen);
    }

    [Fact]
    public void ASlantedQuadIsRecordedAtTheLevelOfItsMinorAxisWithinTheAnisotropyLimit()
    {
        using var renderer = new SceneRenderer(Device, cacheDirectory: GpuFixture.ShaderCacheFolder) { FeedbackPixelMask = 0 };
        using FrameLoop loop = Device.CreateFrameLoop();
        float angle = 80f * MathF.PI / 180f;
        Matrix4x4 rotation = Matrix4x4.CreateRotationY(angle);
        Matrix4x4 world = rotation * Matrix4x4.CreateTranslation(0f, 0f, -8f);
        const float half = 3f;
        using RenderScene scene = renderer.CreateScene(Quads(new Quad(TextureStreamingTests.NoiseTexture("slanted", TextureSize, seed: 120), world, half)));

        uint[] feedback = FeedbackOfAFrame(renderer, scene, loop, AtTheOrigin());
        uint observed = feedback[Named(renderer, "slanted").StreamId];

        // The reference: the footprint of every pixel the quad covers, from the plane's intersection with the pixel's ray (the derivatives of the texture coordinates over a pixel by the difference of the two
        // neighbours), the finest level over them, with and without the anisotropy.
        Vector3 normal = Vector3.TransformNormal(Vector3.UnitZ, rotation);
        var origin = new Vector3(0f, 0f, -8f);
        Matrix4x4.Invert(rotation, out Matrix4x4 inverse);
        Vector2 Uv(float px, float py)
        {
            var ray = new Vector3((((px / Size) * 2f) - 1f) * s_tanHalf, (1f - ((py / Size) * 2f)) * s_tanHalf, -1f);
            float t = Vector3.Dot(normal, origin) / Vector3.Dot(normal, ray);
            Vector3 local = Vector3.Transform((ray * t) - origin, inverse);
            return new Vector2(((local.X / half) + 1f) / 2f, (1f - (local.Y / half)) / 2f);
        }

        uint withAnisotropy = uint.MaxValue;
        uint isotropic = uint.MaxValue;
        int covered = 0;
        for (int y = 0; y < Size; y++)
        {
            for (int x = 0; x < Size; x++)
            {
                Vector2 uv = Uv(x + 0.5f, y + 0.5f);
                if (uv.X is < 0f or > 1f || uv.Y is < 0f or > 1f)
                {
                    continue;
                }

                covered++;
                Vector2 dx = Uv(x + 1f, y + 0.5f) - Uv(x, y + 0.5f);
                Vector2 dy = Uv(x + 0.5f, y + 1f) - Uv(x + 0.5f, y);
                withAnisotropy = Math.Min(withAnisotropy, TextureStreamPolicy.FeedbackValue(TextureStreamPolicy.FootprintLevel(dx, dy, TextureSize, TextureSize)));
                float major = MathF.Max((dx * TextureSize).Length(), (dy * TextureSize).Length());
                isotropic = Math.Min(isotropic, TextureStreamPolicy.FeedbackValue(MathF.Log2(major)));
            }
        }

        Assert.True(covered > 500, "the quad is on screen");
        Assert.True(isotropic >= withAnisotropy + 2, $"the test surface is slanted enough to tell the rule from the isotropic level ({withAnisotropy} and {isotropic})");

        // The hardware's derivatives are those of a quad of 2 by 2 pixels, not of the pixel: a level of tolerance.
        Assert.InRange((long)observed, (long)withAnisotropy - 1, (long)withAnisotropy + 1);
        Assert.True(observed < isotropic, $"the recorded level {observed} is finer than the isotropic one, {isotropic}");
        Assert.Empty(Device.TakeValidationErrors());
    }

    // ---- What is not seen ---------------------------------------------------------------------------------------------------------

    [Fact]
    public void ATextureBehindAnotherIsNotObservedAndIsTheFirstToLoseItsDetailWhenTheMemoryIsFull()
    {
        using var renderer = new SceneRenderer(Device, cacheDirectory: GpuFixture.ShaderCacheFolder) { FeedbackPixelMask = 0 };
        using FrameLoop loop = Device.CreateFrameLoop();
        using RenderScene scene = renderer.CreateScene(Quads(
            new Quad(TextureStreamingTests.NoiseTexture("wall", TextureSize, seed: 130), Matrix4x4.CreateTranslation(0f, 0f, -2f), Half: 1.6f),
            new Quad(TextureStreamingTests.NoiseTexture("hidden", TextureSize, seed: 131), Matrix4x4.CreateTranslation(0f, 0f, -6f), Half: 0.5f)));
        TextureStreamer streamer = renderer.Textures;
        StreamedTexture wall = Named(renderer, "wall");
        StreamedTexture hidden = Named(renderer, "hidden");
        streamer.PrefetchFrames = 4;
        streamer.FeedbackGraceFrames = 4;
        renderer.FlushTextures();
        Assert.Equal(0, wall.ResidentTop);
        Assert.Equal(0, hidden.ResidentTop);

        // (The depth pyramid of a frame hides what is behind the wall from the frames after it: a software rasterizer shades the fragments that fail the depth test of a shader that can discard, a GPU does not.)
        Draw(renderer, scene, loop, AtTheOrigin());
        Draw(renderer, scene, loop, AtTheOrigin());
        uint[] feedback = FeedbackOfAFrame(renderer, scene, loop, AtTheOrigin());
        Assert.NotEqual(TextureStreamPolicy.NoFeedback, feedback[wall.StreamId]);
        Assert.Equal(TextureStreamPolicy.NoFeedback, feedback[hidden.StreamId]);

        // The prefetch period and the grace period go by: the wall is asked for by the feedback, the hidden one asks for nothing.
        for (int i = 0; i < 12; i++)
        {
            Draw(renderer, scene, loop, AtTheOrigin());
        }

        Assert.False(wall.FeedbackIdle);
        Assert.True(hidden.FeedbackIdle);

        // Room for the wall in full and the hidden quad's tail: the hidden one is what gives its levels up.
        renderer.TextureBudgetBytes = wall.Suffix[0] + hidden.Suffix[hidden.Tail] + 10;
        for (int i = 0; i < 3; i++)
        {
            Draw(renderer, scene, loop, AtTheOrigin());
        }

        Assert.Equal(hidden.Tail, hidden.ResidentTop);
        Assert.True(wall.ResidentTop < wall.Tail, "the visible texture keeps its detail");
        Assert.Empty(Device.TakeValidationErrors());
    }

    [Fact]
    public void ATextureThatTheGpuSeesAtItsFullSizeIsLoadedToItsFullSize()
    {
        using var renderer = new SceneRenderer(Device, cacheDirectory: GpuFixture.ShaderCacheFolder);
        using FrameLoop loop = Device.CreateFrameLoop();
        // The quad is two texels of level 0 a pixel wide at the distance where it fills the view: level 1, one finer asked for: 0.
        using RenderScene scene = renderer.CreateScene(Quads(new Quad(TextureStreamingTests.NoiseTexture("seen", TextureSize, seed: 140), Matrix4x4.CreateTranslation(0f, 0f, -1f / s_tanHalf), Half: 1f)));
        StreamedTexture texture = Named(renderer, "seen");

        for (int i = 0; i < 8 && texture.ResidentTop != 0; i++)
        {
            Draw(renderer, scene, loop, AtTheOrigin());
            Assert.True(renderer.Textures.WaitForWorkers(s_patience));
        }

        Assert.Equal(0, texture.ResidentTop);
        Assert.Equal(1, renderer.TextureStats.Observed);
        Assert.Empty(Device.TakeValidationErrors());
    }

    // ---- Materials ----------------------------------------------------------------------------------------------------------------

    [Fact]
    public void AMaterialCarriesTheStreamIdsAndSizesOfTheTexturesOfItsSlotsAndZeroForTheOthers()
    {
        using var streamer = new TextureStreamer(Device, workerCount: 1);
        StreamedTexture a = streamer.TryCreate(TextureStreamingTests.NoiseTexture("a", 1024, seed: 150), TextureQuality.High, instrumented: true)!;
        StreamedTexture b = streamer.TryCreate(TextureStreamingTests.NoiseTexture("b", 512, seed: 151), TextureQuality.High, instrumented: true)!;
        StreamedTexture notWatched = streamer.TryCreate(TextureStreamingTests.NoiseTexture("c", 512, seed: 152), TextureQuality.High)!;
        Assert.NotEqual(0u, a.StreamId);
        Assert.NotEqual(a.StreamId, b.StreamId);
        Assert.Equal(0u, notWatched.StreamId);

        var material = new MaterialData
        {
            BaseColorTexture = new TextureRef(0, 0, Vector2.Zero, Vector2.One, 0f),
            NormalTexture = new TextureRef(1, 0, Vector2.Zero, Vector2.One, 0f),
            EmissiveTexture = new TextureRef(2, 0, Vector2.Zero, Vector2.One, 0f),
            OcclusionTexture = new TextureRef(3, 0, Vector2.Zero, Vector2.One, 0f),   // not streamed (a texture of the model that is not in the list of streamed ones)
        };
        GpuMaterial gpu = GpuModel.MakeMaterial(material, [5, 6, 7, 8], [1, 1, 1, 1], [a, b, notWatched, null]);

        Assert.Equal(new UInt4(a.StreamId, 0, b.StreamId, 0), gpu.StreamIds0);   // base color, metallic-roughness, normal, occlusion
        Assert.Equal(new UInt4(0, 0, 0, 0), gpu.StreamIds1);                     // emissive: its texture is streamed but not watched
        Assert.Equal(new UInt4(1024u | (1024u << 16), 0, 512u | (512u << 16), 0), gpu.StreamSizes0);
        Assert.Equal(new UInt4(0, 0, 0, 0), gpu.StreamSizes1);

        // Without the streamed textures (a material of a renderer that does not stream) nothing is carried.
        GpuMaterial plain = GpuModel.MakeMaterial(material, [5, 6, 7, 8], [1, 1, 1, 1]);
        Assert.Equal(default, plain.StreamIds0);
        streamer.Release(a);
        streamer.Release(b);
        streamer.Release(notWatched);
    }

    [Fact]
    public void AMaterialThatReplacesAModelsOwnCarriesItsTexturesIdsAndTheyAreRecorded()
    {
        using var renderer = new SceneRenderer(Device, cacheDirectory: GpuFixture.ShaderCacheFolder) { FeedbackPixelMask = 0 };
        using FrameLoop loop = Device.CreateFrameLoop();
        TextureData texture = TextureStreamingTests.NoiseTexture("override", TextureSize, seed: 160);
        var material = new MaterialData { Name = "override", Unlit = true, BaseColorTexture = new TextureRef(0, 0, Vector2.Zero, Vector2.One, 0f) };
        using GpuMaterialResource resource = renderer.CreateMaterial(material, [texture]);
        using RenderScene scene = renderer.CreateScene(Quads(new Quad(TextureStreamingTests.NoiseTexture("model's own", TextureSize, seed: 161), Matrix4x4.CreateTranslation(0f, 0f, -4f), Half: 1f)));
        scene.MaterialOverride = resource;
        StreamedTexture own = Named(renderer, "model's own");
        StreamedTexture replaced = Named(renderer, "override");
        Assert.NotEqual(0u, replaced.StreamId);

        uint[] feedback = FeedbackOfAFrame(renderer, scene, loop, AtTheOrigin());

        float pixel = 2f * 4f * s_tanHalf / Size;
        float level = TextureStreamPolicy.FootprintLevel(new Vector2(pixel * 0.5f, 0f), new Vector2(0f, pixel * 0.5f), TextureSize, TextureSize);
        Assert.Equal(TextureStreamPolicy.FeedbackValue(level), feedback[replaced.StreamId]);          // the override's texture is what is sampled...
        Assert.Equal(TextureStreamPolicy.NoFeedback, feedback[own.StreamId]);                          // ...the model's own is not
        Assert.Empty(Device.TakeValidationErrors());
    }

    [Fact]
    public void ACustomShaderMaterialWritesNoFeedbackAndItsTexturesAreStillStreamedByTheEstimate()
    {
        NativeRequirements.Require(typeof(Weft.Native.Slang.Slang).Assembly, "slang_c");
        using var renderer = new SceneRenderer(Device, null, s_shaderCache) { FeedbackPixelMask = 0 };
        using FrameLoop loop = Device.CreateFrameLoop();
        const string source = """
            #include "common.slang"

            MaterialGraphOutput evaluateMaterialGraph(Material material, float3 worldPos, float3 worldNormal, float3 viewDir, float2 uv0, float2 uv1)
            {
                MaterialGraphOutput o;
                o.baseColor = gTextures[material.textures0.x].Sample(gSamplers[material.samplers0.x], uv0).rgb;
                o.alpha = 1.0;
                o.metallic = 0.0;
                o.roughness = 0.5;
                o.normal = worldNormal;
                o.occlusion = 1.0;
                o.emissive = float3(0.0, 0.0, 0.0);
                return o;
            }
            """;
        TextureData texture = TextureStreamingTests.NoiseTexture("custom", TextureSize, seed: 170);
        var material = new MaterialData { Name = "custom", Unlit = true, BaseColorTexture = new TextureRef(0, 0, Vector2.Zero, Vector2.One, 0f) };
        using GpuMaterialResource resource = renderer.CreateMaterial(material, [texture], new MaterialShader("res://shaders/feedback.slang", source, [], ["res://shaders/feedback.slang"], []), waitForShader: true);
        using RenderScene scene = renderer.CreateScene(Quads(new Quad(TextureStreamingTests.NoiseTexture("unused", 64, seed: 171), Matrix4x4.CreateTranslation(0f, 0f, -1f / s_tanHalf), Half: 1f)));
        scene.MaterialOverride = resource;
        renderer.WaitForShaderRebuilds();
        StreamedTexture custom = Named(renderer, "custom");

        Assert.False(custom.Instrumented);
        Assert.Equal(0u, custom.StreamId);
        Assert.Equal(1, renderer.Textures.IdCapacity);   // no id was given: there is no feedback to gather

        for (int i = 0; i < 4 && custom.ResidentTop != 0; i++)
        {
            Draw(renderer, scene, loop, AtTheOrigin());
            Assert.True(renderer.Textures.WaitForWorkers(s_patience));
        }

        Assert.Null(renderer.ReadExactFeedback());
        Assert.Equal(0, custom.TargetTop);               // the estimate, as before: the quad fills the view
        Assert.Equal(0, custom.ResidentTop);
        Assert.Empty(renderer.Shaders.Errors);
        Assert.Empty(Device.TakeValidationErrors());
    }

    // ---- Several renderers --------------------------------------------------------------------------------------------------------

    [Fact]
    public void SeveralRenderersOnOneDeviceMergeTheirFeedbackAndTheFinestLevelWins()
    {
        using var near = new SceneRenderer(Device, cacheDirectory: GpuFixture.ShaderCacheFolder);
        using var far = new SceneRenderer(Device, cacheDirectory: GpuFixture.ShaderCacheFolder);
        using FrameLoop loop = Device.CreateFrameLoop();
        Assert.Same(near.Textures, far.Textures);
        using RenderScene scene = near.CreateScene(Quads(new Quad(TextureStreamingTests.NoiseTexture("shared", TextureSize, seed: 180), Matrix4x4.CreateTranslation(0f, 0f, -1f / s_tanHalf), Half: 1f)));
        StreamedTexture texture = Named(near, "shared");
        TextureStreamer streamer = near.Textures;

        // One viewport has the quad filling the view (level 1 asked for 0), the other sees it far away (the tail). Both draw in the frames of the one loop.
        Camera close = AtTheOrigin();
        var distant = new Camera { Position = new Double3(0, 0, 60), Yaw = 0f, Pitch = 0f };
        GpuImage targetA = Device.CreateImage(new ImageDescription(PixelFormat.R8G8B8A8Unorm, Size, Size, ImageUsage.ColorAttachment | ImageUsage.TransferSource), "A");
        GpuImage targetB = Device.CreateImage(new ImageDescription(PixelFormat.R8G8B8A8Unorm, Size, Size, ImageUsage.ColorAttachment | ImageUsage.TransferSource), "B");
        try
        {
            var targets = new List<int>();
            for (int i = 0; i < 12; i++)
            {
                Frame frame = loop.BeginFrame()!;
                near.Render(frame, scene, close, RenderTarget.Offscreen(targetA), Settings());
                far.Render(frame, scene, distant, RenderTarget.Offscreen(targetB), Settings());
                loop.EndFrame(frame);
                Device.WaitIdle();
                Assert.True(streamer.WaitForWorkers(s_patience));
                targets.Add(texture.TargetTop);
            }

            Assert.Equal(0, texture.ResidentTop);
            Assert.All(targets.Skip(8), t => Assert.Equal(0, t));   // the far viewport's coarse feedback never wins
        }
        finally
        {
            Device.WaitIdle();
            targetA.Dispose();
            targetB.Dispose();
        }

        Assert.Empty(Device.TakeValidationErrors());
    }

    [Fact]
    public void FeedbackFromSeveralFramesMergesToTheFinestLevelAndIgnoresWhatIsNotSeen()
    {
        using var streamer = new TextureStreamer(Device, workerCount: 1);
        StreamedTexture a = streamer.TryCreate(TextureStreamingTests.NoiseTexture("a", 512, seed: 190), TextureQuality.High, instrumented: true)!;
        StreamedTexture b = streamer.TryCreate(TextureStreamingTests.NoiseTexture("b", 512, seed: 191), TextureQuality.High, instrumented: true)!;
        var one = new uint[streamer.IdCapacity];
        var two = new uint[streamer.IdCapacity];
        Array.Fill(one, TextureStreamPolicy.NoFeedback);
        Array.Fill(two, TextureStreamPolicy.NoFeedback);
        one[a.StreamId] = 5;   // asks for 4: the tail is level 2, so the tail
        two[a.StreamId] = 3;   // asks for 2: also the tail (level 2)
        one[b.StreamId] = 1;   // asks for 0

        streamer.ApplyFeedback(one);
        streamer.ApplyFeedback(two);

        Assert.Equal(a.Tail, a.FeedbackTop);
        Assert.Equal(0, b.FeedbackTop);
        streamer.ApplyFeedback(new uint[] { 0, 0 });    // too short for the ids: only what it holds is read, and entry 0 is no texture's
        streamer.Release(a);
        streamer.ApplyFeedback(one);                    // a released texture's id names nothing
        streamer.Release(b);
    }

    // ---- The ids ------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void StreamIdsAreDenseReusedAfterTheQuarantineAndTheirNumberIsBounded()
    {
        using var streamer = new TextureStreamer(Device, workerCount: 1) { IdQuarantineFrames = 3 };
        StreamedTexture Make(int seed) => streamer.TryCreate(TextureStreamingTests.NoiseTexture($"t{seed}", 512, seed), TextureQuality.High, instrumented: true)!;
        StreamedTexture[] first = [.. Enumerable.Range(0, 4).Select(Make)];
        Assert.Equal(new uint[] { 1, 2, 3, 4 }, first.Select(t => t.StreamId));
        Assert.Equal(5, streamer.IdCapacity);

        foreach (StreamedTexture texture in first)
        {
            streamer.Release(texture);
        }

        // Frames of the renderers may still name the ids released: they are not given out at once.
        StreamedTexture[] second = [.. Enumerable.Range(10, 4).Select(Make)];
        Assert.Equal(new uint[] { 5, 6, 7, 8 }, second.Select(t => t.StreamId));
        foreach (StreamedTexture texture in second)
        {
            streamer.Release(texture);
        }

        for (int tick = 0; tick < 4; tick++)
        {
            streamer.FlushAll();    // a tick each
        }

        // The ids of both rounds are free now, and are used before new ones are made: the number stays where it was.
        int capacity = streamer.IdCapacity;
        StreamedTexture[] third = [.. Enumerable.Range(20, 8).Select(Make)];
        Assert.Equal(capacity, streamer.IdCapacity);
        Assert.Equal(Enumerable.Range(1, 8).Select(i => (uint)i).Order(), third.Select(t => t.StreamId).Order());
        foreach (StreamedTexture texture in third)
        {
            streamer.Release(texture);
        }
    }
}
