using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Weft.Content.Import;
using Weft.Editor.Assets;
using Weft.Host;
using Weft.Native.Stb;
using Weft.Native.Tests;
using Xunit;
using KtxApi = Weft.Native.Ktx.Ktx;

namespace Weft.Editor.Tests;

/// <summary>
/// What the editor imports by itself: the decision from the paths alone, and the work on a real project, driven by hand (the project's <c>Update</c> and the job's wait: no timer, no file watcher is waited for).
/// </summary>
[Collection("editor")]
public sealed class AutoImporterTests
{
    private static readonly TimeSpan s_wait = TimeSpan.FromSeconds(60);

    private static string Game(ProjectRig rig) => Path.Combine(rig.Root, "game");

    /// <summary>Frames until what waits has been imported and taken: the job is started by one, waited for, and taken by the next.</summary>
    private static void Settle(EditorProject project)
    {
        for (int i = 0; i < 4 && (project.AutoImport.HasPending || project.Job is not null); i++)
        {
            project.Update(0f);
            if (project.Job is { } job)
            {
                Assert.True(job.Wait(s_wait));
            }
        }

        project.Update(0f);
        Assert.False(project.AutoImport.HasPending);
        Assert.Null(project.Job);
        Assert.False(project.ImportGate.IsHeld);
    }

    [Fact]
    public void WhatTheImportLooksAtIsDecidedFromThePathsAlone()
    {
        IReadOnlyList<IAssetImporter> importers = ScriptSession.Importers;
        string[] paths =
        [
            "res://textures/a.png",
            "res://textures/a.png.wimp",             // its sidecar: the same asset, once
            "res://models/m.glb",
            "res://shaders/water.vshd",
            "res://models/m.bin",                    // a buffer of a .gltf: what reads it is imported again
            "res://scripts/main.luau",               // no importer takes a script
            "res://notes.txt",
            "res://imported/textures/a.png.wtex",    // what an import made
            "res://.hidden/b.png",
            "res://textures/.cache/c.png",
            "mod://core/d.png",                      // not the game's own file
            "res://",
            "res://TEXTURES/UPPER.PNG",
        ];

        Assert.Equal(["res://textures/a.png", "res://models/m.glb", "res://shaders/water.vshd", "res://models/m.bin", "res://TEXTURES/UPPER.PNG"], AutoImporter.Candidates(paths, importers));
        Assert.Equal("textures/a.png", AutoImporter.SourceOf("res://textures/a.png.wimp"));
        Assert.Null(AutoImporter.SourceOf("res://imported/index.xml"));
        Assert.Null(AutoImporter.SourceOf("user://x.png"));
    }

    [Fact]
    public void AVisualShaderMadeFromTheNewMenuIsImportedWithNoReimportEvenInAProjectNeverImported()
    {
        NativeRequirements.Require(typeof(Weft.Native.Slang.Slang).Assembly, "slang_c");
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;
        AssetBrowserModel browser = project.Browser;
        browser.Navigate("res://");
        Assert.False(File.Exists(Path.Combine(Game(rig), "imported", "index.xml")));

        Assert.True(browser.BeginNew(AssetTemplates.Find("visual_shader")!), browser.Notice);
        string? path = browser.AcceptPrompt();
        Assert.Equal("res://New Visual Shader.vshd", path);
        Assert.True(project.AutoImport.HasPending);                      // told by the editor's own write: no waiting for the file watcher

        project.Update(0f);
        Assert.NotNull(project.Job);                                      // started at once, on a worker
        Assert.True(project.Job!.Wait(s_wait));
        Settle(project);

        Assert.Equal(AssetStatus.UpToDate, AssetBrowserModelTests.StatusOf(browser, path!));
        Assert.True(File.Exists(Path.Combine(Game(rig), "imported", "New Visual Shader.vshd.wshd")));
    }

    [Fact]
    public void OnlyWhatChangedIsImportedAndOnAWorkerThread()
    {
        NativeRequirements.Require(typeof(Stbi).Assembly, "stb_image");
        NativeRequirements.Require(typeof(KtxApi).Assembly, "ktx");
        using var rig = new ProjectRig();
        File.WriteAllBytes(Path.Combine(Game(rig), "a.png"), TestAssets.Png(10));
        File.WriteAllBytes(Path.Combine(Game(rig), "b.png"), TestAssets.Png(20));
        EditorProject project = rig.Project;
        ImportedProject.Mark(project);
        var watched = new WatchedImporter(new ImageImporter());
        project.Importers = [watched];

        // Nothing changed: the editor writes a file that is imported already, and nothing is imported again.
        project.NoteWritten("res://a.png");
        Settle(project);
        Assert.Empty(watched.Threads);

        // One of the two changed on disk: it is imported, the other is not touched.
        File.WriteAllBytes(Path.Combine(Game(rig), "a.png"), TestAssets.Png(200));
        project.NoteWritten("res://a.png", "res://b.png");
        project.Update(0f);
        Assert.NotNull(project.Job);
        Assert.True(project.AutoImport.IsRunning || project.Job!.IsEnded);
        Settle(project);

        int worker = Assert.Single(watched.Threads);
        Assert.NotEqual(Environment.CurrentManagedThreadId, worker);
        var importer = new AssetImporter(project.Session.Files!, [watched]);
        Assert.Equal(AssetStatus.UpToDate, importer.StatusOf("a.png"));
        Assert.Equal(AssetStatus.UpToDate, importer.StatusOf("b.png"));
    }

    [Fact]
    public void FilesWaitWhileTheImporterIsHeldAndAreImportedWhenItIsFree()
    {
        NativeRequirements.Require(typeof(Stbi).Assembly, "stb_image");
        NativeRequirements.Require(typeof(KtxApi).Assembly, "ktx");
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;
        ImportedProject.Mark(project);
        File.WriteAllBytes(Path.Combine(Game(rig), "late.png"), TestAssets.Png(30));

        Assert.True(project.ImportGate.TryEnter());                       // another import (a drop, a re-import) is running
        project.NoteWritten("res://late.png");
        project.Update(0f);
        project.Update(0f);
        Assert.Null(project.Job);
        Assert.True(project.AutoImport.HasPending);
        project.ImportGate.Exit();

        Settle(project);
        Assert.Equal(AssetStatus.UpToDate, new AssetImporter(project.Session.Files!, project.Importers).StatusOf("late.png"));
    }

    [Fact]
    public void WhatTheReloaderWouldRaiseWaitsForTheImportAndRunsOnceItEnded()
    {
        NativeRequirements.Require(typeof(Stbi).Assembly, "stb_image");
        NativeRequirements.Require(typeof(KtxApi).Assembly, "ktx");
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;
        ImportedProject.Mark(project);
        File.WriteAllBytes(Path.Combine(Game(rig), "tex.png"), TestAssets.Png(40));
        int raised = 0;

        // Something no importer takes: nothing to wait for.
        Assert.True(project.AutoImport.Defer(["res://notes.txt"], () => raised++));
        Assert.Equal(1, raised);

        // A texture: held until it is imported.
        Assert.True(project.AutoImport.Defer(["res://tex.png"], () => raised++));
        Assert.Equal(1, raised);
        project.Update(0f);
        Assert.NotNull(project.Job);
        Assert.True(project.Job!.Wait(s_wait));
        Assert.Equal(1, raised);                                          // the job ended, nobody took it yet
        project.Update(0f);
        Assert.Equal(2, raised);
        Assert.Equal(AssetStatus.UpToDate, new AssetImporter(project.Session.Files!, project.Importers).StatusOf("tex.png"));
    }

    [Fact]
    public void ARunningGameImportsInPlaceAsItAlwaysDid()
    {
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;
        Assert.True(project.Play(), project.PlayError);
        int raised = 0;

        Assert.False(project.AutoImport.Defer(["res://tex.png"], () => raised++));   // the reloader imports and raises it itself
        Assert.Equal(0, raised);
        project.Stop();
    }

    [Fact]
    public void AFileThatCannotBeImportedIsReportedAndLeftForReimport()
    {
        NativeRequirements.Require(typeof(Stbi).Assembly, "stb_image");
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;
        ImportedProject.Mark(project);
        File.WriteAllText(Path.Combine(Game(rig), "broken.png"), "this is not a png");

        project.NoteWritten("res://broken.png");
        Settle(project);                                                  // the job ended and was taken: it did not stop the editor

        Assert.Equal(AssetStatus.NotImported, new AssetImporter(project.Session.Files!, project.Importers).StatusOf("broken.png"));
        project.Browser.Navigate("res://");
        _ = AssetBrowserModelTests.StatusOf(project.Browser, "res://broken.png");
        Assert.True(project.Browser.CanReimport("res://broken.png"));      // Re-import is still there
    }

    [Fact]
    public void WhatAJobJustLookedAtIsNotImportedAgainUntilItChanges()
    {
        NativeRequirements.Require(typeof(Stbi).Assembly, "stb_image");
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;
        ImportedProject.Mark(project);
        string broken = Path.Combine(Game(rig), "broken.png");
        File.WriteAllText(broken, "this is not a png");
        project.NoteWritten("res://broken.png");
        Settle(project);

        // The watcher reports the file (and its settings file) late, after the job that failed on it ended: nothing starts, and what waited for the import runs at once.
        bool after = false;
        Assert.True(project.AutoImport.Defer(["res://broken.png", "res://broken.png.wimp"], () => after = true));
        project.Update(0f);
        Assert.Null(project.Job);
        Assert.True(after);
        Assert.False(project.AutoImport.HasPending);

        // Once the file changes, it is imported again.
        File.WriteAllText(broken, "still not a png, and longer");
        project.NoteWritten("res://broken.png");
        project.Update(0f);
        Assert.NotNull(project.Job);
        Settle(project);
    }

    [Fact]
    public void AFileSavedWhileItIsBeingImportedIsImportedAgain()
    {
        NativeRequirements.Require(typeof(Stbi).Assembly, "stb_image");
        NativeRequirements.Require(typeof(KtxApi).Assembly, "ktx");
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;
        ImportedProject.Mark(project);
        string picture = Path.Combine(Game(rig), "a.png");
        File.WriteAllBytes(picture, TestAssets.Png(10));
        bool saved = false;
        var watched = new WatchedImporter(new ImageImporter(), () =>
        {
            if (!saved)
            {
                saved = true;
                File.WriteAllBytes(picture, TestAssets.Png(200));       // the import has read the file: this is a newer one
            }
        });
        project.Importers = [watched];

        project.NoteWritten("res://a.png");
        project.Update(0f);
        Assert.True(project.Job!.Wait(s_wait));
        project.NoteWritten("res://a.png");                               // what the watcher says about the save
        Settle(project);

        Assert.Equal(2, watched.Threads.Count);
        Assert.Equal(AssetStatus.UpToDate, new AssetImporter(project.Session.Files!, [watched]).StatusOf("a.png"));
    }

    [Fact]
    public void WhatTheImportWritesItselfIsNotAChange()
    {
        NativeRequirements.Require(typeof(Stbi).Assembly, "stb_image");
        NativeRequirements.Require(typeof(KtxApi).Assembly, "ktx");
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;
        ImportedProject.Mark(project);
        File.WriteAllBytes(Path.Combine(Game(rig), "a.png"), TestAssets.Png(10));
        project.NoteWritten("res://a.png");
        Settle(project);
        Assert.True(File.Exists(Path.Combine(Game(rig), "a.png.wimp")));

        project.NoteWritten("res://a.png.wimp");                          // the watcher saw the sidecar the import wrote
        project.Update(0f);
        Assert.Null(project.Job);
        Assert.False(project.AutoImport.HasPending);
    }

    /// <summary>Takes <c>.dep</c> files and reads <c>shared.dat</c> for each, as a shader reads the module it imports.</summary>
    private sealed class DependentImporter : IAssetImporter
    {
        public string Name => "dep";

        public IReadOnlyList<string> Extensions { get; } = [".dep", ".dat"];

        public string Fingerprint => "1";

        public ImportResult? Import(ImportContext context) => new(context.Source.EndsWith(".dep", StringComparison.Ordinal) ? context.ReadFile("res://shared.dat") : context.Bytes, ".up");
    }

    [Fact]
    public void WhatDependsOnAChangedFileIsImportedAgainAndTheRestOfTheProjectIsNotLookedAt()
    {
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;
        var watched = new WatchedImporter(new DependentImporter());
        project.Importers = [watched];
        project.Session.Reloader!.DeferImport = (_, _) => true;            // the file watcher would report alone.dat too, when this runs slower than its debounce
        foreach (string file in (string[])["shared.dat", "user.dep", "alone.dat"])
        {
            rig.Write("game/" + file, "first");
        }

        var importer = new AssetImporter(project.Session.Files!, [watched]);
        Assert.Equal(3, importer.Run().Imported.Count);
        watched.Threads.Clear();
        rig.Write("game/shared.dat", "second");
        rig.Write("game/alone.dat", "changed, and nobody said so");

        project.NoteWritten("res://shared.dat");
        Settle(project);

        Assert.Equal(2, watched.Threads.Count);
        Assert.Equal(AssetStatus.UpToDate, importer.StatusOf("shared.dat"));
        Assert.Equal(AssetStatus.UpToDate, importer.StatusOf("user.dep"));
        Assert.Equal(AssetStatus.Stale, importer.StatusOf("alone.dat"));   // it is not read for a change of another file
    }

    [Fact]
    public void WhatIsImportedAgainIsLoadedAgainWhoeverAskedForIt()
    {
        NativeRequirements.Require(typeof(Stbi).Assembly, "stb_image");
        NativeRequirements.Require(typeof(KtxApi).Assembly, "ktx");
        using var rig = new ProjectRig();
        File.WriteAllBytes(Path.Combine(Game(rig), "a.png"), TestAssets.Png(10));
        File.WriteAllBytes(Path.Combine(Game(rig), "b.png"), TestAssets.Png(20));
        EditorProject project = rig.Project;
        Assert.Empty(new AssetImporter(project.Session.Files!, project.Importers).Run().Failed);
        string imported = Path.Combine(Game(rig), AssetImporter.LoadIndex(project.Session.Files!).Single(e => e.Source == "b.png").Artifact);
        DateTime before = DateTime.UtcNow.AddDays(-1);
        File.SetLastWriteTimeUtc(imported, before);
        var heard = new List<string>();
        project.Session.Reloader!.AssetsChanged += heard.AddRange;

        // Only that one is imported. What is heard does not say so: the watcher may still report the first write of the other.
        Assert.True(project.TryStartReimport("res://a.png", out string? problem), problem);
        Settle(project);
        Assert.Contains("res://a.png", heard);
        Assert.Equal(before, File.GetLastWriteTimeUtc(imported), TimeSpan.FromSeconds(3));
        heard.Clear();

        // The editor's own write, which the import takes before the file watcher has seen it.
        File.WriteAllBytes(Path.Combine(Game(rig), "b.png"), TestAssets.Png(30));
        project.NoteWritten("res://b.png");
        Settle(project);
        Assert.Contains("res://b.png", heard);
    }

    [Fact]
    public void AProjectThatOpensHasWhatIsOutOfDateImportedAgain()
    {
        NativeRequirements.Require(typeof(Stbi).Assembly, "stb_image");
        NativeRequirements.Require(typeof(KtxApi).Assembly, "ktx");
        using var rig = new ProjectRig();
        File.WriteAllBytes(Path.Combine(Game(rig), "a.png"), TestAssets.Png(10));
        File.WriteAllBytes(Path.Combine(Game(rig), "b.png"), TestAssets.Png(20));
        EditorProject project = rig.Project;
        project.ImportOutdated();
        Assert.False(project.AutoImport.HasPending); // it was never imported

        var importer = new AssetImporter(project.Session.Files!, project.Importers);
        Assert.Empty(importer.Run().Failed);
        File.WriteAllBytes(Path.Combine(Game(rig), "b.png"), TestAssets.Png(30));

        // What was imported is what was written: the watcher may still report the first writes of both files.
        string imported = Path.Combine(Game(rig), AssetImporter.LoadIndex(project.Session.Files!).Single(e => e.Source == "a.png").Artifact);
        DateTime before = DateTime.UtcNow.AddDays(-1);
        File.SetLastWriteTimeUtc(imported, before);
        var heard = new List<string>();
        project.Session.Reloader!.AssetsChanged += heard.AddRange;
        project.ImportOutdated();
        Settle(project);
        Assert.Contains("res://b.png", heard);
        Assert.Equal(before, File.GetLastWriteTimeUtc(imported), TimeSpan.FromSeconds(3));
        Assert.Equal(AssetStatus.UpToDate, importer.StatusOf("b.png"));
    }

    [Fact]
    public void AModelIsImportedAgainWhenOnlyItsBufferChanged()
    {
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;
        var watched = new WatchedImporter(new ModelImporter());
        project.Importers = [watched];
        byte[] buffer = TestAssets.TriangleBuffer();
        rig.Write("game/tri.gltf", TestAssets.GltfWithBuffer("tri.bin"));
        File.WriteAllBytes(Path.Combine(Game(rig), "tri.bin"), buffer);
        var importer = new AssetImporter(project.Session.Files!, [watched]);
        Assert.Equal(["tri.gltf"], importer.Run().Imported);
        watched.Threads.Clear();

        buffer[3] = 0xBF;   // the first corner is at x = -0.5
        File.WriteAllBytes(Path.Combine(Game(rig), "tri.bin"), buffer);
        Assert.Equal(AssetStatus.Stale, importer.StatusOf("tri.gltf"));
        Assert.True(project.AutoImport.Defer(["res://tri.bin"], () => { }));   // what the watcher saw
        Settle(project);

        _ = Assert.Single(watched.Threads);
        Assert.Equal(AssetStatus.UpToDate, importer.StatusOf("tri.gltf"));
    }
}
