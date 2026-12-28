using System.Collections.Generic;
using Weft.Interop;
using Weft.Native.CImGui;

namespace Weft.Editor;

/// <summary>A cut of the window in two: the panels of one side, and what the rest is made of.</summary>
/// <param name="Side">Where the part that is cut off goes.</param>
/// <param name="Share">How much of the room it takes, from 0 to 1.</param>
/// <param name="Panels">The panels in it, as tabs, in their order.</param>
/// <param name="Below">Panels under them in the same part, or none.</param>
public sealed record LayoutCut(ImGuiDir Side, float Share, string[] Panels, string[]? Below = null);

/// <summary>An arrangement of the panels that the Window menu offers.</summary>
/// <param name="Name">What the menu calls it.</param>
/// <param name="Description">What it is good for.</param>
/// <param name="Cuts">The parts, cut off the window one after the other; the viewport gets what is left.</param>
public sealed record PanelLayout(string Name, string Description, IReadOnlyList<LayoutCut> Cuts);

/// <summary>The arrangements of the panels the editor comes with (Window &gt; Layout). A panel can be dragged elsewhere afterwards; the editor remembers where everything is when it closes.</summary>
public static unsafe class PanelLayouts
{
    /// <summary>The panels every arrangement has a place for.</summary>
    public static IReadOnlyList<string> Panels { get; } = ["Viewport", "Hierarchy", "Inspector", "Assets", "Console", "Profiler", "Render graph"];

    /// <summary>The one the editor starts with.</summary>
    public static PanelLayout Default { get; } = new("Default", "The hierarchy, the viewport over the assets, the inspector",
    [
        new(ImGuiDir.Left, 0.18f, ["Hierarchy"]),
        new(ImGuiDir.Right, 0.27f, ["Inspector"]),
        new(ImGuiDir.Down, 0.3f, ["Assets", "Console", "Profiler", "Render graph"]),
    ]);

    /// <summary>All of them.</summary>
    public static IReadOnlyList<PanelLayout> All { get; } =
    [
        Default,
        new("Wide assets", "The assets take the whole width at the bottom",
        [
            new(ImGuiDir.Down, 0.32f, ["Assets", "Console", "Profiler", "Render graph"]),
            new(ImGuiDir.Left, 0.18f, ["Hierarchy"]),
            new(ImGuiDir.Right, 0.27f, ["Inspector"]),
        ]),
        new("Tall viewport", "The assets stand under the hierarchy, and the viewport has the whole height",
        [
            new(ImGuiDir.Left, 0.24f, ["Hierarchy"], ["Assets", "Console", "Profiler", "Render graph"]),
            new(ImGuiDir.Right, 0.29f, ["Inspector"]),
        ]),
        new("Lists on the right", "The hierarchy over the inspector on the right, the viewport on the left",
        [
            new(ImGuiDir.Right, 0.27f, ["Hierarchy"], ["Inspector"]),
            new(ImGuiDir.Down, 0.3f, ["Assets", "Console", "Profiler", "Render graph"]),
        ]),
    ];

    /// <summary>Docks the panels in the dock space <paramref name="dock"/> as <paramref name="layout"/> says, whatever was there.</summary>
    internal static void Build(PanelLayout layout, uint dock, ImVec2 size)
    {
        ImGui.DockBuilderRemoveNode(dock);
        _ = ImGui.DockBuilderAddNode(dock, (ImGuiDockNodeFlags)ImGuiDockNodeFlagsPrivate.DockSpace);
        ImGui.DockBuilderSetNodeSize(dock, size);
        uint rest = dock;
        foreach (LayoutCut cut in layout.Cuts)
        {
            uint part = 0;
            uint left = 0;
            _ = ImGui.DockBuilderSplitNode(rest, cut.Side, cut.Share, &part, &left);
            rest = left;
            if (cut.Below is { } below)
            {
                uint bottom = 0;
                uint top = 0;
                _ = ImGui.DockBuilderSplitNode(part, ImGuiDir.Down, 0.5f, &bottom, &top);
                Dock(below, bottom);
                part = top;
            }

            Dock(cut.Panels, part);
        }

        Dock(["Viewport"], rest);
        ImGui.DockBuilderFinish(dock);
    }

    private static void Dock(string[] panels, uint node)
    {
        foreach (string panel in panels)
        {
            fixed (byte* name = Utf8.ToZeroTerminated(panel))
            {
                ImGui.DockBuilderDockWindow(name, node);
            }
        }
    }
}
