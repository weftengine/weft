using System;
using System.Collections.Generic;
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
/// What the asset browser shows and does, with a real project and no window: the rows of a folder (what is listed and what is not, in what order), sub-assets, the selection, the import status, and making folders
/// and documents. Deleting is in <see cref="AssetDeleteTests"/>.
/// </summary>
[Collection("editor")]
public sealed class AssetBrowserModelTests
{
    private static AssetBrowserModel Browser(ProjectRig rig) => rig.Project.Browser;

    private static string Game(ProjectRig rig) => Path.Combine(rig.Root, "game");

    /// <summary>The status of the file, waited for: the browser looks at it on a worker.</summary>
    internal static AssetStatus? StatusOf(AssetBrowserModel browser, string path)
    {
        AssetStatus? status = null;
        Assert.True(System.Threading.SpinWait.SpinUntil(() => (status = browser.StatusOf(path)) is not null, TimeSpan.FromSeconds(60)));
        return status;
    }

    private static string[] Names(AssetBrowserModel browser) => [.. browser.Entries.Select(e => e.Name)];

    [Fact]
    public void ThePanelLooksAsItWasLeftInTheNextRunOfTheEditor()
    {
        using var rig = new ProjectRig();
        AssetBrowserModel browser = Browser(rig);
        string folder = Path.Combine(rig.Root, "editor");
        string file = Path.Combine(folder, EditorPreferences.FileName);
        EditorPreferences first = EditorPreferences.Open(folder);
        first.CaptureFrom(browser);
        first.Flush();
        Assert.False(File.Exists(file));                    // as it is at first: nothing to write

        foreach (BrowserSort sort in Enum.GetValues<BrowserSort>())
        {
            (browser.View, browser.TileSize, browser.Sort, browser.Descending) = (BrowserView.List, 72f, sort, true);
            first.CaptureFrom(browser);
            first.Flush();
            (browser.View, browser.TileSize, browser.Sort, browser.Descending) = (BrowserView.Grid, 96f, BrowserSort.Name, false);
            EditorPreferences.Open(folder).ApplyTo(browser);
            Assert.Equal((BrowserView.List, 72f, sort, true), (browser.View, browser.TileSize, browser.Sort, browser.Descending));
        }
    }

    [Fact]
    public void FoldersComeFirstAndSidecarsAreHidden()
    {
        using var rig = new ProjectRig();
        rig.Write("game/zeta.txt", "z");
        rig.Write("game/Alpha.wscn", "<Scene version=\"1\"/>");
        rig.Write("game/models/car.glb", "x");
        rig.Write("game/models/car.glb.wimp", "<Import uid=\"uid://0000000000abc\"/>");
        rig.Write("game/b/inner.txt", "i");
        rig.Write("game/.git/config", "hidden");
        rig.Write("game/.hidden.txt", "hidden");
        rig.Write("game/imported/index.xml", "<Imports/>");
        AssetBrowserModel browser = Browser(rig);

        // Folders by name (the package folder of the rig, b, models), then the files by name; no dot-names, no sidecars, no import cache.
        Assert.Equal(["b", "models", "packages", "Alpha.wscn", "zeta.txt"], Names(browser));
        Assert.All(browser.Entries.Take(3), e => Assert.True(e.IsFolder));
        Assert.Equal(["car.glb"], browser.Navigate("res://models") ? Names(browser) : []);
    }

    [Fact]
    public void WhatARowIsComesFromTheFormatTable()
    {
        using var rig = new ProjectRig();
        string[] files = ["a.wscn", "a.wprf", "a.wmat", "a.wdat", "a.wcur", "a.wloc", "a.wfnt", "a.wphy", "a.wsfx", "a.wfx", "a.glb", "a.png", "a.ogg", "a.slang", "a.luau", "a.js", "a.xml", "a.ttf", "a.html", "a.css", "a.txt", "noext"];
        foreach (string file in files)
        {
            rig.Write("game/" + file, "x");
        }

        Dictionary<string, BrowserEntry> rows = Browser(rig).Entries.Where(e => !e.IsFolder).ToDictionary(e => e.Name);
        Assert.Equal(BrowserIcon.Scene, rows["a.wscn"].Icon);
        Assert.True(rows["a.wscn"].IsScene);
        Assert.True(rows["a.wscn"].IsAuthored);
        Assert.Equal("Scene", rows["a.wscn"].KindLabel);
        Assert.Equal(BrowserIcon.Prefab, rows["a.wprf"].Icon);
        Assert.Equal(BrowserIcon.Material, rows["a.wmat"].Icon);
        Assert.Equal(BrowserIcon.Data, rows["a.wdat"].Icon);
        Assert.Equal(BrowserIcon.Curve, rows["a.wcur"].Icon);
        Assert.Equal(BrowserIcon.Strings, rows["a.wloc"].Icon);
        Assert.Equal(BrowserIcon.Font, rows["a.wfnt"].Icon);
        Assert.Equal(BrowserIcon.PhysicsMaterial, rows["a.wphy"].Icon);
        Assert.Equal(BrowserIcon.SoundEvent, rows["a.wsfx"].Icon);
        Assert.Equal(BrowserIcon.Effect, rows["a.wfx"].Icon);
        Assert.Equal("Particle effect", rows["a.wfx"].KindLabel);
        Assert.True(rows["a.wfx"].IsAuthored);
        Assert.Equal("Sound event", rows["a.wsfx"].KindLabel);
        Assert.True(rows["a.wsfx"].IsAuthored);
        Assert.True(rows["a.wprf"].IsPrefab);
        Assert.Equal("Prefab", rows["a.wprf"].KindLabel);
        Assert.Equal(BrowserIcon.Model, rows["a.glb"].Icon);
        Assert.Equal(BrowserIcon.Texture, rows["a.png"].Icon);
        Assert.Equal(BrowserIcon.Sound, rows["a.ogg"].Icon);
        Assert.Equal(BrowserIcon.Shader, rows["a.slang"].Icon);
        Assert.Equal(BrowserIcon.Script, rows["a.luau"].Icon);
        Assert.Equal(BrowserIcon.Script, rows["a.js"].Icon);
        Assert.Equal("JavaScript", rows["a.js"].KindLabel);
        Assert.True(rows["a.js"].IsTextSource);
        Assert.Equal(BrowserIcon.Document, rows["a.xml"].Icon);
        Assert.Equal(BrowserIcon.Font, rows["a.ttf"].Icon);
        Assert.Equal(BrowserIcon.Document, rows["a.html"].Icon);
        Assert.Equal(BrowserIcon.Document, rows["a.css"].Icon);
        Assert.Equal(BrowserIcon.Other, rows["a.txt"].Icon);
        Assert.Equal("TXT file", rows["a.txt"].KindLabel);
        Assert.Equal("File", rows["noext"].KindLabel);
        Assert.False(rows["a.glb"].IsAuthored);
        Assert.Equal(1, rows["a.glb"].Size);
        Assert.All(rows.Values, r => Assert.True(r.CanWrite));
    }

    [Fact]
    public void FilterAndSortAreStable()
    {
        using var rig = new ProjectRig();
        rig.Write("game/b.png", "12345");
        rig.Write("game/a.wscn", "1");
        rig.Write("game/C.png", "123");
        rig.Write("game/c2.png", "123");
        rig.Write("game/d.luau", "");
        AssetBrowserModel browser = Browser(rig);
        string[] FileNames() => [.. browser.Entries.Where(e => !e.IsFolder).Select(e => e.Name)];

        Assert.Equal(["a.wscn", "b.png", "C.png", "c2.png", "d.luau"], FileNames());     // by name, not case-sensitive
        browser.Descending = true;
        Assert.Equal(["d.luau", "c2.png", "C.png", "b.png", "a.wscn"], FileNames());
        browser.Descending = false;
        browser.Sort = BrowserSort.Size;
        Assert.Equal(["d.luau", "a.wscn", "C.png", "c2.png", "b.png"], FileNames());      // by size, equal sizes by name
        browser.Sort = BrowserSort.Kind;
        Assert.Equal(["d.luau", "b.png", "C.png", "c2.png", "a.wscn"], FileNames());      // "Luau script" < "PNG image" < "Scene"; folders stay first
        Assert.True(browser.Entries[0].IsFolder);

        browser.Sort = BrowserSort.Name;
        browser.Filter = "PNG";
        Assert.Equal(["b.png", "C.png", "c2.png"], Names(browser));                         // folders are filtered by name too
        browser.Filter = "c.";
        Assert.Equal(["C.png"], FileNames());
        browser.Filter = "";
        Assert.Equal(5, FileNames().Length);
    }

    [Fact]
    public void TheImportCacheIsNeverListedOrEntered()
    {
        using var rig = new ProjectRig();
        rig.Write("game/imported/index.xml", "<Imports/>");
        rig.Write("game/imported/models/car.glb.wmdl", "x");
        rig.Write("game/packages/scene/imported/index.xml", "<Imports/>");
        rig.Write("game/models/imported/keep.txt", "an ordinary folder that happens to be called imported");
        AssetBrowserModel browser = Browser(rig);

        Assert.DoesNotContain("imported", Names(browser));
        Assert.False(browser.Navigate("res://imported"));
        Assert.False(browser.Navigate("res://imported/models"));
        Assert.Equal("res://", browser.Folder);
        Assert.True(browser.Navigate("res://packages/scene"));
        Assert.DoesNotContain("imported", Names(browser));
        Assert.True(browser.Navigate("res://models"));
        Assert.Contains("imported", Names(browser));                       // only the cache of a root or of a package is hidden

        Assert.True(AssetBrowserModel.IsInCache("res://imported/models/car.glb.wmdl"));
        Assert.True(AssetBrowserModel.IsInCache("res://packages/scene/imported"));
        Assert.True(AssetBrowserModel.IsInCache("mod://scene/imported/index.xml"));
        Assert.True(AssetBrowserModel.IsInCache("res://.git/config"));
        Assert.False(AssetBrowserModel.IsInCache("res://models/imported/keep.txt"));
        Assert.False(AssetBrowserModel.IsInCache("res://models"));
    }

    [Fact]
    public void NavigationKeepsToFoldersThatExist()
    {
        using var rig = new ProjectRig();
        rig.Write("game/a/b/c.txt", "c");
        AssetBrowserModel browser = Browser(rig);

        Assert.False(browser.CanGoUp);
        Assert.False(browser.GoUp());
        Assert.False(browser.Navigate("res://nothing"));
        Assert.False(browser.Navigate("res://a/b/c.txt"));                  // a file is not a folder
        Assert.True(browser.Navigate("res://a/b/"));
        Assert.Equal("res://a/b", browser.Folder);
        Assert.Equal(["res://", "a", "b"], browser.Breadcrumbs.Select(b => b.Label));
        Assert.Equal(["res://", "res://a", "res://a/b"], browser.Breadcrumbs.Select(b => b.Folder));
        Assert.True(browser.GoUp());
        Assert.Equal("res://a", browser.Folder);

        Assert.Equal(OpenOutcome.EnteredFolder, browser.Open("res://a/b"));
        browser.Filter = "zzz";
        Assert.True(browser.Navigate("res://a"));
        Assert.Equal("", browser.Filter);                                   // a new folder starts unfiltered

        // The folder is deleted from under the browser: the nearest one above stands in.
        Assert.True(browser.Navigate("res://a/b"));
        Directory.Delete(Path.Combine(Game(rig), "a", "b"), recursive: true);
        rig.Project.NotifyAssetsChanged();
        Assert.Equal("res://a", browser.Folder);
        Assert.Contains("mod://scene", browser.Roots);
    }

    [Fact]
    public void ARootThatIsAPackageOfTheGameIsListedAndWritesThroughItsFolder()
    {
        using var rig = new ProjectRig();
        AssetBrowserModel browser = Browser(rig);

        Assert.Equal("res://", browser.Roots[0]);
        Assert.Contains("mod://scene", browser.Roots);
        Assert.True(browser.Navigate("mod://scene"));
        Assert.True(AssetBrowserModel.IsRoot(browser.Folder));
        BrowserEntry script = Assert.Single(browser.Entries, e => e.Name == "main.luau");
        Assert.True(script.CanWrite);
        Assert.Equal("res://packages/scene/main.luau", browser.WritableAlias("mod://scene/main.luau"));
        Assert.Equal("res://packages/scene/main.luau", browser.ResolveWritable("mod://scene/main.luau"));
        Assert.Equal("mod://scene/main.luau", browser.ViewAlias("res://packages/scene/main.luau"));
        Assert.Null(browser.ReadOnlyReason("mod://scene/main.luau"));
        Assert.True(browser.CanCreateHere(out _));

        // Making a folder through the package's view makes it in the package's folder.
        Assert.Equal("mod://scene/New Folder", browser.CreateFolder());
        Assert.True(Directory.Exists(Path.Combine(Game(rig), "packages", "scene", "New Folder")));
    }

    [Fact]
    public void AModThatIsNotAFolderOfTheGameStaysReadOnlyWithAReason()
    {
        using var rig = new ProjectRig();
        string outside = Path.Combine(rig.Root, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "main.luau"), "x");
        rig.Project.Session.Files!.Mount("mod://ext", new DirectorySource(outside));
        AssetBrowserModel browser = Browser(rig);

        Assert.True(browser.Navigate("mod://ext"));
        BrowserEntry script = Assert.Single(browser.Entries, e => e.Name == "main.luau");
        Assert.False(script.CanWrite);
        Assert.Null(browser.WritableAlias("mod://ext/main.luau"));
        Assert.Equal("mod://ext/main.luau", browser.ResolveWritable("mod://ext/main.luau"));
        Assert.Contains("read-only", browser.ReadOnlyReason("mod://ext/main.luau"), StringComparison.Ordinal);
        Assert.False(browser.CanCreateHere(out string reason));
        Assert.Contains("read-only", reason, StringComparison.Ordinal);
        Assert.False(browser.BeginNewFolder());
        Assert.NotEmpty(browser.Notice);
    }

    [Fact]
    public void SubAssetsAreReadOnlyRowsUnderTheirModelAndGoWithIt()
    {
        using var rig = new ProjectRig();
        rig.Write("game/models/car.glb", "model");
        rig.Write("game/models/van.glb", "model");
        rig.Write("game/imported/models/car.glb.wmdl", "artifact");
        rig.Write("game/imported/models/car.glb/0.wtex", "texture");
        rig.Write("game/imported/index.xml",
            "<Imports version=\"6\"><Import source=\"models/car.glb\" artifact=\"imported/models/car.glb.wmdl\" key=\"k\">"
            + "<SubAsset name=\"texture/albedo\" path=\"imported/models/car.glb/0.wtex\"/></Import></Imports>");
        AssetBrowserModel browser = Browser(rig);
        Assert.True(browser.Navigate("res://models"));

        Assert.True(browser.HasSubAssets("res://models/car.glb"));
        Assert.False(browser.HasSubAssets("res://models/van.glb"));
        Assert.Equal(["car.glb", "van.glb"], Names(browser));                  // collapsed: just the models
        browser.SetExpanded("res://models/car.glb", true);
        Assert.Equal(["car.glb", "texture/albedo", "van.glb"], Names(browser));
        BrowserEntry sub = browser.Entries[1];
        Assert.True(sub.IsSubAsset);
        Assert.Equal("res://imported/models/car.glb/0.wtex", sub.Path);
        Assert.Equal("res://models/car.glb", sub.Owner);
        Assert.False(sub.CanWrite);
        Assert.Equal(BrowserIcon.Texture, sub.Icon);
        Assert.Equal("res://models/car.glb", browser.OwnerOf(sub.Path));

        // A sub-asset can be carried (a texture field takes it) but never deleted by itself.
        browser.Click(sub.Path);
        Assert.Equal(new BrowserDrag("ASSET", sub.Path), browser.DragOf(sub.Path));
        DeletePlan plan = browser.PlanDelete([sub.Path]);
        Assert.False(plan.CanDelete);
        Assert.Contains("car.glb", Assert.Single(plan.Refused).Reason, StringComparison.Ordinal);
        browser.SetExpanded("res://models/car.glb", false);
        Assert.Equal(["car.glb", "van.glb"], Names(browser));
        Assert.False(browser.IsSelected(sub.Path));                          // the row went away, so the selection dropped it
    }

    [Fact]
    public void ClickCtrlAndShiftSelectLikeAFileManager()
    {
        using var rig = new ProjectRig();
        foreach (string name in new[] { "a", "b", "c", "d", "e" })
        {
            rig.Write($"game/{name}.txt", name);
        }

        AssetBrowserModel browser = Browser(rig);
        int changes = 0;
        browser.SelectionChanged += () => changes++;
        string P(string name) => $"res://{name}.txt";

        browser.Click(P("b"));
        Assert.Equal([P("b")], browser.Selected);
        Assert.Equal(P("b"), browser.Active);
        browser.Click(P("d"), shift: true);
        Assert.Equal([P("b"), P("c"), P("d")], browser.Selected);          // the range in the order shown
        Assert.Equal(P("d"), browser.Active);
        browser.Click(P("e"), ctrl: true);
        Assert.Equal([P("b"), P("c"), P("d"), P("e")], browser.Selected);
        browser.Click(P("c"), ctrl: true);
        Assert.Equal([P("b"), P("d"), P("e")], browser.Selected);          // toggled off
        browser.Click(P("a"), ctrl: true);
        browser.Click(P("c"), ctrl: true, shift: true);                    // adds a..c to what was selected
        Assert.Equal([P("b"), P("d"), P("e"), P("a"), P("c")], browser.Selected);

        browser.Click(P("e"));
        Assert.Equal([P("e")], browser.Selected);
        Assert.Equal(new BrowserDrag("ASSET", P("e")), browser.DragOf(P("e")));
        browser.Click(P("a"), ctrl: true);
        Assert.Equal(new BrowserDrag("ASSETS", P("e") + "\n" + P("a")), browser.DragOf(P("a")));
        Assert.Equal([P("e"), P("a")], browser.DragOf(P("a")).Paths);
        Assert.Equal(new BrowserDrag("ASSET", P("c")), browser.DragOf(P("c")));   // dragging a row that is not selected carries only it

        browser.Click("res://nothing.txt");                                // not listed: nothing happens
        Assert.Equal(2, browser.Selected.Count);
        browser.SelectAll();
        Assert.Equal(browser.Entries.Count, browser.Selected.Count);
        browser.ClearSelection();
        Assert.Empty(browser.Selected);
        Assert.Null(browser.Active);
        Assert.True(changes > 5);

        // What is filtered out, or gone, drops out of the selection.
        browser.Select([P("a"), P("b")]);
        browser.Filter = "a.";
        Assert.Equal([P("a")], browser.Selected);
        File.Delete(Path.Combine(Game(rig), "a.txt"));
        rig.Project.NotifyAssetsChanged();
        Assert.Empty(browser.Selected);
    }

    [Fact]
    public void ADoubleClickOpensAFolderOrAScene()
    {
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;
        project.CreateEmpty();
        project.SaveSceneAs("res://scenes/level");
        project.NewScene();
        rig.Write("game/scenes/broken.wscn", "this is not a scene");
        rig.Write("game/notes.txt", "n");
        AssetBrowserModel browser = Browser(rig);

        Assert.Equal(OpenOutcome.EnteredFolder, browser.Open("res://scenes"));
        Assert.Equal("res://scenes", browser.Folder);
        Assert.Equal(OpenOutcome.OpenedScene, browser.Open("res://scenes/level.wscn"));
        Assert.Equal("res://scenes/level.wscn", project.ScenePath);
        Assert.Equal(OpenOutcome.Failed, browser.Open("res://scenes/broken.wscn"));
        Assert.Contains("could not be opened", browser.Notice, StringComparison.Ordinal);
        Assert.Equal("res://scenes/level.wscn", project.ScenePath);          // the open scene is as it was
        Assert.True(browser.Navigate("res://"));
        Assert.Equal(OpenOutcome.Nothing, browser.Open("res://notes.txt"));
        Assert.Equal(OpenOutcome.Nothing, browser.Open("res://not-listed.txt"));
    }

    [Fact]
    public void ADoubleClickOpensAGraphInItsEditorAndATextSourceInTheSystemsApplication()
    {
        using var rig = new ProjectRig();
        rig.Write("game/lit.vshd", "<VisualShader/>");
        rig.Write("game/walk.wagh", "<AnimationGraph/>");
        rig.Write("game/main.luau", "print(1)");
        rig.Write("game/lit.slang", "// shader");
        rig.Write("game/data.xml", "<a></a>");
        rig.Write("game/ui.html", "<!DOCTYPE html>");
        rig.Write("game/ui.css", "body {}");
        rig.Write("game/app.js", "1");
        rig.Write("game/notes.txt", "n");
        AssetBrowserModel browser = Browser(rig);
        Assert.True(browser.Navigate("res://"));
        var shaders = new List<string>();
        var animations = new List<string>();
        var external = new List<string>();
        var skeletons = new List<string>();
        var curves = new List<string>();
        var handlers = new OpenHandlers(shaders.Add, animations.Add, external.Add, OpenSkeleton: skeletons.Add, OpenCurve: curves.Add);
        rig.Write("game/hop.wcur", "<Curve version=\"1\"><Key time=\"0\" value=\"0\"/></Curve>");
        rig.Write("game/body.wskl", "<Skeleton version=\"1\"><Joint name=\"root\"/></Skeleton>");
        Assert.True(browser.Navigate("res://"));

        Assert.Equal(OpenOutcome.OpenedSkeleton, browser.Open("res://body.wskl", handlers));
        Assert.Equal("res://body.wskl", Assert.Single(skeletons));
        Assert.Equal(OpenOutcome.OpenedCurve, browser.Open("res://hop.wcur", handlers));
        Assert.Equal("res://hop.wcur", Assert.Single(curves));
        Assert.Equal(OpenOutcome.OpenedVisualShader, browser.Open("res://lit.vshd", handlers));
        Assert.Equal(OpenOutcome.OpenedAnimationGraph, browser.Open("res://walk.wagh", handlers));
        foreach (string text in new[] { "main.luau", "lit.slang", "data.xml", "ui.html", "ui.css", "app.js" })
        {
            Assert.Equal(OpenOutcome.OpenedExternally, browser.Open("res://" + text, handlers));
        }

        Assert.Equal(OpenOutcome.Nothing, browser.Open("res://notes.txt", handlers));                  // no format knows it
        Assert.Equal(["res://lit.vshd"], shaders);                                                       // the editors get the virtual path
        Assert.Equal(["res://walk.wagh"], animations);
        Assert.Equal(["main.luau", "lit.slang", "data.xml", "ui.html", "ui.css", "app.js"], external.Select(Path.GetFileName));   // the system gets the real one
        Assert.All(external, p => Assert.True(File.Exists(p), p));
        Assert.Equal(Path.GetFullPath(Path.Combine(rig.Root, "game", "main.luau")), Path.GetFullPath(external[0]));

        // Without the hook a row needs, nothing happens.
        Assert.Equal(OpenOutcome.Nothing, browser.Open("res://lit.vshd"));
        Assert.Equal(OpenOutcome.Nothing, browser.Open("res://main.luau", new OpenHandlers(shaders.Add, animations.Add)));
        Assert.Single(shaders);
    }

    [Fact]
    public void ImportStatusIsLookedAtWhenFilesChangeAndNotByTheClock()
    {
        NativeRequirements.Require(typeof(Stbi).Assembly, "stb_image");
        NativeRequirements.Require(typeof(KtxApi).Assembly, "ktx");
        using var rig = new ProjectRig();
        rig.Write("game/notes.txt", "n");
        File.WriteAllBytes(Path.Combine(Game(rig), "shade.png"), TestAssets.Png(40));
        ImportedProject.Mark(rig.Project);
        File.WriteAllBytes(Path.Combine(Game(rig), "fresh.png"), TestAssets.Png(90));
        AssetBrowserModel browser = Browser(rig);

        Assert.Null(browser.StatusOf("res://shade.png"));                 // not looked at yet: it hashes the file, on a worker
        Assert.NotNull(browser.StatusWork);
        Assert.Equal(AssetStatus.UpToDate, StatusOf(browser, "res://shade.png"));
        Assert.Equal(AssetStatus.NotImported, StatusOf(browser, "res://fresh.png"));
        Assert.Equal(AssetStatus.NotImportable, StatusOf(browser, "res://notes.txt"));
        Assert.Null(browser.StatusWork);
        Assert.Equal("imported", AssetBrowserModel.StatusText(AssetStatus.UpToDate));
        Assert.Equal("", AssetBrowserModel.StatusText(AssetStatus.NotImportable));

        // The file changes on disk: nothing is looked at again until something says the files changed, not by the clock.
        File.WriteAllBytes(Path.Combine(Game(rig), "shade.png"), TestAssets.Png(200));
        browser.Tick(1000);
        Assert.Equal(AssetStatus.UpToDate, browser.StatusOf("res://shade.png"));
        rig.Project.NotifyAssetsChanged();
        Assert.Null(browser.StatusOf("res://shade.png"));
        Assert.Equal(AssetStatus.Stale, StatusOf(browser, "res://shade.png"));

        // What was seen of the files before they changed is not taken for how they are now.
        rig.Project.NotifyAssetsChanged();
        Assert.Null(browser.StatusOf("res://shade.png"));
        Assert.True(System.Threading.SpinWait.SpinUntil(() => browser.StatusWork!.IsCompleted, TimeSpan.FromSeconds(60)));
        rig.Project.NotifyAssetsChanged();
        Assert.Null(browser.StatusOf("res://shade.png"));
        Assert.True(System.Threading.SpinWait.SpinUntil(() => browser.StatusWork!.IsCompleted, TimeSpan.FromSeconds(60)));
        _ = StatusOf(browser, "res://shade.png");

        // While an importer runs nothing is read.
        rig.Project.NotifyAssetsChanged();
        Assert.True(rig.Project.ImportGate.TryEnter());
        try
        {
            Assert.Null(browser.StatusOf("res://shade.png"));
            Assert.Null(browser.StatusWork);
        }
        finally
        {
            rig.Project.ImportGate.Exit();
        }
    }

    [Fact]
    public void ReimportingMakesAChangedAssetUpToDateAndRefusesWhatNoImporterTakes()
    {
        NativeRequirements.Require(typeof(Stbi).Assembly, "stb_image");
        NativeRequirements.Require(typeof(KtxApi).Assembly, "ktx");
        using var rig = new ProjectRig();
        rig.Write("game/notes.txt", "n");
        File.WriteAllBytes(Path.Combine(Game(rig), "shade.png"), TestAssets.Png(40));
        ImportedProject.Mark(rig.Project);
        AssetBrowserModel browser = Browser(rig);
        _ = StatusOf(browser, "res://shade.png");
        Assert.True(browser.CanReimport("res://shade.png"));
        _ = StatusOf(browser, "res://notes.txt");
        Assert.False(browser.CanReimport("res://notes.txt"));
        Assert.False(browser.Reimport("res://notes.txt"));
        Assert.Contains("not something an importer takes", browser.Notice, StringComparison.Ordinal);

        File.WriteAllBytes(Path.Combine(Game(rig), "shade.png"), TestAssets.Png(200));
        rig.Project.NotifyAssetsChanged();
        Assert.Equal(AssetStatus.Stale, StatusOf(browser, "res://shade.png"));

        Assert.True(browser.Reimport("res://shade.png"));       // on a worker: it returns at once
        Assert.Contains("Importing", browser.Notice, StringComparison.Ordinal);
        Assert.True(rig.Project.Job!.Wait(TimeSpan.FromSeconds(60)));
        rig.Project.Update(0f);
        browser.Tick(1.0);
        Assert.Contains("again", browser.Notice, StringComparison.Ordinal);
        Assert.Equal(AssetStatus.UpToDate, StatusOf(browser, "res://shade.png"));
        Assert.False(rig.Project.ImportGate.IsHeld);

        Assert.True(rig.Project.ImportGate.TryEnter());
        try
        {
            Assert.False(browser.CanReimport("res://shade.png"));
            Assert.False(browser.Reimport("res://shade.png"));
            Assert.Contains("import is running", browser.Notice, StringComparison.Ordinal);
        }
        finally
        {
            rig.Project.ImportGate.Exit();
        }
    }

    [Fact]
    public void TheListIsReadAgainWhenTheClockSaysSoAndNotBefore()
    {
        using var rig = new ProjectRig();
        AssetBrowserModel browser = Browser(rig);
        browser.Tick(10);
        Assert.DoesNotContain("late.txt", Names(browser));
        rig.Write("game/late.txt", "x");
        browser.Tick(10.2);
        Assert.DoesNotContain("late.txt", Names(browser));                  // too soon
        browser.Tick(12);
        Assert.Contains("late.txt", Names(browser));
    }

    [Fact]
    public void TheListIsNotMadeAgainWhenNothingChanged()
    {
        using var rig = new ProjectRig();
        AssetBrowserModel browser = Browser(rig);
        rig.Write("game/a.txt", "x");
        browser.Tick(10);
        IReadOnlyList<BrowserEntry> rows = browser.Entries;
        browser.Tick(100);
        Assert.Same(rows, browser.Entries);
    }

    [Fact]
    public void AFileNothingReloadsIsListedAsItIsAfterItWasSaved()
    {
        using var rig = new ProjectRig();
        rig.Write("game/notes.txt", "n");
        AssetBrowserModel browser = Browser(rig);
        browser.Tick(10);
        Assert.Equal(1, browser.Entries.Single(e => e.Name == "notes.txt").Size);
        int assets = rig.Project.AssetsVersion;

        rig.Write("game/notes.txt", "longer");
        Assert.True(System.Threading.SpinWait.SpinUntil(() =>
        {
            rig.Project.Update(0f);
            browser.Tick(10.1);
            return browser.Entries.Single(e => e.Name == "notes.txt").Size == 6;
        }, TimeSpan.FromSeconds(30)));
        Assert.Equal(assets, rig.Project.AssetsVersion);                     // no asset is looked at again for it
    }

    [Fact]
    public void TheTopLevelOfASelectionIsWhatIsInNoOtherSelectedFolder()
    {
        Assert.Equal(["res://b/x.png", "res://a", "mod://core/s"], AssetBrowserModel.TopLevelOf(["res://b/x.png", "res://a/deep/er/x.png", "res://a", "res://a/", "mod://core/s", "mod://core/s/t.luau", "res://b/x.png"]));
        Assert.Equal(["res://"], AssetBrowserModel.TopLevelOf(["res://a", "res://", "res://a/b.png"]));
        Assert.Equal(["res://ab", "res://a"], AssetBrowserModel.TopLevelOf(["res://ab", "res://a"]));      // a name that starts like another is not in it

        // Everything of a big folder selected: a few milliseconds, where comparing every pair took 23 seconds.
        string[] many = [.. Enumerable.Range(0, 50_000).Select(i => $"res://textures/file_{i}.png")];
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(many.Length, AssetBrowserModel.TopLevelOf(many).Count);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"{watch.Elapsed}");
    }

    [Fact]
    public void ANewFolderGetsAUniqueNameAndIsSelected()
    {
        using var rig = new ProjectRig();
        AssetBrowserModel browser = Browser(rig);

        Assert.True(browser.BeginNewFolder());
        Assert.Equal("New Folder", browser.Prompt!.Text);
        Assert.Equal("res://New Folder", browser.AcceptPrompt());
        Assert.True(Directory.Exists(Path.Combine(Game(rig), "New Folder")));
        Assert.Equal(["res://New Folder"], browser.Selected);
        Assert.Equal("res://New Folder", browser.TakeReveal());
        Assert.Null(browser.TakeReveal());
        Assert.Null(browser.Prompt);
        Assert.Contains(browser.Entries, e => e.Name == "New Folder" && e.IsFolder);

        Assert.True(browser.BeginNewFolder());
        Assert.Equal("New Folder 2", browser.Prompt!.Text);               // the next free one
        browser.Prompt.Text = "New Folder";
        Assert.Contains("already", browser.Prompt.Problem, StringComparison.Ordinal);
        Assert.Null(browser.AcceptPrompt());                                // refused, and the question stays
        Assert.NotNull(browser.Prompt);
        Assert.NotEmpty(browser.Notice);
        foreach ((string text, string fragment) in new[] { ("", "Type a name"), ("  ", "Type a name"), ("a/b", "slash"), ("a\\b", "slash"), (".hidden", "dot"), ("what?", "not a name"), ("con", "reserved"), ("end.", "ends with") })
        {
            browser.Prompt.Text = text;
            Assert.Contains(fragment, browser.Prompt.Problem, StringComparison.Ordinal);
        }

        browser.Prompt.Text = "  Maps  ";
        Assert.Null(browser.Prompt.Problem);
        Assert.Equal("res://Maps", browser.AcceptPrompt());
        browser.Navigate("res://Maps");
        Assert.True(browser.BeginNewFolder());
        Assert.Equal("res://Maps", browser.Prompt!.Folder);
        browser.CancelPrompt();
        Assert.Null(browser.Prompt);
        Assert.Null(browser.AcceptPrompt());
    }

    [Fact]
    public void NoNewFilesWhileTheGameIsPlaying()
    {
        using var rig = new ProjectRig();
        Assert.True(rig.Project.Play());
        AssetBrowserModel browser = Browser(rig);
        Assert.False(browser.BeginNewFolder());
        Assert.Contains("Stop the game", browser.Notice, StringComparison.Ordinal);
        rig.Project.Stop();
        Assert.True(browser.BeginNewFolder());
    }

    [Fact]
    public void ANameThatTakesTheSidecarOfAnotherFileIsRefused()
    {
        using var rig = new ProjectRig();
        rig.Write("game/orphan.wscn.wimp", "<Import uid=\"uid://0000000000abc\"/>");
        AssetBrowserModel browser = Browser(rig);
        Assert.Contains("already", browser.ProblemWith("res://", "orphan.wscn"), StringComparison.Ordinal);
        Assert.Null(browser.ProblemWith("res://", "fresh.wscn"));
    }

    [Fact]
    public void TheNewMenuOffersTheFilesTheEngineCanStart()
    {
        string[] expected = ["scene", "prefab", "script", "shader", "visual_shader", "material", "data", "curve", "strings", "font", "physics_material", "animation_graph", "skeleton", "sound_event", "effect", "terrain"];
        Assert.Equal(expected, AssetTemplates.All.Select(t => t.Id));
        // Each makes a format the table knows (an authored document, or a text source), and each format once.
        Assert.All(AssetTemplates.All, t => Assert.Same(t.Format, AssetFormats.FindExtension(t.Format.Extension)));
        Assert.Equal([AssetFormats.Luau, AssetFormats.Slang], AssetTemplates.All.Where(t => t.Format.Kind != AssetFormKind.Authored).Select(t => t.Format));
        Assert.Equal(AssetTemplates.All.Count, AssetTemplates.All.Select(t => t.Format.Extension).Distinct().Count());
        Assert.Equal(AssetTemplates.All[0], AssetTemplates.Find("scene"));
        Assert.Null(AssetTemplates.Find("nothing"));
    }

    [Theory]
    [InlineData("scenes/a.wscn", "Open scene", true)]
    [InlineData("props/a.wprf", "Open prefab", true)]
    [InlineData("a.vshd", "Open in Visual Shader Editor", false)]
    [InlineData("a.wagh", "Open in Animation Graph Editor", false)]
    [InlineData("a.wskl", "Open in Skeleton Editor", false)]
    [InlineData("a.wcur", "Open in Curve Editor", false)]
    [InlineData("a.luau", "Open in its default application", false)]
    [InlineData("a.wmat", null, false)]
    [InlineData("a.png", null, false)]
    public void ARowSaysWhatOpeningItDoes(string file, string? label, bool inPlace)
    {
        AssetFormat? format = AssetFormats.Find("res://" + file);
        var row = new BrowserEntry("res://" + file, file, BrowserRowKind.File, format, "", BrowserEntry.IconOf(format), 0, true);

        Assert.Equal(label, row.OpenLabel);
        Assert.Equal(inPlace, row.OpensInPlaceOfTheScene);
    }
}
