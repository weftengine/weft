using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Core.Assets;
using Xunit;

namespace Weft.Content.Tests;

/// <summary><see cref="AssetDatabase.MoveMany"/>: several assets in one search, with the result of the same moves made one after the other, and a state that can always be finished.</summary>
public sealed class MoveManyTests
{
    private static void Fill(MoveGame game)
    {
        game.AddAsset("models/a.dat", MoveGame.Uid("uid://0000000000aaa"), "a");
        game.AddAsset("models/b.dat", MoveGame.Uid("uid://0000000000bbb"), "b");
        game.Write("scenes/s.wscn",
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<Scene version=\"1\" uid=\"uid://0000000000fff\">\n"
            + "  <Entity name=\"x\"><ModelRenderer Model=\"res://models/a.dat|uid://0000000000aaa\"/></Entity>\n"
            + "  <Entity name=\"y\"><ModelRenderer Model=\"res://models/b.dat\"/></Entity>\n"
            + "  <Entity name=\"z\"><ModelRenderer Model=\"uid://0000000000bbb\"/></Entity>\n</Scene>\n");
        game.Write("scripts/m.luau", "local a = 'res://models/a.dat'\nlocal b = 'res://models/b.dat'\n");
    }

    // Three scenes (authored files: no settings, no import data) and a document that names each of them by its path.
    private static (string Document, IReadOnlyList<(string From, string To)> Moves) FillScenes(MoveGame game)
    {
        for (int i = 1; i <= 3; i++)
        {
            game.Write($"scenes/s{i}.wscn", MoveGame.SceneOf(MoveGame.UidOfNumber(i), MoveGame.Model("res://models/x.dat")));
        }

        game.Write("models/x.dat", "x");
        string document = MoveGame.SceneOf(MoveGame.UidOfNumber(9), "<Next Scene=\"res://scenes/s1.wscn\"/>", "<Next Scene=\"res://scenes/s2.wscn\"/>", "<Next Scene=\"res://scenes/s3.wscn\"/>");
        game.Write("scenes/main.wscn", document);
        return (document, [("res://scenes/s1.wscn", "res://levels/s1.wscn"), ("res://scenes/s2.wscn", "res://levels/s2.wscn"), ("res://scenes/s3.wscn", "res://levels/s3.wscn")]);
    }

    [Fact]
    public void ManyMovesGiveTheTextOfTheSameMovesOneAfterTheOther()
    {
        using var together = new MoveGame();
        using var oneByOne = new MoveGame();
        Fill(together);
        Fill(oneByOne);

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
        using var game = new MoveGame();
        game.AddModel("models/car.glb", MoveGame.Uid("uid://0000000000abd"), subAssets: 1);
        game.Commit();
        game.Write("scenes/s.wscn", "<Scene version=\"1\" uid=\"uid://0000000000fff\"><Entity name=\"x\"><Material Texture=\"res://imported/models/car.glb/0.wtex\"/></Entity></Scene>\n");

        MoveBatchReport preview = game.Assets.MoveMany([("res://models/car.glb", "res://models/van.glb")], dryRun: true);
        ReferenceChange change = Assert.Single(preview.References.Changes);
        Assert.Equal("res://imported/models/van.glb/0.wtex", change.NewValue.Path);

        _ = game.Assets.MoveMany([("res://models/car.glb", "res://models/van.glb")]);

        Assert.Contains("res://imported/models/van.glb/0.wtex", game.Read("scenes/s.wscn"), StringComparison.Ordinal);
        Assert.True(game.Has("imported/models/van.glb/0.wtex"));
        Assert.True(game.Has("imported/models/van.glb.wmdl"));
        Assert.False(game.HasFolder("imported/models/car.glb"));
        Assert.Contains("models/van.glb", game.Read("imported/index.xml"), StringComparison.Ordinal);
        Assert.DoesNotContain("models/car.glb", game.Read("imported/index.xml"), StringComparison.Ordinal);
    }

    [Fact]
    public void AFailedBatchPutsEverythingBack()
    {
        using var game = new MoveGame();
        Fill(game);
        string scene = game.Read("scenes/s.wscn");
        string tooLong = new string('x', 248) + ".dat";           // its settings would need 257 characters: no file system takes that name

        ContentException failure = Assert.Throws<ContentException>(() =>
            game.Assets.MoveMany([("res://models/a.dat", "res://props/a2.dat"), ("res://models/b.dat", "res://props/" + tooLong)]));

        Assert.Contains("put back", failure.Message, StringComparison.Ordinal);
        Assert.True(game.Has("models/a.dat"));                       // the one that went first is back, and so are its settings
        Assert.True(game.Has("models/a.dat.wimp"));
        Assert.True(game.Has("models/b.dat.wimp"));
        Assert.False(game.Has("props/a2.dat"));
        Assert.False(game.HasFolder("props"));                       // and the folder the first one made is gone
        Assert.Equal(scene, game.Read("scenes/s.wscn"));
    }

    [Fact]
    public void TheSameFileTwiceOrANewPathThatIsAnOldOneIsRefusedBeforeAnythingChanges()
    {
        using var game = new MoveGame();
        Fill(game);

        _ = Assert.Throws<ContentException>(() => game.Assets.MoveMany([("res://models/a.dat", "res://x/1.dat"), ("res://models/a.dat", "res://x/2.dat")]));
        _ = Assert.Throws<ContentException>(() => game.Assets.MoveMany([("res://models/a.dat", "res://x/1.dat"), ("res://models/b.dat", "res://x/1.dat")]));
        _ = Assert.Throws<ContentException>(() => game.Assets.MoveMany([("res://models/a.dat", "res://models/b.dat")]));
        Assert.False(game.HasFolder("x"));
        Assert.True(game.Has("models/a.dat"));
    }

    // ---- The batch's own checks, reached ----------------------------------------------------------------------------------------

    [Fact]
    public void AChainIsRefusedByTheBatchBeforeAnythingChanges()
    {
        using var game = new MoveGame();
        Fill(game);
        game.MoveOnDisk("models/a.dat", "models/b2.dat");     // a had moved to b2 (a run that was cut short)
        game.MoveOnDisk("models/a.dat.wimp", "models/b2.dat.wimp");
        Snapshot before = Snapshot.Of(game);

        // a -> b2 has been done; b2 -> c is asked together with it: b2 is both a new path and an old path of the list.
        ContentException error = Assert.Throws<ContentException>(() => game.Assets.MoveMany([("res://models/a.dat", "res://models/b2.dat"), ("res://models/b2.dat", "res://models/c.dat")]));

        Assert.Contains("also being moved away", error.Message, StringComparison.Ordinal);
        before.AssertSame(game);
    }

    [Fact]
    public void ASwapIsRefusedByTheBatchBeforeAnythingChanges()
    {
        using var game = new MoveGame();
        Fill(game);
        game.MoveOnDisk("models/a.dat", "models/b2.dat");
        game.MoveOnDisk("models/a.dat.wimp", "models/b2.dat.wimp");
        Snapshot before = Snapshot.Of(game);

        ContentException error = Assert.Throws<ContentException>(() => game.Assets.MoveMany([("res://models/a.dat", "res://models/b2.dat"), ("res://models/b2.dat", "res://models/a.dat")]));

        Assert.Contains("also being moved away", error.Message, StringComparison.Ordinal);
        before.AssertSame(game);
    }

    [Fact]
    public void NewPathsThatDifferOnlyInCaseOrThatContainEachOtherAreRefusedBeforeAnythingChanges()
    {
        using var game = new MoveGame();
        game.Write("a.png", "a");
        game.Write("b.png", "b");
        game.Write("s", "s");
        Snapshot before = Snapshot.Of(game);

        ContentException byCase = Assert.Throws<ContentException>(() => game.Assets.MoveMany([("res://a.png", "res://x/c.png"), ("res://b.png", "res://x/C.png")]));
        ContentException inside = Assert.Throws<ContentException>(() => game.Assets.MoveMany([("res://a.png", "res://q/r.png"), ("res://s", "res://q")]));
        ContentException same = Assert.Throws<ContentException>(() => game.Assets.MoveMany([("res://a.png", "res://x/c.png"), ("res://a.png", "res://x/d.png")]));

        Assert.Contains("case", byCase.Message, StringComparison.Ordinal);
        Assert.Contains("git", byCase.Message, StringComparison.Ordinal);               // it says why, also where the file system could keep both
        Assert.Contains("x/c.png", byCase.Message, StringComparison.Ordinal);
        Assert.Contains("x/C.png", byCase.Message, StringComparison.Ordinal);
        Assert.Contains("inside", inside.Message, StringComparison.Ordinal);
        Assert.Contains("twice", same.Message, StringComparison.Ordinal);
        before.AssertSame(game);
        Assert.False(game.HasFolder("x"));
        Assert.False(game.HasFolder("q"));
    }

    [Fact]
    public void CopiesWithOneUidAreRefusedTogetherAndMovedOneAfterTheOther()
    {
        using var game = new MoveGame();
        game.AddAsset("models/a.dat", MoveGame.Uid("uid://0000000000aaa"));
        game.AddAsset("models/copy.dat", MoveGame.Uid("uid://0000000000aaa"));     // a copy that was not imported yet: the same UID
        game.Write("scenes/s.wscn", MoveGame.SceneOf(MoveGame.UidOfNumber(5), MoveGame.Model("res://models/a.dat|uid://0000000000aaa"), MoveGame.Model("res://models/copy.dat|uid://0000000000aaa")));
        Snapshot before = Snapshot.Of(game);

        ContentException error = Assert.Throws<ContentException>(() => game.Assets.MoveMany([("res://models/a.dat", "res://x/a.dat"), ("res://models/copy.dat", "res://x/copy.dat")]));

        Assert.Contains("same UID", error.Message, StringComparison.Ordinal);
        before.AssertSame(game);
        _ = game.Assets.MoveMany([("res://models/a.dat", "res://x/a.dat")]);            // one at a time is what the message says
        _ = game.Assets.MoveMany([("res://models/copy.dat", "res://x/copy.dat")]);
        Assert.Contains("res://x/copy.dat|uid", game.Read("scenes/s.wscn"), StringComparison.Ordinal);
    }

    [Fact]
    public void OneFileSpelledTwoWaysByTwoPairsIsRefusedBeforeAnythingChanges()
    {
        using var game = new MoveGame();
        game.Write("dev_mods/p/n.dat", "n");
        game.Write("packages/p/x.dat", "x");
        game.Write("scenes/s.wscn", MoveGame.SceneOf(MoveGame.UidOfNumber(5), MoveGame.Model("mod://p/n.dat")));
        Snapshot before = Snapshot.Of(game);

        // res://packages/p/n.dat and res://dev_mods/p/n.dat are both mod://p/n.dat.
        ContentException error = Assert.Throws<ContentException>(() => game.Assets.MoveMany([("res://packages/p/x.dat", "res://packages/p/n.dat"), ("res://dev_mods/p/n.dat", "res://dev_mods/p/m.dat")]));

        Assert.Contains("mod://p/n.dat", error.Message, StringComparison.Ordinal);
        before.AssertSame(game);
    }

    // ---- An undo that fails, a run that was cut short -----------------------------------------------------------------------------

    [Fact]
    public void EveryUndoIsTriedWhenOneFailsAndTheDocumentsNameTheFilesWhereTheyAre()
    {
        using var game = new MoveGame(flaky: true);
        (string document, IReadOnlyList<(string From, string To)> moves) = FillScenes(game);
        game.Flaky!.FailMove = (from, to) => from == "scenes/s3.wscn" || (from == "levels/s1.wscn" && to == "scenes/s1.wscn");      // s3 cannot move, and s1 cannot go back

        ContentException error = Assert.Throws<ContentException>(() => game.Assets.MoveMany(moves));

        Assert.True(game.Has("levels/s1.wscn"));             // the one that could not be put back
        Assert.True(game.Has("scenes/s2.wscn"));             // tried all the same, and back
        Assert.True(game.Has("scenes/s3.wscn"));
        string main = game.Read("scenes/main.wscn");
        Assert.Contains("res://levels/s1.wscn", main, StringComparison.Ordinal);      // the documents say where each file is
        Assert.Contains("res://scenes/s2.wscn", main, StringComparison.Ordinal);
        Assert.Contains("res://scenes/s3.wscn", main, StringComparison.Ordinal);
        Assert.DoesNotContain("levels/s2", main, StringComparison.Ordinal);
        Assert.Contains("res://levels/s1.wscn", error.Message, StringComparison.Ordinal);      // the message says what is where and how to finish
        Assert.Contains("run the same move again", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(document, main);

        game.Flaky.FailMove = null;
        MoveBatchReport finished = game.Assets.MoveMany(moves);        // the same call finishes it

        Assert.True(finished.Applied);
        foreach (int i in new[] { 1, 2, 3 })
        {
            Assert.True(game.Has($"levels/s{i}.wscn"));
            Assert.False(game.Has($"scenes/s{i}.wscn"));
        }

        string done = game.Read("scenes/main.wscn");
        Assert.Contains("res://levels/s1.wscn", done, StringComparison.Ordinal);
        Assert.Contains("res://levels/s2.wscn", done, StringComparison.Ordinal);
        Assert.Contains("res://levels/s3.wscn", done, StringComparison.Ordinal);
    }

    [Fact]
    public void ASettingsFileThatCannotGoBackStaysWithItsAsset()
    {
        using var game = new MoveGame(flaky: true);
        Fill(game);
        game.Write("scenes/s.wscn", MoveGame.SceneOf(MoveGame.UidOfNumber(9), MoveGame.Model("res://models/a.dat"), MoveGame.Model("res://models/b.dat")));
        game.Flaky!.FailMove = (from, to) => from == "models/b.dat" || (from == "props/a2.dat.wimp" && to == "models/a.dat.wimp");

        ContentException error = Assert.Throws<ContentException>(() => game.Assets.MoveMany([("res://models/a.dat", "res://props/a2.dat"), ("res://models/b.dat", "res://props/b2.dat")]));

        Assert.True(game.Has("props/a2.dat"));              // a is whole at its new path: the asset did not leave its settings behind
        Assert.True(game.Has("props/a2.dat.wimp"));
        Assert.False(game.Has("models/a.dat.wimp"));
        Assert.True(game.Has("models/b.dat"));
        Assert.Contains("res://props/a2.dat\"", game.Read("scenes/s.wscn"), StringComparison.Ordinal);
        Assert.Contains("res://models/b.dat\"", game.Read("scenes/s.wscn"), StringComparison.Ordinal);
        Assert.Contains("props/a2.dat.wimp", error.Message, StringComparison.Ordinal);

        game.Flaky.FailMove = null;
        _ = game.Assets.MoveMany([("res://models/a.dat", "res://props/a2.dat"), ("res://models/b.dat", "res://props/b2.dat")]);

        Assert.True(game.Has("props/b2.dat.wimp"));
        Assert.Contains("res://props/b2.dat\"", game.Read("scenes/s.wscn"), StringComparison.Ordinal);
    }

    [Fact]
    public void ABatchOfWhichSomeAreMovedAlreadyIsFinishedByTheSameCall()
    {
        using var game = new MoveGame();
        (_, IReadOnlyList<(string From, string To)> moves) = FillScenes(game);
        // The process died: s1 moved and the documents were rewritten for it. Its files have no settings and no import data: nothing says it was moved but the file itself.
        _ = AssetReferences.Rewrite(game.Assets, "res://scenes/s1.wscn", "res://levels/s1.wscn");
        game.MoveOnDisk("scenes/s1.wscn", "levels/s1.wscn");

        MoveBatchReport finished = game.Assets.MoveMany(moves);

        Assert.True(finished.Applied);
        foreach (int i in new[] { 1, 2, 3 })
        {
            Assert.True(game.Has($"levels/s{i}.wscn"));
            Assert.False(game.Has($"scenes/s{i}.wscn"));
            Assert.Contains($"res://levels/s{i}.wscn", game.Read("scenes/main.wscn"), StringComparison.Ordinal);
        }

        // And again: nothing is left to do.
        Snapshot before = Snapshot.Of(game);
        MoveBatchReport nothing = game.Assets.MoveMany(moves);
        Assert.Empty(nothing.References.Changes);
        before.AssertSame(game);
    }

    [Fact]
    public void AFolderOfImportedModelsCutShortHalfWayIsFinishedByTheSameCall()
    {
        using var game = new MoveGame();
        foreach (string name in s_abc)
        {
            game.AddModel($"models/{name}.glb", new AssetUid((ulong)(0xa00 + name[0])), subAssets: 2);
        }

        game.Commit();
        game.Write("scenes/s.wscn", MoveGame.SceneOf(
            MoveGame.UidOfNumber(7),
            "<M A=\"res://models/a.glb\" T=\"res://imported/models/a.glb/0.wtex\"/>",
            "<M A=\"res://models/b.glb\" T=\"res://imported/models/b.glb/1.wtex\"/>",
            "<M A=\"res://models/c.glb\" T=\"res://imported/models/c.glb/0.wtex\"/>"));
        (string From, string To)[] moves = [.. s_abc.Select(n => ($"res://models/{n}.glb", $"res://props/{n}.glb"))];

        // a is whole; b's asset moved and nothing else (no settings, no index, no textures); c did not start. The documents say the new paths for a and b.
        _ = game.Assets.MoveMany([moves[0]]);
        _ = AssetReferences.Rewrite(game.Assets, "res://models/b.glb", "res://props/b.glb");
        game.MoveOnDisk("models/b.glb", "props/b.glb");

        _ = game.Assets.MoveMany(moves);

        foreach (string name in s_abc)
        {
            Assert.True(game.Has($"props/{name}.glb"), name);
            Assert.True(game.Has($"props/{name}.glb.wimp"), name);
            Assert.True(game.Has($"imported/props/{name}.glb.wmdl"), name);
            Assert.True(game.Has($"imported/props/{name}.glb/0.wtex"), name);
            Assert.True(game.Has($"imported/props/{name}.glb/1.wtex"), name);
            Assert.False(game.Has($"models/{name}.glb.wimp"), name);
            Assert.False(game.HasFolder($"imported/models/{name}.glb"), name);
            Assert.Contains($"props/{name}.glb\"", game.Read("scenes/s.wscn"), StringComparison.Ordinal);
            Assert.Contains($"imported/props/{name}.glb/", game.Read("scenes/s.wscn"), StringComparison.Ordinal);
        }

        string index = game.Read("imported/index.xml");
        Assert.DoesNotContain("models/", index, StringComparison.Ordinal);
        Assert.Equal(3, index.Split("<Import ").Length - 1);
        Assert.DoesNotContain("models/", game.Read("imported/assets.xml"), StringComparison.Ordinal);
    }

    // ---- The files of an import ---------------------------------------------------------------------------------------------------

    [Fact]
    public void ATextureThatCannotMoveRollsTheWholeBatchBackAndNoDocumentNamesAFileThatIsNotThere()
    {
        using var game = new MoveGame(flaky: true);
        game.AddModel("models/car.glb", MoveGame.Uid("uid://0000000000abd"), subAssets: 3);
        game.Commit();
        game.Write("scenes/s.wscn", MoveGame.SceneOf(MoveGame.UidOfNumber(7), "<M T=\"res://imported/models/car.glb/0.wtex\"/>", "<M T=\"res://imported/models/car.glb/2.wtex\"/>"));
        Snapshot before = Snapshot.Of(game);
        game.Flaky!.FailMove = (from, _) => from == "imported/models/car.glb/2.wtex";

        ContentException error = Assert.Throws<ContentException>(() => game.Assets.MoveMany([("res://models/car.glb", "res://props/van.glb")]));

        Assert.Contains("nothing was changed", error.Message, StringComparison.Ordinal);
        before.AssertSame(game);
        Assert.False(game.HasFolder("props"));
        Assert.False(game.HasFolder("imported/props"));
    }

    [Fact]
    public void ATextureThatCannotGoBackIsNamedByTheDocumentsWhereItIs()
    {
        using var game = new MoveGame(flaky: true);
        game.AddModel("models/car.glb", MoveGame.Uid("uid://0000000000abd"), subAssets: 3);
        game.Commit();
        game.Write("scenes/s.wscn", MoveGame.SceneOf(MoveGame.UidOfNumber(7), "<M T=\"res://imported/models/car.glb/0.wtex\"/>", "<M T=\"res://imported/models/car.glb/2.wtex\"/>"));
        game.Flaky!.FailMove = (from, to) => from == "imported/models/car.glb/2.wtex" || (from == "imported/props/van.glb/0.wtex" && to == "imported/models/car.glb/0.wtex");

        ContentException error = Assert.Throws<ContentException>(() => game.Assets.MoveMany([("res://models/car.glb", "res://props/van.glb")]));

        string scene = game.Read("scenes/s.wscn");
        Assert.True(game.Has("imported/props/van.glb/0.wtex"));
        Assert.Contains("res://imported/props/van.glb/0.wtex", scene, StringComparison.Ordinal);       // it is at the new path, and so named
        Assert.Contains("res://imported/models/car.glb/2.wtex", scene, StringComparison.Ordinal);      // it never left
        Assert.Contains("imported/props/van.glb/0.wtex", error.Message, StringComparison.Ordinal);

        game.Flaky.FailMove = null;
        _ = game.Assets.MoveMany([("res://models/car.glb", "res://props/van.glb")]);

        Assert.Equal(2, game.Read("scenes/s.wscn").Split("res://imported/props/van.glb/").Length - 1);
        Assert.True(game.Has("imported/props/van.glb/2.wtex"));
        Assert.True(game.Has("props/van.glb"));
    }

    [Fact]
    public void ImportDataThatCannotBeWrittenIsAWarningThatNamesWhatFailedAndTheFilesStayRight()
    {
        using var game = new MoveGame(flaky: true);
        game.AddModel("models/car.glb", MoveGame.Uid("uid://0000000000abd"), subAssets: 1);
        game.AddModel("models/bus.glb", MoveGame.Uid("uid://0000000000abe"), subAssets: 1);
        game.Commit();
        game.Write("scenes/s.wscn", MoveGame.SceneOf(MoveGame.UidOfNumber(7), "<M T=\"res://imported/models/car.glb/0.wtex\"/>", "<M T=\"res://imported/models/bus.glb/0.wtex\"/>"));
        game.Flaky!.FailWrite = path => path == "imported/index.xml";
        game.Flaky.FailMove = (from, _) => from == "imported/models/bus.glb.wmdl";

        MoveBatchReport report = game.Assets.MoveMany([("res://models/car.glb", "res://props/car.glb"), ("res://models/bus.glb", "res://props/bus.glb")]);

        Assert.True(report.Applied);
        Assert.Contains(report.Warnings, w => w.Contains("models/bus.glb", StringComparison.Ordinal) && w.Contains("could not be moved", StringComparison.Ordinal));   // the asset whose artifact stayed
        Assert.Contains(report.Warnings, w => w.Contains("imported/index.xml", StringComparison.Ordinal));
        Assert.True(game.Has("imported/props/car.glb/0.wtex"));       // the files the documents name are where the documents say
        Assert.True(game.Has("imported/props/bus.glb/0.wtex"));
        Assert.Contains("res://imported/props/car.glb/0.wtex", game.Read("scenes/s.wscn"), StringComparison.Ordinal);
        Assert.Contains("res://imported/props/bus.glb/0.wtex", game.Read("scenes/s.wscn"), StringComparison.Ordinal);
        Assert.True(game.Has("props/car.glb.wimp"));
        Assert.Contains("uid://0000000000abd", game.Read("props/car.glb.wimp"), StringComparison.Ordinal);
    }

    [Fact]
    public void ADocumentThatMovesTooIsReportedByItsOldPath()
    {
        using var game = new MoveGame();
        game.AddAsset("models/a.dat", MoveGame.Uid("uid://0000000000aaa"));
        game.Write("scenes/s.wscn", MoveGame.SceneOf(MoveGame.UidOfNumber(7), MoveGame.Model("res://models/a.dat")));

        MoveBatchReport report = game.Assets.MoveMany([("res://models/a.dat", "res://props/a.dat"), ("res://scenes/s.wscn", "res://levels/s.wscn")]);

        Assert.Equal(["res://scenes/s.wscn"], report.References.Documents);
        Assert.Equal("res://scenes/s.wscn", Assert.Single(report.References.Changes).Site.Document);
        Assert.Contains("res://props/a.dat", game.Read("levels/s.wscn"), StringComparison.Ordinal);
    }

    // ---- What a person is told ----------------------------------------------------------------------------------------------------

    [Fact]
    public void ADependencyThatMovesWithItsReaderIsNotWarnedAboutAndOneThatDoesNotIs()
    {
        using var game = new MoveGame();
        game.AddModel("models/g.glb", new AssetUid(0x111));
        game.AddModel("models/g.bin", new AssetUid(0x112));
        game.Commit(new Dictionary<string, string[]> { ["models/g.glb"] = ["models/g.bin"] });

        MoveBatchReport together = game.Assets.MoveMany([("res://models/g.glb", "res://props/g.glb"), ("res://models/g.bin", "res://props/g.bin")], dryRun: true);
        MoveBatchReport readerOnly = game.Assets.MoveMany([("res://models/g.glb", "res://props/g.glb")], dryRun: true);
        MoveBatchReport readOnly = game.Assets.MoveMany([("res://models/g.bin", "res://props/g.bin")], dryRun: true);
        MoveBatchReport apart = game.Assets.MoveMany([("res://models/g.glb", "res://props/g.glb"), ("res://models/g.bin", "res://other/g.bin")], dryRun: true);

        Assert.Empty(together.Warnings);
        Assert.Contains(readerOnly.Warnings, w => w.Contains("reads 1 other file(s)", StringComparison.Ordinal));
        Assert.Contains(readOnly.Warnings, w => w.Contains("models/g.glb reads models/g.bin", StringComparison.Ordinal));
        Assert.NotEmpty(apart.Warnings);
    }

    [Fact]
    public void AWarningNamesTheAssetWhoseFileIsNamedInText()
    {
        using var game = new MoveGame();
        game.AddModel("models/a.glb", new AssetUid(0x111));
        game.AddModel("models/car.glb", new AssetUid(0x112), subAssets: 1);
        game.Commit();
        game.Write("scenes/s.wscn", MoveGame.SceneOf(MoveGame.UidOfNumber(7), "<Tex>res://imported/models/car.glb/0.wtex</Tex>"));

        MoveBatchReport report = game.Assets.MoveMany([("res://models/a.glb", "res://props/a.glb"), ("res://models/car.glb", "res://props/car.glb")], dryRun: true);

        string warning = Assert.Single(report.Warnings, w => w.Contains("scenes/s.wscn", StringComparison.Ordinal));
        Assert.Contains("res://imported/models/car.glb/0.wtex", warning, StringComparison.Ordinal);
        Assert.DoesNotContain("models/a.glb", warning, StringComparison.Ordinal);
    }

    // ---- Limits -------------------------------------------------------------------------------------------------------------------

    private static readonly string[] s_xyz = ["x", "y", "z"];

    private static readonly string[] s_abc = ["a", "b", "c"];

    private static string ManyReferences(string path, int count) => string.Concat(Enumerable.Repeat($"<M A=\"{path}\"/>\n", count));

    [Fact]
    public void TheLimitOnTheReferencesOfADocumentIsForEachAssetAsWhenTheyAreMovedOneByOne()
    {
        using var game = new MoveGame();
        game.Write("models/a.dat", "a");
        game.Write("models/b.dat", "b");
        int each = AssetReferences.MaxReferencesPerDocument - 10;
        game.Write("scenes/s.wscn", "<Scene version=\"1\" uid=\"uid://0000000000fff\">\n" + ManyReferences("res://models/a.dat", each) + ManyReferences("res://models/b.dat", each) + "</Scene>\n");

        // Together they are more than one asset may be named, and each is within its own limit: both are rewritten.
        MoveBatchReport batch = game.Assets.MoveMany([("res://models/a.dat", "res://props/a.dat"), ("res://models/b.dat", "res://props/b.dat")]);

        Assert.Empty(batch.References.Skipped);
        Assert.Equal(2 * each, batch.References.Changes.Count);
        Assert.DoesNotContain("res://models/", game.Read("scenes/s.wscn"), StringComparison.Ordinal);
    }

    [Fact]
    public void ADocumentThatNamesOneAssetTooOftenIsSkippedAndReportedAsInAMoveOfOne()
    {
        using var game = new MoveGame();
        game.Write("models/a.dat", "a");
        game.Write("models/b.dat", "b");
        game.Write("scenes/s.wscn", "<Scene version=\"1\" uid=\"uid://0000000000fff\">\n" + ManyReferences("res://models/a.dat", AssetReferences.MaxReferencesPerDocument + 1) + ManyReferences("res://models/b.dat", 1) + "</Scene>\n");
        string text = game.Read("scenes/s.wscn");

        ContentException refused = Assert.Throws<ContentException>(() => game.Assets.MoveMany([("res://models/a.dat", "res://props/a.dat"), ("res://models/b.dat", "res://props/b.dat")]));
        MoveBatchReport reported = game.Assets.MoveMany([("res://models/a.dat", "res://props/a.dat"), ("res://models/b.dat", "res://props/b.dat")], dryRun: true);

        Assert.Contains("scenes/s.wscn", refused.Message, StringComparison.Ordinal);       // a skipped document that could have been written refuses the move, unless the caller says go on
        SkippedDocument skipped = Assert.Single(reported.References.Skipped);
        Assert.True(skipped.Blocking);
        Assert.Contains("more than", skipped.Reason, StringComparison.Ordinal);
        Assert.Equal(text, game.Read("scenes/s.wscn"));
        Assert.True(game.Has("models/a.dat"));
    }

    [Fact]
    public void TheMemoryOfAPlanIsOneBudgetAndAFileThatGoesOverRefusesTheWholeBatch()
    {
        using var game = new MoveGame();
        game.Write("models/a.dat", "a");
        game.Write("models/b.dat", "b");
        foreach (string name in s_xyz)
        {
            game.Write($"scenes/{name}.wscn", MoveGame.SceneOf(MoveGame.UidOfNumber(name[0]), MoveGame.Model("res://models/a.dat"), MoveGame.Model("res://models/b.dat")));
        }

        int one = game.Files.ReadAllBytes("res://scenes/x.wscn").Length;
        AssetReferences.MoveTarget[] targets = [new(AssetUid.None, "res://models/a.dat", "res://props/a.dat", 0), new(AssetUid.None, "res://models/b.dat", "res://props/b.dat", 1)];

        // One asset: the documents that go over are skipped and reported, as before.
        AssetReferences.ReferencePlan single = AssetReferences.PlanMany(game.Assets, [targets[0]], null, false, (4L * one) + 8);
        Assert.Equal(2, single.Edits.Count);
        Assert.Contains("memory", Assert.Single(single.Report.Skipped).Reason, StringComparison.Ordinal);

        // Several: the budget is for all of them, and a batch that does not fit is refused as a whole (a skipped document would break references that nobody was shown).
        ContentException error = Assert.Throws<ContentException>(() => AssetReferences.PlanMany(game.Assets, targets, null, false, (4L * one) + 8, refuseOverBudget: true));
        Assert.Contains("Move fewer files at once", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AScriptThatNamesManyFilesIsListedUpToOneCapForAll()
    {
        using var game = new MoveGame();
        game.Write("models/a.dat", "a");
        game.Write("models/b.dat", "b");
        int each = (ReferenceSearch.MaxMentionsPerScript * 3 / 4) + 100;
        game.Write("scripts/m.luau", string.Concat(Enumerable.Repeat("a('res://models/a.dat') b('res://models/b.dat')\n", each)));

        MoveBatchReport report = game.Assets.MoveMany([("res://models/a.dat", "res://props/a.dat"), ("res://models/b.dat", "res://props/b.dat")], dryRun: true);

        Assert.Equal(ReferenceSearch.MaxMentionsPerScript, report.References.ScriptMentions.Count);
    }

    // ---- Several files with a state as they are ---------------------------------------------------------------------------------

    [Fact]
    public void ABatchGoingToTheSameFolderMakesItOnceAndAFailureLeavesNoEmptyFolder()
    {
        using var game = new MoveGame(flaky: true);
        game.Write("a.dat", "a");
        game.Write("b.dat", "b");
        game.Flaky!.FailMove = (from, _) => from == "b.dat";

        _ = Assert.Throws<ContentException>(() => game.Assets.MoveMany([("res://a.dat", "res://deep/er/a.dat"), ("res://b.dat", "res://deep/er/b.dat")]));

        Assert.False(game.HasFolder("deep"));
        Assert.True(game.Has("a.dat"));
    }

    // ---- What a move may take for a move that was made already, what it keeps until it is done ---------------------------------------

    private static readonly AssetUid s_car = MoveGame.Uid("uid://0000000000abd");

    // A model with two textures, a scene that names the asset (by path and UID) and each texture by its path, and the files an import leaves.
    private static MoveGame CarGame(bool flaky = false)
    {
        var game = new MoveGame(flaky);
        game.AddModel("models/car.glb", s_car, subAssets: 2);
        game.Commit();
        game.Write("scenes/s.wscn", MoveGame.SceneOf(MoveGame.UidOfNumber(7), "<M A=\"res://models/car.glb|uid://0000000000abd\" T0=\"res://imported/models/car.glb/0.wtex\" T1=\"res://imported/models/car.glb/1.wtex\"/>"));
        return game;
    }

    private static readonly (string From, string To)[] s_carMove = [("res://models/car.glb", "res://props/van.glb")];

    private static string[] StrayFiles(MoveGame game) => [.. Directory.EnumerateFiles(game.Root, "*.tmp", SearchOption.AllDirectories)];

    [Fact]
    public void AnotherSceneAtTheNewPathIsNotTakenForTheMovedOneWhenTheListSaysWhoMoved()
    {
        using var game = new MoveGame();
        game.Write("levels/s1.wscn", MoveGame.SceneOf(MoveGame.UidOfNumber(77), MoveGame.Model("res://models/x.dat")));      // the user's own scene, with a UID of its own
        game.Write("scenes/main.wscn", MoveGame.SceneOf(MoveGame.UidOfNumber(9), "<Next Scene=\"res://scenes/s1.wscn\"/>"));
        game.Write("imported/assets.xml", $"<Assets version=\"1\"><Asset uid=\"{MoveGame.UidOfNumber(1)}\" path=\"res://scenes/s1.wscn\"/></Assets>");      // s1 was scene number 1
        Snapshot before = Snapshot.Of(game);

        ContentException error = Assert.Throws<ContentException>(() => game.Assets.MoveMany([("res://scenes/s1.wscn", "res://levels/s1.wscn")]));

        Assert.Contains("not the asset", error.Message, StringComparison.Ordinal);
        Assert.Contains(MoveGame.UidOfNumber(77).ToString(), error.Message, StringComparison.Ordinal);
        before.AssertSame(game);       // no document was written to name somebody else's file
    }

    [Fact]
    public void AnotherAssetWithSettingsAtTheNewPathIsNotTakenForTheMovedOne()
    {
        using var game = new MoveGame();
        game.AddAsset("props/a2.dat", MoveGame.Uid("uid://0000000000bbb"));          // someone else's, with its settings
        game.Write("scenes/s.wscn", MoveGame.SceneOf(MoveGame.UidOfNumber(9), MoveGame.Model("res://models/a.dat")));
        game.Write("imported/assets.xml", "<Assets version=\"1\"><Asset uid=\"uid://0000000000aaa\" path=\"res://models/a.dat\"/></Assets>");
        Snapshot before = Snapshot.Of(game);

        ContentException error = Assert.Throws<ContentException>(() => game.Assets.MoveMany([("res://models/a.dat", "res://props/a2.dat")]));

        Assert.Contains("not the asset", error.Message, StringComparison.Ordinal);
        before.AssertSame(game);
    }

    [Fact]
    public void ASettingsFileLeftAtTheOldPathNamesWhoMovedAndAFileWithAnotherUidAtTheNewPathIsRefused()
    {
        using var game = new MoveGame();
        game.Write("models/a.dat.wimp", "<Import uid=\"uid://0000000000aaa\"/>");           // what an interrupted move left
        game.Write("levels/a.wscn", MoveGame.SceneOf(MoveGame.UidOfNumber(77)));      // and a different asset where it was going
        Snapshot before = Snapshot.Of(game);

        ContentException error = Assert.Throws<ContentException>(() => game.Assets.MoveMany([("res://models/a.dat", "res://levels/a.wscn")]));

        Assert.Contains("not the asset", error.Message, StringComparison.Ordinal);
        before.AssertSame(game);
    }

    [Fact]
    public void TheAssetThatMovedIsRecognisedByItsOwnUidAndIsFinished()
    {
        using var game = new MoveGame();
        game.Write("levels/s1.wscn", MoveGame.SceneOf(MoveGame.UidOfNumber(1)));          // moved by the process that died
        game.Write("scenes/main.wscn", MoveGame.SceneOf(MoveGame.UidOfNumber(9), "<Next Scene=\"res://scenes/s1.wscn\"/>"));
        game.Write("imported/assets.xml", $"<Assets version=\"1\"><Asset uid=\"{MoveGame.UidOfNumber(1)}\" path=\"res://scenes/s1.wscn\"/></Assets>");

        MoveBatchReport report = game.Assets.MoveMany([("res://scenes/s1.wscn", "res://levels/s1.wscn")]);

        Assert.True(report.Applied);
        Assert.Contains("res://levels/s1.wscn", game.Read("scenes/main.wscn"), StringComparison.Ordinal);
        Assert.Contains("res://levels/s1.wscn", game.Read("imported/assets.xml"), StringComparison.Ordinal);
    }

    // ---- The asset and its settings are put back together or not at all -----------------------------------------------------------------

    [Fact]
    public void AnAssetThatCannotGoBackKeepsItsSettingsAtTheNewPathToo()
    {
        using var game = new MoveGame(flaky: true);
        Fill(game);
        game.Write("scenes/s.wscn", MoveGame.SceneOf(MoveGame.UidOfNumber(9), MoveGame.Model("res://models/a.dat"), MoveGame.Model("res://models/b.dat")));
        game.Flaky!.FailMove = (from, to) => from == "models/b.dat" || (from == "props/a2.dat" && to == "models/a.dat");      // b cannot move, and a's asset cannot go back

        ContentException error = Assert.Throws<ContentException>(() => game.Assets.MoveMany([("res://models/a.dat", "res://props/a2.dat"), ("res://models/b.dat", "res://props/b2.dat")]));

        Assert.True(game.Has("props/a2.dat"));
        Assert.True(game.Has("props/a2.dat.wimp"));          // not split from its asset
        Assert.False(game.Has("models/a.dat.wimp"));
        Assert.Contains("props/a2.dat.wimp", error.Message, StringComparison.Ordinal);     // both are reported
        Assert.Contains("res://props/a2.dat\"", game.Read("scenes/s.wscn"), StringComparison.Ordinal);
        Assert.Contains("res://models/b.dat\"", game.Read("scenes/s.wscn"), StringComparison.Ordinal);

        game.Flaky.FailMove = null;
        _ = game.Assets.MoveMany([("res://models/a.dat", "res://props/a2.dat"), ("res://models/b.dat", "res://props/b2.dat")]);
        Assert.True(game.Has("props/b2.dat.wimp"));
        Assert.True(game.Has("props/a2.dat.wimp"));
    }

    [Fact]
    public void AnAssetAndItsSettingsThatBothCannotGoBackAreBothReported()
    {
        using var game = new MoveGame(flaky: true);
        Fill(game);
        game.Flaky!.FailMove = (from, to) => from == "models/b.dat" || (from.StartsWith("props/", StringComparison.Ordinal) && to.StartsWith("models/a.dat", StringComparison.Ordinal));

        ContentException error = Assert.Throws<ContentException>(() => game.Assets.MoveMany([("res://models/a.dat", "res://props/a2.dat"), ("res://models/b.dat", "res://props/b2.dat")]));

        Assert.True(game.Has("props/a2.dat"));
        Assert.True(game.Has("props/a2.dat.wimp"));
        Assert.Contains("props/a2.dat.wimp", error.Message, StringComparison.Ordinal);
    }

    // ---- What a move replaces is kept until the move is done ---------------------------------------------------------------------------

    [Fact]
    public void AFileOfAnEarlierImportAtTheNewPathIsKeptWhenTheBatchFailsAndGoneWhenItWorks()
    {
        using var game = CarGame(flaky: true);
        game.Write("imported/props/van.glb/0.wtex", "left over from an earlier asset");
        Snapshot before = Snapshot.Of(game);
        game.Flaky!.FailMove = (from, _) => from == "imported/models/car.glb/1.wtex";       // the second texture cannot move, after the first went over the leftover

        _ = Assert.Throws<ContentException>(() => game.Assets.MoveMany(s_carMove));

        before.AssertSame(game);                                                     // the leftover is back, as it was
        Assert.Equal("left over from an earlier asset", game.Read("imported/props/van.glb/0.wtex"));
        Assert.Empty(StrayFiles(game));

        game.Flaky.FailMove = null;
        _ = game.Assets.MoveMany(s_carMove);

        Assert.Equal("texture", game.Read("imported/props/van.glb/0.wtex"));        // the one that moved is the good one
        Assert.Empty(StrayFiles(game));
    }

    [Fact]
    public void AFileOfAnEarlierImportThatCannotBePutBackIsReportedWhereItIs()
    {
        using var game = CarGame(flaky: true);
        game.Write("imported/props/van.glb/0.wtex", "left over from an earlier asset");
        // The first texture moved over the leftover, the second cannot, and the first cannot go back: it stays at its new path, so the leftover must stay aside, and the error says where.
        game.Flaky!.FailMove = (from, to) => from == "imported/models/car.glb/1.wtex" || (from == "imported/props/van.glb/0.wtex" && to == "imported/models/car.glb/0.wtex");

        ContentException error = Assert.Throws<ContentException>(() => game.Assets.MoveMany(s_carMove));

        Assert.Equal("texture", game.Read("imported/props/van.glb/0.wtex"));
        string[] aside = StrayFiles(game);
        _ = Assert.Single(aside);
        Assert.Equal("left over from an earlier asset", File.ReadAllText(aside[0]));
        Assert.Contains(Path.GetFileName(aside[0]), error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnArtifactThatCannotMoveKeepsWhatWasAtItsNewPathAndNoDocumentNamesAFileThatIsNotThere()
    {
        using var game = CarGame(flaky: true);
        game.Write("imported/props/van.glb.wmdl", "an artifact left over from an earlier asset");
        game.Write("scenes/names-artifact.wscn", MoveGame.SceneOf(MoveGame.UidOfNumber(8), "<M A=\"res://imported/models/car.glb.wmdl\"/>"));
        game.Flaky!.FailMove = (from, _) => from == "imported/models/car.glb.wmdl";

        MoveBatchReport report = game.Assets.MoveMany(s_carMove);

        Assert.Contains(report.Warnings, w => w.Contains("could not be moved", StringComparison.Ordinal));
        Assert.True(game.Has("imported/models/car.glb.wmdl"));                          // the artifact stayed where it was
        Assert.Equal("an artifact left over from an earlier asset", game.Read("imported/props/van.glb.wmdl"));      // and what was at the new path was not deleted for nothing
        Assert.Contains("res://imported/models/car.glb.wmdl", game.Read("scenes/names-artifact.wscn"), StringComparison.Ordinal);      // an artifact is not rewritten, so what names it still finds it
        Assert.Contains("res://imported/props/van.glb/0.wtex", game.Read("scenes/s.wscn"), StringComparison.Ordinal);      // a texture is, and it moved
        Assert.True(game.Has("imported/props/van.glb/0.wtex"));
        Assert.Empty(StrayFiles(game));
    }

    // ---- A process that dies: the same call finishes it ----------------------------------------------------------------------------------

    // The state a process that died leaves after the documents were written and k of the files moved (the asset, its settings, the two textures, the artifact: in this order).
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void AProcessThatDiedAfterTheDocumentsWereWrittenIsFinishedByTheSameCallAtEveryStep(int moved)
    {
        using var twin = CarGame();
        _ = twin.Assets.MoveMany(s_carMove);

        using var game = CarGame();
        game.Write("scenes/s.wscn", twin.Read("scenes/s.wscn"));       // step 2 was done: the documents name the new paths
        (string From, string To)[] files =
        [
            ("models/car.glb", "props/van.glb"),
            ("models/car.glb.wimp", "props/van.glb.wimp"),
            ("imported/models/car.glb/0.wtex", "imported/props/van.glb/0.wtex"),
            ("imported/models/car.glb/1.wtex", "imported/props/van.glb/1.wtex"),
            ("imported/models/car.glb.wmdl", "imported/props/van.glb.wmdl"),
        ];
        foreach ((string from, string to) in files.Take(moved))
        {
            game.MoveOnDisk(from, to);
        }

        MoveBatchReport report = game.Assets.MoveMany(s_carMove);

        Assert.True(report.Applied);
        Assert.Empty(report.Warnings);
        AssertSameAs(twin, game);
        Snapshot done = Snapshot.Of(game);
        _ = game.Assets.MoveMany(s_carMove);         // and a second time is nothing
        done.AssertSame(game);
    }

    [Theory]
    [InlineData("imported/index.xml")]
    [InlineData("imported/assets.xml")]
    public void AProcessThatDiedBeforeTheImportDataWasWrittenIsFinishedByTheSameCall(string lost)
    {
        using var twin = CarGame();
        _ = twin.Assets.MoveMany(s_carMove);

        using var game = CarGame(flaky: true);
        game.Flaky!.FailWrite = path => path == lost;          // everything is done but this one file
        MoveBatchReport interrupted = game.Assets.MoveMany(s_carMove);
        Assert.Contains(interrupted.Warnings, w => w.Contains(lost, StringComparison.Ordinal));
        game.Flaky.FailWrite = null;

        _ = game.Assets.MoveMany(s_carMove);

        AssertSameAs(twin, game);
    }

    private static void AssertSameAs(MoveGame expected, MoveGame actual)
    {
        SortedDictionary<string, byte[]> want = expected.Snapshot();
        SortedDictionary<string, byte[]> got = actual.Snapshot();
        Assert.Equal(want.Keys, got.Keys);
        foreach ((string path, byte[] bytes) in want)
        {
            Assert.True(bytes.AsSpan().SequenceEqual(got[path]), path);
        }

        Assert.Equal(expected.Folders(), actual.Folders());
    }

    /// <summary>Everything in a game folder at one moment, to see that a refused request changed nothing.</summary>
    private sealed class Snapshot
    {
        private SortedDictionary<string, byte[]> _files = [];
        private List<string> _folders = [];

        public static Snapshot Of(MoveGame game) => new() { _files = game.Snapshot(), _folders = game.Folders() };

        public void AssertSame(MoveGame game)
        {
            SortedDictionary<string, byte[]> now = game.Snapshot();
            Assert.Equal(_files.Keys, now.Keys);
            foreach ((string path, byte[] bytes) in _files)
            {
                Assert.True(bytes.AsSpan().SequenceEqual(now[path]), path);
            }

            Assert.Equal(_folders, game.Folders());
        }
    }
}
