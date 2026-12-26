using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Weft.Content.Materials;
using Weft.Core.Assets;
using Weft.Editor.Assets;
using Weft.Editor.Editing;
using Weft.Editor.Graphs;
using Weft.Editor.Panels;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>Nothing that has unsaved changes is closed without a question: what counts as unsaved (<see cref="EditorProject.Unsaved()"/>), and what the answers do (<see cref="LeaveGate"/>).</summary>
[Collection("editor")]
public sealed class LeaveGateTests
{
    private static string Graph => MaterialGraphRegistry.CreateDefaultGraph(AssetUid.New()).ToXml();

    private static UnsavedDocument Document(string name, List<string> log, bool saves = true, string? error = null) =>
        new(name, () =>
        {
            log.Add(name);
            return (saves, error);
        });

    [Fact]
    public void WithNothingUnsavedItGoesOnAtOnce()
    {
        bool gone = false;
        var gate = new LeaveGate(_ => { }, _ => { });

        gate.Ask("Quit", [], () => gone = true);

        Assert.True(gone);
        Assert.False(gate.IsAsking);
        Assert.False(gate.TakeOpen());
    }

    [Fact]
    public void ItWaitsForTheAnswerAndSavesInOrder()
    {
        List<string> log = [];
        int gone = 0;
        var gate = new LeaveGate(log.Add, _ => { });

        gate.Ask("Quit", [Document("a", log), Document("b", log)], () => gone++);
        Assert.True(gate.IsAsking);
        Assert.True(gate.TakeOpen());
        Assert.False(gate.TakeOpen());   // the popup is opened once
        Assert.Equal(0, gone);

        gate.Save();
        Assert.Equal(["a", "b"], log);
        Assert.Equal(1, gone);
        Assert.False(gate.IsAsking);

        gate.Ask("Quit", [Document("c", log)], () => gone++);
        gate.Cancel();
        gate.Save();
        Assert.Equal(1, gone);

        gate.Ask("Quit", [Document("c", log)], () => gone++);
        gate.Discard();
        Assert.Equal(2, gone);
        Assert.Equal(["a", "b"], log);
    }

    [Fact]
    public void ADocumentThatIsNotSavedKeepsEverythingOpen()
    {
        List<string> log = [];
        bool gone = false;
        var gate = new LeaveGate(message => log.Add("told " + message), _ => log.Add("asked where"));

        gate.Ask("Quit", [Document("a", log, saves: false, "disk full"), Document("b", log)], () => gone = true);
        gate.Save();

        Assert.Equal(["a", "told disk full"], log);
        Assert.False(gone);
        Assert.False(gate.IsAsking);
    }

    [Fact]
    public void ASceneWithNoFileIsAskedAboutAndThenItGoesOn()
    {
        List<string> log = [];
        bool gone = false;
        Action? saved = null;
        var gate = new LeaveGate(log.Add, then => saved = then);

        gate.Ask("Quit", [Document("scene", log, saves: false), Document("settings", log)], () => gone = true);
        gate.Save();
        Assert.False(gone);
        Assert.Equal(["scene"], log);

        saved!();   // the user chose a file
        Assert.Equal(["scene", "settings"], log);
        Assert.True(gone);
    }

    [Fact]
    public void TheProjectListsEverythingThatIsNotSaved()
    {
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;
        rig.Write("game/shaders/water.vshd", Graph);
        Assert.Empty(project.Unsaved());

        project.CreateEmpty();
        project.SaveSceneAs("res://scenes/level");
        Assert.Empty(project.Unsaved());
        project.CreateEmpty();
        using var panel = new MaterialGraphPanel();
        panel.OpenGraph(project, "res://shaders/water.vshd");
        Assert.Null(panel.Model!.LoadProblem);
        _ = panel.Model.AddNode("math.add", 0f, 0f);

        Assert.Equal(["the graph res://shaders/water.vshd", "the scene res://scenes/level.wscn"], project.Unsaved().Select(d => d.Name));
        Assert.Equal(["the scene res://scenes/level.wscn"], project.UnsavedInWorld().Select(d => d.Name));

        foreach (UnsavedDocument document in project.Unsaved())
        {
            Assert.Equal((true, null), document.Save());
        }

        Assert.Empty(project.Unsaved());
        Assert.Contains("math.add", File.ReadAllText(Path.Combine(rig.Root, "game/shaders/water.vshd")), StringComparison.Ordinal);

        _ = panel.Model.AddNode("math.add", 9f, 0f);
        panel.Close();
        Assert.Empty(project.Graphs);
    }

    [Fact]
    public void OpeningTheGraphThatIsOpenShowsItWithItsChanges()
    {
        using var rig = new ProjectRig();
        rig.Write("game/shaders/water.vshd", Graph);
        rig.Write("game/shaders/fire.vshd", Graph);
        using var panel = new MaterialGraphPanel();
        panel.OpenGraph(rig.Project, "res://shaders/water.vshd");
        GraphEditorModel water = panel.Model!;
        _ = water.AddNode("math.add", 0f, 0f);
        panel.Open = false;   // the window was closed

        Assert.True(panel.Shows("res://shaders/water.vshd"));
        panel.OpenGraph(rig.Project, "res://shaders/water.vshd");

        Assert.Same(water, panel.Model);
        Assert.True(panel.Open);
        Assert.True(water.Dirty);
        Assert.False(panel.Shows("res://shaders/fire.vshd"));
        panel.OpenGraph(rig.Project, "res://shaders/fire.vshd");
        Assert.Equal([panel.Model!], rig.Project.Graphs);
    }

    [Theory]
    [InlineData("res://shaders/water.vshd", "res://shaders/sea.vshd", "res://shaders/sea.vshd")]
    [InlineData("res://shaders/water.vshd", "res://shaders/Water.vshd", "res://shaders/Water.vshd")]
    [InlineData("res://shaders", "res://looks", "res://looks/water.vshd")]
    public void AnOpenGraphFollowsItsFileWhenItMoves(string from, string to, string now)
    {
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;
        rig.Write("game/shaders/water.vshd", Graph);
        project.NotifyAssetsChanged();
        using var panel = new MaterialGraphPanel();
        panel.OpenGraph(project, "res://shaders/water.vshd");
        _ = panel.Model!.AddNode("math.add", 0f, 0f);

        MoveResult moved = new MoveDialogModel(project, [(from, to)]) { Consent = true, SaveSceneConsent = true }.Apply();

        Assert.Equal(MoveOutcome.Moved, moved.Outcome);
        Assert.Equal(now, panel.CurrentPath);
        Assert.True(project.SaveGraph(panel.Model), panel.Model.SaveProblem);
        Assert.Contains("math.add", project.Session.World.Files!.ReadAllText(now), StringComparison.Ordinal);
        Assert.Equal([now], project.Session.World.Files!.EnumerateFiles("res://", "*.vshd", recursive: true));
    }

    [Fact]
    public void DeletingTheFileOfAnOpenGraphSaysSoAndClosesIt()
    {
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;
        rig.Write("game/shaders/water.vshd", Graph);
        project.NotifyAssetsChanged();
        using var panel = new MaterialGraphPanel();
        panel.OpenGraph(project, "res://shaders/water.vshd");
        _ = panel.Model!.AddNode("math.add", 0f, 0f);

        DeletePlan plan = project.Browser.PlanDelete(["res://shaders"]);
        Assert.Contains(plan.Warnings, w => w.Contains("res://shaders/water.vshd is open in a graph editor", StringComparison.Ordinal) && w.Contains("unsaved changes are lost", StringComparison.Ordinal));
        Assert.True(project.Browser.Delete(plan).Success);

        Assert.Empty(project.Graphs);
        Assert.Empty(project.Unsaved());
        Assert.False(panel.Shows("res://shaders/water.vshd"));
    }

    [Fact]
    public void OpeningASceneFromTheAssetsPanelDoesNotDropTheOpenOne()
    {
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;
        project.CreateEmpty();
        project.SaveSceneAs("res://scenes/level");
        project.NewScene();
        project.CreateEmpty();
        AssetBrowserModel browser = project.Browser;
        browser.Navigate("res://scenes");
        List<string> asked = [];

        Assert.Equal(OpenOutcome.Failed, browser.Open("res://scenes/level.wscn"));   // no editor to ask
        Assert.Contains("Save or discard", browser.Notice, StringComparison.Ordinal);
        Assert.Equal(OpenOutcome.AskedForScene, browser.Open("res://scenes/level.wscn", new OpenHandlers(OpenScene: asked.Add)));

        Assert.Equal(["res://scenes/level.wscn"], asked);
        Assert.Null(project.ScenePath);
        Assert.Single(project.World.Roots());
    }
}
