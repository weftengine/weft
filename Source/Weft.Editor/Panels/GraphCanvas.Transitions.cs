using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Content.Animation;
using Weft.Content.Graphs;
using Weft.DevTools;
using Weft.Editor.Graphs;
using Weft.Editor.Icons;
using Weft.Native.CImGui;
using Weft.Native.ImNodes;
using Weft.Rendering.Animation;
using ContentGraphNode = Weft.Content.Graphs.GraphNode;

namespace Weft.Editor.Panels;

// The inside of a state machine: its transitions, as arrows between the states under the nodes, and the handle of a state that a new one is pulled from.
internal sealed unsafe partial class GraphCanvas
{
    private const string TransitionPopup = "##graph_transition_menu";
    private const float HandleRadius = 6f;
    private const float Reach = 8f;

    private int _transition = -1;
    private GraphTransition? _transitionWas;
    private bool _openTransitionMenu;
    private string? _pullingFrom;
    private bool _pullingByMenu;
    private IReadOnlyList<Vector2[]> _paths = [];

    /// <summary>The place of the selected transition in the graph, or -1.</summary>
    public int SelectedTransition => _transition;

    /// <summary>Selects the transition at <paramref name="index"/>, and nothing else.</summary>
    public void SelectTransition(int index)
    {
        _transition = index;
        _transitionWas = null;
        _pendingSelect = null;
        _clearNodes = true;
    }

    private bool _clearNodes;

    // An undo, or another editor of the file, may have put another transition in its place: it is no longer selected then.
    private void KeepTransition(GraphEditorModel model)
    {
        GraphTransition? now = (uint)_transition < (uint)model.Document.Transitions.Count ? model.Document.Transitions[_transition] : null;
        if (now is null || (_transitionWas is { } was && (was.From, was.To) != (now.From, now.To)))
        {
            _transition = -1;
            now = null;
        }

        _transitionWas = now;
    }

    private Dictionary<string, CanvasRect> Places(GraphEditorModel model)
    {
        var places = new Dictionary<string, CanvasRect>(StringComparer.Ordinal);
        foreach (ContentGraphNode node in model.Document.Nodes)
        {
            if (DrawnSize(node.Id) is not { } size)
            {
                continue;
            }

            float x = node.X;
            float y = node.Y;
            if (!_placeAll)
            {
                Nodes.GetNodeGridSpacePos(_nodeIds[node.Id], &x, &y);
            }

            Vector2 min = GridToScreen(new Vector2(x, y));
            places[node.Id] = new CanvasRect(min, min + new Vector2(size.Width, size.Height));
        }

        return places;
    }

    // Before the frames and the nodes are drawn: what is under the pointer takes the click, so that the canvas does not begin to select with a box.
    private void HandleTransitions(GraphEditorModel model, Dictionary<string, CanvasRect> places)
    {
        KeepTransition(model);
        _paths = TransitionLayout.Paths(model.Document.Transitions, places);
        Vector2 mouse = Gui.Mouse;
        bool isFree = _pullingFrom is null && InCanvas(mouse) && !Gui.AnyPopupOpen();
        string? under = null;
        foreach ((string id, CanvasRect place) in places)
        {
            under = place.Contains(mouse) ? id : under;
            if (model.ReadOnly)
            {
                continue;
            }

            Vector2 handle = HandleOf(place);
            Gui.PushId(id);
            ImGui.SetCursorScreenPos(Gui.V(handle - new Vector2(HandleRadius + 2f)));
            Gui.InvisibleButton("##transition_from", new Vector2((HandleRadius + 2f) * 2f));
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.None) && _pullingFrom is null)
            {
                _hoveredHandle = id;
                _transitionTip = "Pull a transition to another state, or let it go on the empty canvas to add a state";
            }

            if (ImGui.IsItemActivated())
            {
                (_pullingFrom, _pullingByMenu) = (id, false);
            }

            Gui.PopId();
        }

        _hoveredTransition = isFree && under is null && _hoveredHandle is null ? TransitionLayout.Nearest(_paths, mouse, Reach) : -1;
        if (_hoveredTransition >= 0)
        {
            ImGui.SetCursorScreenPos(Gui.V(mouse - new Vector2(Reach)));
            Gui.InvisibleButton("##transition", new Vector2(Reach * 2f));
            GraphTransition transition = model.Document.Transitions[_hoveredTransition];
            string when = AnimationGraphText.When(transition, model.Root);
            _transitionTip = $"{StateName(model, transition.From)} to {StateName(model, transition.To)}\n{(when.Length > 0 ? when : "No condition yet")}";
            if (Gui.MouseClicked(ImGuiMouseButton.Left) || Gui.MouseClicked(ImGuiMouseButton.Right))
            {
                SelectTransition(_hoveredTransition);
                _openTransitionMenu = Gui.MouseClicked(ImGuiMouseButton.Right);
            }
        }
        else if (isFree && Gui.MouseClicked(ImGuiMouseButton.Left))
        {
            _transition = -1; // a click beside it
        }
    }

    // After the nodes were drawn: what changes the graph, and what is drawn over it.
    private void FinishTransitions(GraphEditorModel model, Dictionary<string, CanvasRect> places)
    {
        if (_transitionTip is { } tip)
        {
            _transitionTip = null;
            _ = ImGui.BeginTooltip();
            Ui.Text(tip);
            ImGui.EndTooltip();
        }

        Vector2 mouse = Gui.Mouse;
        string? under = null;
        foreach ((string id, CanvasRect place) in places)
        {
            under = place.Contains(mouse) ? id : under;
        }

        FinishPulling(model, places, under, mouse);
    }

    private string? _transitionTip;
    private int _hoveredTransition = -1;
    private string? _hoveredHandle;

    private static string StateName(GraphEditorModel model, string id) => model.Document.FindNode(id) is { } node ? GraphEditorModel.NameOf(node) : id;

    private static Vector2 HandleOf(CanvasRect state) => new(state.Max.X + HandleRadius + 3f, state.Center.Y);

    // The arrow that is being pulled goes to the state it is let go on (a click on it, when it was begun from the menu), or to a new one.
    private void FinishPulling(GraphEditorModel model, Dictionary<string, CanvasRect> places, string? under, Vector2 mouse)
    {
        if (_pullingFrom is not { } from)
        {
            return;
        }

        if (!places.ContainsKey(from) || Gui.KeyPressed(ImGuiKey.ImGuiKeyEscape) || Gui.MouseClicked(ImGuiMouseButton.Right))
        {
            _pullingFrom = null;
            return;
        }

        if (_pullingByMenu ? !Gui.MouseClicked(ImGuiMouseButton.Left) : Gui.MouseDown(ImGuiMouseButton.Left))
        {
            return;
        }

        _pullingFrom = null;
        int added = under is not null && under != from ? model.AddTransition(from, under)
            : under is null && InCanvas(mouse) && Vector2.Distance(mouse, HandleOf(places[from])) > 24f ? model.AddStateAfter(from, ScreenToGrid(mouse).X, ScreenToGrid(mouse).Y - 20f)
            : -1;
        if (added >= 0)
        {
            SelectTransition(added);
        }
    }

    private bool InCanvas(Vector2 point) => ImGui.IsWindowHovered(ImGuiHoveredFlags.ChildWindows | ImGuiHoveredFlags.AllowWhenBlockedByActiveItem) && new CanvasRect(_canvasMin, _canvasMin + _canvasSize).Contains(point);

    // Over the frames, under the nodes.
    private void DrawTransitions(GraphEditorModel model, Dictionary<string, CanvasRect> places)
    {
        ImDrawList* draw = ImGui.GetWindowDrawList();
        StateMachineStatus? status = hooks.Status?.Invoke(model);
        for (int i = 0; i < _paths.Count; i++)
        {
            GraphTransition transition = model.Document.Transitions[i];
            if (status is { } doing && doing.Transition == i && doing.State.Id == transition.To)
            {
                DrawArrow(draw, _paths[i], GraphStyle.Good, 7f); // under it: it can be selected too
            }

            bool isEmpty = transition.Conditions.Count == 0 && transition.Exit is null;
            uint color = i == _transition ? GraphStyle.Selection : isEmpty ? GraphStyle.Bad : i == _hoveredTransition ? GraphStyle.TransitionHovered : GraphStyle.Transition;
            DrawArrow(draw, _paths[i], color, i == _transition || i == _hoveredTransition ? 3f : 2f);
        }

        foreach ((string id, CanvasRect place) in places)
        {
            if (id == model.StartState)
            {
                // Where the machine begins: an arrow from nowhere.
                Vector2 at = new(place.Min.X, place.Center.Y);
                DrawArrow(draw, [at - new Vector2(34f, 0f), at], GraphStyle.Good, 2.5f);
                ImGui.ImDrawListAddCircleFilled(draw, Gui.V(at - new Vector2(34f, 0f)), 5f, GraphStyle.Good, 0);
            }

            if (!model.ReadOnly)
            {
                bool isHot = id == _hoveredHandle || id == _pullingFrom;
                ImGui.ImDrawListAddCircleFilled(draw, Gui.V(HandleOf(place)), isHot ? HandleRadius : HandleRadius - 2f, isHot ? GraphStyle.Selection : GraphStyle.WithAlpha(GraphStyle.Transition, 110), 0);
            }
        }

        if (status is { } now)
        {
            DrawActivity(draw, places, now.State.Id, now.Shows, now.Played);
            if (now.Leaving is { } leaving && leaving.Id != now.State.Id)
            {
                DrawActivity(draw, places, leaving.Id, 1f - now.Shows, null);
            }
        }

        _hoveredHandle = null;
        if (_pullingFrom is { } from && places.TryGetValue(from, out CanvasRect start))
        {
            Vector2 mouse = Gui.Mouse;
            foreach ((string id, CanvasRect place) in places)
            {
                if (id != from && place.Contains(mouse) && model.Document.FindNode(id) is { Type: AnimationGraphRegistry.State })
                {
                    ImGui.ImDrawListAddRect(draw, Gui.V(place.Min - new Vector2(4f)), Gui.V(place.Max + new Vector2(4f)), GraphStyle.Selection, GraphStyle.NodeRounding + 4f, 2.5f, ImDrawFlags.None);
                }
            }

            DrawArrow(draw, [HandleOf(start), mouse], GraphStyle.Selection, 2.5f);
        }
    }

    // The state that plays while the graph is tried: a frame around it, as strong as the state shows, and under it a line as long as what it has played of its length.
    private static void DrawActivity(ImDrawList* draw, Dictionary<string, CanvasRect> places, string id, float shows, float? played)
    {
        if (!places.TryGetValue(id, out CanvasRect place))
        {
            return;
        }

        uint color = GraphStyle.WithAlpha(GraphStyle.Good, (byte)(60f + (195f * Math.Clamp(shows, 0f, 1f))));
        ImGui.ImDrawListAddRect(draw, Gui.V(place.Min - new Vector2(4f)), Gui.V(place.Max + new Vector2(4f)), color, GraphStyle.NodeRounding + 4f, 2.5f, ImDrawFlags.None);
        if (played is { } share)
        {
            float part = share > 1f ? share - MathF.Floor(share) : MathF.Max(share, 0f);
            Vector2 from = new(place.Min.X, place.Max.Y + 10f);
            ImGui.ImDrawListAddRectFilled(draw, Gui.V(from), Gui.V(new Vector2(place.Max.X, from.Y + 3f)), GraphStyle.WithAlpha(GraphStyle.Good, 50), 1.5f, ImDrawFlags.None);
            ImGui.ImDrawListAddRectFilled(draw, Gui.V(from), Gui.V(new Vector2(from.X + ((place.Max.X - place.Min.X) * part), from.Y + 3f)), GraphStyle.Good, 1.5f, ImDrawFlags.None);
        }
    }

    private static void DrawArrow(ImDrawList* draw, Vector2[] path, uint color, float thickness)
    {
        if (path.Length < 2)
        {
            return;
        }

        Vector2 tip = path[^1];
        Vector2 way = tip - path[^2];
        if (way.LengthSquared() < 1e-3f)
        {
            return;
        }

        way = Vector2.Normalize(way);
        Vector2 aside = new(-way.Y, way.X);
        Vector2 neck = tip - (way * 11f);
        for (int i = 1; i < path.Length; i++)
        {
            ImGui.ImDrawListAddLine(draw, Gui.V(path[i - 1]), Gui.V(i == path.Length - 1 && Vector2.Distance(path[i], path[i - 1]) > 11f ? neck : path[i]), color, thickness, ImDrawFlags.None);
        }

        ImGui.ImDrawListAddTriangleFilled(draw, Gui.V(tip), Gui.V(neck + (aside * 6f)), Gui.V(neck - (aside * 6f)), color);
    }

    private void DrawTransitionMenu(EditorContext ctx, GraphEditorModel model)
    {
        if (_openTransitionMenu)
        {
            _openTransitionMenu = false;
            Gui.OpenPopup(TransitionPopup);
        }

        if (!Gui.BeginPopup(TransitionPopup))
        {
            return;
        }

        if (_transition >= 0 && IconUi.MenuItem(ctx.Icons, IconId.Delete, "Delete", ctx.Shortcut("graph.delete"), enabled: !model.ReadOnly))
        {
            _ = model.RemoveTransition(_transition);
            _transition = -1;
        }

        ImGui.EndPopup();
    }

    // What the menu of a node has for a state, or the node of any state.
    private void DrawStateItems(EditorContext ctx, GraphEditorModel model, ContentGraphNode node)
    {
        bool isState = node.Type == AnimationGraphRegistry.State;
        if (IconUi.MenuItem(ctx.Icons, IconId.Next, "New transition", enabled: !model.ReadOnly))
        {
            (_pullingFrom, _pullingByMenu) = (node.Id, true);
        }

        if (isState && IconUi.MenuItem(ctx.Icons, IconId.Refresh, "New transition to itself", enabled: !model.ReadOnly) && model.AddTransition(node.Id, node.Id) is >= 0 and int added)
        {
            SelectTransition(added);
        }

        if (isState && IconUi.MenuItem(ctx.Icons, IconId.Play, "Start here", enabled: !model.ReadOnly && model.StartState != node.Id))
        {
            _ = model.SetStartState(node.Id);
        }
    }
}
