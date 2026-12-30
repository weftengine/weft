using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Content.Packages;
using Weft.Content.Packs;
using Weft.Content.Xml;
using Weft.Core.Assets;
using Xunit;

namespace Weft.Content.Tests;

/// <summary><see cref="GamePacker"/>: what a pack of a game folder holds, plain and cooked, and the patch packs over it.</summary>
public class GamePackerTests
{
    /// <summary>Takes <c>.dat</c> files and makes their text in capitals; no native library involved, so these tests are about packs and nothing else.</summary>
    private sealed class DatImporter : IAssetImporter
    {
        public string Name => "dat";

        public IReadOnlyList<string> Extensions { get; } = [".dat"];

        public string Fingerprint => "1";

        public ImportResult? Import(ImportContext context) => new(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(context.Bytes).ToUpperInvariant()), ".up");
    }

    private sealed class PngImporter : IAssetImporter
    {
        public string Name => "png";

        public IReadOnlyList<string> Extensions { get; } = [".png"];

        public string Fingerprint => "1";

        public ImportResult? Import(ImportContext context) => new(context.Bytes, ".tex");
    }

    private const string Scene = "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<!-- kept in the source, not in the pack -->\n<Scene version=\"1\">\n  <Entity id=\"1\" name=\"ground\">\n    <Transform Position=\"0 -0.5 0\"/>\n    <Entity id=\"2\"/>\n  </Entity>\n</Scene>\n";

    private sealed class Game : IDisposable
    {
        private readonly TempFolder _folder = new();

        public Game()
        {
            Files = new VirtualFileSystem();
            Files.Mount("res://", new DirectorySource(Root, writable: true));
        }

        public VirtualFileSystem Files { get; }

        public string Root => Path.Combine(_folder.Root, "game");

        public string Out(string name) => Path.Combine(_folder.Root, "out", name);

        public void Write(string path, string text)
        {
            string full = Path.Combine(Root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text);
        }

        public ImportReport Import() => new AssetImporter(Files, [new DatImporter()]).Run();

        /// <summary>A game with a model-like asset, a scene, a script and a dot-folder.</summary>
        public void Populate()
        {
            Write("models/a.dat", "one");
            Write("scenes/start.wscn", Scene);
            Write("packages/core/main.luau", "print('hi')");
            Write(".git/config", "left out");
        }

        public PackRequest Request(string name = "game.wpak", bool cooked = false) => new() { Folder = Root, Output = Out(name), Cooked = cooked };

        public void Dispose() => _folder.Dispose();
    }

    private static VirtualFileSystem Mount(PackSource pack)
    {
        var files = new VirtualFileSystem();
        files.Mount("res://", pack);
        return files;
    }

    private static List<string> Listed(PackSource pack) => [.. Mount(pack).EnumerateFiles("res://", recursive: true).Select(p => p["res://".Length..])];

    [Fact]
    public void APlainPackHoldsEveryFile()
    {
        using var game = new Game();
        game.Populate();
        game.Import();

        PackReport report = GamePacker.Pack(game.Request());

        Assert.Equal(game.Out("game.wpak"), Assert.Single(report.Parts));
        Assert.Equal(0, report.CookedDocuments);
        Assert.Equal((report.Added, 0, 0), (Listed(PackSource.Open(report.Parts[0])).Count, report.Unchanged, report.Removed));
        using var pack = PackSource.Open(report.Parts[0]);
        List<string> paths = Listed(pack);
        Assert.Contains("models/a.dat", paths);
        Assert.Contains("models/a.dat.wimp", paths);
        Assert.Contains("imported/index.xml", paths);
        Assert.DoesNotContain(paths, p => p.StartsWith(".git", StringComparison.Ordinal)); // names that start with a dot are left out
        Assert.Equal(paths, GamePacker.PathsOf(game.Request()));
        Assert.Equal(File.ReadAllText(Path.Combine(game.Root, "scenes", "start.wscn")), Encoding.UTF8.GetString(Mount(pack).ReadAllBytes("res://scenes/start.wscn"))); // plain: the text as it is
        Assert.True(report.PackedBytes > 0 && report.RawBytes > 0);
    }

    [Fact]
    public void ACookedPackDropsSourcesAndKeepsArtifacts()
    {
        using var game = new Game();
        game.Populate();
        game.Import();
        ImportEntry entry = Assert.Single(AssetImporter.LoadIndex(game.Files));

        PackReport report = GamePacker.Pack(game.Request(cooked: true));

        using var pack = PackSource.Open(report.Parts[0]);
        List<string> paths = Listed(pack);
        Assert.DoesNotContain("models/a.dat", paths);
        Assert.DoesNotContain("models/a.dat.wimp", paths);
        Assert.Contains(entry.Artifact, paths);
        Assert.Contains("imported/index.xml", paths);
        Assert.Contains("packages/core/main.luau", paths);
        Assert.Equal(paths, GamePacker.PathsOf(game.Request(cooked: true)));
        Assert.Equal("ONE", Encoding.UTF8.GetString(Mount(pack).ReadAllBytes("res://" + entry.Artifact)));
    }

    [Fact]
    public void ATerrainTravelsWithItsMapsAndTheDocumentIsCookedLikeAnyOther()
    {
        using var game = new Game();
        game.Populate();
        string[] maps = ["levels/hill.heights.png", "levels/hill.splat.png", "levels/hill.holes.png"];
        game.Write("levels/hill.wter", Weft.Content.Terrain.TerrainAsset.Starter(Weft.Core.Assets.AssetUid.New(), "hill").ToXml());
        foreach (string map in maps)
        {
            game.Write(map, "pixels of " + map);
        }

        game.Import();

        PackReport plain = GamePacker.Pack(game.Request());
        PackReport cooked = GamePacker.Pack(game.Request("cooked.wpak", cooked: true));

        using var plainPack = PackSource.Open(plain.Parts[0]);
        using var cookedPack = PackSource.Open(cooked.Parts[0]);
        foreach (string map in maps)
        {
            Assert.Equal("pixels of " + map, Mount(plainPack).ReadAllText("res://" + map));
            Assert.Equal("pixels of " + map, Mount(cookedPack).ReadAllText("res://" + map));   // no importer took it, so no artifact replaced it
        }

        Assert.StartsWith("<Terrain", Mount(plainPack).ReadAllText("res://levels/hill.wter"), StringComparison.Ordinal);
        Assert.True(XmlBinary.IsBinary(Mount(cookedPack).ReadAllBytes("res://levels/hill.wter")));
        Assert.Equal(["res://levels/hill.heights.png"], Weft.Content.Terrain.TerrainAsset.Parse(Mount(cookedPack).ReadAllBytes("res://levels/hill.wter"), "hill.wter").MapPaths("res://levels/hill.wter"));
    }

    [Fact]
    public void ACookedPackKeepsTheMapsATerrainNamesWhateverTheyAreCalled()
    {
        using var game = new Game();
        game.Populate();
        // A terrain that was renamed: its document names the map it was made with. And one whose map is in another folder.
        game.Write("levels/hills.wter", Weft.Content.Terrain.TerrainAsset.Starter(Weft.Core.Assets.AssetUid.New(), "New Terrain").ToXml());
        game.Write("levels/far.wter", Weft.Content.Terrain.TerrainAsset.Starter(Weft.Core.Assets.AssetUid.New(), "../maps/far").ToXml());
        string[] maps = ["levels/New Terrain.heights.png", "maps/far.heights.png"];
        foreach (string map in maps)
        {
            game.Write(map, "pixels of " + map);
        }

        ImportReport import = new AssetImporter(game.Files, [new DatImporter(), new PngImporter()]).Run();
        Assert.DoesNotContain("levels/New Terrain.heights.png", import.Imported);
        PackReport cooked = GamePacker.Pack(game.Request(cooked: true));

        using var pack = PackSource.Open(cooked.Parts[0]);
        Assert.All(maps, map => Assert.Equal("pixels of " + map, Mount(pack).ReadAllText("res://" + map)));
    }

    [Fact]
    public void ACookedPackHoldsAuthoredDocumentsAsBinaryAtTheirPaths()
    {
        using var game = new Game();
        game.Populate();
        game.Write("dev_mods/tool/scenes/mine.wscn", Scene);
        game.Write("notes.xml", "<Notes/>");
        game.Import();

        PackReport report = GamePacker.Pack(game.Request(cooked: true));

        using var pack = PackSource.Open(report.Parts[0]);
        VirtualFileSystem files = Mount(pack);
        Assert.True(XmlBinary.IsBinary(files.ReadAllBytes("res://scenes/start.wscn")));
        Assert.True(XmlBinary.IsBinary(files.ReadAllBytes("res://imported/assets.xml")));
        Assert.Equal(2, report.CookedDocuments);
        Assert.Equal(File.ReadAllText(Path.Combine(game.Root, "dev_mods", "tool", "scenes", "mine.wscn")), Encoding.UTF8.GetString(files.ReadAllBytes("res://dev_mods/tool/scenes/mine.wscn"))); // dev mods are never cooked
        Assert.Equal("<Notes/>", files.ReadAllText("res://notes.xml")); // other XML is left as it is
        Assert.StartsWith("<Imports", files.ReadAllText("res://imported/index.xml"), StringComparison.Ordinal); // the index stays text
    }

    [Fact]
    public void ACookedPackHoldsTheDefinitionsOfBasePackagesAsBinaryAndLeavesTheRestAsText()
    {
        using var game = new Game();
        game.Populate();
        game.Write("packages/core/mod.wmod", "<Mod id=\"core\" version=\"1.0.0\"><Script path=\"main.luau\"/><Content path=\"data\"/><Content path=\"more/\"/><Schema path=\"schemas\"/></Mod>");
        game.Write("packages/core/data/crates.xml", "<Crates>\n  <Crate id=\"a\"/>\n</Crates>");
        game.Write("packages/core/data/deep/barrel.xml", "<Barrel id=\"b\"/>");
        game.Write("packages/core/more/chest.xml", "<Chest id=\"c\"/>");
        game.Write("packages/core/data/readme.txt", "not XML");
        game.Write("packages/core/schemas/crate.xsd", "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\"/>");
        game.Write("packages/core/other/loose.xml", "<Loose/>"); // not in a content folder
        game.Write("packages/broken/mod.wmod", "<Mod>"); // a manifest that does not read: its package is packed as it is
        game.Write("packages/broken/data/crate.xml", "<Crate id=\"x\"/>");
        game.Write("dev_mods/mine/mod.wmod", "<Mod id=\"mine\" version=\"1.0.0\"><Content path=\"data\"/></Mod>");
        game.Write("dev_mods/mine/data/crate.xml", "<Crate id=\"m\"/>");
        game.Import();

        PackReport report = GamePacker.Pack(game.Request(cooked: true));

        using var pack = PackSource.Open(report.Parts[0]);
        VirtualFileSystem files = Mount(pack);
        foreach (string cooked in new[] { "packages/core/data/crates.xml", "packages/core/data/deep/barrel.xml", "packages/core/more/chest.xml" })
        {
            Assert.True(XmlBinary.IsBinary(files.ReadAllBytes("res://" + cooked)), cooked);
        }

        foreach (string text in new[] { "packages/core/mod.wmod", "packages/core/data/readme.txt", "packages/core/schemas/crate.xsd", "packages/core/other/loose.xml", "packages/broken/mod.wmod", "packages/broken/data/crate.xml", "dev_mods/mine/mod.wmod", "dev_mods/mine/data/crate.xml" })
        {
            Assert.Equal(File.ReadAllText(Path.Combine(game.Root, text)), Encoding.UTF8.GetString(files.ReadAllBytes("res://" + text)));
        }

        Assert.Equal(5, report.CookedDocuments); // the scene, the UID list and the three definition files
        XmlNode crates = XmlFile.Read(files, "res://packages/core/data/crates.xml");
        Assert.Equal(("Crates", "a", 2), (crates.Name, crates.Children[0].Attribute("id"), crates.Children[0].Line)); // as the text reads, with its lines

        // The base package's definitions load from the pack as they do from the folder.
        using var packages = PackageSet.Load(files, new PackageOptions { UserModsPath = "user://none", DevModsPath = "res://none" });
        DefDatabase defs = packages.LoadDefs();
        Assert.Equal(["a", "b", "c"], defs.All.Select(d => d.Id).Order());
        Assert.False(defs.HasErrors);
    }

    [Fact]
    public void ACookedDocumentReadsBackEqualToItsSource()
    {
        using var game = new Game();
        game.Populate();
        game.Import(); // gives the scene a uid
        string source = File.ReadAllText(Path.Combine(game.Root, "scenes", "start.wscn"));

        PackReport report = GamePacker.Pack(game.Request(cooked: true));

        using var pack = PackSource.Open(report.Parts[0]);
        XmlNode cooked = XmlFile.Read(Mount(pack), "res://scenes/start.wscn");
        XmlNode text = XmlNode.Parse(source);
        Assert.Equal(text.ToXml(), cooked.ToXml());
        AssertSame(text, cooked);
        Assert.NotEqual(AssetUid.None, AuthoredAssets.ReadUid(Mount(pack).ReadAllBytes("res://scenes/start.wscn"))); // the uid is still in the root
    }

    private static void AssertSame(XmlNode expected, XmlNode actual)
    {
        Assert.Equal(expected.Name, actual.Name);
        Assert.Equal(expected.Line, actual.Line);
        Assert.Equal(expected.Text, actual.Text);
        Assert.Equal(expected.Attributes, actual.Attributes);
        Assert.Equal(expected.Children.Count, actual.Children.Count);
        for (int i = 0; i < expected.Children.Count; i++)
        {
            AssertSame(expected.Children[i], actual.Children[i]);
        }
    }

    [Fact]
    public void ACookedPackKeepsTheUidsOfDroppedSidecars()
    {
        using var game = new Game();
        game.Populate();
        game.Import();
        AssetUid assetUid = ImportSidecar.ReadUid(File.ReadAllText(Path.Combine(game.Root, "models", "a.dat.wimp")));
        AssetUid sceneUid = AuthoredAssets.ReadUid(File.ReadAllBytes(Path.Combine(game.Root, "scenes", "start.wscn")));
        Assert.False(assetUid.IsNone || sceneUid.IsNone);

        PackReport report = GamePacker.Pack(game.Request(cooked: true));

        using var pack = PackSource.Open(report.Parts[0]);
        VirtualFileSystem files = Mount(pack);
        Assert.False(files.FileExists("res://models/a.dat.wimp"));
        var database = new AssetDatabase(files);
        Assert.Equal("res://models/a.dat", database.PathOf(assetUid)); // from the cooked list: the sidecar and the source are not there
        Assert.Equal("res://scenes/start.wscn", database.PathOf(sceneUid));
        Assert.Equal("res://models/a.dat", database.ResolvePath(assetUid.ToString()));

        // Both ways, and still after a UID that nothing has made the database look at every file.
        Assert.Equal(assetUid, database.UidOf("res://models/a.dat"));
        Assert.Equal(new AssetRef("res://models/a.dat", assetUid), new AssetDatabase(files).RefOf("res://models/a.dat"));
        Assert.True(database.UidOf("res://models/never.dat").IsNone);
        Assert.Null(database.PathOf(new AssetUid(0x1234)));
        Assert.Equal("res://models/a.dat", database.PathOf(assetUid));
        Assert.Equal("res://scenes/start.wscn", database.PathOf(sceneUid));
        Assert.Equal("res://models/a.dat", database.Resolve(new AssetRef("res://models/old.dat", assetUid))); // an old save after an update moved it
        Assert.Empty(database.Duplicates);
    }

    [Fact]
    public void ACookedPackKnowsTheImportedAssetsOfItsPackagesByTheirModAddress()
    {
        using var game = new Game();
        game.Populate();
        game.Write("packages/core/b.dat", "two");
        game.Import();
        AssetUid uid = ImportSidecar.ReadUid(File.ReadAllText(Path.Combine(game.Root, "packages", "core", "b.dat.wimp")));
        PackReport report = GamePacker.Pack(game.Request(cooked: true));

        using var pack = PackSource.Open(report.Parts[0]);
        VirtualFileSystem files = Mount(pack);
        files.Mount("mod://core", new VfsSubtreeSource(files, "res://packages/core"));
        var database = new AssetDatabase(files);
        database.Roots.Add("mod://core/");
        Assert.Equal(uid, database.UidOf("mod://core/b.dat"));
        Assert.Equal("mod://core/b.dat", database.PathOf(uid));
        Assert.Null(database.PathOf(new AssetUid(0x1234)));
        Assert.Equal("mod://core/b.dat", database.PathOf(uid));
        Assert.Empty(database.Duplicates);
        Assert.Equal("mod://core/b.dat", database.Resolve(AssetRef.FromPath("mod://core/b.dat"))); // a reference that has no UID
        Assert.Null(database.Resolve(AssetRef.FromPath("mod://core/never.dat")));
        Assert.StartsWith("res://imported/packages/core/b.dat.", new ContentLoader(files).ArtifactPathFor("mod://core/b.dat"));
    }

    [Fact]
    public void ACookedPackResolvesAPathOnlyReferenceToAnImportedAssetWhoseSourceIsNotThere()
    {
        using var game = new Game();
        game.Populate();
        game.Import();
        PackReport report = GamePacker.Pack(game.Request(cooked: true));

        using var pack = PackSource.Open(report.Parts[0]);
        VirtualFileSystem files = Mount(pack);
        Assert.False(files.FileExists("res://models/a.dat")); // the source stayed out of the pack
        var database = new AssetDatabase(files);
        Assert.Equal("res://models/a.dat", database.Resolve(AssetRef.FromPath("res://models/a.dat")));
        Assert.Null(database.Resolve(AssetRef.FromPath("res://models/never.dat"))); // only what the index names
        Assert.Null(database.Resolve(AssetRef.FromPath("res://models/a.dat.up")));

        // The folder before cooking is not a cooked root: a source that is gone there is gone.
        File.Delete(Path.Combine(game.Root, "models", "a.dat"));
        Assert.Null(new AssetDatabase(game.Files).Resolve(AssetRef.FromPath("res://models/a.dat")));
    }

    [Fact]
    public void ExcludedPrefixesAreLeftOut()
    {
        using var game = new Game();
        game.Populate();
        game.Write("dev_mods/tool/mod.wmod", "<Mod/>");
        game.Write("dev_modsx/keep.txt", "kept: the prefix needs its slash to stop at the folder");
        game.Write("data/old.wpak", "x");
        game.Write("game.wgam", "<Game/>");
        game.Import();
        PackRequest request = game.Request() with { Exclude = ["dev_mods/", "data\\", "game.wgam"] };

        PackReport report = GamePacker.Pack(request);

        using var pack = PackSource.Open(report.Parts[0]);
        List<string> paths = Listed(pack);
        Assert.DoesNotContain(paths, p => p.StartsWith("dev_mods/", StringComparison.Ordinal) || p.StartsWith("data/", StringComparison.Ordinal) || p == "game.wgam");
        Assert.Contains("dev_modsx/keep.txt", paths);
        Assert.Equal(paths, GamePacker.PathsOf(request));
        Assert.Throws<ArgumentException>(() => GamePacker.PathsOf(game.Request() with { Exclude = [""] }));
    }

    [Fact]
    public void CookedWithoutAnImportIsAContentError()
    {
        using var game = new Game();
        game.Populate();

        ContentException error = Assert.Throws<ContentException>(() => GamePacker.Pack(game.Request(cooked: true)));
        Assert.Contains("nothing imported", error.Message, StringComparison.Ordinal);
        Assert.Throws<ContentException>(() => GamePacker.PathsOf(game.Request(cooked: true)));
        Assert.False(File.Exists(game.Out("game.wpak")));
        Assert.Throws<ContentException>(() => GamePacker.Pack(game.Request() with { Folder = Path.Combine(game.Root, "nope") }));
    }

    [Fact]
    public void NothingToCookIsNotAnErrorWhenAsked()
    {
        using var game = new Game();
        game.Write("packages/core/main.luau", "print('hi')");
        game.Write("scenes/start.wscn", Scene);
        PackRequest request = game.Request(cooked: true) with { AllowNothingImported = true };

        PackReport report = GamePacker.Pack(request);

        using var pack = PackSource.Open(report.Parts[0]);
        Assert.Equal(["packages/core/main.luau", "scenes/start.wscn"], Listed(pack));
        Assert.True(XmlBinary.IsBinary(Mount(pack).ReadAllBytes("res://scenes/start.wscn"))); // the scene is cooked all the same
        Assert.Equal(1, report.CookedDocuments);
        Assert.Equal(["packages/core/main.luau", "scenes/start.wscn"], GamePacker.PathsOf(request));
    }

    [Fact]
    public void ADocumentThatDoesNotParseIsAContentError()
    {
        using var game = new Game();
        game.Populate();
        game.Import();
        game.Write("scenes/broken.wscn", "<Scene version=\"1\"><Entity id=\"1\">");

        ContentException error = Assert.ThrowsAny<ContentException>(() => GamePacker.Pack(game.Request(cooked: true)));
        Assert.Contains("broken.wscn", error.Message, StringComparison.Ordinal);
        Assert.Equal(["imported/assets.xml", "imported/index.xml"], GamePacker.PathsOf(game.Request(cooked: true)).Where(p => p.StartsWith("imported/", StringComparison.Ordinal) && !p.EndsWith(".up", StringComparison.Ordinal)).ToArray()); // PathsOf does not read documents
        Assert.Contains("scenes/broken.wscn", GamePacker.PathsOf(game.Request(cooked: true)));
    }

    [Fact]
    public void APathThatCannotBeInAPackIsAContentErrorNamingIt()
    {
        // Every character a pack path refuses is one that Windows refuses in a file name too, so a file with such a name can only exist on another OS.
        Assert.SkipWhen(OperatingSystem.IsWindows(), "a file with a name the pack refuses cannot be made on Windows: that file system refuses it first");
        using var game = new Game();
        game.Write("good.txt", "x");
        game.Write("bad|name.txt", "x");

        ContentException error = Assert.Throws<ContentException>(() => GamePacker.Pack(game.Request()));
        Assert.Contains("bad|name.txt", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void APatchPackOverACookedBaseHoldsOnlyChanges()
    {
        using var game = new Game();
        game.Populate();
        game.Write("old.txt", "to be removed");
        game.Import();
        PackReport first = GamePacker.Pack(game.Request("game.wpak", cooked: true));

        // Nothing changed: the cooked documents are the same bytes, so the patch is empty.
        PackReport same = GamePacker.Pack(game.Request("same.wpak", cooked: true) with { Bases = [first.Parts[0]] });
        Assert.Equal((0, first.Added, 0, 0), (same.Added, same.Unchanged, same.Removed, same.CookedDocuments));

        game.Write("scenes/start.wscn", Scene.Replace("ground", "floor", StringComparison.Ordinal));
        File.Delete(Path.Combine(game.Root, "old.txt"));
        game.Import(); // the changed scene keeps no uid of its own, so it gets a new one
        PackReport patch = GamePacker.Pack(game.Request("patch.wpak", cooked: true) with { Bases = [first.Parts[0]] });

        Assert.Equal((1, 1), (patch.Removed, patch.CookedDocuments)); // the scene (it keeps its uid: the list remembered it)
        using var pack = PackSource.Open(patch.Parts[0]);
        Assert.Equal(["scenes/start.wscn"], Listed(pack).Where(p => p != "old.txt"));
        Assert.Equal(FileKind.Removed, ((IFileSource)pack).Kind("old.txt"));
        Assert.True(XmlBinary.IsBinary(Mount(pack).ReadAllBytes("res://scenes/start.wscn")));
    }

    [Fact]
    public void PackingTwiceMakesTheSameBytesAndAnEncryptedPackReadsBack()
    {
        using var game = new Game();
        game.Populate();
        game.Import();

        PackReport a = GamePacker.Pack(game.Request("a.wpak", cooked: true));
        PackReport b = GamePacker.Pack(game.Request("b.wpak", cooked: true));
        using (PackSource packA = PackSource.Open(a.Parts[0]))
        using (PackSource packB = PackSource.Open(b.Parts[0])) // deterministic: cooking adds nothing random
        {
            List<string> paths = Listed(packA);
            Assert.Equal(paths, Listed(packB));
            foreach (string path in paths)
            {
                Assert.Equal(Mount(packA).ReadAllBytes("res://" + path), Mount(packB).ReadAllBytes("res://" + path));
            }
        }


        PackKey key = PackKey.Parse("000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f");
        PackReport sealedPack = GamePacker.Pack(game.Request("sealed.wpak", cooked: true) with { Key = key, CompressionLevel = 3, SplitBytes = 1024 });
        using var pack = PackSource.Open(sealedPack.Parts[0], key);
        Assert.True(pack.IsEncrypted);
        Assert.True(XmlBinary.IsBinary(Mount(pack).ReadAllBytes("res://scenes/start.wscn")));
        Assert.True(sealedPack.Parts.Count > 1);
    }

    [Fact]
    public void UiPagesAndJavaScriptStayTextInPlainAndCookedPacks()
    {
        using var game = new Game();
        game.Populate();
        game.Write("ui/page.html", "<!DOCTYPE html><script src=\"app.js\"></script>");
        game.Write("ui/style.css", "body { color: white; }");
        game.Write("ui/app.js", "game.post('ready', 1);");
        game.Import();

        foreach (bool cooked in new[] { false, true })
        {
            PackReport report = GamePacker.Pack(game.Request(cooked ? "cooked.wpak" : "plain.wpak", cooked: cooked));
            using var pack = PackSource.Open(report.Parts[0]);
            VirtualFileSystem files = Mount(pack);
            Assert.Equal("game.post('ready', 1);", files.ReadAllText("res://ui/app.js"));
            Assert.Equal("body { color: white; }", files.ReadAllText("res://ui/style.css"));
            Assert.Equal("<!DOCTYPE html><script src=\"app.js\"></script>", files.ReadAllText("res://ui/page.html"));
        }
    }
}
