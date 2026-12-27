using System;
using System.IO;
using System.Linq;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Core.Assets;
using Weft.Editor.Assets;
using Weft.Host;
using Weft.Native.Stb;
using Weft.Native.Tests;
using Xunit;
using KtxApi = Weft.Native.Ktx.Ktx;

namespace Weft.Editor.Tests;

/// <summary>
/// Deleting from the asset browser: the plan lists everything that goes and everything that names it before anything is touched, the importer (not the browser) removes what it made, and what must not go is refused.
/// </summary>
[Collection("editor")]
public sealed class AssetDeleteTests
{
    private static string Game(ProjectRig rig) => Path.Combine(rig.Root, "game");

    private static string Physical(ProjectRig rig, string virtualPath) => Path.Combine(Game(rig), virtualPath["res://".Length..].Replace('/', Path.DirectorySeparatorChar));

    /// <summary>A scene file that names the model, made by the editor as a person would, and the scene closed.</summary>
    private static void SceneUsing(ProjectRig rig, string model, string scene)
    {
        rig.Write("game/" + model["res://".Length..], "not a real model");
        EditorProject project = rig.Project;
        project.CreateModel(model, default);
        project.SaveSceneAs(scene);
        project.NewScene();
        project.NotifyAssetsChanged();
    }

    [Fact]
    public void DeleteListsTheReferencesBeforeAnythingGoes()
    {
        using var rig = new ProjectRig(script: "local m = 'res://models/box.glb'\nprint(m)");
        SceneUsing(rig, "res://models/box.glb", "res://scenes/level");
        rig.Write("game/game.wgam", "<Game name=\"G\" version=\"1.0.0\" identifier=\"g.g\"><EntryScene path=\"scenes/level.wscn\"/></Game>");
        AssetBrowserModel browser = rig.Project.Browser;

        DeletePlan model = browser.PlanDelete(["res://models/box.glb"]);

        Assert.True(model.CanDelete);
        Assert.Equal(["res://models/box.glb"], model.Files);
        DeleteReference scene = Assert.Single(model.References, r => r.Kind == ReferenceKind.Attribute);
        Assert.Equal("res://scenes/level.wscn", scene.Document);
        Assert.Equal("ModelRenderer", scene.Element);
        Assert.Equal("Model", scene.Attribute);
        Assert.True(scene.Line > 0);
        Assert.Equal("res://models/box.glb", scene.Target);
        DeleteReference script = Assert.Single(model.References, r => r.Kind == ReferenceKind.Script);   // scripts are listed apart: they are never rewritten
        Assert.Equal("mod://scene/main.luau", script.Document);               // the address the game uses for a package's file
        Assert.Equal("", script.Attribute);
        Assert.True(File.Exists(Physical(rig, "res://models/box.glb")));                                      // a plan deletes nothing
        Assert.True(File.Exists(Physical(rig, "res://scenes/level.wscn")));

        // The game's manifest names the scene by a path it cannot follow: that is listed too, as what it is.
        DeletePlan level = browser.PlanDelete(["res://scenes/level.wscn"]);
        DeleteReference manifest = Assert.Single(level.References);
        Assert.Equal(ReferenceKind.Manifest, manifest.Kind);
        Assert.Equal("res://game.wgam", manifest.Document);
        Assert.Equal("EntryScene", manifest.Element);

        // A reference inside a file that goes too is not a reference that breaks.
        DeletePlan both = browser.PlanDelete(["res://models/box.glb", "res://scenes/level.wscn"]);
        Assert.DoesNotContain(both.References, r => r.Document == "res://scenes/level.wscn");
        Assert.Equal(["res://models/box.glb", "res://scenes/level.wscn"], both.Files);
    }

    [Fact]
    public void ConfirmingDeletesTheFilesAndOnlyThen()
    {
        using var rig = new ProjectRig();
        rig.Write("game/a.txt", "a");
        rig.Write("game/b.txt", "b");
        AssetBrowserModel browser = rig.Project.Browser;

        Assert.False(browser.BeginDelete());                                  // nothing selected
        Assert.Contains("Select", browser.Notice, StringComparison.Ordinal);
        browser.Click("res://a.txt");
        Assert.True(browser.BeginDelete());
        Assert.NotNull(browser.PendingDelete);
        Assert.True(File.Exists(Physical(rig, "res://a.txt")));
        browser.CancelDelete();
        Assert.Null(browser.PendingDelete);
        Assert.True(File.Exists(Physical(rig, "res://a.txt")));
        Assert.Null(browser.ConfirmDelete());

        Assert.True(browser.BeginDelete());
        DeleteResult result = browser.ConfirmDelete()!;
        Assert.True(result.Success);
        Assert.Equal(["res://a.txt"], result.Deleted);
        Assert.False(File.Exists(Physical(rig, "res://a.txt")));
        Assert.True(File.Exists(Physical(rig, "res://b.txt")));
        Assert.DoesNotContain("a.txt", browser.Entries.Select(e => e.Name));  // the rows were rebuilt
        Assert.Empty(browser.Selected);
        Assert.Contains("Deleted 1 file", browser.Notice, StringComparison.Ordinal);
    }

    [Fact]
    public void DeleteRemovesTheSidecarAndTheArtifact()
    {
        NativeRequirements.Require(typeof(Stbi).Assembly, "stb_image");
        NativeRequirements.Require(typeof(KtxApi).Assembly, "ktx");
        using var rig = new ProjectRig();
        File.WriteAllBytes(Path.Combine(Game(rig), "shade.png"), TestAssets.Png(40));
        File.WriteAllBytes(Path.Combine(Game(rig), "keep.png"), TestAssets.Png(90));
        ImportedProject.Mark(rig.Project);
        string artifact = Physical(rig, "res://imported/shade.png.wtex");
        Assert.True(File.Exists(artifact));
        Assert.True(File.Exists(Physical(rig, "res://shade.png.wimp")));
        AssetUid uid = rig.Project.Session.World.Assets!.UidOf("res://shade.png");
        Assert.False(uid.IsNone);
        AssetBrowserModel browser = rig.Project.Browser;

        DeletePlan plan = browser.PlanDelete(["res://shade.png"]);
        Assert.Equal(["res://shade.png"], plan.Files);
        Assert.Equal(["res://shade.png.wimp"], plan.Sidecars);
        Assert.Equal(["res://imported/shade.png.wtex"], plan.Artifacts);       // said before it happens, though the browser deletes none of it

        DeleteResult result = browser.Delete(plan);

        Assert.True(result.Success, result.Message);
        Assert.False(File.Exists(Physical(rig, "res://shade.png")));
        Assert.False(File.Exists(Physical(rig, "res://shade.png.wimp")));
        Assert.False(File.Exists(artifact));                                    // the importer removed it
        Assert.Equal(1, result.ArtifactsRemoved);
        Assert.DoesNotContain(AssetImporter.LoadIndex(rig.Project.Session.Files!), e => e.Source == "shade.png");
        Assert.Null(rig.Project.Session.World.Assets!.PathOf(uid));              // and the list of UIDs forgot it
        Assert.True(File.Exists(Physical(rig, "res://keep.png")));              // the other asset is untouched
        Assert.True(File.Exists(Physical(rig, "res://imported/keep.png.wtex")));
        Assert.False(rig.Project.ImportGate.IsHeld);
    }

    [Fact]
    public void ASourceWithSubAssetsTakesThemWithIt()
    {
        using var rig = new ProjectRig();
        rig.Write("game/models/car.glb", "model");
        rig.Write("game/models/car.glb.wimp", "<Import uid=\"uid://0000000000abc\"/>");
        rig.Write("game/imported/models/car.glb.wmdl", "artifact");
        rig.Write("game/imported/models/car.glb/0.wtex", "texture");
        rig.Write("game/imported/index.xml",
            "<Imports version=\"6\"><Import source=\"models/car.glb\" artifact=\"imported/models/car.glb.wmdl\" key=\"k\">"
            + "<SubAsset name=\"texture/albedo\" path=\"imported/models/car.glb/0.wtex\"/></Import></Imports>");
        AssetBrowserModel browser = rig.Project.Browser;

        DeletePlan plan = browser.PlanDelete(["res://models/car.glb"]);
        Assert.Equal(["res://imported/models/car.glb.wmdl", "res://imported/models/car.glb/0.wtex"], plan.Artifacts);
        DeleteResult result = browser.Delete(plan);

        Assert.True(result.Success, result.Message);
        Assert.False(File.Exists(Physical(rig, "res://models/car.glb.wimp")));
        Assert.False(File.Exists(Physical(rig, "res://imported/models/car.glb.wmdl")));
        Assert.False(File.Exists(Physical(rig, "res://imported/models/car.glb/0.wtex")));
        Assert.False(Directory.Exists(Physical(rig, "res://imported/models/car.glb")));      // and the folder the importer made for it
        Assert.Empty(AssetImporter.LoadIndex(rig.Project.Session.Files!));
    }

    [Fact]
    public void AFolderGoesWithEverythingInItAndTheUnionOfTheReferences()
    {
        using var rig = new ProjectRig();
        SceneUsing(rig, "res://props/box.glb", "res://scenes/level");
        rig.Write("game/props/deep/leaf.txt", "leaf");
        rig.Write("game/props/box.glb.wimp", "<Import uid=\"uid://0000000000abc\"/>");
        rig.Write("game/props/readme.txt", "r");
        AssetBrowserModel browser = rig.Project.Browser;

        DeletePlan plan = browser.PlanDelete(["res://props"]);

        Assert.True(plan.CanDelete);
        Assert.Equal(["res://props/box.glb", "res://props/deep/leaf.txt", "res://props/readme.txt"], plan.Files);
        Assert.Equal(["res://props/box.glb.wimp"], plan.Sidecars);
        Assert.Equal(["res://props/deep", "res://props"], plan.Folders);        // deepest first
        Assert.Single(plan.References, r => r.Document == "res://scenes/level.wscn" && r.Target == "res://props/box.glb");

        // Selecting the folder and a file in it is the folder.
        Assert.Equal(["res://props"], AssetBrowserModel.TopLevelOf(["res://props/readme.txt", "res://props", "res://props"]));
        Assert.Equal(["res://props-2/a", "res://props"], AssetBrowserModel.TopLevelOf(["res://props-2/a", "res://props"]));

        DeleteResult result = browser.Delete(plan);
        Assert.True(result.Success, result.Message);
        Assert.False(Directory.Exists(Physical(rig, "res://props")));
        Assert.Contains("3 files and 2 folders", result.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(Physical(rig, "res://scenes/level.wscn")));
    }

    [Fact]
    public void TheOpenSceneCannotBeDeleted()
    {
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;
        project.CreateEmpty();
        project.SaveSceneAs("res://scenes/level");
        AssetBrowserModel browser = project.Browser;

        DeletePlan plan = browser.PlanDelete(["res://scenes/level.wscn"]);
        Assert.False(plan.CanDelete);
        Assert.Contains("open scene", Assert.Single(plan.Refused).Reason, StringComparison.Ordinal);
        Assert.False(browser.PlanDelete(["res://scenes"]).CanDelete);          // nor the folder that holds it
        DeleteResult result = browser.Delete(plan);
        Assert.Empty(result.Deleted);
        Assert.True(File.Exists(Physical(rig, "res://scenes/level.wscn")));

        // Opened by its UID it is the same file.
        AssetUid uid = AuthoredAssets.ReadUid(File.ReadAllBytes(Physical(rig, "res://scenes/level.wscn")));
        project.NewScene();
        project.OpenScene(uid.ToString());
        Assert.False(browser.PlanDelete(["res://scenes/level.wscn"]).CanDelete);

        project.NewScene();
        Assert.True(browser.PlanDelete(["res://scenes/level.wscn"]).CanDelete);   // closed: it can go
    }

    [Fact]
    public void WhatBelongsToTheImporterTheManifestsAndReadOnlyPackagesAreRefused()
    {
        using var rig = new ProjectRig();
        rig.Write("game/imported/index.xml", "<Imports/>");
        rig.Write("game/game.wgam", "<Game name=\"G\" version=\"1.0.0\" identifier=\"g.g\"/>");
        rig.Write("game/a.txt", "a");
        AssetBrowserModel browser = rig.Project.Browser;

        Assert.Contains("import cache", Assert.Single(browser.PlanDelete(["res://imported"]).Refused).Reason, StringComparison.Ordinal);
        Assert.False(browser.PlanDelete(["res://imported/index.xml"]).CanDelete);
        Assert.False(browser.PlanDelete(["res://packages/scene/imported"]).CanDelete);
        Assert.Contains("manifest", Assert.Single(browser.PlanDelete(["res://game.wgam"]).Refused).Reason, StringComparison.Ordinal);
        Assert.Contains("manifest", Assert.Single(browser.PlanDelete(["res://packages/scene/mod.wmod"]).Refused).Reason, StringComparison.Ordinal);
        string outside = Path.Combine(rig.Root, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "main.luau"), "x");
        rig.Project.Session.Files!.Mount("mod://ext", new DirectorySource(outside));
        Assert.Contains("read-only", Assert.Single(browser.PlanDelete(["mod://ext/main.luau"]).Refused).Reason, StringComparison.Ordinal);
        // A package of the game is read through mod:// and written through its folder: the same file.
        Assert.Equal(["res://packages/scene/main.luau"], browser.PlanDelete(["mod://scene/main.luau"]).Files);
        Assert.Contains("root", Assert.Single(browser.PlanDelete(["res://"]).Refused).Reason, StringComparison.Ordinal);
        Assert.Contains("not there", Assert.Single(browser.PlanDelete(["res://nothing.txt"]).Refused).Reason, StringComparison.Ordinal);
        Assert.False(browser.PlanDelete([]).CanDelete);

        // One refusal refuses the whole plan: nothing is deleted.
        DeletePlan mixed = browser.PlanDelete(["res://a.txt", "res://game.wgam"]);
        Assert.False(mixed.CanDelete);
        DeleteResult result = browser.Delete(mixed);
        Assert.Empty(result.Deleted);
        Assert.True(File.Exists(Physical(rig, "res://a.txt")));

        // A folder that holds a package says so.
        DeletePlan package = browser.PlanDelete(["res://packages/scene"]);
        Assert.True(package.CanDelete);
        Assert.Contains("package", Assert.Single(package.Warnings), StringComparison.Ordinal);
    }

    [Fact]
    public void NothingIsDeletedWhilePlayingOrWhileAnImportRuns()
    {
        using var rig = new ProjectRig();
        rig.Write("game/a.txt", "a");
        AssetBrowserModel browser = rig.Project.Browser;
        DeletePlan plan = browser.PlanDelete(["res://a.txt"]);

        Assert.True(rig.Project.ImportGate.TryEnter());
        try
        {
            DeleteResult busy = browser.Delete(plan);
            Assert.Empty(busy.Deleted);
            Assert.Contains("import is running", busy.Message, StringComparison.Ordinal);
            Assert.True(rig.Project.ImportGate.IsHeld);                         // the gate is the importer's: it was not taken or given back
        }
        finally
        {
            rig.Project.ImportGate.Exit();
        }

        Assert.True(rig.Project.Play());
        DeleteResult playing = browser.Delete(plan);
        Assert.Empty(playing.Deleted);
        Assert.Contains("stop the game", playing.Message, StringComparison.Ordinal);
        rig.Project.Stop();
        Assert.True(File.Exists(Physical(rig, "res://a.txt")));
        Assert.True(browser.Delete(plan).Success);
    }

    [Fact]
    public void AFileThatCannotBeDeletedStaysAndIsReported()
    {
        using var rig = new ProjectRig();
        rig.Write("game/dir/keep.txt", "k");
        rig.Write("game/dir/go.txt", "g");
        AssetBrowserModel browser = rig.Project.Browser;
        DeletePlan plan = browser.PlanDelete(["res://dir"]);
        // A plan made earlier, for a file that has gone meanwhile, is not a failure: it is gone.
        File.Delete(Physical(rig, "res://dir/go.txt"));

        // The file is held open without sharing (Windows refuses to delete it; elsewhere a delete works, which is the other half of the claim).
        using var held = new FileStream(Physical(rig, "res://dir/keep.txt"), FileMode.Open, FileAccess.Read, FileShare.None);
        DeleteResult result = browser.Delete(plan);
        if (OperatingSystem.IsWindows())
        {
            Assert.False(result.Success);
            Assert.True(File.Exists(Physical(rig, "res://dir/keep.txt")));
            Assert.True(Directory.Exists(Physical(rig, "res://dir")));           // the folder with something left in it stays
            Assert.Equal("res://dir/keep.txt", Assert.Single(result.Failed).Path);
        }
        else
        {
            Assert.True(result.Success, result.Message);
        }
    }

    [Fact]
    public void EveryFileOfABigFolderIsLookedForInOneSearch()
    {
        const int Count = 3000;
        using var rig = new ProjectRig(script: $"print('res://many/f{Count - 1}.txt')");
        for (int i = 0; i < Count; i++)
        {
            rig.Write($"game/many/f{i}.txt", "x");
        }

        rig.Project.NotifyAssetsChanged();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        DeletePlan plan = rig.Project.Browser.PlanDelete(["res://many"]);
        watch.Stop();

        Assert.Equal(Count, plan.Files.Count);
        Assert.Empty(plan.NotChecked);
        Assert.Equal($"res://many/f{Count - 1}.txt", Assert.Single(plan.References).Target);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"{watch.Elapsed}");    // a search for each took about 5 ms in this empty project
    }

    [Fact]
    public void WhatTheOpenSceneNamesAndWasNotSavedIsListed()
    {
        using var rig = new ProjectRig();
        rig.Write("game/models/box.glb", "not a real model");
        rig.Write("game/models/other.glb", "not a real model");
        EditorProject project = rig.Project;
        project.NotifyAssetsChanged();
        project.CreateModel("res://models/box.glb", default);

        DeleteReference unsaved = Assert.Single(project.Browser.PlanDelete(["res://models/box.glb"]).References);        // the scene has no file yet
        Assert.Equal("the open scene (not saved yet)", unsaved.Document);
        Assert.Equal(("ModelRenderer", "Model"), (unsaved.Element, unsaved.Attribute));

        project.SaveSceneAs("res://scenes/level");
        project.CreateModel("res://models/other.glb", default);
        DeletePlan plan = project.Browser.PlanDelete(["res://models"]);
        Assert.Equal(["res://models/box.glb", "res://models/other.glb"], plan.References.Select(r => r.Target).Order(StringComparer.Ordinal));   // the saved one once
        Assert.All(plan.References, r => Assert.Equal("res://scenes/level.wscn", r.Document));
    }

    [Fact]
    public void ADocumentThatCannotBeReadIsSaidToBeUnchecked()
    {
        using var rig = new ProjectRig();
        rig.Write("game/a.txt", "a");
        rig.Write("game/scenes/broken.wscn", "<Scene version=\"1\"><Entity name=\"x\" Model=\"res://a.txt\"><unclosed></Scene>");
        DeletePlan plan = rig.Project.Browser.PlanDelete(["res://a.txt"]);

        Assert.True(plan.CanDelete);                                            // a warning, not a reason to refuse
        Assert.Contains("res://scenes/broken.wscn", Assert.Single(plan.NotChecked), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("res://shared")]
    [InlineData("res://art")]
    public void DeletingALinkToAFolderLeavesWhatItLeadsTo(string target)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Creating a symbolic link needs a privilege on Windows.");
        using var rig = new ProjectRig();
        string library = Path.Combine(rig.Root, "library");
        Directory.CreateDirectory(Path.Combine(library, "deep"));
        File.WriteAllText(Path.Combine(library, "a.txt"), "a");
        File.WriteAllText(Path.Combine(library, "deep", "b.txt"), "b");
        rig.Write("game/art/own.txt", "own");
        string link = target == "res://art" ? Path.Combine(Game(rig), "art", "shared") : Path.Combine(Game(rig), "shared");
        Directory.CreateSymbolicLink(link, library);
        AssetBrowserModel browser = rig.Project.Browser;

        DeletePlan plan = browser.PlanDelete([target]);
        DeleteResult result = browser.Delete(plan);

        Assert.True(result.Success, result.Message);
        Assert.DoesNotContain(plan.Files, f => f.Contains("shared", StringComparison.Ordinal));
        Assert.Contains(plan.Warnings, w => w.Contains("shared is a link", StringComparison.Ordinal));
        Assert.False(Directory.Exists(link));
        Assert.True(File.Exists(Path.Combine(library, "a.txt")));
        Assert.True(File.Exists(Path.Combine(library, "deep", "b.txt")));
        Assert.Equal(target == "res://shared", Directory.Exists(Path.Combine(Game(rig), "art")));
    }

    [Fact]
    public void AFileThatWasNotInTheListStaysWithItsFolder()
    {
        using var rig = new ProjectRig();
        rig.Write("game/dir/a.txt", "a");
        rig.Write("game/dir/deep/b.txt", "b");
        AssetBrowserModel browser = rig.Project.Browser;
        DeletePlan plan = browser.PlanDelete(["res://dir"]);
        rig.Write("game/dir/deep/later.txt", "made while the question was open");

        DeleteResult result = browser.Delete(plan);

        Assert.False(result.Success);
        Assert.True(File.Exists(Physical(rig, "res://dir/deep/later.txt")));
        Assert.False(File.Exists(Physical(rig, "res://dir/a.txt")));
        Assert.Equal("res://dir/deep", Assert.Single(result.Failed).Path);
        Assert.Contains("not in the list", result.Failed[0].Message, StringComparison.Ordinal);
    }
}
