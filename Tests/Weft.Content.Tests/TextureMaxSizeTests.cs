using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Weft.Content.Import;
using Weft.Content.Packages;
using Weft.Content.Packs;
using Weft.Content.FileSystem;
using Weft.Content.Textures;
using Weft.Native.Ktx;
using Weft.Native.Stb;
using Weft.Native.Tests;
using Xunit;
using KtxApi = Weft.Native.Ktx.Ktx;

namespace Weft.Content.Tests;

/// <summary>The <c>maxSize</c> of imported textures: the size an image or a model's texture keeps, where the setting and the game's default come from, and which assets they make import again.</summary>
public class TextureMaxSizeTests
{
    private static string GameWith(string maxSize) => "<Game name=\"G\" organization=\"O\" version=\"1.0.0\">\n  <ImportDefaults maxSize=\"" + maxSize + "\"/>\n</Game>\n";

    public TextureMaxSizeTests()
    {
        NativeRequirements.Require(typeof(KtxApi).Assembly, "ktx");
        NativeRequirements.Require(typeof(Stbi).Assembly, "stb_image");
    }

    // 1 pixel black, 1 pixel white, alternating: every 2x2 block averages to half white.
    private static byte[] Checker(int width, int height)
    {
        byte[] rgba = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = (y * width + x) * 4;
                byte v = (x + y) % 2 == 0 ? (byte)255 : (byte)0;
                rgba[i] = v;
                rgba[i + 1] = v;
                rgba[i + 2] = v;
                rgba[i + 3] = 255;
            }
        }

        return rgba;
    }

    private static byte[] Gradient(int width, int height)
    {
        byte[] rgba = new byte[width * height * 4];
        for (int i = 0; i < width * height; i++)
        {
            rgba[i * 4] = (byte)(i * 7);
            rgba[i * 4 + 1] = (byte)(i * 3);
            rgba[i * 4 + 2] = (byte)(i * 11);
            rgba[i * 4 + 3] = 255;
        }

        return rgba;
    }

    private static byte[] Image(int width, int height) => Png.Encode(width, height, Gradient(width, height));

    private static (int Width, int Height, int Mips) SizeOf(ModelSubAssetTests.Project project, string artifact)
    {
        WtexInfo info = WtexFile.Read(project.Files.ReadAllBytes("res://imported/" + artifact), artifact).Info;
        return (info.Width, info.Height, info.MipCount);
    }

    [Fact]
    public void TheLongestSideBecomesTheMaxSizeAndTheOtherKeepsTheAspectRatio()
    {
        Assert.Equal((128, 64), ImageDecoder.FitSize(512, 256, 128));
        Assert.Equal((64, 128), ImageDecoder.FitSize(256, 512, 128));
        Assert.Equal((256, 85), ImageDecoder.FitSize(300, 100, 256)); // 85.33, not a power of two
        Assert.Equal((43, 128), ImageDecoder.FitSize(100, 300, 128));
        Assert.Equal((256, 1), ImageDecoder.FitSize(4096, 1, 256));  // the other side never goes under 1
        Assert.Equal((100, 50), ImageDecoder.FitSize(100, 50, 256)); // smaller: kept
        Assert.Equal((256, 256), ImageDecoder.FitSize(256, 256, 256));
        Assert.Equal((300, 100), ImageDecoder.FitSize(300, 100, 0)); // 0 is no limit
    }

    [Fact]
    public void ADownscaledImageIsTheAverageOfTheAreaItCovers()
    {
        // 4x4 to 2x2: each pixel is the mean of its 2x2 block (in linear data).
        byte[] source = Gradient(4, 4);
        byte[] small = ImageDecoder.Downscale(source, 4, 4, 2, 2, srgb: false);
        for (int y = 0; y < 2; y++)
        {
            for (int x = 0; x < 2; x++)
            {
                for (int c = 0; c < 3; c++)
                {
                    int sum = 0;
                    for (int dy = 0; dy < 2; dy++)
                    {
                        for (int dx = 0; dx < 2; dx++)
                        {
                            sum += source[((y * 2 + dy) * 4 + x * 2 + dx) * 4 + c];
                        }
                    }

                    Assert.InRange(small[(y * 2 + x) * 4 + c], (int)Math.Round(sum / 4.0) - 1, (int)Math.Round(sum / 4.0) + 1);
                }
            }
        }

        // A flat image stays flat at a size that is no fraction of the old one, and so does its alpha.
        byte[] flat = new byte[7 * 5 * 4];
        for (int i = 0; i < flat.Length; i += 4)
        {
            (flat[i], flat[i + 1], flat[i + 2], flat[i + 3]) = (200, 100, 50, 180);
        }

        byte[] odd = ImageDecoder.Downscale(flat, 7, 5, 3, 2, srgb: true);
        Assert.Equal(3 * 2 * 4, odd.Length);
        for (int i = 0; i < odd.Length; i += 4)
        {
            Assert.Equal(((byte)200, (byte)100, (byte)50, (byte)180), (odd[i], odd[i + 1], odd[i + 2], odd[i + 3]));
        }
    }

    [Fact]
    public void ColorsAreAveragedInLinearLightAndDataAsItIs()
    {
        byte[] checker = Checker(4, 4);

        byte[] color = ImageDecoder.Downscale(checker, 4, 4, 1, 1, srgb: true);
        byte[] data = ImageDecoder.Downscale(checker, 4, 4, 1, 1, srgb: false);

        Assert.Equal(188, color[0]);     // half the light of white is 0.5 linear, which sRGB writes as 188
        Assert.Equal(128, data[0]);
        Assert.Equal(255, color[3]);     // the alpha is never gamma encoded
        Assert.Throws<ArgumentException>(() => ImageDecoder.Downscale(checker, 4, 4, 5, 4, srgb: false)); // only down
    }

    [Fact]
    public void AnImageOverTheMaxSizeIsMadeSmallerBeforeItsMipsAndNoSettingChangesNothing()
    {
        using var project = new ModelSubAssetTests.Project();
        project.Write("big.png", Image(512, 256));
        project.Write("big.png.wimp", "<Import maxSize=\"128\"/>");
        project.Write("plain.png", Image(512, 256));
        project.Write("npot.png", Image(300, 100));
        project.Write("npot.png.wimp", "<Import maxSize=\"256\"/>");
        project.Write("small.png", Image(64, 32));
        project.Write("small.png.wimp", "<Import maxSize=\"256\"/>");

        ImportReport first = project.Import();
        Assert.True(first.Success, string.Join("; ", first.Failed));

        Assert.Equal((128, 64, 8), SizeOf(project, "big.png.wtex"));    // 128 down to 1: 8 levels
        Assert.Equal((512, 256, 10), SizeOf(project, "plain.png.wtex")); // no setting: as it was
        Assert.Equal((256, 85, 9), SizeOf(project, "npot.png.wtex"));
        Assert.Equal((64, 32, 7), SizeOf(project, "small.png.wtex"));    // not bigger than the limit: untouched
    }

    [Fact]
    public void TheDownscaleKeepsTheColorSpaceOfTheTexture()
    {
        using var project = new ModelSubAssetTests.Project();
        project.Write("color.png", Png.Encode(512, 512, Checker(512, 512)));
        project.Write("color.png.wimp", "<Import maxSize=\"256\" compression=\"none\" mips=\"false\"/>");
        project.Write("data.png", Png.Encode(512, 512, Checker(512, 512)));
        project.Write("data.png.wimp", "<Import maxSize=\"256\" compression=\"none\" mips=\"false\" srgb=\"false\"/>");

        Assert.True(project.Import().Success);

        WtexFile color = WtexFile.Read(project.Files.ReadAllBytes("res://imported/color.png.wtex"), "color");
        WtexFile data = WtexFile.Read(project.Files.ReadAllBytes("res://imported/data.png.wtex"), "data");
        Assert.Equal((256, 256), (color.Info.Width, color.Info.Height));
        Assert.True(color.Info.Flags.HasFlag(WtexTraits.Srgb));
        Assert.False(data.Info.Flags.HasFlag(WtexTraits.Srgb));
        Assert.Equal(188, color.ReadLevel(0).ToArray()[0]);
        Assert.Equal(128, data.ReadLevel(0).ToArray()[0]);
    }

    [Fact]
    public void TheSidecarOnlyTakesTheWordsTheSchemaHas()
    {
        Assert.Null(ImportSettings.Parse("<Import/>", "a.wimp").MaxSize);
        Assert.Equal(0, ImportSettings.Parse("<Import maxSize=\"none\"/>", "a.wimp").MaxSize);
        Assert.Equal(1024, ImportSettings.Parse("<Import maxSize=\"1024\"/>", "a.wimp").MaxSize);
        Assert.Equal(1024, ImportSettings.Parse("<Import maxSize=\"1024\"/>", "a.wimp").MaxTextureSize);
        Assert.Equal(0, new ImportSettings().MaxTextureSize);
        foreach (string bad in new[] { "300", "16", "32768", "big", "0", "-256" })
        {
            Assert.Throws<ContentException>(() => ImportSettings.Parse($"<Import maxSize=\"{bad}\"/>", "a.wimp"));
        }

        Assert.True(ImportSettings.SaysMaxSize("<Import uid=\"x\" maxSize=\"none\"/>"));
        Assert.False(ImportSettings.SaysMaxSize("<Import/>"));
        Assert.False(ImportSettings.SaysMaxSize("not xml"));
    }

    [Fact]
    public void TheGameManifestHasTheDefaultAndItIsCheckedLikeTheSetting()
    {
        Assert.True(GameManifest.TryParse(GameWith("2048"), "game.wgam", out GameManifest? manifest, out _));
        Assert.Equal(2048, manifest!.ImportMaxSize);
        Assert.Contains("<ImportDefaults maxSize=\"2048\" />", manifest.ToXml(), StringComparison.Ordinal);
        Assert.True(GameManifest.TryParse(manifest.ToXml(), "game.wgam", out GameManifest? again, out _));
        Assert.Equal(2048, again!.ImportMaxSize);

        Assert.True(GameManifest.TryParse(GameWith("none"), "game.wgam", out manifest, out _));
        Assert.Equal(0, manifest!.ImportMaxSize);
        Assert.True(GameManifest.TryParse("<Game name=\"G\" organization=\"O\" version=\"1.0.0\"/>", "game.wgam", out manifest, out _));
        Assert.Equal(0, manifest!.ImportMaxSize);
        Assert.DoesNotContain("ImportDefaults", manifest.ToXml(), StringComparison.Ordinal);
        Assert.False(GameManifest.TryParse(GameWith("300"), "game.wgam", out _, out IReadOnlyList<string> problems));
        Assert.NotEmpty(problems);
    }

    [Fact]
    public void TheGameDefaultAppliesAndAnImagesOwnSettingOverridesIt()
    {
        using var project = new ModelSubAssetTests.Project();
        project.Write("game.wgam", GameWith("128"));
        project.Write("a.png", Image(512, 256));
        project.Write("own.png", Image(512, 256));
        project.Write("own.png.wimp", "<Import maxSize=\"256\"/>");
        project.Write("full.png", Image(512, 256));
        project.Write("full.png.wimp", "<Import maxSize=\"none\"/>");
        project.Write("other.png", Image(512, 256));
        project.Write("other.png.wimp", "<Import srgb=\"false\"/>"); // a sidecar that says nothing of the size: the default

        Assert.True(project.Import().Success);

        Assert.Equal((128, 64), (SizeOf(project, "a.png.wtex").Width, SizeOf(project, "a.png.wtex").Height));
        Assert.Equal(256, SizeOf(project, "own.png.wtex").Width);
        Assert.Equal(512, SizeOf(project, "full.png.wtex").Width);
        Assert.Equal(128, SizeOf(project, "other.png.wtex").Width);
    }

    [Fact]
    public void ChangingTheSettingImportsOnlyThatTexture()
    {
        using var project = new ModelSubAssetTests.Project();
        project.Write("a.png", Image(512, 256));
        project.Write("b.png", Image(512, 256));
        Assert.True(project.Import().Success);
        Assert.Equal(512, SizeOf(project, "a.png.wtex").Width);

        project.Write("a.png.wimp", "<Import maxSize=\"256\"/>");
        ImportReport report = project.Import();

        Assert.Equal(["a.png"], report.Imported);
        Assert.Equal(["b.png"], report.UpToDate);
        Assert.Equal(256, SizeOf(project, "a.png.wtex").Width);
        Assert.Equal(AssetStatus.UpToDate, new AssetImporter(project.Files).StatusOf("a.png"));

        project.Write("a.png.wimp", "<Import maxSize=\"512\"/>");
        Assert.Equal(AssetStatus.Stale, new AssetImporter(project.Files).StatusOf("a.png"));
        Assert.Equal(AssetStatus.UpToDate, new AssetImporter(project.Files).StatusOf("b.png"));
    }

    [Fact]
    public void ChangingTheGameDefaultImportsTheTexturesThatTakeItAndNothingElse()
    {
        using var project = new ModelSubAssetTests.Project();
        project.Write("takes.png", Image(512, 256));
        project.Write("own.png", Image(512, 256));
        project.Write("own.png.wimp", "<Import maxSize=\"256\"/>");
        project.Write("art/cyan.ktx2", File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ktx2", "cyan_rgb_reference_uastc.ktx2")));
        Assert.True(project.Import().Success);
        ImportReport none = project.Import();
        Assert.Empty(none.Imported); // no game.wgam, no default: nothing to do twice

        project.Write("game.wgam", GameWith("128"));
        Assert.Equal(AssetStatus.Stale, new AssetImporter(project.Files).StatusOf("takes.png"));
        Assert.Equal(AssetStatus.UpToDate, new AssetImporter(project.Files).StatusOf("own.png"));
        ImportReport report = project.Import();

        Assert.Equal(["takes.png"], report.Imported);   // the image with its own size and the .ktx2 (which keeps its payload) are not made again
        Assert.Equal(128, SizeOf(project, "takes.png.wtex").Width);

        project.Write("game.wgam", GameWith("none"));
        Assert.Equal(["takes.png"], project.Import().Imported);
        Assert.Equal(512, SizeOf(project, "takes.png.wtex").Width);
    }

    private static byte[] BigModel()
    {
        var builder = new GltfBuilder
        {
            Images = $"[{{\"uri\":\"{GltfBuilder.PngUri(512, 256, (x, y) => ((byte)x, (byte)y, (byte)(x ^ y), (byte)255))}\"}}]",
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
        project.Write("game.wgam", GameWith("128"));
        project.Write("models/default.glb", BigModel());
        project.Write("models/own.glb", BigModel());
        project.Write("models/own.glb.wimp", "<Import maxSize=\"256\"/>");
        project.Write("models/full.glb", BigModel());
        project.Write("models/full.glb.wimp", "<Import maxSize=\"none\"/>");

        Assert.True(project.Import().Success);

        Assert.Equal((128, 64), (SizeOf(project, "models/default.glb/0.wtex").Width, SizeOf(project, "models/default.glb/0.wtex").Height));
        Assert.Equal((256, 128), (SizeOf(project, "models/own.glb/0.wtex").Width, SizeOf(project, "models/own.glb/0.wtex").Height));
        Assert.Equal(512, SizeOf(project, "models/full.glb/0.wtex").Width);

        // Only the model that takes the setting is made again when it changes.
        project.Write("models/own.glb.wimp", "<Import maxSize=\"512\"/>");
        ImportReport report = project.Import();
        Assert.Equal(["models/own.glb"], report.Imported);
        Assert.Equal(512, SizeOf(project, "models/own.glb/0.wtex").Width);
    }

    [Fact]
    public void ACookedPackCarriesTheSmallSize()
    {
        using var project = new ModelSubAssetTests.Project();
        project.Write("game.wgam", GameWith("128"));
        project.Write("textures/ground.png", Image(512, 256));
        project.Write("textures/ground.png.wimp", "<Import group=\"world\"/>"); // named: a cooked game takes it for a world texture
        project.Write("models/wall.glb", BigModel());
        Assert.True(project.Import().Success);
        string pack = Path.Combine(project.Root, "out", "game.wpak");

        PackReport report = GamePacker.Pack(new PackRequest { Folder = project.Root, Output = pack, Cooked = true });

        Assert.True(report.Added > 0);
        using PackSource packed = PackSource.Open(pack);
        var files = new VirtualFileSystem();
        files.Mount("res://", packed);
        var loader = new ContentLoader(files);
        TextureData ground = loader.LoadTexture("res://textures/ground.png", srgb: true, new TextureCaps(Bc: true, Astc: false));
        Assert.Equal((128, 64, 8), (ground.Width, ground.Height, ground.LevelCount));
        ModelData model = loader.LoadModel("res://models/wall.glb", new ContentOptions { TextureCaps = new TextureCaps(Bc: true, Astc: false) });
        Assert.Equal((128, 64), (model.Textures[0].Width, model.Textures[0].Height));
    }
}
