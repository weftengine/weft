using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Weft.Content.Import;
using Weft.Content.Packages;
using Weft.Content.Textures;
using Weft.Core.Graphics;
using Weft.Native.Ktx;
using Weft.Native.Stb;
using Weft.Native.Tests;
using Xunit;
using KtxApi = Weft.Native.Ktx.Ktx;

namespace Weft.Content.Tests;

/// <summary>The <c>rdo</c> of imported textures: off unless asked for, the setting and the game's default, which assets they make import again, and the encoder's bytes on any number of threads.</summary>
public class TextureRdoTests
{
    public TextureRdoTests()
    {
        NativeRequirements.Require(typeof(KtxApi).Assembly, "ktx");
        NativeRequirements.Require(typeof(Stbi).Assembly, "stb_image");
    }

    private static string GameWith(string attributes) => "<Game name=\"G\" organization=\"O\" version=\"1.0.0\">\n  <ImportDefaults " + attributes + "/>\n</Game>\n";

    // Noise over a gradient: smooth pictures are the same with and without RDO at small sizes.
    private static byte[] Noisy(int width, int height, int seed)
    {
        byte[] rgba = new byte[width * height * 4];
        uint state = (uint)seed * 2654435761u + 1;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                state = state * 1664525u + 1013904223u;
                int n = (int)(state >> 24) & 31;
                int i = (y * width + x) * 4;
                rgba[i] = (byte)(((x >> 2) * 3 + n + (y * x >> 9)) & 255);
                rgba[i + 1] = (byte)(((y >> 2) * 2 + n * 2) & 255);
                rgba[i + 2] = (byte)((((x ^ y) >> 1) + n) & 255);
                rgba[i + 3] = 255;
            }
        }

        return rgba;
    }

    private static byte[] Image(int seed = 1) => Png.Encode(96, 96, Noisy(96, 96, seed));

    private static TextureData Texture(int width, int height, int seed = 1) => ImageDecoder.Decode("t", Png.Encode(width, height, Noisy(width, height, seed)), srgb: true, SamplerData.Default);

    /// <summary>The KTX 2 payload of an imported texture, which is what its encoding is (the file around it has the import's own fields).</summary>
    private static byte[] Payload(ModelSubAssetTests.Project project, string artifact) => WtexFile.Read(project.Files.ReadAllBytes("res://imported/" + artifact), artifact).ToKtx2();

    /// <summary>What importing the picture makes of it: the encoder's bytes in the file of the texture, read back.</summary>
    private static byte[] Expected(int seed, bool rdo)
    {
        TextureData texture = ImageDecoder.Decode("t", Image(seed), srgb: true, SamplerData.Default, true);
        return WtexFile.Read(WtexFile.FromKtx2("t", BasisEncoder.Encode(texture, normalMap: false, rdo: rdo), new WtexSettings { Sampler = texture.Sampler }), "t").ToKtx2();
    }

    [Fact]
    public void TheEncoderDoesNotUseRdoUnlessItIsAskedFor()
    {
        TextureData texture = Texture(96, 96);
        byte[] byDefault = BasisEncoder.Encode(texture, normalMap: false);
        byte[] off = BasisEncoder.Encode(texture, normalMap: false, rdo: false);
        byte[] on = BasisEncoder.Encode(texture, normalMap: false, rdo: true);

        Assert.True(byDefault.AsSpan().SequenceEqual(off));
        Assert.False(byDefault.AsSpan().SequenceEqual(on));
        Assert.True(on.Length < byDefault.Length, "RDO makes the file smaller");
        Assert.True(byDefault.AsSpan().SequenceEqual(BasisEncoder.Encode(texture, normalMap: false))); // and the same bytes every time
    }

    [Fact]
    public void ANormalMapNeverGoesThroughRdo()
    {
        TextureData texture = Texture(64, 64, 2);

        Assert.False(BasisEncoder.UsesRdo(rdo: true, normalMap: true));
        Assert.True(BasisEncoder.UsesRdo(rdo: true, normalMap: false));
        Assert.False(BasisEncoder.UsesRdo(rdo: false, normalMap: false));
        Assert.True(BasisEncoder.Encode(texture, normalMap: true, rdo: true).AsSpan().SequenceEqual(BasisEncoder.Encode(texture, normalMap: true, rdo: false)));
    }

    [Fact]
    public void TheMinimumNumberOfThreadsIsFourOnlyWithRdo()
    {
        Assert.Equal(BasisEncoder.MinimumThreads, BasisEncoder.MinimumThreadsFor(rdo: true));
        Assert.Equal(BasisEncoder.MinimumThreadsWithoutRdo, BasisEncoder.MinimumThreadsFor(rdo: false));
        Assert.Equal(BasisEncoder.MinimumThreadsWithoutRdo, BasisEncoder.MinimumThreadsFor(rdo: true, normalMap: true));
        Assert.Equal(1, BasisEncoder.MinimumThreadsWithoutRdo);
        Assert.Equal(4, BasisEncoder.MinimumThreads);
    }

    [Fact]
    public void WithoutRdoTheBytesAreTheSameOnAnyNumberOfThreads()
    {
        TextureData texture = Texture(512, 256, 3);
        byte[]? first = null;
        foreach (int threads in new[] { 1, 2, 3, 4, 8 })
        {
            using PixelPyramid pyramid = PixelPyramid.From(texture.Mips, texture.Width, texture.Height);
            byte[] bytes = BasisEncoder.Encode("t", pyramid, PixelFormat.R8G8B8A8Srgb, normalMap: false, normalMapRg: false, rdo: false, threads);
            first ??= bytes;
            Assert.True(first.AsSpan().SequenceEqual(bytes), $"{threads} threads");
        }
    }

    [Fact]
    public void TheSidecarSaysRdoAsABoolean()
    {
        Assert.Null(ImportSettings.Parse("<Import/>", "a.wimp").Rdo);
        Assert.False(ImportSettings.Parse("<Import/>", "a.wimp").RdoEnabled);
        Assert.True(ImportSettings.Parse("<Import rdo=\"true\"/>", "a.wimp").Rdo);
        Assert.True(ImportSettings.Parse("<Import rdo=\"true\"/>", "a.wimp").RdoEnabled);
        Assert.False(ImportSettings.Parse("<Import rdo=\"false\"/>", "a.wimp").Rdo);
        Assert.False(new ImportSettings().RdoEnabled);
        foreach (string bad in new[] { "maybe", "yes", "2", "" })
        {
            Assert.Throws<ContentException>(() => ImportSettings.Parse($"<Import rdo=\"{bad}\"/>", "a.wimp"));
        }

        Assert.True(ImportSettings.SaysRdo("<Import uid=\"x\" rdo=\"false\"/>"));
        Assert.False(ImportSettings.SaysRdo("<Import/>"));
        Assert.False(ImportSettings.SaysRdo("not xml"));
        Assert.False(ImportSettings.SaysRdo(""));
    }

    [Fact]
    public void TheGameManifestHasTheDefaultAndKeepsItWhenItIsWritten()
    {
        Assert.True(GameManifest.TryParse(GameWith("rdo=\"true\""), "game.wgam", out GameManifest? manifest, out _));
        Assert.True(manifest!.ImportRdo);
        Assert.Equal(0, manifest.ImportMaxSize);
        Assert.Contains("<ImportDefaults rdo=\"true\" />", manifest.ToXml(), StringComparison.Ordinal);
        Assert.True(GameManifest.TryParse(manifest.ToXml(), "game.wgam", out GameManifest? again, out _));
        Assert.True(again!.ImportRdo);

        Assert.True(GameManifest.TryParse(GameWith("maxSize=\"512\" rdo=\"true\""), "game.wgam", out manifest, out _));
        Assert.Equal((512, true), (manifest!.ImportMaxSize, manifest.ImportRdo));
        Assert.Contains("<ImportDefaults maxSize=\"512\" rdo=\"true\" />", manifest.ToXml(), StringComparison.Ordinal);

        Assert.True(GameManifest.TryParse(GameWith("rdo=\"false\""), "game.wgam", out manifest, out _));
        Assert.False(manifest!.ImportRdo);
        Assert.DoesNotContain("ImportDefaults", manifest.ToXml(), StringComparison.Ordinal);
        Assert.True(GameManifest.TryParse("<Game name=\"G\" organization=\"O\" version=\"1.0.0\"/>", "game.wgam", out manifest, out _));
        Assert.False(manifest!.ImportRdo);
        Assert.False(GameManifest.TryParse(GameWith("rdo=\"maybe\""), "game.wgam", out _, out IReadOnlyList<string> problems));
        Assert.NotEmpty(problems);
    }

    [Fact]
    public void AnImageIsImportedWithoutRdoUnlessItsSettingsOrTheGameSayTrue()
    {
        using var project = new ModelSubAssetTests.Project();
        project.Write("plain.png", Image());
        project.Write("on.png", Image());
        project.Write("on.png.wimp", "<Import rdo=\"true\"/>");
        project.Write("off.png", Image());
        project.Write("off.png.wimp", "<Import rdo=\"false\"/>");
        Assert.True(project.Import().Success);

        byte[] without = Expected(1, rdo: false);
        byte[] with = Expected(1, rdo: true);
        Assert.True(Payload(project, "plain.png.wtex").AsSpan().SequenceEqual(without));
        Assert.True(Payload(project, "off.png.wtex").AsSpan().SequenceEqual(without));
        Assert.True(Payload(project, "on.png.wtex").AsSpan().SequenceEqual(with));
    }

    [Fact]
    public void TheGameDefaultAppliesAndAnImagesOwnSettingOverridesItBothWays()
    {
        using var project = new ModelSubAssetTests.Project();
        project.Write("game.wgam", GameWith("rdo=\"true\""));
        project.Write("a.png", Image());
        project.Write("off.png", Image());
        project.Write("off.png.wimp", "<Import rdo=\"false\"/>");
        project.Write("other.png", Image());
        project.Write("other.png.wimp", "<Import srgb=\"true\"/>"); // says nothing of RDO: the default
        Assert.True(project.Import().Success);

        byte[] without = Expected(1, rdo: false);
        byte[] with = Expected(1, rdo: true);
        Assert.True(Payload(project, "a.png.wtex").AsSpan().SequenceEqual(with));
        Assert.True(Payload(project, "other.png.wtex").AsSpan().SequenceEqual(with));
        Assert.True(Payload(project, "off.png.wtex").AsSpan().SequenceEqual(without));
    }

    [Fact]
    public void ChangingTheSettingImportsOnlyThatTexture()
    {
        using var project = new ModelSubAssetTests.Project();
        project.Write("a.png", Image(1));
        project.Write("b.png", Image(2));
        Assert.True(project.Import().Success);
        byte[] before = Payload(project, "a.png.wtex");

        project.Write("a.png.wimp", "<Import rdo=\"true\"/>");
        Assert.Equal(AssetStatus.Stale, new AssetImporter(project.Files).StatusOf("a.png"));
        Assert.Equal(AssetStatus.UpToDate, new AssetImporter(project.Files).StatusOf("b.png"));
        ImportReport report = project.Import();

        Assert.Equal(["a.png"], report.Imported);
        Assert.Equal(["b.png"], report.UpToDate);
        Assert.False(before.AsSpan().SequenceEqual(Payload(project, "a.png.wtex")));

        project.Write("a.png.wimp", "<Import rdo=\"false\"/>");
        Assert.Equal(AssetStatus.Stale, new AssetImporter(project.Files).StatusOf("a.png"));
        Assert.Equal(["a.png"], project.Import().Imported);
        Assert.True(before.AsSpan().SequenceEqual(Payload(project, "a.png.wtex")));
    }

    [Fact]
    public void ChangingTheGameDefaultImportsTheTexturesThatTakeItAndNothingElse()
    {
        using var project = new ModelSubAssetTests.Project();
        project.Write("takes.png", Image());
        project.Write("own.png", Image());
        project.Write("own.png.wimp", "<Import rdo=\"false\"/>");
        project.Write("art/cyan.ktx2", File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ktx2", "cyan_rgb_reference_uastc.ktx2")));
        Assert.True(project.Import().Success);

        project.Write("game.wgam", GameWith("rdo=\"true\""));
        Assert.Equal(AssetStatus.Stale, new AssetImporter(project.Files).StatusOf("takes.png"));
        Assert.Equal(AssetStatus.UpToDate, new AssetImporter(project.Files).StatusOf("own.png"));      // says rdo itself
        Assert.Equal(AssetStatus.UpToDate, new AssetImporter(project.Files).StatusOf("art/cyan.ktx2")); // keeps its payload
        Assert.Equal(["takes.png"], project.Import().Imported);

        project.Write("game.wgam", GameWith("rdo=\"false\""));
        Assert.Equal(["takes.png"], project.Import().Imported);
    }

    private static byte[] Model(int seed)
    {
        byte[] noise = Noisy(96, 96, seed);
        var builder = new GltfBuilder
        {
            Images = $"[{{\"uri\":\"{GltfBuilder.PngUri(96, 96, (x, y) => (noise[(y * 96 + x) * 4], noise[(y * 96 + x) * 4 + 1], noise[(y * 96 + x) * 4 + 2], (byte)255))}\"}}]",
            Textures = "[{\"source\":0}]",
            Materials = "[{\"name\":\"wall\",\"pbrMetallicRoughness\":{\"baseColorTexture\":{\"index\":0}}}]",
        };
        builder.AddMesh(GltfBuilder.Quad, indices: [0, 1, 2, 0, 2, 3], normals: [Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ], uvs: [Vector2.Zero, Vector2.UnitX, Vector2.One, Vector2.UnitY], material: 0);
        return builder.ToBytes();
    }

    [Fact]
    public void AModelsTexturesTakeTheModelsSettingThenTheGamesDefault()
    {
        using var project = new ModelSubAssetTests.Project();
        project.Write("models/plain.glb", Model(4));
        project.Write("models/on.glb", Model(4));
        project.Write("models/on.glb.wimp", "<Import rdo=\"true\"/>");
        Assert.True(project.Import().Success);

        byte[] plain = Payload(project, "models/plain.glb/0.wtex");
        byte[] on = Payload(project, "models/on.glb/0.wtex");
        Assert.False(plain.AsSpan().SequenceEqual(on)); // the same picture, with and without RDO

        project.Write("game.wgam", GameWith("rdo=\"true\""));
        project.Write("models/off.glb", Model(4));
        project.Write("models/off.glb.wimp", "<Import rdo=\"false\"/>");
        ImportReport report = project.Import();

        Assert.Equal(["models/off.glb", "models/plain.glb"], report.Imported.Order(StringComparer.Ordinal).ToArray()); // off.glb is new; plain.glb takes the default; on.glb says its own
        Assert.True(Payload(project, "models/plain.glb/0.wtex").AsSpan().SequenceEqual(on));
        Assert.True(Payload(project, "models/off.glb/0.wtex").AsSpan().SequenceEqual(plain));
    }

    [Fact]
    public void TheEncoderSettingsAndTheFingerprintsChangedSoOldImportsRunOnce()
    {
        Assert.Contains("only when asked for", BasisEncoder.Settings, StringComparison.Ordinal);
        Assert.DoesNotContain("rdo 1.0 /", BasisEncoder.Settings, StringComparison.Ordinal); // the text of the key before RDO was off by default
        Assert.StartsWith("4; wtex", new ImageImporter().Fingerprint, StringComparison.Ordinal);
        Assert.StartsWith("7; wmdl", new ModelImporter().Fingerprint, StringComparison.Ordinal);
    }
}
