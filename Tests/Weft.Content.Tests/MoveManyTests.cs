using System;
using System.IO;
using System.Linq;
using System.Text;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Xunit;

namespace Weft.Content.Tests;

/// <summary><see cref="AssetDatabase.MoveMany"/>: several assets in one search, with the result of the same moves made one after the other.</summary>
public sealed class MoveManyTests
{
    private sealed class Game : IDisposable
    {
        private readonly TempFolder _folder = new();

        public Game()
        {
            Files = new VirtualFileSystem();
            Files.Mount("res://", new DirectorySource(_folder.Root, writable: true));
            Assets = new AssetDatabase(Files);
        }

        public VirtualFileSystem Files { get; }

        public AssetDatabase Assets { get; }

        public string Root => _folder.Root;

        public void Write(string path, string text) => _folder.Write(path, text);

        public string Read(string path) => Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(_folder.Root, path)));

        public bool Has(string path) => File.Exists(Path.Combine(_folder.Root, path));

        public void Dispose() => _folder.Dispose();

        public void Fill()
        {
            Write("models/a.dat", "a");
            Write("models/a.dat.wimp", "<Import uid=\"uid://0000000000aaa\"/>");
            Write("models/b.dat", "b");
            Write("models/b.dat.wimp", "<Import uid=\"uid://0000000000bbb\"/>");
            Write("scenes/s.wscn",
                "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<Scene version=\"1\" uid=\"uid://0000000000fff\">\n"
                + "  <Entity name=\"x\"><ModelRenderer Model=\"res://models/a.dat|uid://0000000000aaa\"/></Entity>\n"
                + "  <Entity name=\"y\"><ModelRenderer Model=\"res://models/b.dat\"/></Entity>\n"
                + "  <Entity name=\"z\"><ModelRenderer Model=\"uid://0000000000bbb\"/></Entity>\n</Scene>\n");
            Write("scripts/m.luau", "local a = 'res://models/a.dat'\nlocal b = 'res://models/b.dat'\n");
        }
    }

    [Fact]
    public void ManyMovesGiveTheTextOfTheSameMovesOneAfterTheOther()
    {
        using var together = new Game();
        using var oneByOne = new Game();
        together.Fill();
        oneByOne.Fill();

        MoveBatchReport preview = together.Assets.MoveMany([("res://models/a.dat", "res://props/a2.dat"), ("res://models/b.dat", "res://props/b2.dat")], dryRun: true);
        Assert.False(preview.Applied);
        Assert.Equal(2, preview.References.Changes.Count);
        Assert.Equal(2, preview.References.ScriptMentions.Count);
        Assert.True(together.Has("models/a.dat"));                                         // a preview moves nothing

        MoveBatchReport batch = together.Assets.MoveMany([("res://models/a.dat", "res://props/a2.dat"), ("res://models/b.dat", "res://props/b2.dat")]);
        _ = oneByOne.Assets.Move("res://models/a.dat", "res://props/a2.dat");
        _ = oneByOne.Assets.Move("res://models/b.dat", "res://props/b2.dat");

        Assert.True(batch.Applied);
        Assert.Equal(oneByOne.Read("scenes/s.wscn"), together.Read("scenes/s.wscn"));
        Assert.Contains("res://props/a2.dat|uid://0000000000aaa", together.Read("scenes/s.wscn"), StringComparison.Ordinal);
        Assert.Contains("res://props/b2.dat\"", together.Read("scenes/s.wscn"), StringComparison.Ordinal);
        Assert.Equal(oneByOne.Read("scripts/m.luau"), together.Read("scripts/m.luau"));       // scripts are never rewritten
        foreach (string file in new[] { "props/a2.dat", "props/a2.dat.wimp", "props/b2.dat", "props/b2.dat.wimp" })
        {
            Assert.True(together.Has(file), file);
        }

        Assert.False(together.Has("models/a.dat"));
        Assert.Equal(["res://props/a2.dat", "res://props/a2.dat.wimp"], batch.Moves[0].Files.Order());
    }

    [Fact]
    public void AFileOfAnAssetsImportIsRenamedInTheDocumentsThatNameIt()
    {
        using var game = new Game();
        game.Write("models/car.glb", "model");
        game.Write("models/car.glb.wimp", "<Import uid=\"uid://0000000000abd\"/>");
        game.Write("imported/models/car.glb.wmdl", "artifact");
        game.Write("imported/models/car.glb/0.wtex", "texture");
        game.Write("imported/index.xml",
            "<Imports version=\"6\"><Import source=\"models/car.glb\" artifact=\"imported/models/car.glb.wmdl\" key=\"k\">"
            + "<SubAsset name=\"texture/albedo\" path=\"imported/models/car.glb/0.wtex\"/></Import></Imports>");
        game.Write("scenes/s.wscn", "<Scene version=\"1\" uid=\"uid://0000000000fff\"><Entity name=\"x\"><Material Texture=\"res://imported/models/car.glb/0.wtex\"/></Entity></Scene>\n");

        MoveBatchReport preview = game.Assets.MoveMany([("res://models/car.glb", "res://models/van.glb")], dryRun: true);
        ReferenceChange change = Assert.Single(preview.References.Changes);
        Assert.Equal("res://imported/models/van.glb/0.wtex", change.NewValue.Path);

        _ = game.Assets.MoveMany([("res://models/car.glb", "res://models/van.glb")]);

        Assert.Contains("res://imported/models/van.glb/0.wtex", game.Read("scenes/s.wscn"), StringComparison.Ordinal);
        Assert.True(game.Has("imported/models/van.glb/0.wtex"));
    }

    [Fact]
    public void AFailedBatchPutsEverythingBack()
    {
        using var game = new Game();
        game.Fill();
        string scene = game.Read("scenes/s.wscn");
        string tooLong = new string('x', 248) + ".dat";           // its settings would need 257 characters: no file system takes that name

        ContentException failure = Assert.Throws<ContentException>(() =>
            game.Assets.MoveMany([("res://models/a.dat", "res://props/a2.dat"), ("res://models/b.dat", "res://props/" + tooLong)]));

        Assert.Contains("put back", failure.Message, StringComparison.Ordinal);
        Assert.True(game.Has("models/a.dat"));                       // the one that went first is back, and so are its settings
        Assert.True(game.Has("models/a.dat.wimp"));
        Assert.True(game.Has("models/b.dat.wimp"));
        Assert.False(game.Has("props/a2.dat"));
        Assert.Equal(scene, game.Read("scenes/s.wscn"));
    }

    [Fact]
    public void TheSameFileTwiceOrAChainIsRefusedBeforeAnythingChanges()
    {
        using var game = new Game();
        game.Fill();

        _ = Assert.Throws<ContentException>(() => game.Assets.MoveMany([("res://models/a.dat", "res://x/1.dat"), ("res://models/a.dat", "res://x/2.dat")]));
        _ = Assert.Throws<ContentException>(() => game.Assets.MoveMany([("res://models/a.dat", "res://x/1.dat"), ("res://models/b.dat", "res://x/1.dat")]));
        _ = Assert.Throws<ContentException>(() => game.Assets.MoveMany([("res://models/a.dat", "res://models/b.dat")]));
        Assert.False(Directory.Exists(Path.Combine(game.Root, "x")));
        Assert.True(game.Has("models/a.dat"));
    }
}
