using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Content.Packs;
using Weft.Content.Textures;
using Weft.Core.Assets;
using Weft.Core.Graphics;
using Weft.Native.Ktx;
using Weft.Native.Stb;
using Weft.Native.Tests;
using Xunit;
using KtxApi = Weft.Native.Ktx.Ktx;

namespace Weft.Content.Tests;

/// <summary>What a cooked pack holds of the textures of a game: their GPU forms at the paths of the portable ones, the cache that keeps them, and that nothing changes for a pack that is not cooked.</summary>
public class CookedTexturePackTests
{
    public CookedTexturePackTests()
    {
        NativeRequirements.Require(typeof(KtxApi).Assembly, "ktx");
        NativeRequirements.Require(typeof(Stbi).Assembly, "stb_image");
    }

    private static readonly TextureCaps s_bc = new(Bc: true, Astc: false);

    private static byte[] Image(int width, int height)
    {
        byte[] rgba = new byte[width * height * 4];
        for (int i = 0; i < rgba.Length; i += 4)
        {
            int p = i / 4;
            rgba[i] = (byte)(p % width * 255 / width);
            rgba[i + 1] = (byte)(p / width * 255 / height);
            rgba[i + 2] = (byte)((p % width / 4 + p / width / 4) % 2 == 0 ? 220 : 40);
            rgba[i + 3] = 255;
        }

        return Png.Encode(width, height, rgba);
    }

    /// <summary>An imported game folder: a ground texture, a mask of one channel, a user interface image, a model with two textures, and a mod folder.</summary>
    private sealed class Game : IDisposable
    {
        private readonly TempFolder _folder = new();
        private readonly VirtualFileSystem _files = new();

        public Game()
        {
            _files.Mount("res://", new DirectorySource(Root, writable: true));
            Write("textures/ground.png", Image(64, 48));
            Write("textures/ground.png.wimp", "<Import group=\"world\"/>");
            Write("textures/mask.png", Image(32, 32));
            Write("textures/mask.png.wimp", "<Import channels=\"r\" group=\"world\"/>");
            Write("ui/plain.png", Image(24, 24));
            Write("ui/logo.png", Image(40, 20));
            Write("ui/logo.png.wimp", "<Import group=\"ui\"/>");
            Write("models/crate.glb", ModelSubAssetTests.Crate());
            Assert.True(Import().Success);
        }

        public string Root => Path.Combine(_folder.Root, "game");

        public string Cache => Path.Combine(Root, "imported", ".cooked");

        public string Out(string name) => Path.Combine(_folder.Root, "out", name);

        public void Write(string path, byte[] bytes)
        {
            string full = Path.Combine(Root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, bytes);
        }

        public void Write(string path, string text) => Write(path, System.Text.Encoding.UTF8.GetBytes(text));

        public ImportReport Import() => new AssetImporter(_files).Run();

        public PackRequest Request(string name, bool cooked = true, string? cache = null) => new() { Folder = Root, Output = Out(name), Cooked = cooked, TextureCache = cache };

        public WtexFile Packed(string pack, string path)
        {
            using PackSource source = PackSource.Open(Out(pack));
            return WtexFile.Read(source.ReadAllBytes(path), path);
        }

        public void Dispose() => _folder.Dispose();
    }

    private static readonly string[] s_textures =
    [
        "imported/textures/ground.png.wtex", "imported/textures/mask.png.wtex", "imported/ui/logo.png.wtex",
        "imported/models/crate.glb/0.wtex", "imported/models/crate.glb/1.wtex",
    ];

    [Fact]
    public void ACookedPackHoldsTheGpuFormAtThePathOfThePortableOne()
    {
        using var game = new Game();

        PackReport report = GamePacker.Pack(game.Request("cooked.wpak"));

        WtexFile ground = game.Packed("cooked.wpak", "imported/textures/ground.png.wtex");
        Assert.Equal((WtexPayload.Bc7, false, WtexTraits.Srgb), (ground.Info.Payload, ground.Info.IsPortable, ground.Info.Flags));
        Assert.Equal((48 / 4) * (64 / 4) * 16, ground.ReadLevel(0).Length);
        Assert.Equal(WtexPayload.Bc4, game.Packed("cooked.wpak", "imported/textures/mask.png.wtex").Info.Payload);
        WtexFile logo = game.Packed("cooked.wpak", "imported/ui/logo.png.wtex");
        Assert.Equal((WtexPayload.Rgba8, WtexGroup.Ui, false), (logo.Info.Payload, logo.Info.Group, logo.Info.IsPortable));
        Assert.Equal((WtexPayload.Bc7, false), (game.Packed("cooked.wpak", "imported/models/crate.glb/0.wtex").Info.Payload, game.Packed("cooked.wpak", "imported/models/crate.glb/0.wtex").Info.IsPortable));
        Assert.Equal((WtexPayload.Bc5, false), (game.Packed("cooked.wpak", "imported/models/crate.glb/1.wtex").Info.Payload, game.Packed("cooked.wpak", "imported/models/crate.glb/1.wtex").Info.IsPortable));

        Assert.Equal((s_textures.Length, 0), (report.TexturesTranscoded, report.TexturesCached)); // the plain image is not one of them
    }

    [Fact]
    public void ATextureAParticleEffectNamesIsACookedWorldTextureByPathAndByUid()
    {
        using var game = new Game();
        game.Write("fx/spark.png", Image(32, 32));
        game.Write("fx/ember.png", Image(32, 16));
        game.Write("fx/unused.png", Image(16, 16));
        Assert.True(game.Import().Success);
        AssetUid emberUid = ImportSidecar.ReadUid(File.ReadAllText(Path.Combine(game.Root, "fx", "ember.png.wimp")));
        Assert.False(emberUid.IsNone);
        game.Write("fx/sparks.wfx", "<Effect version=\"1\"><Emitter><Render texture=\"res://fx/spark.png\"/></Emitter></Effect>");
        game.Write("fx/embers.wfx", $"<Effect version=\"1\"><Emitter><Render texture=\"{emberUid}\"/></Emitter><Emitter name=\"Missing\"><Render texture=\"res://fx/not-there.png\"/></Emitter></Effect>");

        PackReport report = GamePacker.Pack(game.Request("fx.wpak"));

        // The two textures the effects name are in the GPU's form (BC7 for colour); the image nothing names stays as it was imported, as does the one of a user interface.
        Assert.Equal(WtexPayload.Bc7, game.Packed("fx.wpak", "imported/fx/spark.png.wtex").Info.Payload);
        Assert.Equal(WtexPayload.Bc7, game.Packed("fx.wpak", "imported/fx/ember.png.wtex").Info.Payload);
        Assert.True(game.Packed("fx.wpak", "imported/fx/unused.png.wtex").Info.IsPortable);
        Assert.True(game.Packed("fx.wpak", "imported/ui/plain.png.wtex").Info.IsPortable);
        Assert.Equal(s_textures.Length + 2, report.TexturesTranscoded);

        // An effect that is not packed cooked leaves them as they are.
        GamePacker.Pack(game.Request("plain.wpak", cooked: false));
        using PackSource plain = PackSource.Open(game.Out("plain.wpak"));
        Assert.True(WtexFile.Read(plain.ReadAllBytes("imported/fx/spark.png.wtex")).Info.IsPortable);
    }

    [Fact]
    public void AStandaloneImageThatIsNotToldItIsAWorldTextureStaysPortableAndLoadsWithoutBc()
    {
        using var game = new Game();

        GamePacker.Pack(game.Request("cooked.wpak"));

        // What the interface shows is an image like this one: nothing says it is not, so it is packed as it was imported, and loads as in development, through libktx, where no GPU format exists.
        using PackSource pack = PackSource.Open(game.Out("cooked.wpak"));
        byte[] bytes = pack.ReadAllBytes("imported/ui/plain.png.wtex");
        Assert.Equal(File.ReadAllBytes(Path.Combine(game.Root, "imported", "ui", "plain.png.wtex")), bytes);
        Assert.True(WtexFile.Read(bytes).Info.IsPortable);
        var files = new VirtualFileSystem();
        files.Mount("res://", pack);
        TextureData image = new ContentLoader(files).LoadTexture("res://ui/plain.png", srgb: false, TextureCaps.None);
        Assert.Equal((PixelFormat.R8G8B8A8Srgb, 24, 24), (image.Format, image.Width, image.Height));
    }

    [Fact]
    public void AnImageOfGroupUiIsRgba8AndAModelsTexturesAreGpuForms()
    {
        using var game = new Game();

        GamePacker.Pack(game.Request("cooked.wpak"));

        using PackSource pack = PackSource.Open(game.Out("cooked.wpak"));
        var files = new VirtualFileSystem();
        files.Mount("res://", pack);
        Assert.Equal(PixelFormat.R8G8B8A8Srgb, new ContentLoader(files).LoadTexture("res://ui/logo.png", srgb: false, TextureCaps.None).Format);
        ModelData model = new ContentLoader(files).LoadModel("res://models/crate.glb", new ContentOptions { TextureCaps = s_bc });
        Assert.All(model.Textures, t => Assert.True(t.IsPacked && t.Format is PixelFormat.Bc7SrgbBlock or PixelFormat.Bc5UnormBlock)); // colour as BC7, normal map as BC5
        Assert.Contains(model.Textures, t => t.Format == PixelFormat.Bc5UnormBlock);
        Assert.Equal(2, model.Textures.Count);
    }

    [Fact]
    public void ThePackedTexturesKeepTheirUidAndTheirImportHash()
    {
        using var game = new Game();
        GamePacker.Pack(game.Request("cooked.wpak"));

        foreach (string path in s_textures)
        {
            WtexFile portable = WtexFile.Read(File.ReadAllBytes(Path.Combine(game.Root, path)), path);
            WtexFile cooked = game.Packed("cooked.wpak", path);
            Assert.Equal(path.StartsWith("imported/models/", StringComparison.Ordinal), !portable.Uid.IsNone); // a model's textures are sub-assets with a UID of their own
            Assert.Equal(portable.Uid, cooked.Uid);
            Assert.Equal(portable.ImportHash.ToArray(), cooked.ImportHash.ToArray());
        }
    }

    [Fact]
    public void ACookedTextureLoadsWithoutLibktxToWhatThePortableOneTranscodesTo()
    {
        using var game = new Game();
        GamePacker.Pack(game.Request("cooked.wpak"));

        foreach (string path in new[] { "imported/textures/ground.png.wtex", "imported/models/crate.glb/0.wtex" })
        {
            byte[] portable = File.ReadAllBytes(Path.Combine(game.Root, path));
            using PackSource pack = PackSource.Open(game.Out("cooked.wpak"));
            byte[] cooked = pack.ReadAllBytes(path);

            TextureData fromPortable = TextureLoader.Load(path, portable, TextureLoader.IsSrgb(path, portable), s_bc);
            TextureData fromCooked = TextureLoader.Load(path, cooked, TextureLoader.IsSrgb(path, cooked), s_bc);

            Assert.False(fromPortable.IsPacked);
            Assert.True(fromCooked.IsPacked);
            Assert.Equal(fromPortable.Format, fromCooked.Format);
            Assert.Equal(fromPortable.Mips.Count, fromCooked.Mips.Count);
            for (int level = 0; level < fromPortable.Mips.Count; level++)
            {
                Assert.Equal(fromPortable.Mips[level], fromCooked.Mips[level]); // the same blocks: tolerance none
            }
        }
    }

    [Fact]
    public void APackThatIsNotCookedKeepsThePortableTextures()
    {
        using var game = new Game();

        PackReport report = GamePacker.Pack(game.Request("plain.wpak", cooked: false));

        Assert.True(game.Packed("plain.wpak", "imported/textures/ground.png.wtex").Info.IsPortable);
        Assert.Equal((0, 0), (report.TexturesTranscoded, report.TexturesCached));
        Assert.False(Directory.Exists(game.Cache));
    }

    [Fact]
    public void ATextureOfADevModIsPackedAsItIs()
    {
        using var game = new Game();
        string loose = Path.Combine(game.Root, "dev_mods", "m", "tex.wtex");
        Directory.CreateDirectory(Path.GetDirectoryName(loose)!);
        File.Copy(Path.Combine(game.Root, "imported", "textures", "ground.png.wtex"), loose);

        GamePacker.Pack(game.Request("cooked.wpak"));

        Assert.True(game.Packed("cooked.wpak", "dev_mods/m/tex.wtex").Info.IsPortable);
    }

    [Fact]
    public void ACookedPackIsTheSameBytesEveryTime()
    {
        using var game = new Game();
        GamePacker.Pack(game.Request("a.wpak"));
        Directory.Delete(game.Cache, recursive: true); // a second pack that transcodes again
        PackReport second = GamePacker.Pack(game.Request("b.wpak"));

        Assert.Equal(s_textures.Length, second.TexturesTranscoded);
        AssertSamePack(game.Out("a.wpak"), game.Out("b.wpak"));
    }

    /// <summary>The two packs hold the same files with the same bytes (the pack file itself has an id of its own).</summary>
    private static void AssertSamePack(string a, string b)
    {
        using PackSource first = PackSource.Open(a);
        using PackSource second = PackSource.Open(b);
        var one = new VirtualFileSystem();
        one.Mount("res://", first);
        var two = new VirtualFileSystem();
        two.Mount("res://", second);
        string[] paths = [.. one.EnumerateFiles("res://", recursive: true)];
        Assert.Equal(paths, two.EnumerateFiles("res://", recursive: true).ToArray());
        Assert.All(paths, p => Assert.True(one.ReadAllBytes(p).AsSpan().SequenceEqual(two.ReadAllBytes(p)), p));
    }

    // ---- The cache -------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void ASecondPackTranscodesNothingAndMakesTheSamePack()
    {
        using var game = new Game();
        PackReport first = GamePacker.Pack(game.Request("a.wpak"));
        string[] cached = [.. Directory.EnumerateFiles(game.Cache, "*.wtex").Select(Path.GetFileName).Order(StringComparer.Ordinal)!];

        PackReport second = GamePacker.Pack(game.Request("b.wpak"));

        Assert.Equal(s_textures.Length, first.TexturesTranscoded);
        Assert.Equal((0, s_textures.Length), (second.TexturesTranscoded, second.TexturesCached));
        Assert.Equal(s_textures.Length, cached.Length);
        Assert.All(cached, name => Assert.Matches("^[0-9a-f]{32}\\.wtex$", name!));
        AssertSamePack(game.Out("a.wpak"), game.Out("b.wpak"));
        Assert.Equal(cached, Directory.EnumerateFiles(game.Cache, "*.wtex").Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void TheCacheIsNotPackedAndNeitherIsAnythingThatStartsWithADot()
    {
        using var game = new Game();
        GamePacker.Pack(game.Request("a.wpak"));

        using PackSource pack = PackSource.Open(game.Out("a.wpak"));
        var files = new VirtualFileSystem();
        files.Mount("res://", pack);
        Assert.DoesNotContain(files.EnumerateFiles("res://", recursive: true), p => p.Contains("/.cooked", StringComparison.Ordinal));
        Assert.DoesNotContain(GamePacker.PathsOf(game.Request("x.wpak")), p => p.Contains(".cooked", StringComparison.Ordinal));
    }

    [Fact]
    public void ATextureThatChangedIsTranscodedAgainAndTheOthersAreNot()
    {
        using var game = new Game();
        GamePacker.Pack(game.Request("a.wpak"));
        game.Write("textures/ground.png", Image(32, 16)); // imported again: a texture of other bytes

        Assert.Equal(["textures/ground.png"], game.Import().Imported);
        PackReport report = GamePacker.Pack(game.Request("b.wpak"));

        Assert.Equal((1, s_textures.Length - 1), (report.TexturesTranscoded, report.TexturesCached));
        Assert.Equal((32 / 4) * (16 / 4) * 16, game.Packed("b.wpak", "imported/textures/ground.png.wtex").ReadLevel(0).Length);
    }

    [Fact]
    public void ADamagedOrForeignCacheFileIsMadeAgain()
    {
        using var game = new Game();
        GamePacker.Pack(game.Request("a.wpak"));
        string[] files = [.. Directory.EnumerateFiles(game.Cache, "*.wtex").Order(StringComparer.Ordinal)];
        File.WriteAllBytes(files[0], [1, 2, 3]);                       // not a texture
        byte[] flipped = File.ReadAllBytes(files[1]);
        flipped[^7] ^= 0x55;                                           // a level that fails its checksum
        File.WriteAllBytes(files[1], flipped);
        File.Copy(files[3], files[2], overwrite: true);                // another texture under this name

        PackReport report = GamePacker.Pack(game.Request("b.wpak"));

        Assert.Equal(3, report.TexturesTranscoded);
        AssertSamePack(game.Out("a.wpak"), game.Out("b.wpak"));
        Assert.Equal(0, GamePacker.Pack(game.Request("c.wpak")).TexturesTranscoded); // and the cache is whole again
    }

    [Fact]
    public void ACacheThatCannotBeWrittenIsNotAnError()
    {
        using var game = new Game();
        File.WriteAllText(game.Cache, "a file where the folder would be"); // creating the folder fails

        PackReport report = GamePacker.Pack(game.Request("a.wpak"));

        Assert.Equal(s_textures.Length, report.TexturesTranscoded);
        Assert.Equal(WtexPayload.Bc7, game.Packed("a.wpak", "imported/textures/ground.png.wtex").Info.Payload);
    }

    [Fact]
    public void TheCacheMayBeAnotherFolder()
    {
        using var game = new Game();
        string elsewhere = Path.Combine(Path.GetDirectoryName(game.Root)!, "elsewhere-cache");

        PackReport report = GamePacker.Pack(game.Request("a.wpak", cache: elsewhere));

        Assert.Equal(s_textures.Length, Directory.EnumerateFiles(elsewhere, "*.wtex").Count());
        Assert.False(Directory.Exists(game.Cache));
        Assert.Equal(s_textures.Length, report.TexturesTranscoded);
    }

    [Fact]
    public void APatchPackOfAnUnchangedCookedGameHoldsNothing()
    {
        using var game = new Game();
        GamePacker.Pack(game.Request("base.wpak"));

        PackRequest patch = game.Request("patch.wpak") with { Bases = [game.Out("base.wpak")] };
        PackReport report = GamePacker.Pack(patch);

        Assert.Equal((0, 0), (report.Added, report.Removed));
        Assert.True(report.Unchanged > 0);
    }

    [Fact]
    public void AGameWhoseTextureIsDamagedCannotBeCooked()
    {
        using var game = new Game();
        string path = Path.Combine(game.Root, "imported", "textures", "ground.png.wtex");
        File.WriteAllBytes(path, File.ReadAllBytes(path)[..200]);

        Assert.Contains("ground.png.wtex", Assert.Throws<ContentException>(() => GamePacker.Pack(game.Request("a.wpak"))).Message, StringComparison.Ordinal);
    }

    // ---- What the cache trusts ---------------------------------------------------------------------------------------------------------

    [Fact]
    public void TheCacheFolderIgnoresItself()
    {
        using var game = new Game();

        GamePacker.Pack(game.Request("a.wpak"));

        Assert.Equal("*\n", File.ReadAllText(Path.Combine(game.Cache, ".gitignore")));
    }

    [Fact]
    public void ARelativeCacheIsRelativeToTheGameFolder()
    {
        using var game = new Game();

        GamePacker.Pack(game.Request("a.wpak", cache: "my-cache"));

        Assert.Equal(s_textures.Length, Directory.EnumerateFiles(Path.Combine(game.Root, "my-cache"), "*.wtex").Count());
    }

    [Fact]
    public void ACacheFileThatIsTheSameTextureInAnotherFormIsMadeAgain()
    {
        using var game = new Game();
        GamePacker.Pack(game.Request("a.wpak"));
        string path = Path.Combine(game.Root, "imported", "textures", "ground.png.wtex");
        byte[] portable = File.ReadAllBytes(path);
        string cached = Path.Combine(game.Cache, TextureCooker.CacheName(portable, TextureProfile.Desktop));
        WtexFile real = WtexFile.Read(File.ReadAllBytes(cached));
        // The same name, shape, UID and import hash, and a payload that is not the one the profile gives: BC4 where BC7 is due.
        WtexInfo other = real.Info with { Payload = WtexPayload.Bc4, Flags = WtexTraits.None };
        File.WriteAllBytes(cached, WtexFile.Write(other, Enumerable.Range(0, other.MipCount).Select(l => (ReadOnlyMemory<byte>)new byte[other.LevelSize(l)]).ToArray(), new WtexWriteOptions { Uid = real.Uid, ImportHash = real.ImportHash, ZstdLevel = 0 }));

        PackReport report = GamePacker.Pack(game.Request("b.wpak"));

        Assert.Equal(1, report.TexturesTranscoded);
        Assert.Equal(WtexPayload.Bc7, game.Packed("b.wpak", "imported/textures/ground.png.wtex").Info.Payload);
    }

    [Fact]
    public void ThePackedTexturesAreTheFilesOfTheCache()
    {
        using var game = new Game();
        GamePacker.Pack(game.Request("a.wpak"));

        string cached = Path.Combine(game.Cache, TextureCooker.CacheName(File.ReadAllBytes(Path.Combine(game.Root, "imported", "textures", "ground.png.wtex")), TextureProfile.Desktop));
        using PackSource pack = PackSource.Open(game.Out("a.wpak"));
        Assert.Equal(File.ReadAllBytes(cached), pack.ReadAllBytes("imported/textures/ground.png.wtex"));
    }

    [Fact]
    public void ATextureThatIsNotTwoDimensionalIsPackedAsItIsNotAnError()
    {
        using var game = new Game();
        var cube = new WtexInfo { Width = 8, Height = 8, Faces = 6, MipCount = 1, Payload = WtexPayload.Rgba8, Flags = WtexTraits.Cube | WtexTraits.Portable };
        byte[] bytes = WtexFile.Write(cube, [new byte[cube.LevelSize(0)]]);
        File.WriteAllBytes(Path.Combine(game.Root, "imported", "textures", "ground.png.wtex"), bytes); // a world texture by its settings

        PackReport report = GamePacker.Pack(game.Request("a.wpak"));

        Assert.Equal(bytes, ReadPacked(game, "a.wpak", "imported/textures/ground.png.wtex"));
        Assert.Equal(s_textures.Length - 1, report.TexturesTranscoded);
    }

    private static byte[] ReadPacked(Game game, string pack, string path)
    {
        using PackSource source = PackSource.Open(game.Out(pack));
        return source.ReadAllBytes(path);
    }
}
