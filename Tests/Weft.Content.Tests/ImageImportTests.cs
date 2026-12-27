using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Content.Packs;
using Weft.Content.Textures;
using Weft.Core.Graphics;
using Weft.Native.Ktx;
using Weft.Native.Stb;
using Weft.Native.Tests;
using Xunit;
using KtxApi = Weft.Native.Ktx.Ktx;

namespace Weft.Content.Tests;

/// <summary>Images and KTX 2 files imported into <c>.wtex</c> textures: what the file says, that it is the same bytes every time, and what a game loads from it and from its pack.</summary>
public class ImageImportTests
{
    public ImageImportTests()
    {
        NativeRequirements.Require(typeof(KtxApi).Assembly, "ktx");
        NativeRequirements.Require(typeof(Stbi).Assembly, "stb_image");
    }

    private static byte[] Gradient(int width, int height)
    {
        byte[] rgba = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = ((y * width) + x) * 4;
                rgba[i] = (byte)(x * 255 / Math.Max(1, width - 1));
                rgba[i + 1] = (byte)(y * 255 / Math.Max(1, height - 1));
                rgba[i + 2] = (byte)(((x / 8) + (y / 8)) % 2 == 0 ? 200 : 60);
                rgba[i + 3] = 255;
            }
        }

        return rgba;
    }

    private static byte[] Image(int width, int height) => Png.Encode(width, height, Gradient(width, height));

    private static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ktx2", name));

    private sealed class Project : IDisposable
    {
        private readonly TempFolder _folder = new();

        public Project()
        {
            Files = new VirtualFileSystem();
            Files.Mount("res://", new DirectorySource(Root, writable: true));
        }

        public VirtualFileSystem Files { get; }

        public string Root => Path.Combine(_folder.Root, "game");

        public string OutFolder => Path.Combine(_folder.Root, "out");

        public void Write(string path, byte[] bytes)
        {
            string full = Path.Combine(Root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, bytes);
        }

        public void Write(string path, string text) => Write(path, Encoding.UTF8.GetBytes(text));

        public string Read(string path) => File.ReadAllText(Path.Combine(Root, path));

        public ImportReport Import(bool force = false) => new AssetImporter(Files).Run(force);

        public WtexFile Texture(string artifact) => WtexFile.Read(Files.ReadAllBytes("res://imported/" + artifact), artifact);

        public void Dispose() => _folder.Dispose();
    }

    [Fact]
    public void AnImageIsImportedAsAPortableUastcTexture()
    {
        using var project = new Project();
        project.Write("textures/ground.png", Image(40, 24));

        ImportReport report = project.Import();

        Assert.True(report.Success);
        Assert.Equal(["textures/ground.png"], report.Imported);
        Assert.True(project.Files.FileExists("res://imported/textures/ground.png.wtex"));
        Assert.False(project.Files.Exists("res://imported/textures/ground.png.ktx2"));
        WtexInfo info = project.Texture("textures/ground.png.wtex").Info;
        Assert.Equal((40, 24, 6), (info.Width, info.Height, info.MipCount));
        Assert.Equal(WtexPayload.Uastc, info.Payload);
        Assert.Equal(WtexTraits.Portable | WtexTraits.Srgb, info.Flags);
        Assert.Equal((WtexGroup.World, (sbyte)0, WtexChannels.Rgba, 0.5f), (info.Group, info.LodBias, info.Channels, info.AlphaCutoff));
        Assert.Contains("artifact=\"imported/textures/ground.png.wtex\"", project.Read("imported/index.xml"), StringComparison.Ordinal);
    }

    [Fact]
    public void ThePixelsAreWhatTheEncoderMakes()
    {
        using var project = new Project();
        project.Write("a.png", Image(40, 24));
        project.Import();
        byte[] encoded = BasisEncoder.Encode(ImageDecoder.Decode("a.png", Image(40, 24), true, SamplerData.Default, true), false);

        WtexFile wtex = project.Texture("a.png.wtex");

        // The wtex is the rewrap of the encoder's file: same blocks, no second encoding.
        Assert.Equal(WtexFile.FromKtx2("a.png", encoded), project.Files.ReadAllBytes("res://imported/a.png.wtex"));
        WtexTexture direct = WtexFile.ReadKtx2("a.png", encoded);
        for (int level = 0; level < direct.Levels.Length; level++)
        {
            Assert.Equal(direct.Levels[level], wtex.ReadLevel(level).ToArray());
        }
    }

    [Fact]
    public void WithoutCompressionTheTextureIsRgba8()
    {
        using var project = new Project();
        project.Write("plain.png", Image(40, 24));
        project.Write("plain.png.wimp", "<Import compression=\"none\"/>");
        project.Write("tiny.png", Image(2, 2));

        Assert.True(project.Import().Success);

        WtexFile plain = project.Texture("plain.png.wtex");
        Assert.Equal((WtexPayload.Rgba8, WtexTraits.Portable | WtexTraits.Srgb), (plain.Info.Payload, plain.Info.Flags));
        TextureData decoded = ImageDecoder.Decode("plain.png", Image(40, 24), true, SamplerData.Default, true);
        Assert.Equal(decoded.Mips.Count, plain.Info.MipCount);
        for (int level = 0; level < decoded.Mips.Count; level++)
        {
            Assert.Equal(decoded.Mips[level], plain.ReadLevel(level).ToArray());
        }

        Assert.Equal(WtexPayload.Rgba8, project.Texture("tiny.png.wtex").Info.Payload); // smaller than a block: not worth compressing
    }

    [Fact]
    public void ColourSpaceAndMipsFollowTheSettings()
    {
        using var project = new Project();
        project.Write("rough.png", Image(32, 32));
        project.Write("rough.png.wimp", "<Import srgb=\"false\"/>");
        project.Write("normal.png", Image(32, 32));
        project.Write("normal.png.wimp", "<Import normalMap=\"true\"/>");
        project.Write("flat.png", Image(32, 32));
        project.Write("flat.png.wimp", "<Import mips=\"false\"/>");

        Assert.True(project.Import().Success);

        Assert.Equal(WtexTraits.Portable, project.Texture("rough.png.wtex").Info.Flags);
        Assert.Equal(WtexTraits.Portable | WtexTraits.NormalMapRG, project.Texture("normal.png.wtex").Info.Flags); // linear and two-channel normal map whatever srgb says
        Assert.Equal(1, project.Texture("flat.png.wtex").Info.MipCount);
    }

    // The share of the pixels of each level that an alpha test keeps.
    private static double[] Coverage(TextureData texture, float cutoff) =>
        [.. texture.Mips.Select(m => Enumerable.Range(0, m.Length / 4).Count(i => m[(i * 4) + 3] / 255f >= cutoff) / (m.Length / 4.0))];

    [Theory]
    [InlineData(0.3, 0.5f)]
    [InlineData(0.6, 0.5f)]
    [InlineData(0.3, 0.2f)]
    [InlineData(0.1, 0.9f)]
    public void TheMipsKeepTheAlphaCoverageWhenTheSidecarAsksForIt(double share, float cutoff)
    {
        // Leaves: solid spots with holes between them.
        var random = new Random(5);
        byte[] rgba = new byte[256 * 256 * 4];
        for (int i = 0; i < rgba.Length; i += 4)
        {
            rgba[i + 1] = 200;
            rgba[i + 3] = (byte)(random.NextDouble() < share ? 255 : 0);
        }

        using var project = new Project();
        project.Write("plain.png", Png.Encode(256, 256, rgba));
        project.Write("plain.png.wimp", "<Import compression=\"none\"/>");
        project.Write("leaves.png", Png.Encode(256, 256, rgba));
        project.Write("leaves.png.wimp", FormattableString.Invariant($"<Import compression=\"none\" alphaCoverage=\"true\" alphaCutoff=\"{cutoff}\"/>"));
        Assert.True(new AssetImporter(project.Files).Run().Success);
        var loader = new ContentLoader(project.Files);
        TextureData plain = loader.LoadTexture("res://plain.png", true, TextureCaps.None);
        TextureData leaves = loader.LoadTexture("res://leaves.png", true, TextureCaps.None);

        double[] kept = Coverage(leaves, cutoff);
        Assert.Equal(share, kept[0], 0.01);
        for (int level = 1; level <= 4; level++) // down to 16 x 16
        {
            Assert.Equal(kept[0], kept[level], level <= 2 ? 0.15 : 0.04); // a level has only so many different alphas: a step of one is about 5% of the pixels of the last
        }

        Assert.True(Math.Abs(Coverage(plain, cutoff)[4] - share) > 0.05, "the test shows nothing");
        Assert.Equal(plain.Mips[0], leaves.Mips[0]);
        Assert.Equal(plain.Mips[4].Where((_, i) => i % 4 != 3), leaves.Mips[4].Where((_, i) => i % 4 != 3)); // the colours are the same

        // An image without holes stays as it is.
        project.Write("solid.png", Image(16, 16));
        project.Write("solid.png.wimp", "<Import compression=\"none\" alphaCoverage=\"true\"/>");
        Assert.True(new AssetImporter(project.Files).Run().Success);
        Assert.All(loader.LoadTexture("res://solid.png", true, TextureCaps.None).Mips, m => Assert.All(m.Where((_, i) => i % 4 == 3), a => Assert.Equal(255, a)));
    }

    [Fact]
    public void TheEnginesOptionsAreKeptInTheTextureAndTheSidecarIsEditedAsText()
    {
        using var project = new Project();
        project.Write("fx/spark.png", Image(16, 16));
        const string Written = "<Import  srgb=\"false\"   group=\"effects\"\n        lodBias=\"-2\" channels=\"r\" alphaCoverage=\"true\" alphaCutoff=\"0.25\"/>\n";
        project.Write("fx/spark.png.wimp", Written);

        Assert.True(project.Import().Success);

        WtexInfo info = project.Texture("fx/spark.png.wtex").Info;
        Assert.Equal((WtexGroup.Effects, (sbyte)-2, WtexChannels.R, 0.25f), (info.Group, info.LodBias, info.Channels, info.AlphaCutoff));
        Assert.Equal(WtexTraits.Portable | WtexTraits.AlphaCoverage, info.Flags);

        // The importer added its own attributes to the sidecar and left what people wrote as it was.
        string sidecar = project.Read("fx/spark.png.wimp");
        Assert.StartsWith("<Import ", sidecar, StringComparison.Ordinal);
        Assert.Contains("srgb=\"false\"   group=\"effects\"\n        lodBias=\"-2\" channels=\"r\" alphaCoverage=\"true\" alphaCutoff=\"0.25\"", sidecar, StringComparison.Ordinal);
        Assert.Contains("uid=\"uid://", sidecar, StringComparison.Ordinal);
        Assert.Contains("sourceHash=\"", sidecar, StringComparison.Ordinal);

        // That is not a change of the settings.
        Assert.Equal(["fx/spark.png"], project.Import().UpToDate);
    }

    [Fact]
    public void ChangingAnOptionImportsAgain()
    {
        using var project = new Project();
        project.Write("a.png", Image(16, 16));
        project.Import();
        Assert.Equal(WtexGroup.World, project.Texture("a.png.wtex").Info.Group);

        project.Write("a.png.wimp", "<Import group=\"ui\"/>");

        Assert.Equal(["a.png"], project.Import().Imported);
        Assert.Equal(WtexGroup.Ui, project.Texture("a.png.wtex").Info.Group);
    }

    [Theory]
    [InlineData("<Import group=\"sky\"/>", "group")]
    [InlineData("<Import lodBias=\"9\"/>", "lodBias")]
    [InlineData("<Import channels=\"g\"/>", "channels")]
    [InlineData("<Import alphaCutoff=\"1.5\"/>", "alphaCutoff")]
    [InlineData("<Import normalMap=\"true\" channels=\"r\"/>", "mask")]
    public void OptionsThatAreNotOnesAreRefused(string sidecar, string mentions)
    {
        using var project = new Project();
        project.Write("a.png", Image(16, 16));
        project.Write("a.png.wimp", sidecar);

        ImportReport report = project.Import();

        Assert.False(report.Success);
        Assert.Contains(mentions, Assert.Single(report.Failed).Message, StringComparison.Ordinal);
        Assert.False(project.Files.Exists("res://imported/a.png.wtex"));
    }

    [Fact]
    public void TheSameInputMakesTheSameBytes()
    {
        byte[] first;
        using (var one = new Project())
        {
            one.Write("a.png", Image(40, 24));
            one.Write("b.png", Image(8, 8));
            one.Write("b.png.wimp", "<Import compression=\"none\" group=\"ui\"/>");
            one.Import();
            first = [.. one.Files.ReadAllBytes("res://imported/a.png.wtex"), .. one.Files.ReadAllBytes("res://imported/b.png.wtex")];
        }

        using var two = new Project();
        two.Write("a.png", Image(40, 24));
        two.Write("b.png", Image(8, 8));
        two.Write("b.png.wimp", "<Import compression=\"none\" group=\"ui\"/>");
        two.Import();
        two.Import(force: true);

        byte[] second = [.. two.Files.ReadAllBytes("res://imported/a.png.wtex"), .. two.Files.ReadAllBytes("res://imported/b.png.wtex")];
        Assert.Equal(first, second);
    }

    // ---- KTX 2 as a source ------------------------------------------------------------------------------------------------------------

    [Fact]
    public void AKtx2FileIsASourceWhosePayloadIsRewrapped()
    {
        using var project = new Project();
        byte[] ktx2 = Fixture("cyan_rgb_reference_uastc.ktx2");
        project.Write("art/cyan.ktx2", ktx2);
        project.Write("art/cyan.ktx2.wimp", "<Import group=\"character\" lodBias=\"1\" alphaCoverage=\"true\"/>");

        ImportReport report = project.Import();

        Assert.True(report.Success);
        Assert.Equal(["art/cyan.ktx2"], report.Imported);
        WtexFile wtex = project.Texture("art/cyan.ktx2.wtex");
        Assert.Equal(WtexPayload.Uastc, wtex.Info.Payload);
        Assert.Equal((WtexGroup.Character, (sbyte)1), (wtex.Info.Group, wtex.Info.LodBias));
        Assert.Equal(WtexTraits.Portable | WtexTraits.AlphaCoverage | (wtex.Info.Flags & WtexTraits.Srgb), wtex.Info.Flags);

        // The same blocks as the file has: nothing was encoded again.
        WtexTexture direct = WtexFile.ReadKtx2("cyan", ktx2);
        Assert.Equal(direct.Info.MipCount, wtex.Info.MipCount);
        for (int level = 0; level < direct.Levels.Length; level++)
        {
            Assert.Equal(direct.Levels[level], wtex.ReadLevel(level).ToArray());
        }

        TextureData loaded = new ContentLoader(project.Files).LoadTexture("res://art/cyan.ktx2", srgb: true, TextureCaps.None);
        Assert.Equal(PixelFormat.R8G8B8A8Srgb, loaded.Format);
        Assert.InRange(loaded.Mips[0][1], 207, 255); // cyan
    }

    [Fact]
    public void AnRgba8Ktx2FileKeepsItsPixels()
    {
        using var project = new Project();
        TextureData source = ImageDecoder.Decode("a.png", Image(24, 12), false, SamplerData.Default, true);
        project.Write("raw.ktx2", Ktx2Writer.Write(source, Ktx2Writer.ImportLevel));

        Assert.True(project.Import().Success);

        WtexFile wtex = project.Texture("raw.ktx2.wtex");
        Assert.Equal((WtexPayload.Rgba8, WtexTraits.Portable), (wtex.Info.Payload, wtex.Info.Flags));
        for (int level = 0; level < source.Mips.Count; level++)
        {
            Assert.Equal(source.Mips[level], wtex.ReadLevel(level).ToArray());
        }
    }

    [Fact]
    public void AKtx2FileThatCannotBeRewrappedIsRefusedAndSaysWhy()
    {
        using var project = new Project();
        byte[] valid = Fixture("cyan_rgb_reference_uastc.ktx2");
        project.Write("etc1s.ktx2", Fixture("cyan_rgb_reference_basis.ktx2"));
        project.Write("noise.ktx2", new byte[200]);
        project.Write("cut.ktx2", valid[..100]);
        project.Write("fine.ktx2", valid);

        ImportReport report = project.Import();

        Assert.Equal(["fine.ktx2"], report.Imported);
        Dictionary<string, string> failed = report.Failed.ToDictionary(f => f.Source, f => f.Message);
        Assert.Contains("ETC1S", failed["etc1s.ktx2"], StringComparison.Ordinal);
        Assert.Contains("not a KTX 2 file", failed["noise.ktx2"], StringComparison.Ordinal);
        Assert.Contains("cut short", failed["cut.ktx2"], StringComparison.Ordinal);
        foreach (string name in (string[])["etc1s", "noise", "cut"])
        {
            Assert.False(project.Files.Exists($"res://imported/{name}.ktx2.wtex"));
        }
    }

    [Fact]
    public void AKtx2WithAHostileHeaderIsOnlyEverAContentException()
    {
        byte[] valid = Fixture("cyan_rgb_reference_uastc.ktx2");
        var random = new Random(7);
        for (int i = 0; i < 200; i++)
        {
            byte[] file = (byte[])valid.Clone();
            for (int n = random.Next(1, 4); n > 0; n--)
            {
                file[random.Next(0, 160)] = (byte)random.Next(256);
            }

            try
            {
                _ = WtexFile.FromKtx2("hostile.ktx2", file);
            }
            catch (ContentException)
            {
                // refused: fine
            }
        }
    }

    // ---- What a game loads ------------------------------------------------------------------------------------------------------------

    [Fact]
    public void AnOldKtx2ArtifactIsReplacedNotKept()
    {
        using var project = new Project();
        project.Write("a.png", Image(16, 16));
        project.Write("imported/a.png.ktx2", new byte[] { 1, 2, 3 });
        project.Write("imported/index.xml", "<Imports version=\"4\"><Import source=\"a.png\" artifact=\"imported/a.png.ktx2\" key=\"old\"/></Imports>");

        ImportReport report = project.Import();

        Assert.Equal(["a.png"], report.Imported);
        Assert.False(project.Files.Exists("res://imported/a.png.ktx2"));
        Assert.True(project.Files.Exists("res://imported/a.png.wtex"));
        Assert.Equal(16, new ContentLoader(project.Files).LoadTexture("res://a.png", true, TextureCaps.None).Width);
    }

    [Fact]
    public void ACookedPackHoldsTheTextureAndNotTheImage()
    {
        using var project = new Project();
        project.Write("textures/ground.png", Image(32, 32));
        project.Write("textures/mask.png", Image(16, 16));
        project.Write("textures/mask.png.wimp", "<Import compression=\"none\" srgb=\"false\"/>");
        project.Write("art/cyan.ktx2", Fixture("cyan_rgb_reference_uastc.ktx2"));
        Assert.True(project.Import().Success);
        string pack = Path.Combine(project.OutFolder, "game.wpak");

        PackReport report = GamePacker.Pack(new PackRequest { Folder = project.Root, Output = pack, Cooked = true });

        Assert.True(report.Added > 0);
        using PackSource packed = PackSource.Open(pack);
        var files = new VirtualFileSystem();
        files.Mount("res://", packed);
        string[] names = [.. files.EnumerateFiles("res://", recursive: true).Select(p => p["res://".Length..])];
        Assert.Contains("imported/textures/ground.png.wtex", names);
        Assert.Contains("imported/textures/mask.png.wtex", names);
        Assert.Contains("imported/art/cyan.ktx2.wtex", names);
        Assert.DoesNotContain(names, n => n.EndsWith(".png", StringComparison.Ordinal) || n.EndsWith(".ktx2", StringComparison.Ordinal) || n.EndsWith(".wimp", StringComparison.Ordinal));

        var loader = new ContentLoader(files);
        TextureData ground = loader.LoadTexture("res://textures/ground.png", srgb: false, new TextureCaps(Bc: true, Astc: false));
        Assert.Equal((PixelFormat.Bc7SrgbBlock, 32, 6), (ground.Format, ground.Width, ground.Mips.Count));
        TextureData mask = loader.LoadTexture("res://textures/mask.png", srgb: true, TextureCaps.None);
        Assert.Equal((PixelFormat.R8G8B8A8Unorm, 16), (mask.Format, mask.Width)); // the texture knows it is linear
        Assert.Equal(PixelFormat.R8G8B8A8Srgb, loader.LoadTexture("res://art/cyan.ktx2", srgb: true, TextureCaps.None).Format);
        Assert.Equal(files.ReadAllBytes("res://imported/textures/ground.png.wtex"), project.Files.ReadAllBytes("res://imported/textures/ground.png.wtex"));
    }
}
