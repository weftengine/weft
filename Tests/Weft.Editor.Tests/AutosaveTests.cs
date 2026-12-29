using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Weft.Content.Materials;
using Weft.Core.Assets;
using Weft.Core.Logging;
using Weft.Ecs;
using Weft.Editor.Graphs;
using Weft.Editor.Recovery;
using Weft.Reflection;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>
/// The copies of unsaved work and their recovery. A crash is an <see cref="Autosave"/> that is disposed without <see cref="Autosave.End"/>, with its project; the clock is moved by hand.
/// </summary>
[Collection("editor")]
public sealed class AutosaveTests
{
    private const string ScenePath = "res://scenes/level.wscn";
    private const string PrefabPath = "res://prefabs/lamp.wprf";
    private const string GraphPath = "res://materials/test.vshd";

    private const string PrefabText = """
        <?xml version="1.0" encoding="utf-8"?>
        <Prefab version="1" uid="uid://3c5v7b9n1m2kx" nextId="3">
          <Entity id="1" name="Lamp">
            <Transform Position="0 0 0" Rotation="0 0 0 1" Scale="1 1 1"/>
            <Entity id="2" name="Bulb"><Transform Position="0 1 0" Rotation="0 0 0 1" Scale="1 1 1"/></Entity>
          </Entity>
        </Prefab>
        """;

    private readonly ManualTime _time = new();
    private double _minutes = 2;

    private static string Recovery(ProjectRig rig) => Path.Combine(rig.Root, "editor", "recovery");

    private Autosave Start(ProjectRig rig, EditorProject project) => new(project, Recovery(rig), _time, () => _minutes);

    private static EditorProject Reopen(ProjectRig rig) => new(Path.Combine(rig.Root, "game"), Path.Combine(rig.Root, "user"));

    // The files that hold copies (not the indexes and the locks).
    private static List<string> Copies(ProjectRig rig) =>
        Directory.Exists(Recovery(rig)) ? [.. Directory.GetFiles(Recovery(rig), "*", SearchOption.AllDirectories).Where(f => Path.GetFileName(f) is not ("index.xml" or "lock"))] : [];

    private static Dictionary<string, string> GameFiles(ProjectRig rig)
    {
        string game = Path.Combine(rig.Root, "game");
        return Directory.GetFiles(game, "*", SearchOption.AllDirectories)
            .Where(f => !Path.GetRelativePath(game, f).StartsWith("imported", StringComparison.Ordinal))
            .ToDictionary(f => Path.GetRelativePath(game, f), File.ReadAllText);
    }

    private void Pass(Autosave autosave, double minutes = 2)
    {
        autosave.Update();   // the first look at unsaved work starts the interval
        _time.Advance(TimeSpan.FromMinutes(minutes));
        autosave.Update();
    }

    private static GraphEditorModel OpenGraph(EditorProject project)
    {
        var model = new GraphEditorModel(project.Session.Files!, GraphPath);
        project.AddGraph(model);
        return model;
    }

    private static string[] Names(World world) => [.. world.UserEntities().Select(e => world.GetName(e) ?? "").Order(StringComparer.Ordinal)];

    [Fact]
    public void NothingIsKeptWhileNothingIsUnsaved()
    {
        using var rig = new ProjectRig();
        using Autosave autosave = Start(rig, rig.Project);

        Pass(autosave, 60);
        Assert.True(rig.Project.Play(), rig.Project.PlayError);
        rig.Project.Stop();

        Assert.False(Directory.Exists(Recovery(rig)));
    }

    [Fact]
    public void ACopyIsMadeAfterTheIntervalAndAgainOnlyAfterAChange()
    {
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;
        using Autosave autosave = Start(rig, project);
        project.SaveSceneAs(ScenePath);
        Dictionary<string, string> game = GameFiles(rig);
        project.CreateEmpty();

        Pass(autosave, 1.9);
        Assert.Empty(Copies(rig));
        _time.Advance(TimeSpan.FromMinutes(0.1));
        autosave.Update();
        string first = Assert.Single(Copies(rig));
        Assert.Contains("Empty", File.ReadAllText(first));

        Pass(autosave, 10);
        Assert.Equal(first, Assert.Single(Copies(rig)));

        project.CreatePointLight();
        Pass(autosave);
        string second = Assert.Single(Copies(rig));
        Assert.NotEqual(first, second);
        Assert.Contains("Point Light", File.ReadAllText(second));

        Assert.True(project.SceneDirty);
        Assert.Equal(game, GameFiles(rig));
    }

    [Fact]
    public void ACopyIsMadeBeforePlayAndTheGameThatPlaysIsNotCopied()
    {
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;
        using Autosave autosave = Start(rig, project);
        project.CreateEmpty();

        Assert.True(project.Play(), project.PlayError);
        string copy = Assert.Single(Copies(rig));
        Pass(autosave);
        Assert.Equal(copy, Assert.Single(Copies(rig)));
        project.Stop();
        Pass(autosave);
        Assert.Equal(copy, Assert.Single(Copies(rig)));
    }

    [Fact]
    public void WithAnIntervalOfZeroNothingIsKept()
    {
        using var rig = new ProjectRig();
        using Autosave autosave = Start(rig, rig.Project);
        _minutes = 0;
        rig.Project.CreateEmpty();

        Pass(autosave, 100);
        Assert.True(rig.Project.Play(), rig.Project.PlayError);
        rig.Project.Stop();

        Assert.False(Directory.Exists(Recovery(rig)));
    }

    [Fact]
    public void ACopyGoesWhenItsDocumentIsSavedUndoneDroppedOrTheProjectIsClosed()
    {
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;
        rig.Write("game/materials/test.vshd", MaterialGraphRegistry.CreateDefaultGraph(AssetUid.New()).ToXml());
        project.NotifyAssetsChanged();
        using Autosave autosave = Start(rig, project);

        project.CreateEmpty();
        Pass(autosave);
        Assert.Single(Copies(rig));
        project.SaveSceneAs(ScenePath);
        autosave.Update();
        Assert.Empty(Copies(rig));

        project.CreateEmpty();
        Pass(autosave);
        Assert.Single(Copies(rig));
        Assert.True(project.Undo());
        autosave.Update();
        Assert.Empty(Copies(rig));

        project.CreateEmpty();
        GraphEditorModel graph = OpenGraph(project);
        graph.AddNode("math.add", 200f, 120f);
        Pass(autosave);
        Assert.Equal(2, Copies(rig).Count);
        project.NewScene();           // "do not save" of the scene
        autosave.Update();
        Assert.EndsWith(".vshd", Assert.Single(Copies(rig)), StringComparison.Ordinal);
        project.CloseGraph(graph);    // and of the graph
        autosave.Update();
        Assert.Empty(Copies(rig));

        project.CreateEmpty();
        Pass(autosave);
        Assert.Single(Copies(rig));
        autosave.End();
        Assert.Empty(Directory.GetFiles(Recovery(rig), "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void OnlyWhatAnEditorThatEndedLeftIsOffered()
    {
        using var rig = new ProjectRig();
        Autosave first = Start(rig, rig.Project);
        rig.Project.CreateEmpty();
        Pass(first);

        using (Autosave other = Start(rig, rig.Project))
        {
            Assert.Empty(other.Offers);   // the first one still runs
        }

        first.Dispose();
        using Autosave next = Start(rig, rig.Project);
        RecoveryOffer offer = Assert.Single(next.Offers);
        Assert.Equal("the scene, which has no file yet", offer.Name);
        Assert.False(offer.FileIsNewer);
    }

    [Fact]
    public void RecoverBringsBackTheSceneAPrefabAndAGraphUnsavedAndASecondCrashKeepsThem()
    {
        using var rig = new ProjectRig();
        rig.Write("game/prefabs/lamp.wprf", PrefabText);
        rig.Write("game/materials/test.vshd", MaterialGraphRegistry.CreateDefaultGraph(AssetUid.New()).ToXml());
        EditorProject project = rig.Project;
        project.NotifyAssetsChanged();
        project.SaveSceneAs(ScenePath);
        int nodes;
        using (Autosave autosave = Start(rig, project))
        {
            project.CreatePointLight();
            Assert.True(project.TryOpenPrefab(PrefabPath, out string? problem), problem);
            Entity shade = project.CreateEmpty(project.ActiveStage!.Stage.Root);
            Assert.True(project.Rename(shade, "Shade"));
            GraphEditorModel graph = OpenGraph(project);
            graph.AddNode("math.add", 200f, 120f);
            nodes = graph.Document.Nodes.Count;
            Pass(autosave);
            Assert.Equal(3, Copies(rig).Count);
        }

        Dictionary<string, string> game = GameFiles(rig);
        project.Dispose();

        using (EditorProject second = Reopen(rig))
        {
            Assert.True(second.TryOpenScene(ScenePath, out string? problem), problem);
            using Autosave autosave = Start(rig, second);
            Assert.Equal(3, autosave.Offers.Count);
            GraphEditorModel? graph = null;
            Assert.Empty(autosave.Recover(path => graph = OpenGraph(second)));

            Assert.Empty(autosave.Offers);
            Assert.Equal(ScenePath, second.ScenePath);
            Assert.True(second.SceneDirty);
            Assert.Contains("Point Light", Names(second.SceneWorld));
            Assert.True(second.StageDirty);
            Assert.Equal(["Bulb", "Lamp", "Shade"], Names(second.World));
            Assert.True(graph!.Dirty);
            Assert.Equal(nodes, graph.Document.Nodes.Count);
            Assert.Equal(game, GameFiles(rig));
            Assert.Equal(3, Copies(rig).Count);   // this run's own, the old ones are gone
            Assert.Single(Directory.GetFiles(Recovery(rig), "index.xml", SearchOption.AllDirectories));
        }

        // Crashed again at once.
        using EditorProject third = Reopen(rig);
        using Autosave last = Start(rig, third);
        Assert.Equal(3, last.Offers.Count);
        Assert.Empty(last.Recover(_ => OpenGraph(third)));
        Assert.True(third.TrySaveActiveStage(out string? error), error);
        Assert.Contains("Shade", File.ReadAllText(Path.Combine(rig.Root, "game", "prefabs", "lamp.wprf")));
    }

    [Fact]
    public void ASceneThatHadNoFileComesBackAsAnUnsavedNewOne()
    {
        using var rig = new ProjectRig();
        using (Autosave autosave = Start(rig, rig.Project))
        {
            rig.Project.CreateEmpty();
            Pass(autosave);
        }

        rig.Project.Dispose();
        using EditorProject project = Reopen(rig);
        using Autosave next = Start(rig, project);
        Assert.Empty(next.Recover(_ => null));

        Assert.Null(project.ScenePath);
        Assert.True(project.SceneDirty);
        Assert.Contains("Empty", Names(project.SceneWorld));
    }

    [Fact]
    public void WithAnIntervalOfZeroTheRecoveredCopyStaysUntilTheDocumentIsSaved()
    {
        using var rig = new ProjectRig();
        using (Autosave autosave = Start(rig, rig.Project))
        {
            rig.Project.CreateEmpty();
            Pass(autosave);
        }

        string old = Assert.Single(Copies(rig));
        _minutes = 0;
        using Autosave next = Start(rig, rig.Project);
        rig.Project.NewScene();
        Assert.Empty(next.Recover(_ => null));
        next.Update();
        Assert.Equal(old, Assert.Single(Copies(rig)));

        rig.Project.SaveSceneAs(ScenePath);
        next.Update();
        Assert.Empty(Copies(rig));
    }

    [Fact]
    public void DiscardDeletesAndNotNowAsksAgain()
    {
        using var rig = new ProjectRig();
        using (Autosave autosave = Start(rig, rig.Project))
        {
            rig.Project.CreateEmpty();
            Pass(autosave);
        }

        rig.Project.NewScene();
        using (Autosave next = Start(rig, rig.Project))
        {
            next.NotNow();
            Assert.Empty(next.Offers);
            next.End();
        }

        using (Autosave next = Start(rig, rig.Project))
        {
            Assert.Single(next.Offers);
            next.Discard();
        }

        Assert.Empty(Copies(rig));
        using Autosave last = Start(rig, rig.Project);
        Assert.Empty(last.Offers);
    }

    [Fact]
    public void AFileWrittenAfterTheCopyIsSaidToBeNewer()
    {
        using var rig = new ProjectRig();
        rig.Project.SaveSceneAs(ScenePath);
        using (Autosave autosave = Start(rig, rig.Project))
        {
            rig.Project.CreateEmpty();
            Pass(autosave);
        }

        File.SetLastWriteTimeUtc(Path.Combine(rig.Root, "game", "scenes", "level.wscn"), DateTime.UtcNow.AddHours(1));
        using Autosave next = Start(rig, rig.Project);
        Assert.True(Assert.Single(next.Offers).FileIsNewer);
    }

    [Fact]
    public void ABrokenIndexOrCopyDoesNotStopTheRest()
    {
        using var rig = new ProjectRig();
        var folders = new List<string>();
        foreach (string name in new[] { "Broken index", "Broken copy", "Good" })
        {
            rig.Project.NewScene();
            using var autosave = new Autosave(rig.Project, Path.Combine(rig.Root, "apart", name), _time, () => _minutes);
            rig.Project.CreateEmpty();
            Assert.True(rig.Project.Rename(rig.Project.Selection!.Value, name));
            Pass(autosave);
            folders.Add(Directory.GetDirectories(Directory.GetDirectories(Path.Combine(rig.Root, "apart", name)).Single()).Single());
        }

        // The three in one project's folder, as three runs would leave them.
        string project = Path.Combine(Recovery(rig), Path.GetFileName(Path.GetDirectoryName(folders[0])!));
        Directory.CreateDirectory(project);
        folders = [.. folders.Select((folder, i) =>
        {
            string to = Path.Combine(project, $"run{i}");
            Directory.Move(folder, to);
            return to;
        })];
        File.WriteAllText(Path.Combine(folders[0], "index.xml"), "<Recovery><Copy");
        File.WriteAllText(Directory.GetFiles(folders[1], "*.wscn").Single(), "not a scene");

        rig.Project.NewScene();
        using Autosave next = Start(rig, rig.Project);
        Assert.Equal(2, next.Offers.Count);
        Assert.Single(next.Recover(_ => null));

        Assert.Contains("Good", Names(rig.Project.SceneWorld));
        Assert.True(File.Exists(Path.Combine(folders[1], "index.xml")));
        Assert.True(File.Exists(Path.Combine(folders[0], "index.bad.xml")));
        Assert.Single(Directory.GetFiles(folders[0], "*.wscn"));
    }

    [Fact]
    public void AFolderThatCannotBeWrittenIsSaidOnceAndTriedAgain()
    {
        using var rig = new ProjectRig();
        var log = new EditorLog { EchoToConsole = false };
        Log.AddSink(log);
        try
        {
            using Autosave autosave = Start(rig, rig.Project);
            string blocker = rig.Write("editor/recovery", "a file where the folder should be");
            rig.Project.CreateEmpty();
            Pass(autosave);
            Pass(autosave);
            Assert.True(rig.Project.Play(), rig.Project.PlayError);
            rig.Project.Stop();
            Assert.Single(log.Entries(), e => e.Message.StartsWith("A copy of the unsaved work could not be kept", StringComparison.Ordinal));

            File.Delete(blocker);
            Pass(autosave);
            Assert.Single(Copies(rig));
        }
        finally
        {
            Log.RemoveSink(log);
        }
    }
}
