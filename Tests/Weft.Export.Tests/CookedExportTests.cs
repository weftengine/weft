using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Weft.Content;
using Weft.Content.FileSystem;
using Weft.Content.Packs;
using Weft.Content.Textures;
using Weft.Native.Ktx;
using Weft.Native.Stb;
using Weft.Native.Tests;
using Xunit;
using KtxApi = Weft.Native.Ktx.Ktx;

namespace Weft.Export.Tests;

/// <summary>What a cooked export does with the textures of a game: the form it packs for each target, and that a second export of the same assets transcodes nothing.</summary>
public class CookedExportTests
{
    public CookedExportTests()
    {
        NativeRequirements.Require(typeof(KtxApi).Assembly, "ktx");
        NativeRequirements.Require(typeof(Stbi).Assembly, "stb_image");
    }

    private const string GameXml = "<Game name=\"Texture Game\" organization=\"Test Studio\" version=\"1.0.0\" executable=\"TextureGame\" identifier=\"org.test.texturegame\"/>";

    private static byte[] Image(int size)
    {
        byte[] rgba = new byte[size * size * 4];
        for (int i = 0; i < rgba.Length; i += 4)
        {
            rgba[i] = (byte)(i / 4 % size * 255 / size);
            rgba[i + 1] = (byte)(i / 4 / size * 255 / size);
            rgba[i + 2] = 90;
            rgba[i + 3] = 255;
        }

        return Png.Encode(size, size, rgba);
    }

    /// <summary>A game with three images (a world texture by its settings, one of the user interface by its settings, and one that says nothing), and a runtime for a target.</summary>
    private sealed class Setup : IDisposable
    {
        private readonly Scratch _scratch = new();

        public Setup(ExportTarget target)
        {
            Target = target;
            _scratch.Write("game/game.wgam", GameXml);
            _scratch.Write("game/packages/core/mod.wmod", "<Mod id=\"core\" version=\"1.0.0\"/>");
            _scratch.Write("game/packages/core/main.luau", "print('hi')");
            _scratch.Write("game/textures/ground.png", Image(64));
            _scratch.Write("game/textures/ground.png.wimp", "<Import group=\"world\"/>");
            _scratch.Write("game/ui/plain.png", Image(16));
            _scratch.Write("game/ui/logo.png", Image(32));
            _scratch.Write("game/ui/logo.png.wimp", "<Import group=\"ui\"/>");
            Runtime = FakeRuntime.Make(_scratch, target);
        }

        public ExportTarget Target { get; }

        public string Game => _scratch.Path("game");

        public string Runtime { get; }

        public string Cache => Path.Combine(Game, "imported", ".cooked");

        public string Out(string name) => _scratch.Path(name);

        public ExportOptions Options(string output, bool cooked = true) => new()
        {
            GameFolder = Game,
            OutputFolder = Out(output),
            Target = Target,
            RuntimeDirectory = Runtime,
            Cooked = cooked,
        };

        public void Dispose() => _scratch.Dispose();
    }

    private static WtexFile Texture(ExportResult result, string path)
    {
        using PackSource source = PackSource.Open(Path.Combine(result.GameRoot, "data", "game.wpak"));
        return WtexFile.Read(source.ReadAllBytes(path), path);
    }

    [Fact]
    public void ATargetThatIsNotOneTheEngineExportsForIsAnExportError()
    {
        using var setup = new Setup(new ExportTarget("linux", "x64"));
        ExportOptions options = setup.Options("out") with { Target = new ExportTarget("plan9", "mips") };

        Assert.Contains("plan9-mips", Assert.Throws<ExportException>(() => GameExporter.Export(options)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryTargetIsCookedForTheDesktopGpus()
    {
        foreach (ExportTarget target in ExportTarget.Supported)
        {
            Assert.Equal(TextureProfile.Desktop, target.TextureProfile);
        }
    }

    [Theory]
    [InlineData("linux-x64")]
    [InlineData("win-x64")]
    [InlineData("osx-arm64")]
    [InlineData("osx-x64")]
    public void ACookedExportPacksTheTexturesInTheFormTheTargetSamples(string rid)
    {
        Assert.True(ExportTarget.TryParse(rid, out ExportTarget target, out _));
        using var setup = new Setup(target);

        ExportResult result = GameExporter.Export(setup.Options("out"));

        WtexFile ground = Texture(result, "imported/textures/ground.png.wtex");
        Assert.Equal((WtexPayload.Bc7, false), (ground.Info.Payload, ground.Info.IsPortable));
        WtexFile logo = Texture(result, "imported/ui/logo.png.wtex");
        Assert.Equal((WtexPayload.Rgba8, false), (logo.Info.Payload, logo.Info.IsPortable));
        // An image that says nothing may be one the interface shows: it stays what the import made, and loads as it does in development.
        Assert.True(Texture(result, "imported/ui/plain.png.wtex").Info.IsPortable);
    }

    [Fact]
    public void ExportDoesNotTranscodeTwice()
    {
        using var setup = new Setup(new ExportTarget("linux", "x64"));
        var first = new List<string>();
        var second = new List<string>();

        GameExporter.Export(setup.Options("one"), first.Add);
        string[] cached = [.. Directory.EnumerateFiles(setup.Cache, "*.wtex").Select(Path.GetFileName).Order(StringComparer.Ordinal)!];
        GameExporter.Export(setup.Options("two"), second.Add);

        Assert.Contains("Cooked 2 textures for linux-x64: 2 transcoded, 0 from the cache", first);
        Assert.Contains("Cooked 2 textures for linux-x64: 0 transcoded, 2 from the cache", second);
        Assert.Equal(2, cached.Length);
        Assert.Equal(cached, Directory.EnumerateFiles(setup.Cache, "*.wtex").Select(Path.GetFileName).Order(StringComparer.Ordinal));
        // The two exports hold the same textures.
        foreach (string path in new[] { "imported/textures/ground.png.wtex", "imported/ui/logo.png.wtex" })
        {
            using PackSource a = PackSource.Open(Path.Combine(setup.Out("one"), "data", "game.wpak"));
            using PackSource b = PackSource.Open(Path.Combine(setup.Out("two"), "data", "game.wpak"));
            Assert.True(a.ReadAllBytes(path).AsSpan().SequenceEqual(b.ReadAllBytes(path)), path);
        }
    }

    [Fact]
    public void AnExportForAnotherTargetUsesTheSameCookedTextures()
    {
        // Every target is the desktop profile, so the cache made for one serves another; a profile of its own would have other names.
        using var setup = new Setup(new ExportTarget("win", "x64"));
        GameExporter.Export(setup.Options("win"));
        var log = new List<string>();

        GameExporter.Export(new ExportOptions
        {
            GameFolder = setup.Game,
            OutputFolder = setup.Out("mac"),
            Target = new ExportTarget("win", "x64"),
            RuntimeDirectory = setup.Runtime,
            Cooked = true,
        }, log.Add);

        Assert.Contains("Cooked 2 textures for win-x64: 0 transcoded, 2 from the cache", log);
    }

    [Fact]
    public void AChangedTextureIsTheOnlyOneTranscodedAgain()
    {
        using var setup = new Setup(new ExportTarget("linux", "x64"));
        GameExporter.Export(setup.Options("one"));
        File.WriteAllBytes(Path.Combine(setup.Game, "textures", "ground.png"), Image(48));
        var log = new List<string>();

        GameExporter.Export(setup.Options("two"), log.Add);

        Assert.Contains("Cooked 2 textures for linux-x64: 1 transcoded, 1 from the cache", log);
    }

    [Fact]
    public void AnExportThatIsNotCookedKeepsThePortableTexturesAndMakesNoCache()
    {
        using var setup = new Setup(new ExportTarget("linux", "x64"));

        ExportResult result = GameExporter.Export(setup.Options("out", cooked: false));

        using PackSource source = PackSource.Open(Path.Combine(result.GameRoot, "data", "game.wpak"));
        var files = new VirtualFileSystem();
        files.Mount("res://", source);
        Assert.Contains("res://textures/ground.png", files.EnumerateFiles("res://", recursive: true));
        Assert.False(Directory.Exists(setup.Cache));
    }

    [Fact]
    public void TheCacheIsTheOnlyThingAnExportWritesInTheGameFolder()
    {
        using var setup = new Setup(new ExportTarget("linux", "x64"));
        string[] before = [.. Directory.EnumerateFiles(setup.Game, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(setup.Game, f)).Order(StringComparer.Ordinal)];

        GameExporter.Export(setup.Options("out"));

        string[] after = [.. Directory.EnumerateFiles(setup.Game, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(setup.Game, f)).Order(StringComparer.Ordinal)];
        Assert.Equal(before, after.Where(f => !f.StartsWith(Path.Combine("imported", ".cooked") + Path.DirectorySeparatorChar, StringComparison.Ordinal)));
        Assert.Equal(3, after.Count(f => f.StartsWith(Path.Combine("imported", ".cooked") + Path.DirectorySeparatorChar, StringComparison.Ordinal))); // two textures and the .gitignore that keeps them out of version control
    }
}
