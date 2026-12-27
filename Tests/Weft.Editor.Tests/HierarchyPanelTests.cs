using System;
using System.Collections.Generic;
using Weft.DevTools;
using Weft.Ecs;
using Weft.Editor.Editing;
using Weft.Editor.Panels;
using Weft.Editor.Input;
using Weft.Native.CImGui;
using Weft.Native.Tests;
using Weft.Reflection;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>The hierarchy, drawn for real in a headless ImGui frame and used with the mouse.</summary>
[Collection("editor")]
public sealed unsafe class HierarchyPanelTests
{
    private const string LampPrefab = """
        <Prefab>
          <Entity id="1" name="Lamp"><Entity id="2" name="Bulb"/></Entity>
        </Prefab>
        """;

    // The panel in a window of its own at the top left of the display.
    private sealed class PanelRig : IDisposable
    {
        private readonly ImGuiHost _host = new();
        private readonly HierarchyPanel _panel = new();

        public PanelRig(ProjectRig rig)
        {
            Context = new EditorContext(rig.Project, new EditorCamera(), new EditorLog(), _host) { Clipboard = new MemoryClipboard() };
            Frames(3);
        }

        public EditorContext Context { get; }

        public void Frames(int count)
        {
            for (int i = 0; i < count; i++)
            {
                _host.BeginFrame(800, 1200, 1f, 1f / 60f);
                ImGui.SetNextWindowPos(new ImVec2(), ImGuiCond.Always, new ImVec2());
                ImGui.SetNextWindowSize(new ImVec2 { X = 400, Y = 500 }, ImGuiCond.Always);
                _panel.Draw(Context);
                _host.EndFrame();
            }
        }

        public void Click(float x, float y, ImGuiMouseButton button = ImGuiMouseButton.Left)
        {
            ImGui.ImGuiIOAddMousePosEvent(_host.IO, x, y);
            Frames(2);
            ImGui.ImGuiIOAddMouseButtonEvent(_host.IO, (int)button, true);
            Frames(2);
            ImGui.ImGuiIOAddMouseButtonEvent(_host.IO, (int)button, false);
            Frames(2);
        }

        public void Dispose() => _host.Dispose();
    }

    private static Entity ParentWithChildren(EditorProject project)
    {
        Entity parent = project.CreateEmpty();
        project.CreateEmpty(project.CreateEmpty(parent));
        return parent;
    }

    private static Entity Instance(EditorProject project)
    {
        Assert.True(project.TryInstantiatePrefab("res://prefabs/lamp.wprf", default, null, out Entity lamp, out string? error), error);
        return lamp;
    }

    // A menu item changes the world while the tree is being drawn from lists that were read before: every item of the menu, clicked in turn, has to leave the panel drawing what is there.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EveryItemOfTheMenuOfARowCanBeClicked(bool instance)
    {
        NativeRequirements.Require(typeof(ImGui).Assembly, "cimgui");
        float row = FindRow(instance);
        var seen = new HashSet<string>();
        for (float below = 8; below < 330; below += 9)
        {
            using var rig = new ProjectRig();
            rig.Write("game/prefabs/lamp.wprf", LampPrefab);
            EditorProject project = rig.Project;
            Entity target = instance ? Instance(project) : ParentWithChildren(project);
            using var panel = new PanelRig(rig);
            project.Selected.Set(target);
            project.Copy(panel.Context.Clipboard);
            int before = rig.World.Roots().Count;

            panel.Click(120, row, ImGuiMouseButton.Right);
            panel.Click(160, row + below);
            panel.Frames(3);

            seen.Add(project.ActiveStage is not null ? "opened" : !rig.World.IsAlive(target) ? "deleted"
                : rig.World.Roots().Count > before ? "added" : instance && !rig.World.IsPrefabInstance(target) ? "unpacked" : "nothing");
        }

        Assert.Contains("deleted", seen);
        Assert.Contains("added", seen);
        Assert.Equal(instance, seen.Contains("unpacked"));
        Assert.Equal(instance, seen.Contains("opened"));
    }

    [Fact]
    public void TheShortcutsAreTheGamesWhileItPlaysInTheFocusedViewport()
    {
        NativeRequirements.Require(typeof(ImGui).Assembly, "cimgui");
        using var rig = new ProjectRig();
        using var panel = new PanelRig(rig);
        EditorContext context = panel.Context;
        context.ViewportFocused = true;
        Assert.Equal(KeyContext.Global, context.GlobalShortcutContext);

        Assert.True(rig.Project.Play(), rig.Project.PlayError);
        Assert.Equal(KeyContext.Game, context.GlobalShortcutContext);
        context.ViewportFocused = false;
        Assert.Equal(KeyContext.Global, context.GlobalShortcutContext);
        rig.Project.Stop();
    }

    // The height at which a click selects the first row.
    private static float FindRow(bool instance)
    {
        using var rig = new ProjectRig();
        rig.Write("game/prefabs/lamp.wprf", LampPrefab);
        Entity target = instance ? Instance(rig.Project) : ParentWithChildren(rig.Project);
        using var panel = new PanelRig(rig);
        for (float y = 30; y < 200; y += 6)
        {
            rig.Project.Selected.Clear();
            panel.Click(120, y);
            if (rig.Project.Selection == target)
            {
                return y + 3;
            }
        }

        throw new InvalidOperationException("no click selected the first row");
    }
}
