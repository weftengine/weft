using System;
using System.Collections.Generic;
using System.Linq;
using Weft.DevTools;
using Weft.Editor.Icons;
using Weft.Native.CImGui;
using Weft.Native.ImNodes;
using Weft.Rendering.Graph;

namespace Weft.Editor.Panels;

/// <summary>A pin of a pass: one resource it reads (input) or writes (output).</summary>
public sealed record GraphPin(int Id, string Resource);

/// <summary>A pass of the render graph laid out as a node: its column is how many passes it waits for in a row, its row the place among the passes of that column.</summary>
public sealed record GraphNode(int Id, string Name, int Column, int Row, IReadOnlyList<GraphPin> Inputs, IReadOnlyList<GraphPin> Outputs);

/// <summary>A resource handed from the pass that last wrote it to a pass that reads it.</summary>
public sealed record GraphLink(int Id, int FromPin, int ToPin);

/// <summary>The render graph's plan as nodes and links: what the render graph panel draws, with no ImGui in it so that it is tested on its own.</summary>
public static class RenderGraphLayout
{
    public static (List<GraphNode> Nodes, List<GraphLink> Links) Build(GraphPlan plan)
    {
        var nodes = new List<GraphNode>();
        var links = new List<GraphLink>();
        var lastWriter = new Dictionary<string, (int Node, int Pin)>(StringComparer.Ordinal);
        var column = new Dictionary<int, int>();
        var rowsInColumn = new Dictionary<int, int>();
        int index = 0;
        foreach (PassPlan pass in plan.Passes.Where(p => !p.Culled))
        {
            int id = ++index;
            var inputs = new List<GraphPin>();
            var outputs = new List<GraphPin>();
            int level = 0;
            foreach (string resource in pass.Reads.Distinct(StringComparer.Ordinal).Take(49))
            {
                var pin = new GraphPin((id * 100) + inputs.Count, resource);
                inputs.Add(pin);
                if (lastWriter.TryGetValue(resource, out (int Node, int Pin) writer))
                {
                    links.Add(new GraphLink(links.Count + 1, writer.Pin, pin.Id));
                    level = Math.Max(level, column[writer.Node] + 1);
                }
            }

            foreach (string resource in pass.Writes.Distinct(StringComparer.Ordinal).Take(49))
            {
                var pin = new GraphPin((id * 100) + 50 + outputs.Count, resource);
                outputs.Add(pin);
                lastWriter[resource] = (id, pin.Id);
            }

            column[id] = level;
            int row = rowsInColumn.GetValueOrDefault(level);
            rowsInColumn[level] = row + 1;
            nodes.Add(new GraphNode(id, pass.Name, level, row, inputs, outputs));
        }

        return (nodes, links);
    }
}

/// <summary>The passes of the last frame's render graph as a read-only node view (imnodes): which pass writes what and which reads it.</summary>
public sealed class RenderGraphPanel
{
    private string _positionedFor = "";

    public void Draw(EditorContext ctx)
    {
        if (!Ui.Begin("Render graph", Gui.PanelFlags))
        {
            Ui.End();
            return;
        }

        if (ctx.Plan is not { } plan)
        {
            Ui.Text("No frame has been drawn yet.");
            Ui.End();
            return;
        }

        (List<GraphNode> nodes, List<GraphLink> links) = RenderGraphLayout.Build(plan);
        string signature = string.Join('|', nodes.Select(n => n.Name));
        bool place = signature != _positionedFor;
        _positionedFor = signature;

        if (EditorUi.ToolButton(ctx.Icons, IconId.Refresh, "rg_place", "Put the passes back where they belong", text: "Arrange"))
        {
            place = true;
        }

        Gui.SameLine(0f);
        bool minimap = ctx.Preferences.GraphMinimap;
        if (EditorUi.ToolButton(ctx.Icons, IconId.Layout, "rg_minimap", "The small map of the whole graph", active: minimap, text: "Map"))
        {
            ctx.Preferences.GraphMinimap = !minimap;
        }

        EditorUi.ToolbarSeparator();
        ImGui.AlignTextToFramePadding();
        EditorUi.Muted($"{nodes.Count} passes, {links.Count} links");
        Ui.Separator();
        DrawGraph(nodes, links, place, ctx.Preferences.GraphMinimap);
        Ui.End();
    }

    /// <summary>
    /// Draws the passes as nodes and their resources as links in an imnodes editor, in the editor window that is current. <paramref name="place"/> puts the nodes at the places their columns and rows give
    /// (when the graph is not the one drawn before; after that the person's own arrangement stays).
    /// </summary>
    public static void DrawGraph(IReadOnlyList<GraphNode> nodes, IReadOnlyList<GraphLink> links, bool place, bool minimap)
    {
        // The colours of the other graph editors, and the node editor's own grid (this view draws no grid of its own); the title bars keep the blue they always had, with white text in every theme.
        GraphStyle.PushEditorColors();
        Nodes.PushColorStyle((int)AnodesColor.GridLine, GraphStyle.GridMajor);
        Nodes.PushColorStyle((int)AnodesColor.GridLinePrimary, GraphStyle.GridDot);
        Nodes.PushColorStyle((int)AnodesColor.TitleBar, GraphStyle.Abgr(0x29, 0x4A, 0x7A));
        Nodes.PushColorStyle((int)AnodesColor.TitleBarHovered, GraphStyle.Abgr(0x34, 0x61, 0x99));
        Nodes.PushColorStyle((int)AnodesColor.TitleBarSelected, GraphStyle.Abgr(0x3A, 0x66, 0xA8));
        Nodes.BeginNodeEditor();
        foreach (GraphNode node in nodes)
        {
            uint passBar = PassTitleColor(node.Name);
            Nodes.PushColorStyle((int)AnodesColor.TitleBar, passBar);
            Nodes.PushColorStyle((int)AnodesColor.TitleBarHovered, passBar);
            Nodes.BeginNode(node.Id);
            Nodes.BeginNodeTitleBar();
            ImGui.PushStyleColorU32(ImGuiCol.Text, GraphStyle.HeaderText);
            bool passBold = EditorFonts.PushBold();
            Ui.Text(node.Name);
            EditorFonts.Pop(passBold);
            ImGui.PopStyleColor(1);
            Nodes.EndNodeTitleBar();
            Nodes.PopColorStyle();
            Nodes.PopColorStyle();
            ImGui.PushStyleColorU32(ImGuiCol.Text, GraphStyle.PinText);
            foreach (GraphPin pin in node.Inputs)
            {
                Nodes.BeginInputAttribute(pin.Id, (int)AnodesPinShape.CircleFilled);
                Ui.Text(pin.Resource);
                Nodes.EndInputAttribute();
            }

            foreach (GraphPin pin in node.Outputs)
            {
                Nodes.BeginOutputAttribute(pin.Id, (int)AnodesPinShape.QuadFilled);
                Ui.Text(pin.Resource);
                Nodes.EndOutputAttribute();
            }

            if (node.Inputs.Count == 0 && node.Outputs.Count == 0)
            {
                // A pass that reads and writes nothing is only its title bar: the node's content starts at a cursor position nothing is drawn at, which ImGui reports as an error unless an item follows.
                ImGui.Dummy(default);
            }

            ImGui.PopStyleColor(1);
            Nodes.EndNode();
            if (place)
            {
                Nodes.SetNodeGridSpacePos(node.Id, 20 + (node.Column * 230), 20 + (node.Row * 150));
            }
        }

        foreach (GraphLink link in links)
        {
            Nodes.Link(link.Id, link.FromPin, link.ToPin);
        }

        if (minimap)
        {
            Nodes.Minimap(GraphStyle.MinimapSize, (int)GraphStyle.MinimapLocation);
        }

        Nodes.EndNodeEditor();
        for (int i = 0; i < 5; i++)
        {
            Nodes.PopColorStyle();
        }

        GraphStyle.PopEditorColors();
    }

    private static uint PassTitleColor(string name)
    {
        if (name.Contains("Shadow", StringComparison.OrdinalIgnoreCase))
        {
            return GraphStyle.Abgr(0x8A, 0x58, 0x28);
        }

        if (name.Contains("Post", StringComparison.OrdinalIgnoreCase) || name.Contains("Tone", StringComparison.OrdinalIgnoreCase) || name.Contains("Bloom", StringComparison.OrdinalIgnoreCase) || name.Contains("FXAA", StringComparison.OrdinalIgnoreCase) || name.Contains("TAA", StringComparison.OrdinalIgnoreCase))
        {
            return GraphStyle.Abgr(0x68, 0x3A, 0x78);
        }

        if (name.Contains("Light", StringComparison.OrdinalIgnoreCase) || name.Contains("Sky", StringComparison.OrdinalIgnoreCase) || name.Contains("GI", StringComparison.OrdinalIgnoreCase) || name.Contains("SSAO", StringComparison.OrdinalIgnoreCase) || name.Contains("Cluster", StringComparison.OrdinalIgnoreCase))
        {
            return GraphStyle.Abgr(0x28, 0x60, 0x6B);
        }

        if (name.Contains("ImGui", StringComparison.OrdinalIgnoreCase) || name.Contains("UI", StringComparison.OrdinalIgnoreCase) || name.Contains("Clear", StringComparison.OrdinalIgnoreCase) || name.Contains("Present", StringComparison.OrdinalIgnoreCase))
        {
            return GraphStyle.Abgr(0x34, 0x6E, 0x3C);
        }

        return GraphStyle.Abgr(0x29, 0x4A, 0x7A);
    }
}
