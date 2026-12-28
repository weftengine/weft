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
using Weft.Editor.Preview;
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
    internal override GraphCanvasHooks CreateHooks() => new()
    {
        DrawNodeBody = DrawNodeBody,
        Title = static node => node.Type == AnimationGraphRegistry.State ? GraphEditorModel.NameOf(node) : null,
        Opens = node => AnimationNodeView.FileOf(Ctx!, node) is not null,
        Open = OpenNode,
        Status = model => _trying && model.IsMachine ? _trial.Playing?.StatusOf(string.Join('/', model.Level)) : null,
    };

    /// <inheritdoc/>
    protected override void OnOpened(EditorProject project)
    {
        _parameters.Clear();
        _trial = new GraphTrial();
    }

    /// <inheritdoc/>
    protected override void DrawToolbarExtras(EditorContext ctx, GraphEditorModel model)
    {
        Ui.SameLine();
        if (Gui.Checkbox("Try it", ref _trying) && _trying)
        {
            _trial.Restart();
        }

        Gui.Tooltip("Plays the graph on a model as it is edited: the parameters are moved by hand, and the states and transitions that play are lit.");
    }

    private GraphTrial _trial = new();
    private bool _trying;
    private readonly ImGuiInspectorUi _ui = new();

    private readonly AnimationParametersView _parameters = new();
    private readonly BlendPlaneView _plane = new();

    // Goes into the graph inside a node, or opens the file it names.
    private void OpenNode(ContentGraphNode node)
    {
        if (node.Inner is not null)
        {
            Canvas?.Enter(node.Id);
        }
        else if (AnimationNodeView.FileOf(Ctx!, node) is { } file)
        {
            OpenAfter(file);
        }
    }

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

        if (AnimationNodeView.FileOf(Ctx!, node) is { } file)
        {
            ImGui.Dummy(Gui.V(new Vector2(0f, 2f)));
            if (Gui.SmallButton($"{VfsPath.FileName(file)}...##open_{node.Id}"))
            {
                OpenNode(node);
            }

            Gui.Tooltip("Open this graph (or double-click the node)");
            return;
        }

        GraphProperty? summary = node.FindProperty("clip") is { Value.Length: > 0 } clip ? clip : node.FindProperty("param") is { Value.Length: > 0 } param ? param : node.FindProperty("slot") is { Value.Length: > 0 } slot ? slot : null;
        if (summary is null)
        {
            return;
        }

        ImGui.Dummy(Gui.V(new Vector2(0f, 2f)));
        ImGui.PushStyleColorVec4(ImGuiCol.Text, *ImGui.GetStyleColorVec4(ImGuiCol.TextDisabled));
        string second = node.FindProperty("paramY") is { Value.Length: > 0 } up ? $", {up.Value}" : "";
        Ui.Text($"{FieldLabels.Humanize(summary.Name)}: {AnimationNodeView.AssetText(summary)}{second}");
        ImGui.PopStyleColor(1);
    }

    /// <inheritdoc/>
    private protected override void DrawSidePanel(EditorContext ctx, GraphEditorModel model, GraphCanvas canvas)
    {
        if (_trying && ctx.GraphPreview is { } preview)
        {
            _trial.Use(model.LastAnimationCompile?.Graph, ctx.Project.Session.Models.Animations);
            _trial.Skeleton = ctx.Project.Session.Models.Skeletons.Find(preview.BodySkeleton);
            preview.Player = _trial.Play;
            preview.Wanted = _trial.Clips;
            preview.Show(model.Path);
            GraphTrialView.Draw(ctx, _ui, preview, _trial);
        }

        _parameters.Draw(ctx, model, _trying ? _trial.Playing : null);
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
            AnimationNodeView.Draw(ctx, model, node, OpenNode, _plane, _trying ? _trial.Playing : null);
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
