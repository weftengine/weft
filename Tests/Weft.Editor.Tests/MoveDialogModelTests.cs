using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Weft.Content.Assets;
using Weft.Editor.Assets;
using Weft.Reflection;
using Weft.Rendering;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>
/// Renaming and moving from the asset browser: the preview lists every place that changes or goes stale before anything is touched, what must not move is refused, consent is asked where references will
/// break, and the open scene is saved (with consent) first and read again afterwards.
/// </summary>
[Collection("editor")]
public sealed class MoveDialogModelTests
{
    private const string Uid = "uid://0000000000abc";
    private const string Units = "<Units>\n  <Unit mesh=\"res://models/box.glb\"/>\n</Units>\n";

    private static string Physical(ProjectRig rig, string virtualPath) => Path.Combine(rig.Root, "game", virtualPath["res://".Length..].Replace('/', Path.DirectorySeparatorChar));

    private static string Text(ProjectRig rig, string virtualPath) => File.ReadAllText(Physical(rig, virtualPath)).Replace("\r\n", "\n");

    /// <summary>A model with a sidecar (so its UID goes with it) and a scene that uses it, made by the editor as a person would; the scene is left closed unless <paramref name="keepOpen"/>.</summary>
    private static void SceneUsingBox(ProjectRig rig, string model = "res://models/box.glb", string scene = "res://scenes/level", bool keepOpen = false)
    {
        rig.Write("game/" + model["res://".Length..], "not a real model");
        rig.Write("game/" + model["res://".Length..] + ".wimp", $"<Import uid=\"{Uid}\"/>");
        EditorProject project = rig.Project;
        project.NotifyAssetsChanged();
        _ = project.CreateModel(model, default);
        project.SaveSceneAs(scene);
        if (!keepOpen)
        {
            project.NewScene();
        }

        project.NotifyAssetsChanged();
    }

    private static MoveDialogModel Dialog(ProjectRig rig, string from, string to) => new(rig.Project, [(from, to)]);

    private static MoveDialogModel Agreed(ProjectRig rig, string from, string to)
    {
        MoveDialogModel dialog = Dialog(rig, from, to);
        dialog.Consent = true;
        dialog.SaveSceneConsent = true;
        return dialog;
    }

    // ---- The preview ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public void APreviewChangesNothingAndListsEverySite()
    {
        using var rig = new ProjectRig(script: "local m = 'res://models/box.glb'\nprint(m)", content: Units);
        SceneUsingBox(rig);
        rig.Write("game/scenes/broken.wscn", "<Scene version=\"1\"><Entity name=\"x\" Model=\"res://models/box.glb\"><unclosed></Scene>");
        rig.Write("game/scenes/byuid.wscn", "<Scene version=\"2\" uid=\"uid://0000000000fff\"><Entity name=\"y\"><ModelRenderer Model=\"" + Uid + "\"/></Entity></Scene>");
        string sceneBefore = Text(rig, "res://scenes/level.wscn");

        MovePreview preview = Dialog(rig, "res://models/box.glb", "res://props/crate.glb").Preview;

        Assert.True(preview.CanApply);
        FileMove move = Assert.Single(preview.Moves);
        Assert.Contains("res://props/crate.glb.wimp", move.Files);                       // the settings go with the file
        MoveChange scene = Assert.Single(preview.Changes, c => c.Document == "res://scenes/level.wscn");
        Assert.Equal(("ModelRenderer", "Model"), (scene.Element, scene.Attribute));
        Assert.True(scene.Line > 0);
        Assert.Equal("res://models/box.glb", scene.Old);
        Assert.Equal("res://props/crate.glb", scene.New);
        MoveMention script = Assert.Single(preview.ScriptMentions);                      // scripts are listed and never rewritten
        Assert.EndsWith("main.luau", script.Document, StringComparison.Ordinal);
        Assert.Equal(1, script.Line);
        Assert.Contains(preview.Skipped, s => s.Document.EndsWith("broken.wscn", StringComparison.Ordinal) && s.Blocking);
        Assert.Contains(preview.Skipped, s => s.Document.EndsWith("units.xml", StringComparison.Ordinal) && !s.Blocking && s.Reason.Contains("read-only", StringComparison.Ordinal));
        Assert.Equal(["res://scenes/byuid.wscn"], preview.UnchangedDocuments);            // named by UID alone: nothing to rewrite, but it is said
        Assert.True(preview.NeedsConsent);
        Assert.False(preview.IsTrivial);

        // A preview writes nothing and moves nothing.
        Assert.True(File.Exists(Physical(rig, "res://models/box.glb")));
        Assert.True(File.Exists(Physical(rig, "res://models/box.glb.wimp")));
        Assert.False(File.Exists(Physical(rig, "res://props/crate.glb")));
        Assert.Equal(sceneBefore, Text(rig, "res://scenes/level.wscn"));
    }

    [Fact]
    public void ADocumentThatNamesAFileByItsOwnUidIsNotAReference()
    {
        using var rig = new ProjectRig();
        SceneUsingBox(rig);

        // Moving the scene: its own UID, in its root, is not something that names it.
        MovePreview preview = Dialog(rig, "res://scenes/level.wscn", "res://scenes/main/level.wscn").Preview;

        Assert.True(preview.CanApply);
        Assert.Empty(preview.UnchangedDocuments);
        Assert.True(preview.IsTrivial);
    }

    [Fact]
    public void ABlockingSkipNeedsConsent()
    {
        using var rig = new ProjectRig();
        SceneUsingBox(rig);
        rig.Write("game/scenes/broken.wscn", "<Scene version=\"1\"><Entity name=\"x\" Model=\"res://models/box.glb\"><unclosed></Scene>");
        MoveDialogModel dialog = Dialog(rig, "res://models/box.glb", "res://props/crate.glb");

        Assert.Single(dialog.Preview.BlockingSkips);
        Assert.True(dialog.Preview.NeedsConsent);
        Assert.False(dialog.CanApply);
        MoveResult refused = dialog.Apply();
        Assert.Equal(MoveOutcome.Refused, refused.Outcome);
        Assert.Contains("tick the box", refused.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(Physical(rig, "res://models/box.glb")));          // nothing moved
        Assert.Contains("models/box.glb", Text(rig, "res://scenes/level.wscn"), StringComparison.Ordinal);

        dialog.Consent = true;
        Assert.True(dialog.CanApply);
        MoveResult moved = dialog.Apply();
        Assert.True(moved.Success, moved.Message);
        Assert.False(File.Exists(Physical(rig, "res://models/box.glb")));
        Assert.True(File.Exists(Physical(rig, "res://props/crate.glb")));
        Assert.Contains("res://props/crate.glb|" + Uid, Text(rig, "res://scenes/level.wscn"), StringComparison.Ordinal);   // rewritten, its UID kept
        Assert.False(rig.Project.ImportGate.IsHeld);
    }

    [Fact]
    public void MovingAFolderMovesEachFileAndRewritesEveryReferenceInOneConsistentPass()
    {
        using var rig = new ProjectRig();
        SceneUsingBox(rig, "res://props/box.glb");
        rig.Write("game/props/ball.glb", "ball");
        rig.Write("game/props/deep/leaf.txt", "leaf");
        Directory.CreateDirectory(Physical(rig, "res://props/nothing"));
        string scene = "<Scene version=\"2\" uid=\"uid://0000000000fff\">\n  <!-- kept -->\n  <Entity name=\"a\"><ModelRenderer Model=\"res://props/ball.glb\"/></Entity>\n  <Entity name=\"b\"><ModelRenderer Model=\"res://props/box.glb\"/></Entity>\n</Scene>\n";
        rig.Write("game/scenes/two.wscn", scene);
        MoveDialogModel dialog = Dialog(rig, "res://props", "res://items");

        MovePreview preview = dialog.Preview;
        Assert.True(preview.CanApply);
        Assert.Equal(["res://props/ball.glb", "res://props/box.glb", "res://props/deep/leaf.txt"], preview.Moves.Select(m => m.From));
        Assert.Equal(3, preview.Changes.Count(c => c.Document is "res://scenes/two.wscn" or "res://scenes/level.wscn"));   // two in one scene, one in the other
        Assert.Contains(("res://props/nothing", "res://items/nothing"), preview.Folders);

        MoveResult result = dialog.Apply();

        Assert.True(result.Success, result.Message);
        Assert.Equal(3, result.Moved.Count);
        Assert.True(File.Exists(Physical(rig, "res://items/ball.glb")));
        Assert.True(File.Exists(Physical(rig, "res://items/box.glb.wimp")));
        Assert.True(File.Exists(Physical(rig, "res://items/deep/leaf.txt")));
        Assert.True(Directory.Exists(Physical(rig, "res://items/nothing")));        // an empty folder moves too
        Assert.False(Directory.Exists(Physical(rig, "res://props")));              // the old folders went when they were empty
        Assert.Equal(scene.Replace("res://props/", "res://items/", StringComparison.Ordinal), Text(rig, "res://scenes/two.wscn"));   // only the paths changed, every other character is as it was
        Assert.Contains("res://items/box.glb|" + Uid, Text(rig, "res://scenes/level.wscn"), StringComparison.Ordinal);
    }

    [Fact]
    public void AFolderThatHoldsHiddenFilesKeepsThemAndSaysSo()
    {
        using var rig = new ProjectRig();
        rig.Write("game/a/x.txt", "x");
        rig.Write("game/a/.DS_Store", "junk");
        rig.Write("game/a/orphan.txt.wimp", "<Import uid=\"uid://0000000000ccc\"/>");     // the settings of a file that is gone
        MoveDialogModel dialog = Dialog(rig, "res://a", "res://b");

        string warning = Assert.Single(dialog.Preview.Warnings);
        Assert.Contains(".DS_Store", warning, StringComparison.Ordinal);
        Assert.Contains("orphan.txt.wimp", warning, StringComparison.Ordinal);
        Assert.True(dialog.Preview.CanApply);
        MoveResult result = dialog.Apply();

        Assert.True(result.Success, result.Message);
        Assert.True(File.Exists(Physical(rig, "res://b/x.txt")));
        Assert.True(File.Exists(Physical(rig, "res://a/.DS_Store")));               // what is hidden stays, and so does its folder
        Assert.Contains("still holds", result.Message, StringComparison.Ordinal);
    }

    // ---- The open scene --------------------------------------------------------------------------------------------------------------

    [Fact]
    public void TheOpenSceneIsReadAgainAfterARewriteWithItsSelectionAndWithoutHistory()
    {
        using var rig = new ProjectRig();
        SceneUsingBox(rig, keepOpen: true);
        EditorProject project = rig.Project;
        Entity other = project.CreateEmpty();
        project.SaveScene();
        project.Selection = other;
        Assert.False(project.Dirty);
        Assert.True(project.History.CanUndo);                                         // the history holds the steps that made the scene

        MoveResult first = Dialog(rig, "res://models/box.glb", "res://props/crate.glb").Apply();

        Assert.True(first.Success, first.Message);
        Assert.True(first.SceneReloaded);
        Assert.False(first.SceneSaved);                                              // nothing was unsaved
        Assert.Equal("res://scenes/level.wscn", project.ScenePath);
        Assert.False(project.History.CanUndo);                                        // cleared by the move
        Assert.Equal("Empty", project.World.GetName(project.Selection!.Value));        // the selected one was found again by its name, and not the other
        Entity box = project.World.Roots().Single(e => project.World.GetName(e) != "Empty");
        uint model = project.World.Get<ModelRenderer>(box).Model;
        Assert.Equal("res://props/crate.glb", project.Session.Models.PathOf(model));    // what is in memory names the new path
        Assert.False(project.Dirty);

        // Saving what is open writes the new path with its UID: no stale path.
        project.SaveScene();
        Assert.Contains("res://props/crate.glb|" + Uid, Text(rig, "res://scenes/level.wscn"), StringComparison.Ordinal);
    }

    [Fact]
    public void TheOpenSceneFollowsItsOwnMoveAndKeepsItsHistoryOnlyWhenNothingMovedUnderIt()
    {
        using var rig = new ProjectRig();
        SceneUsingBox(rig, keepOpen: true);
        EditorProject project = rig.Project;
        Assert.True(project.History.CanUndo);

        // The scene moves itself: it is not read again, its path follows it.
        MoveResult result = Dialog(rig, "res://scenes/level.wscn", "res://scenes/main/level.wscn").Apply();

        Assert.True(result.Success, result.Message);
        Assert.False(result.SceneReloaded);
        Assert.Equal("res://scenes/main/level.wscn", project.ScenePath);
        Assert.False(project.Dirty);
        Assert.True(File.Exists(Physical(rig, "res://scenes/main/level.wscn")));
        Assert.False(project.History.CanUndo);                                        // a move clears the history, as every move does
    }

    [Fact]
    public void UndoingAcrossAMoveCannotBringBackAStalePath()
    {
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;
        rig.Write("game/a.txt", "a");
        _ = project.CreateEmpty();
        project.SaveSceneAs("res://scenes/level");
        Assert.True(project.History.CanUndo);

        // A move that no document names is done at once, and it clears the history all the same.
        Assert.True(project.Browser.BeginMove([("res://a.txt", "res://b.txt")]));
        Assert.Null(project.Browser.PendingMove);
        Assert.True(File.Exists(Physical(rig, "res://b.txt")));
        Assert.False(project.History.CanUndo);
        Assert.False(project.History.Undo());
    }

    [Fact]
    public void ADirtySceneIsSavedFirstOnlyWithConsent()
    {
        using var rig = new ProjectRig();
        SceneUsingBox(rig, keepOpen: true);
        EditorProject project = rig.Project;
        _ = project.CreateEmpty();
        Assert.True(project.Dirty);
        string onDisk = Text(rig, "res://scenes/level.wscn");
        MoveDialogModel dialog = Dialog(rig, "res://models/box.glb", "res://props/crate.glb");
        Assert.True(dialog.SavesOpenScene);
        dialog.Consent = true;
        Assert.False(dialog.CanApply);                                               // the save is a choice of its own

        MoveResult refused = dialog.Apply();

        Assert.Equal(MoveOutcome.Refused, refused.Outcome);
        Assert.Contains("unsaved changes", refused.Message, StringComparison.Ordinal);
        Assert.Equal(onDisk, Text(rig, "res://scenes/level.wscn"));                    // untouched
        Assert.True(File.Exists(Physical(rig, "res://models/box.glb")));
        Assert.True(project.Dirty);
        Assert.True(project.History.CanUndo);

        dialog.SaveSceneConsent = true;
        MoveResult result = dialog.Apply();

        Assert.True(result.Success, result.Message);
        Assert.True(result.SceneSaved);
        Assert.True(result.SceneReloaded);
        Assert.False(project.Dirty);
        string scene = Text(rig, "res://scenes/level.wscn");
        Assert.Contains("Empty", scene, StringComparison.Ordinal);                  // the edit made before the move was kept
        Assert.Contains("res://props/crate.glb|" + Uid, scene, StringComparison.Ordinal);
        Assert.Contains("Empty", project.World.Roots().Select(project.World.GetName));
    }

    [Fact]
    public void AMoveThatIsNotTrivialOrWhereTheSceneHasChangesAsksFirst()
    {
        using var rig = new ProjectRig();
        SceneUsingBox(rig, keepOpen: true);
        EditorProject project = rig.Project;
        rig.Write("game/a.txt", "a");
        rig.Write("game/d/b.txt", "b");

        // A file the open scene names always asks, so does a folder and so do several files.
        Assert.True(project.Browser.BeginMove([("res://models/box.glb", "res://props/crate.glb")]));
        Assert.NotNull(project.Browser.PendingMove);
        project.Browser.CancelMove();
        Assert.True(project.Browser.BeginMove([("res://d", "res://e")]));
        Assert.NotNull(project.Browser.PendingMove);
        project.Browser.CancelMove();
        Assert.True(project.Browser.BeginMove([("res://a.txt", "res://a2.txt"), ("res://d/b.txt", "res://d/b2.txt")]));
        Assert.NotNull(project.Browser.PendingMove);
        project.Browser.CancelMove();

        // A scene with changes asks for what it names...
        _ = project.CreateEmpty();
        Assert.True(project.Browser.BeginMove([("res://models/box.glb", "res://props/crate.glb")]));
        Assert.True(project.Browser.PendingMove!.SavesOpenScene);
        project.Browser.CancelMove();

        // ...and has nothing to do with another file: that one moves, and the changes are still there and still unsaved.
        Assert.True(project.Browser.BeginMove([("res://a.txt", "res://a2.txt")]));
        Assert.Null(project.Browser.PendingMove);
        Assert.True(File.Exists(Physical(rig, "res://a2.txt")));
        Assert.True(project.Dirty);
        Assert.DoesNotContain("Empty", Text(rig, "res://scenes/level.wscn"), StringComparison.Ordinal);
        Assert.Contains("Empty", project.World.Roots().Select(project.World.GetName));
    }

    [Fact]
    public void AFileThatWasJustMadeGetsItsNameWithNoQuestionAndNothingIsForgotten()
    {
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;
        project.SaveSceneAs("res://scenes/level");
        _ = project.CreateEmpty();                                                     // unsaved
        AssetBrowserModel browser = project.Browser;

        Assert.NotNull(browser.Create(AssetTemplates.Find("material")!));
        browser.Prompt!.Text = "Lacquer";
        Assert.True(browser.AcceptRename());

        Assert.Null(browser.PendingMove);
        Assert.True(File.Exists(Physical(rig, "res://Lacquer.wmat")));
        Assert.True(project.Dirty);
        Assert.True(project.History.CanUndo);                                          // the entity can still be taken back
    }

    [Fact]
    public void SavingTheSceneCanChangeThePreviewAndThenNothingMoves()
    {
        using var rig = new ProjectRig();
        rig.Write("game/models/box.glb", "not a real model");
        rig.Write("game/models/box.glb.wimp", $"<Import uid=\"{Uid}\"/>");
        EditorProject project = rig.Project;
        project.NotifyAssetsChanged();
        project.SaveSceneAs("res://scenes/level");                                    // a scene that does not name the model yet...
        _ = project.CreateModel("res://models/box.glb", default);                     // ...until an unsaved edit does
        MoveDialogModel dialog = Dialog(rig, "res://models/box.glb", "res://props/crate.glb");
        Assert.Empty(dialog.Preview.Changes);
        dialog.SaveSceneConsent = true;

        MoveResult changed = dialog.Apply();

        Assert.Equal(MoveOutcome.Changed, changed.Outcome);
        Assert.True(changed.SceneSaved);
        Assert.DoesNotContain("nothing was changed", changed.Message, StringComparison.OrdinalIgnoreCase);   // the scene was written
        Assert.True(File.Exists(Physical(rig, "res://models/box.glb")));
        Assert.Single(dialog.Preview.Changes);                                         // the dialog now shows the scene
        Assert.False(dialog.Consent);

        MoveResult result = dialog.Apply();
        Assert.True(result.Success, result.Message);
        Assert.True(result.SceneReloaded);
        Assert.Contains("res://props/crate.glb|" + Uid, Text(rig, "res://scenes/level.wscn"), StringComparison.Ordinal);
    }

    [Fact]
    public void ASceneWithNoFileThatUsesTheFileIsRefusedUntilItIsSaved()
    {
        using var rig = new ProjectRig();
        SceneUsingBox(rig, "res://models/a&b.glb");                                  // a name that the scene text writes as a&amp;b
        EditorProject project = rig.Project;
        _ = project.CreateModel("res://models/a&b.glb", default);                     // an untitled scene that holds the model
        MoveDialogModel dialog = Dialog(rig, "res://models/a&b.glb", "res://props/crate.glb");

        Assert.Contains("not been saved", dialog.Blocker, StringComparison.Ordinal);
        MoveResult result = dialog.Apply();
        Assert.Equal(MoveOutcome.Refused, result.Outcome);
        Assert.True(File.Exists(Physical(rig, "res://models/a&b.glb")));

        // Another file does not matter to it, not even one whose name starts with the same text.
        rig.Write("game/models/a&b.glb.bak", "o");
        Assert.True(Dialog(rig, "res://models/a&b.glb.bak", "res://models/other.bak").Apply().Success);
    }

    [Fact]
    public void ASceneThatCannotBeReadAgainIsClosedWithItsContentInItsFile()
    {
        using var rig = new ProjectRig();
        SceneUsingBox(rig, keepOpen: true);
        EditorProject project = rig.Project;
        MoveDialogModel dialog = Dialog(rig, "res://models/box.glb", "res://props/crate.glb");
        dialog.AfterMove = () => File.WriteAllText(Physical(rig, "res://scenes/level.wscn"), "not a scene at all");   // whatever breaks it between the move and the reading

        MoveResult result = dialog.Apply();

        Assert.True(result.Success, result.Message);
        Assert.False(result.SceneReloaded);
        Assert.Contains("could not be read again", result.Message, StringComparison.Ordinal);
        Assert.Null(project.ScenePath);                                               // closed: a Save cannot write the stale paths over it
        Assert.Empty(project.World.Roots());
        Assert.False(project.History.CanUndo);
    }

    [Fact]
    public void AFailedMoveStillReadsAgainAScenesFileThatIsNotWhatItWas()
    {
        using var rig = new ProjectRig();
        SceneUsingBox(rig, keepOpen: true);
        EditorProject project = rig.Project;
        MoveDialogModel dialog = Dialog(rig, "res://models/box.glb", "res://props/crate.glb");
        // Something writes the scene between the check and the move, and the move then fails: the file differs from what the editor holds, so it is read again whatever the outcome.
        dialog.BeforeRun = () =>
        {
            File.AppendAllText(Physical(rig, "res://scenes/level.wscn"), "\n");
            rig.Write("game/props/crate.glb", "in the way");
        };

        MoveResult result = dialog.Apply();

        Assert.Equal(MoveOutcome.Failed, result.Outcome);
        Assert.Contains("exist", result.Message, StringComparison.Ordinal);
        Assert.True(result.SceneReloaded);                                           // what is in memory is what is in the file again
        Assert.True(File.Exists(Physical(rig, "res://models/box.glb")));               // nothing moved
        Assert.Empty(result.Moved);
        Assert.False(rig.Project.ImportGate.IsHeld);
    }

    // ---- What goes wrong -------------------------------------------------------------------------------------------------------------

    [Fact]
    public void AMoveThatFailsAfterThePreviewMovesNothingAndSaysSo()
    {
        using var rig = new ProjectRig();
        rig.Write("game/a/first.txt", "1");
        rig.Write("game/a/second.txt", "2");
        var dialog = new MoveDialogModel(rig.Project, [("res://a/first.txt", "res://b/first.txt"), ("res://a/second.txt", "res://b/second.txt")]);
        Assert.True(dialog.Preview.CanApply);
        dialog.BeforeRun = () => rig.Write("game/b/second.txt", "in the way");          // appears between the check and the move

        MoveResult result = dialog.Apply();

        Assert.Equal(MoveOutcome.Failed, result.Outcome);
        Assert.Empty(result.Moved);
        Assert.Equal(["res://a/first.txt", "res://a/second.txt"], result.NotMoved);
        Assert.Contains("exist", result.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(Physical(rig, "res://a/first.txt")));                   // all or nothing: the first did not go either
        Assert.False(File.Exists(Physical(rig, "res://b/first.txt")));
        Assert.False(rig.Project.ImportGate.IsHeld);
    }

    [Fact]
    public void TheGateIsHeldWhileTheFilesMoveAndGivenBack()
    {
        using var rig = new ProjectRig();
        rig.Write("game/a.txt", "a");
        MoveDialogModel dialog = Dialog(rig, "res://a.txt", "res://b.txt");
        bool heldDuring = false;
        dialog.BeforeRun = () => heldDuring = rig.Project.ImportGate.IsHeld;

        Assert.True(dialog.Apply().Success);

        Assert.True(heldDuring);
        Assert.False(rig.Project.ImportGate.IsHeld);
    }

    [Fact]
    public void ACaseOnlyRenameWorksThroughATemporaryNameThatKeepsItsExtension()
    {
        using var rig = new ProjectRig();
        SceneUsingBox(rig);
        MoveDialogModel dialog = Dialog(rig, "res://models/box.glb", "res://models/Box.glb");

        Assert.Null(rig.Project.Browser.RenameProblem("res://models/box.glb", "Box.glb"));
        MovePreview preview = dialog.Preview;
        Assert.True(preview.CanApply);
        Assert.Empty(preview.Warnings);                                               // not "changes extension": the names compared are the final ones
        (string temporary, string final) = Assert.Single(preview.CaseSteps);
        Assert.Equal("res://models/Box.glb", final);
        Assert.Matches(@"^res://models/Box\.moving-[0-9a-f]{8}\.glb$", temporary);      // the marker is before the extension: a file left there is still a model
        Assert.Equal("res://models/Box.glb", Assert.Single(preview.Changes).New);        // the person reads the name asked for

        MoveResult result = dialog.Apply();

        Assert.True(result.Success, result.Message);
        Assert.Equal([("res://models/box.glb", "res://models/Box.glb")], result.Moved);
        Assert.Equal(["Box.glb", "Box.glb.wimp"], Directory.GetFiles(Physical(rig, "res://models")).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Contains("res://models/Box.glb|" + Uid, Text(rig, "res://scenes/level.wscn"), StringComparison.Ordinal);
    }

    [Fact]
    public void ACaseOnlyRenameOfAFolderIsRefusedWhenHiddenFilesWouldKeepTheOldOne()
    {
        using var rig = new ProjectRig();
        rig.Write("game/Props/a.txt", "a");
        Assert.True(Dialog(rig, "res://Props", "res://props").Preview.CanApply);
        rig.Write("game/Props/.DS_Store", "junk");

        MovePreview preview = Dialog(rig, "res://Props", "res://props").Preview;

        MoveRefusal refusal = Assert.Single(preview.Refused);
        Assert.Contains(".DS_Store", refusal.Reason, StringComparison.Ordinal);
        Assert.Contains("two steps", refusal.Reason, StringComparison.Ordinal);
        Assert.True(File.Exists(Physical(rig, "res://Props/a.txt")));
    }

    [Fact]
    public void AFileStrandedUnderATemporaryNameStaysAnAssetOfItsKind()
    {
        using var rig = new ProjectRig();
        SceneUsingBox(rig);
        MoveDialogModel dialog = Dialog(rig, "res://scenes/level.wscn", "res://scenes/Level.wscn");
        MovePreview preview = dialog.Preview;

        (string temporary, _) = Assert.Single(preview.CaseSteps);

        Assert.True(AssetFormats.Scene.Matches(temporary), temporary);               // not level.wscn.moving-xx: the second step failing leaves a scene
        Assert.EndsWith(".wscn", temporary, StringComparison.Ordinal);
    }

    [Fact]
    public void ANameThatIsTakenOrTooCloseToOneThatIsIsRefusedWithAClearMessage()
    {
        using var rig = new ProjectRig();
        rig.Write("game/a.txt", "a");
        rig.Write("game/b.txt", "b");
        rig.Write("game/Cap.txt", "c");
        rig.Write("game/caf\u00e9.txt", "composed");
        AssetBrowserModel browser = rig.Project.Browser;

        Assert.Contains("already in", browser.RenameProblem("res://a.txt", "b.txt"), StringComparison.Ordinal);
        Assert.Contains("too close to Cap.txt", browser.RenameProblem("res://a.txt", "cap.txt"), StringComparison.Ordinal);   // two files on Linux, one on Windows and macOS
        Assert.Contains("too close", browser.RenameProblem("res://a.txt", "café.txt"), StringComparison.Ordinal);       // the other Unicode form of an accent
        Assert.Contains("already its name", browser.RenameProblem("res://a.txt", "a.txt"), StringComparison.Ordinal);
        Assert.NotNull(browser.RenameProblem("res://a.txt", "x/y.txt"));
        Assert.NotNull(browser.RenameProblem("res://a.txt", ""));
        Assert.Null(browser.RenameProblem("res://a.txt", "c.txt"));
        Assert.Null(browser.RenameProblem("res://Cap.txt", "cap.txt"));                // the file itself: only its case changes
        Assert.Null(browser.ProblemWith("res://", "BAR.TXT"));                                // an unused name is fine
        string? nextToB = browser.ProblemWith("res://", "B.txt");                                                             // a new file next to b.txt
        Assert.True(nextToB is not null && (nextToB.Contains("too close", StringComparison.Ordinal) || nextToB.Contains("already in", StringComparison.Ordinal)), nextToB);   // two files on Linux, the same file on Windows and macOS

        MoveDialogModel dialog = Dialog(rig, "res://a.txt", "res://b.txt");
        MoveRefusal refusal = Assert.Single(dialog.Preview.Refused);
        Assert.Contains("b.txt is already in res://", refusal.Reason, StringComparison.Ordinal);
        Assert.False(dialog.CanApply);
        Assert.Equal(MoveOutcome.Refused, dialog.Apply().Outcome);
        Assert.Equal("a", File.ReadAllText(Physical(rig, "res://a.txt")));

        // Moving into a folder with a name that differs from one in it only by case.
        rig.Write("game/dir/A.TXT", "x");
        Assert.Contains("too close to A.TXT", Assert.Single(Dialog(rig, "res://a.txt", "res://dir/a.txt").Preview.Refused).Reason, StringComparison.Ordinal);

        // Two files of a move that end up with the same name, and a folder into itself.
        rig.Write("game/x/same.txt", "1");
        rig.Write("game/y/same.txt", "2");
        var both = new MoveDialogModel(rig.Project, [("res://x/same.txt", "res://z/same.txt"), ("res://y/same.txt", "res://z/same.txt")]);
        Assert.NotEmpty(both.Preview.Refused);
        Assert.Contains("into itself", Assert.Single(Dialog(rig, "res://x", "res://x/inner").Preview.Refused).Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void NamesAndPathsThatAreTooLongAreRefusedBeforeAnythingMoves()
    {
        using var rig = new ProjectRig();
        rig.Write("game/a.txt", "a");

        // With its .wimp settings the name must stay under 255 bytes; no file system takes more.
        MoveRefusal refusal = Assert.Single(Dialog(rig, "res://a.txt", "res://" + new string('x', 247) + ".txt").Preview.Refused);

        Assert.Contains("too long", refusal.Reason, StringComparison.Ordinal);
        Assert.Contains("too long", rig.Project.Browser.RenameProblem("res://a.txt", new string('x', 247) + ".txt"), StringComparison.Ordinal);
        Assert.Null(rig.Project.Browser.RenameProblem("res://a.txt", new string('x', 240) + ".txt"));
    }

    [Fact]
    public void TheCacheAManifestAReadOnlyPlaceAndAPathThatIsNotOneAreRefused()
    {
        using var rig = new ProjectRig();
        rig.Write("game/imported/index.xml", "<Imports/>");
        rig.Write("game/game.wgam", "<Game name=\"G\" version=\"1.0.0\" identifier=\"g.g\"/>");
        rig.Write("game/a.txt", "a");

        Assert.Contains("import cache", Assert.Single(Dialog(rig, "res://imported/index.xml", "res://x.xml").Preview.Refused).Reason, StringComparison.Ordinal);
        Assert.Contains("import cache", Assert.Single(Dialog(rig, "res://a.txt", "res://imported/a.txt").Preview.Refused).Reason, StringComparison.Ordinal);
        Assert.Contains("manifest", Assert.Single(Dialog(rig, "res://game.wgam", "res://other.wgam").Preview.Refused).Reason, StringComparison.Ordinal);
        Assert.Contains("manifest", Assert.Single(Dialog(rig, "res://packages/scene/mod.wmod", "res://packages/scene/m.wmod").Preview.Refused).Reason, StringComparison.Ordinal);
        Assert.Contains("read-only", Assert.Single(Dialog(rig, "mod://scene/main.luau", "res://main.luau").Preview.Refused).Reason, StringComparison.Ordinal);
        Assert.Contains("read-only", Assert.Single(Dialog(rig, "res://a.txt", "mod://scene/a.txt").Preview.Refused).Reason, StringComparison.Ordinal);
        Assert.Contains("root", Assert.Single(Dialog(rig, "res://", "res://x").Preview.Refused).Reason, StringComparison.Ordinal);
        Assert.Contains("not a path", Assert.Single(Dialog(rig, "/etc/passwd", "res://x").Preview.Refused).Reason, StringComparison.Ordinal);
        Assert.Contains("not there", Assert.Single(Dialog(rig, "res://nothing.txt", "res://x.txt").Preview.Refused).Reason, StringComparison.Ordinal);
        Assert.True(File.Exists(Physical(rig, "res://a.txt")));
    }

    [Fact]
    public void AFolderOfMoreThanTheLimitIsRefused()
    {
        using var rig = new ProjectRig();
        for (int i = 0; i <= MoveDialogModel.MaxFiles; i++)
        {
            rig.Write($"game/many/f{i:D3}.txt", "x");
        }

        MoveRefusal refusal = Assert.Single(Dialog(rig, "res://many", "res://more").Preview.Refused);

        Assert.Contains($"more than {MoveDialogModel.MaxFiles} files", refusal.Reason, StringComparison.Ordinal);
        Assert.True(Directory.Exists(Physical(rig, "res://many")));
    }

    [Fact]
    public void AFolderThatIsOrHoldsALinkIsNotMoved()
    {
        using var rig = new ProjectRig();
        string outside = Path.Combine(rig.Root, "shared");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "lib.txt"), "library");
        rig.Write("game/own/a.txt", "a");
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(rig.Root, "game", "linked"), outside);
            Directory.CreateSymbolicLink(Path.Combine(rig.Root, "game", "own", "inner"), outside);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            return;   // this system gives no links to this account (Windows without the privilege): nothing to check here
        }

        Assert.Contains("link", Assert.Single(Dialog(rig, "res://linked", "res://renamed").Preview.Refused).Reason, StringComparison.Ordinal);
        Assert.Contains("link", Assert.Single(Dialog(rig, "res://own", "res://own2").Preview.Refused).Reason, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(outside, "lib.txt")));
    }

    [Fact]
    public void MovingAcrossAPackageBoundaryWarns()
    {
        using var rig = new ProjectRig();
        rig.Write("game/packages/scene/extra.txt", "e");

        MovePreview preview = Dialog(rig, "res://packages/scene/extra.txt", "res://extra.txt").Preview;

        Assert.True(preview.CanApply, string.Join("; ", preview.Refused.Select(r => r.Reason)));
        Assert.Contains("the package scene to the game folder", Assert.Single(preview.Warnings), StringComparison.Ordinal);
        Assert.False(preview.IsTrivial);
    }

    [Fact]
    public void ASubAssetCannotBeMovedOnItsOwn()
    {
        using var rig = new ProjectRig();
        rig.Write("game/models/car.glb", "model");
        rig.Write("game/models/car.glb.wimp", "<Import uid=\"uid://0000000000abd\"/>");
        rig.Write("game/imported/models/car.glb.wmdl", "artifact");
        rig.Write("game/imported/models/car.glb/0.wtex", "texture");
        rig.Write("game/imported/index.xml",
            "<Imports version=\"6\"><Import source=\"models/car.glb\" artifact=\"imported/models/car.glb.wmdl\" key=\"k\">"
            + "<SubAsset name=\"texture/albedo\" path=\"imported/models/car.glb/0.wtex\"/></Import></Imports>");
        rig.Write("game/materials/m.wmat", "<Material version=\"1\" uid=\"uid://0000000000ddd\" Albedo=\"res://imported/models/car.glb/0.wtex\"/>\n");
        AssetBrowserModel browser = rig.Project.Browser;

        MoveDialogModel dialog = Dialog(rig, "res://imported/models/car.glb/0.wtex", "res://textures/0.wtex");
        Assert.Contains("car.glb", Assert.Single(dialog.Preview.Refused).Reason, StringComparison.Ordinal);
        Assert.False(browser.BeginRename("res://imported/models/car.glb/0.wtex"));
        Assert.Null(browser.Prompt);
        Assert.Contains("car.glb", browser.Notice, StringComparison.Ordinal);

        // The model takes its imported files with it, into the folder of its new name, and what names one of them follows.
        MoveDialogModel model = Dialog(rig, "res://models/car.glb", "res://models/van.glb");
        MoveChange change = Assert.Single(model.Preview.Changes);
        Assert.Equal(("res://materials/m.wmat", "res://imported/models/van.glb/0.wtex"), (change.Document, change.New));
        MoveResult result = model.Apply();
        Assert.True(result.Success, result.Message);
        Assert.True(File.Exists(Physical(rig, "res://imported/models/van.glb/0.wtex")));
        Assert.True(File.Exists(Physical(rig, "res://imported/models/van.glb.wmdl")));
        Assert.False(Directory.Exists(Physical(rig, "res://imported/models/car.glb")));
        Assert.Contains("res://imported/models/van.glb/0.wtex", Text(rig, "res://materials/m.wmat"), StringComparison.Ordinal);
    }

    [Fact]
    public void AMoveThatWasCutShortIsFinishedByMovingItAgain()
    {
        using var rig = new ProjectRig();
        rig.Write("game/a.txt", "a");
        rig.Write("game/a.txt.wimp", "<Import uid=\"uid://0000000000eee\"/>");
        rig.Write("game/scenes/s.wscn", "<Scene version=\"2\" uid=\"uid://0000000000fff\"><Entity name=\"x\"><ModelRenderer Model=\"res://b.txt|uid://0000000000eee\"/></Entity></Scene>");
        File.Move(Physical(rig, "res://a.txt"), Physical(rig, "res://b.txt"));       // what a crash left: the file moved, its settings did not
        rig.Project.NotifyAssetsChanged();

        MoveDialogModel dialog = Dialog(rig, "res://a.txt", "res://b.txt");
        Assert.True(dialog.Preview.CanApply, string.Join("; ", dialog.Preview.Refused.Select(r => r.Reason)));
        MoveResult result = dialog.Apply();

        Assert.True(result.Success, result.Message);
        Assert.True(File.Exists(Physical(rig, "res://b.txt.wimp")));
        Assert.False(File.Exists(Physical(rig, "res://a.txt.wimp")));
    }

    [Fact]
    public void NothingMovesWhilePlayingOrWhileAnImportRuns()
    {
        using var rig = new ProjectRig();
        rig.Write("game/a.txt", "a");
        AssetBrowserModel browser = rig.Project.Browser;
        MoveDialogModel dialog = Dialog(rig, "res://a.txt", "res://b.txt");

        Assert.True(rig.Project.ImportGate.TryEnter());
        try
        {
            MoveResult busy = dialog.Apply();
            Assert.Equal(MoveOutcome.Refused, busy.Outcome);
            Assert.Contains("import is running", busy.Message, StringComparison.Ordinal);
            Assert.True(rig.Project.ImportGate.IsHeld);                              // the gate is the importer's: not taken, not given back
            Assert.False(browser.BeginMoveInto(["res://a.txt"], "res://"));
            Assert.Null(browser.PendingMove);
        }
        finally
        {
            rig.Project.ImportGate.Exit();
        }

        Assert.True(rig.Project.Play());
        MoveResult playing = dialog.Apply();
        Assert.Equal(MoveOutcome.Refused, playing.Outcome);
        Assert.Contains("Stop the game", playing.Message, StringComparison.Ordinal);
        Assert.False(browser.BeginRename("res://a.txt"));
        Assert.False(browser.BeginMoveInto(["res://a.txt"], "res://"));
        rig.Project.Stop();
        Assert.True(File.Exists(Physical(rig, "res://a.txt")));
        Assert.True(Dialog(rig, "res://a.txt", "res://b.txt").Apply().Success);
    }

    // ---- The browser -----------------------------------------------------------------------------------------------------------------

    [Fact]
    public void ARenameEditsTheNameWithoutItsExtensionUnlessAskedTo()
    {
        using var rig = new ProjectRig();
        rig.Write("game/a.txt", "a");
        rig.Write("game/dir/in/z.txt", "k");
        AssetBrowserModel browser = rig.Project.Browser;

        Assert.True(browser.BeginRename("res://a.txt"));
        NamePrompt prompt = browser.Prompt!;
        Assert.Equal(PromptKind.Rename, prompt.Kind);
        Assert.Equal("a", prompt.Text);                                               // the base name is what is edited
        Assert.Equal(".txt", prompt.Suffix);
        prompt.Text = "renamed";
        Assert.Equal("renamed.txt", prompt.FileName);
        Assert.Null(prompt.Warning);

        // Changing the extension is a choice of its own, with its warning.
        prompt.ChangeExtension = true;
        Assert.Equal("renamed.txt", prompt.Text);
        prompt.Text = "renamed.png";
        Assert.Contains("extension changes from .txt to .png", prompt.Warning, StringComparison.Ordinal);
        prompt.Text = "renamed.txt";
        prompt.ChangeExtension = false;
        Assert.Equal("renamed", prompt.Text);

        // Nothing names it: it is done at once, and the row stays selected under its new name.
        Assert.Equal("res://a.txt", browser.AcceptPrompt());
        Assert.Null(browser.PendingMove);
        Assert.True(File.Exists(Physical(rig, "res://renamed.txt")));
        Assert.Equal(["res://renamed.txt"], browser.Selected);

        // A folder asks first, and its dialog is made lazily: nothing is looked at until it is wanted.
        Assert.True(browser.BeginMoveInto(["res://renamed.txt", "res://dir"], "res://dir/in"));
        Assert.False(File.Exists(Physical(rig, "res://dir/in/renamed.txt")));
        MoveDialogModel pending = Assert.IsType<MoveDialogModel>(browser.PendingMove);
        Assert.False(pending.IsPrepared);
        Assert.NotEmpty(pending.Preview.Refused);                                      // the folder into itself, and it says why
        Assert.True(pending.IsPrepared);
        browser.CancelMove();
        Assert.Null(browser.PendingMove);
    }

    [Fact]
    public void ADropOnTheFolderAFileIsAlreadyInDoesNothing()
    {
        using var rig = new ProjectRig();
        rig.Write("game/dir/a.txt", "a");
        rig.Write("game/dir/sub/b.txt", "b");
        AssetBrowserModel browser = rig.Project.Browser;

        Assert.False(browser.BeginMoveInto(["res://dir/a.txt"], "res://dir"));          // already there: no dialog, no refusal
        Assert.Null(browser.PendingMove);
        Assert.False(browser.BeginMoveInto(["res://dir/sub"], "res://dir/sub/"));        // a folder dropped on itself
        Assert.Null(browser.PendingMove);

        // A folder and a file in it dropped together are the folder.
        Directory.CreateDirectory(Physical(rig, "res://dir/other"));
        Assert.True(browser.BeginMoveInto(["res://dir/sub/b.txt", "res://dir/sub"], "res://dir/other"));
        MoveDialogModel dialog = Assert.IsType<MoveDialogModel>(browser.PendingMove);
        Assert.Equal([("res://dir/sub", "res://dir/other/sub")], dialog.Requested);
        browser.CancelMove();

        // A folder dropped on one of its own children is refused with the reason, not moved.
        Assert.True(browser.BeginMoveInto(["res://dir"], "res://dir/sub"));
        Assert.Contains("into itself", Assert.Single(browser.PendingMove!.Preview.Refused).Reason, StringComparison.Ordinal);
        Assert.True(File.Exists(Physical(rig, "res://dir/a.txt")));
    }

    [Fact]
    public void ADropOfAFileThatSomethingNamesAsksFirstAndKeepsAskingWhenThePreviewChanges()
    {
        using var rig = new ProjectRig();
        SceneUsingBox(rig);
        rig.Write("game/dir/keep.txt", "k");
        AssetBrowserModel browser = rig.Project.Browser;

        Assert.True(browser.BeginMoveInto(["res://models/box.glb"], "res://dir"));
        MoveDialogModel pending = Assert.IsType<MoveDialogModel>(browser.PendingMove);
        Assert.NotEmpty(pending.Preview.Changes);
        Assert.True(File.Exists(Physical(rig, "res://models/box.glb")));

        // The files change while the dialog is open: it is not the move that was agreed to, and the dialog stays with the new preview.
        rig.Write("game/scenes/other.wscn", "<Scene version=\"2\" uid=\"uid://0000000000fff\"><Entity name=\"y\"><ModelRenderer Model=\"res://models/box.glb\"/></Entity></Scene>");
        MoveResult changed = browser.ConfirmMove()!;
        Assert.Equal(MoveOutcome.Changed, changed.Outcome);
        Assert.Same(pending, browser.PendingMove);
        Assert.Equal(2, pending.Preview.Changes.Count);

        MoveResult result = browser.ConfirmMove()!;
        Assert.True(result.Success, result.Message);
        Assert.Null(browser.PendingMove);
        Assert.True(File.Exists(Physical(rig, "res://dir/box.glb")));
        Assert.Contains("res://dir/box.glb", Text(rig, "res://scenes/other.wscn"), StringComparison.Ordinal);
    }
}
