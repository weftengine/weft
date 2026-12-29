using Weft.Rendering;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>What the viewport's menus chose to see of how the picture is made stays when the game is played and stopped; what a script chose goes with the game.</summary>
[Collection("editor")]
public class DebugViewChoiceTests
{
    [Fact]
    public void AChoiceOfTheMenuGoesFromSessionToSessionAndOneOfAScriptDoesNot()
    {
        var gizmo = new GizmoSettings();
        var edited = new DebugViewOptions();
        gizmo.ChangeView(edited, o => o.View = DebugView.Wireframe);
        gizmo.ChangeView(edited, o => o.ShowBounds = true);
        Assert.Equal((DebugView.Wireframe, true), (edited.View, edited.ShowBounds));

        var played = new DebugViewOptions();
        gizmo.KeepView(played);
        Assert.Equal((DebugView.Wireframe, true), (played.View, played.ShowBounds));
        played.View = DebugView.Unlit; // a script of the game

        var stopped = new DebugViewOptions();
        gizmo.KeepView(stopped);
        Assert.Equal((DebugView.Wireframe, true), (stopped.View, stopped.ShowBounds));

        var chosen = new DebugViewOptions { View = DebugView.Overdraw }; // a script that chose while the scene was starting
        gizmo.KeepView(chosen);
        Assert.Equal((DebugView.Overdraw, false), (chosen.View, chosen.ShowBounds));
    }

    [Fact]
    public void AProjectsSessionHasTheOptionsItsScriptsChange()
    {
        using var rig = new ProjectRig();
        Assert.Same(rig.Project.Session.DebugView, DebugDrawLibrary.ViewTarget);
        rig.Project.Session.DebugView.View = DebugView.Depth;
        Assert.Equal("depth", DebugDrawLibrary.GetView());
    }
}
