using System;
using System.Linq;
using System.Numerics;
using Weft.Content.Animation;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Graphs;
using Weft.Core.Assets;
using Weft.DevTools;
using Weft.Editor.Assets;
using Weft.Editor.Graphs;
using Weft.Editor.Icons;
using Weft.Editor.Inspector;
using Weft.Host.Editing;
using Weft.Native.CImGui;
using ContentGraphNode = Weft.Content.Graphs.GraphNode;
using ContentGraphPin = Weft.Content.Graphs.GraphPin;

namespace Weft.Editor.Panels;

/// <summary>
/// The editor of <c>.wagh</c> animation graphs (blend trees and state machines): the node canvas with the nodes of <see cref="AnimationGraphRegistry"/> and a side panel with the properties of the selected node.
/// </summary>
public sealed unsafe class AnimationGraphPanel() : GraphPanelBase("Animation graph", "AnimationGraph", GraphKind.Animation, "Select a .wagh animation graph in the Asset Browser to edit it.")
{
    /// <inheritdoc/>
    internal override GraphEditorModel CreateModel(EditorProject project, string path) => new(project.Session.World.Files!, path, AnimationGraphRegistry.CreateNode, assets: project.Session.World.Assets);

    /// <inheritdoc/>
    internal override GraphCanvasHooks CreateHooks() => new() { DrawNodeBody = DrawNodeBody, Title = static node => node.Type == AnimationGraphRegistry.State ? GraphEditorModel.NameOf(node) : null };

    private const string ClipProperty = "clip";

    // What a person reads for the clip of a node: its name, or for one of another file the file's and its own (walk.glb#Walk).
    internal static string ClipText(GraphProperty clip) => VfsPath.IsVirtual(clip.Value) && AssetRef.TryParse(clip.Value, out AssetRef reference) ? AssetCatalog.NameOf(reference.HasPath ? reference.Path : clip.Value) : clip.Value;

    // A line in the node that says what it plays or reads: the clip, the parameter. One with a graph has a button that opens it.
    private void DrawNodeBody(ContentGraphNode node, float width)
    {
        if (node.Inner is { } inner)
        {
            ImGui.Dummy(Gui.V(new Vector2(0f, 2f)));
            string holds = node.Type == AnimationGraphRegistry.Machine
                ? Plural.Of(inner.Nodes.Count(static n => n.Type == AnimationGraphRegistry.State), "state")
                : string.Join(", ", inner.Nodes.Where(static n => n.Type != AnimationGraphRegistry.Output && n.Type != AnimationGraphRegistry.Clip).Select(GraphEditorModel.NameOf).DefaultIfEmpty("Graph").Take(2));
            if (Gui.SmallButton($"{holds}...##open_{node.Id}"))
            {
                Canvas?.Enter(node.Id);
            }

            Gui.Tooltip("Open the graph inside (or double-click the node)");
            return;
        }

        GraphProperty? summary = node.FindProperty("clip") is { Value.Length: > 0 } clip ? clip : node.FindProperty("param") is { Value.Length: > 0 } param ? param : null;
        if (summary is null)
        {
            return;
        }

        ImGui.Dummy(Gui.V(new Vector2(0f, 2f)));
        ImGui.PushStyleColorVec4(ImGuiCol.Text, *ImGui.GetStyleColorVec4(ImGuiCol.TextDisabled));
        Ui.Text($"{FieldLabels.Humanize(summary.Name)}: {(summary.Name == ClipProperty ? ClipText(summary) : summary.Value)}");
        ImGui.PopStyleColor(1);
    }

    // The clip of a node: the name of one of the model's, typed (the graph does not know the model it will play on), or one of another file, picked from the list of the clips there are or dropped as a model file.
    private static void DrawClip(EditorContext ctx, GraphEditorModel model, ContentGraphNode node, GraphProperty prop)
    {
        AssetCatalog catalog = ctx.Project.Catalog;
        AssetPicker picker = catalog.PickerFor(AssetCatalog.ClipType);
        string value = prop.Value;
        Gui.PushId(node.Id);
        ImGui.SetNextItemWidth(-(ImGui.GetFrameHeight() + ImGui.GetStyle()->ItemInnerSpacing.X));
        if (Gui.InputText("##clip", ref value))
        {
            model.SetProperty(node.Id, GraphProperty.Text(prop.Name, value), merge: true);
        }

        if (VfsPath.IsVirtual(prop.Value))
        {
            Gui.Tooltip(prop.Value);
        }

        string? picked = null;
        if (Gui.BeginDropTarget())
        {
            if (Gui.AcceptText("ASSET") is { } dropped)
            {
                picked = AssetPart.TrySplit(dropped, out _, out _) ? dropped : AssetKinds.TypeOfPath(dropped) == "model" && catalog.ClipsOf(dropped) is [string first, ..] ? AssetPart.Join(dropped, first) : null;
            }

            Gui.EndDropTarget();
        }

        ImGui.SameLine(0f, ImGui.GetStyle()->ItemInnerSpacing.X);
        if (IconUi.IconButton(ctx.Icons, IconId.FileAnimationGraph, "pick_clip", "Pick a clip of a model file"))
        {
            picker.Open();
            Gui.OpenPopup("pick");
        }

        picked = ImGuiInspectorUi.DrawPicker(picker) ?? picked;
        if (picked is not null)
        {
            model.SetProperty(node.Id, GraphProperty.Asset(prop.Name, catalog.RefOf(picked)));
        }

        Gui.PopId();
    }

    /// <inheritdoc/>
    private protected override void DrawSidePanel(EditorContext ctx, GraphEditorModel model, GraphCanvas canvas)
    {
        if (canvas.SelectedTransition is >= 0 and var transition && transition < model.Document.Transitions.Count)
        {
            TransitionView.Draw(ctx, model, canvas, transition);
            return;
        }

        if (canvas.SelectedNode is { } id && model.Document.FindNode(id) is { } node)
        {
            AnimationNodeDef? def = AnimationGraphRegistry.Find(node.Type);
            GraphCategoryStyle style = GraphStyle.Category(def?.Category ?? "");
            IconUi.Inline(ctx.Icons, style.Icon, tint: GraphStyle.WithAlpha(style.Selected, 255));
            Ui.Text(def?.DisplayName ?? node.Type);
            ImGui.PushStyleColorVec4(ImGuiCol.Text, *ImGui.GetStyleColorVec4(ImGuiCol.TextDisabled));
            Ui.Text($"{def?.Category ?? "Unknown"} node, id {node.Id}");
            ImGui.PopStyleColor(1);
            ImGui.Spacing();
            Gui.SeparatorText("Properties");
            bool any = false;
            foreach (GraphProperty prop in node.Properties.Where(p => !p.IsRef || p.Name == ClipProperty))
            {
                any = true;
                Ui.Text(FieldLabels.Humanize(prop.Name));
                if (prop.Name == ClipProperty)
                {
                    DrawClip(ctx, model, node, prop);
                    continue;
                }

                string value = prop.Value;
                ImGui.SetNextItemWidth(-1f);
                if (Gui.InputText($"##{node.Id}_{prop.Name}", ref value))
                {
                    model.SetProperty(node.Id, GraphProperty.Text(prop.Name, value), merge: true);
                }
            }

            if (!any)
            {
                Ui.Text("This node has no properties.");
            }

            if (model.IsMachine)
            {
                TransitionView.DrawList(ctx, model, canvas, node.Id);
            }

            return;
        }

        if (canvas.SelectedNodes.Count > 1)
        {
            Ui.Text($"{canvas.SelectedNodes.Count} nodes selected");
            return;
        }

        Gui.SeparatorText("Graph");
        Ui.Text(VfsPath.FileName(model.Path));
        ImGui.PushStyleColorVec4(ImGuiCol.Text, *ImGui.GetStyleColorVec4(ImGuiCol.TextDisabled));
        Ui.Text(model.Path);
        ImGui.PopStyleColor(1);
        ImGui.Spacing();
        Ui.Text(SizeOf(model));
        Ui.Text(model.ReadOnly ? "Read-only (from a package or a mod)" : model.Dirty ? "Unsaved changes" : "Saved");
        ImGui.Spacing();
        ImGui.PushStyleColorVec4(ImGuiCol.Text, *ImGui.GetStyleColorVec4(ImGuiCol.TextDisabled));
        ImGui.PushTextWrapPos(0f);
        Ui.Text(model.IsMachine
            ? "Select a state or a transition to edit it. Pull the dot on the right side of a state to another one for a transition, or to the empty canvas for a new state. The green arrow points at the state it starts in (right click a state to change it)."
            : "Select a node to edit its properties. Right click, Space or Tab on the canvas adds a node; drag a link off a pin and let go on the canvas to add one that fits it.");
        ImGui.PopTextWrapPos();
        ImGui.PopStyleColor(1);
    }
}
