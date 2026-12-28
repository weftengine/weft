using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;
using Weft.Content.Graphs;
using Weft.DevTools;
using Weft.Editor.Graphs;
using Weft.Editor.Icons;
using Weft.Interop;
using Weft.Native.CImGui;
using Weft.Rendering.Animation;
using Weft.Native.ImNodes;
using ContentGraphLink = Weft.Content.Graphs.GraphLink;
using ContentGraphNode = Weft.Content.Graphs.GraphNode;
using ContentGraphPin = Weft.Content.Graphs.GraphPin;

namespace Weft.Editor.Panels;

/// <summary>What a graph editor puts in the nodes of its canvas besides the pins: the values of the unconnected inputs and the node's own properties. The canvas draws and lays out the rest.</summary>
internal sealed class GraphCanvasHooks
{
    /// <summary>How wide the value of an unconnected input pin is (0: it has none).</summary>
    public Func<ContentGraphNode, ContentGraphPin, float>? PinValueWidth { get; init; }

    /// <summary>Draws the value of an unconnected input pin, <see cref="PinValueWidth"/> wide, on the pin's row.</summary>
    public Action<ContentGraphNode, ContentGraphPin>? DrawPinValue { get; init; }

    /// <summary>Draws the node's own properties under its pins, in the width it is given.</summary>
    public Action<ContentGraphNode, float>? DrawNodeBody { get; init; }

    /// <summary>Whether a node shows a picture: it goes in the room under its inputs, beside its outputs.</summary>
    public Func<ContentGraphNode, bool>? HasPicture { get; init; }

    /// <summary>Draws the picture of a node at the cursor, in a square with the side it is given.</summary>
    public Action<ContentGraphNode, float>? DrawPicture { get; init; }

    /// <summary>What the header of a node says, when it is not the name of its type (null).</summary>
    public Func<ContentGraphNode, string?>? Title { get; init; }

    /// <summary>Whether a node with no graph inside opens something else: a file that it names.</summary>
    public Func<ContentGraphNode, bool>? Opens { get; init; }

    /// <summary>What the state machine that is edited is doing while the graph is tried, or null.</summary>
    public Func<GraphEditorModel, StateMachineStatus?>? Status { get; init; }

    /// <summary>Opens what <see cref="Opens"/> says a node does.</summary>
    public Action<ContentGraphNode>? Open { get; init; }
}

/// <summary>
/// The node canvas of a graph editor, over the node editor (ImNodes): the grid, the frames behind the nodes, the nodes with their pins in two columns (inputs on the left, outputs on the right, sharing rows), the links
/// coloured by the type they carry, the menu that adds a node (also what a link dropped on the empty canvas opens), the menu of a node and of a frame, and selection. Every change goes through the
/// <see cref="GraphEditorModel"/>, one undo step for each thing the author does.
/// </summary>
internal sealed unsafe partial class GraphCanvas(GraphKind kind, GraphCanvasHooks hooks) : IDisposable
{
    private const int PinsPerNode = 64;          // a node has at most GraphDocument.MaxPinsPerNode pins: pin number n of node number k is attribute k * 64 + n
    private const string AddPopup = "##graph_add_node";
    private const string NodePopup = "##graph_node_menu";
    private const string FramePopup = "##graph_frame_menu";

    private readonly Dictionary<string, int> _nodeIds = new(StringComparer.Ordinal);
    private readonly Dictionary<int, string> _nodeById = [];
    private readonly Dictionary<int, ContentGraphLink> _linkById = [];
    private readonly HashSet<string> _placed = new(StringComparer.Ordinal);
    private readonly List<string> _selected = [];
    private int _nextNodeId = 1;
    private bool _placeAll;
    private string? _pendingSelect;
    private bool _isCentered;
    private bool _showSelection;

    private Vector2 _origin;
    private Vector2 _panning;
    private Vector2 _canvasMin;
    private Vector2 _canvasSize;

    private string _search = "";
    private int _highlight;
    private bool _scrollToHighlight;
    private bool _openAdd;
    private Vector2 _spawn;
    private (string Node, string Pin, GraphPinDirection Direction)? _anchor;

    private string? _contextNode;
    private int _contextFrame = -1;
    private bool _openNodeMenu;
    private bool _openFrameMenu;
    private string _frameTitle = "";

    private FrameDrag? _frameDrag;
    private AnodesEditor* _editor;

    private sealed record FrameDrag(int Index, GraphGroup Start, bool Resize, List<(string Id, Vector2 Position)> Carried);

    // Each canvas has an editor of its own in the node editor (its panning, its nodes, its selection): the other editors on the screen (the render graph, the other graph window) have theirs. The one that was current is given back.
    internal AnodesEditor* Enter()
    {
        _editor = _editor != null ? _editor : Nodes.EditorCreate();
        AnodesEditor* previous = Nodes.EditorGet();
        Nodes.EditorSet(_editor);
        return previous;
    }

    /// <summary>Frees the node editor's state of this canvas.</summary>
    public void Dispose()
    {
        if (_editor != null)
        {
            Nodes.EditorFree(_editor);
            _editor = null;
        }
    }

    /// <summary>The ids of the selected nodes, as they were when the canvas was last drawn.</summary>
    public IReadOnlyList<string> SelectedNodes => _selected;

    /// <summary>The id of the one selected node, or null when none or several are.</summary>
    public string? SelectedNode => _selected.Count == 1 ? _selected[0] : null;

    /// <summary>Asks for every node to be put where the model has it on the next frame (after an undo, a redo or a reload moved or removed nodes behind the canvas's back).</summary>
    public void PlaceAll() => _placeAll = true;

    /// <summary>Selects the node <paramref name="nodeId"/> (and nothing else) once it has been drawn.</summary>
    public void Select(string nodeId) => _pendingSelect = nodeId;

    /// <summary>Moves the view so that <paramref name="nodeId"/> is in the middle of it, when it is not in the view.</summary>
    public void Reveal(string nodeId) => _revealed = nodeId;

    /// <summary>Moves the view so that the selected nodes are in the middle of it, or the whole graph when none is selected.</summary>
    public void ShowSelection() => _showSelection = true;

    private string? _revealed;

    private void RevealAsked(GraphEditorModel model)
    {
        if (_revealed is null || !_isCentered)
        {
            return; // a level that is entered now shows the whole of its graph first
        }

        if (model.Document.FindNode(_revealed) is { } node && DrawnSize(node.Id) is { } size)
        {
            Vector2 min = new Vector2(node.X, node.Y) + _panning;
            if (min.X < 0f || min.Y < 0f || min.X + size.Width > _canvasSize.X || min.Y + size.Height > _canvasSize.Y)
            {
                Vector2 pan = ((_canvasSize - new Vector2(size.Width, size.Height)) * 0.5f) - new Vector2(node.X, node.Y);
                Nodes.EditorResetPanning(MathF.Round(pan.X), MathF.Round(pan.Y));
            }
        }

        _revealed = null;
    }

    /// <summary>Opens the menu of node types for a node that will be added in the middle of the canvas.</summary>
    public void OpenAddMenu()
    {
        Open(null, _canvasMin + (_canvasSize * 0.5f));
    }

    /// <summary>The point of the grid that is at <paramref name="screen"/> on the screen.</summary>
    public Vector2 ScreenToGrid(Vector2 screen) => screen - _origin - _panning;

    private Vector2 GridToScreen(Vector2 grid) => grid + _origin + _panning;

    /// <summary>Draws the canvas (it fills what is left of the window), the menus it opens and the dragging of frames; makes the changes the author asks for in <paramref name="model"/>.</summary>
    public void Draw(EditorContext ctx, GraphEditorModel model)
    {
        _canvasMin = Gui.CursorScreen;
        _canvasSize = Gui.Available;
        foreach (ContentGraphNode node in model.Document.Nodes)
        {
            if (!_nodeIds.TryGetValue(node.Id, out _))
            {
                int number = _nextNodeId++;
                _nodeIds[node.Id] = number;
                _nodeById[number] = node.Id;
            }
        }

        AnodesEditor* previousEditor = Enter();
        KeepSelection(model);
        CenterAsked(model);
        RevealAsked(model);
        var linkedIn = new HashSet<(string Node, string Pin)>();
        var linkedOut = new HashSet<(string Node, string Pin)>();
        foreach (ContentGraphLink link in model.Document.Links)
        {
            linkedOut.Add((link.FromNode, link.FromPin));
            linkedIn.Add((link.ToNode, link.ToPin));
        }

        GraphStyle.PushEditorColors();
        Nodes.BeginNodeEditor();
        _origin = Gui.N(ImGui.GetCursorScreenPos());
        float panX = 0f;
        float panY = 0f;
        Nodes.GetPanning(&panX, &panY);
        _panning = new Vector2(panX, panY);
        DrawGrid();
        Dictionary<string, CanvasRect> states = [];
        if (model.IsMachine)
        {
            states = Places(model);
            HandleTransitions(model, states); // before the frames: the pointer is over an arrow, not over the frame behind it
        }

        DrawFrames(ctx, model);
        if (model.IsMachine)
        {
            DrawTransitions(model, states);
        }

        foreach (ContentGraphNode node in model.Document.Nodes)
        {
            DrawNode(ctx, model, node, linkedIn, linkedOut);
        }

        _placeAll = false;

        int nextLinkId = 1;
        ContentGraphLink[] drawnBefore = [.. _linkById.Values];
        _linkById.Clear();
        foreach (ContentGraphLink link in model.Document.Links)
        {
            if (model.Document.FindNode(link.FromNode) is not { } from || from.Pins.ToList().FindIndex(p => p.Direction == GraphPinDirection.Out && p.Name == link.FromPin) is not (>= 0 and int fromIndex)
                || model.Document.FindNode(link.ToNode) is not { } to || to.Pins.ToList().FindIndex(p => p.Direction == GraphPinDirection.In && p.Name == link.ToPin) is not (>= 0 and int toIndex))
            {
                continue;
            }

            (uint color, uint hovered) = GraphStyle.PinColor(from.Pins[fromIndex].Type);
            Nodes.PushColorStyle((int)AnodesColor.Link, color);
            Nodes.PushColorStyle((int)AnodesColor.LinkHovered, hovered);
            int lid = nextLinkId++;
            _linkById[lid] = link;
            Nodes.Link(lid, PinId(_nodeIds[link.FromNode], fromIndex), PinId(_nodeIds[link.ToNode], toIndex));
            Nodes.PopColorStyle();
            Nodes.PopColorStyle();
        }

        // A link's number is its place among the links, and the node editor remembers the numbers that are selected: when the links are others (an undo, a node deleted), the selected one would be another.
        if (!drawnBefore.AsSpan().SequenceEqual([.. _linkById.Values]))
        {
            Nodes.ClearLinkSelection();
        }

        if (ctx.Preferences.GraphMinimap)
        {
            Nodes.Minimap(GraphStyle.MinimapSize, (int)GraphStyle.MinimapLocation);
        }

        Nodes.EndNodeEditor();
        GraphStyle.PopEditorColors();

        UpdateSelection();
        HandleLinks(model);
        if (model.IsMachine)
        {
            FinishTransitions(model, states);
        }

        HandleOpeningMenus(model);
        DrawAddPopup(ctx, model);
        DrawNodeMenu(ctx, model);
        DrawFrameMenu(ctx, model);
        DrawTransitionMenu(ctx, model);
        DrawPinTooltip(model);

        // The canvas moves a dragged node itself; the model hears of it once, when the button is released.
        var positions = new List<(string NodeId, float X, float Y)>(model.Document.Nodes.Count);
        foreach (ContentGraphNode node in model.Document.Nodes)
        {
            if (_nodeIds.TryGetValue(node.Id, out int nid) && _placed.Contains(node.Id))
            {
                float gx = 0f;
                float gy = 0f;
                Nodes.GetNodeGridSpacePos(nid, &gx, &gy);
                positions.Add((node.Id, gx, gy));
            }
        }

        if (_frameDrag is null)
        {
            GraphNodeDrag.Settle(model, positions, Gui.MouseDown(ImGuiMouseButton.Left));
        }

        Nodes.EditorSet(previousEditor);
        if (_entered is { } entered)
        {
            _entered = null;
            if (!model.Enter(entered) && model.Document.FindNode(entered) is { } node && hooks.Opens?.Invoke(node) == true) // after everything that is of this graph
            {
                hooks.Open?.Invoke(node);
            }
        }
    }

    private string? _entered;

    /// <summary>Goes into the graph inside <paramref name="nodeId"/> once the canvas has been drawn: a node may ask for it while it is.</summary>
    public void Enter(string nodeId) => _entered = nodeId;

    /// <summary>Duplicates <paramref name="nodeIds"/> (the surface output is not copied: a graph has one of each unique node) as one undo step, a little down and to the right.</summary>
    public void Duplicate(GraphEditorModel model, IEnumerable<string> nodeIds)
    {
        string[] ids = [.. nodeIds.Where(id => model.Document.FindNode(id) is { } n && kind.Find(n.Type) is not { Unique: true })];
        if (model.DuplicateNodes(ids, 40f, 40f).Count > 0)
        {
            _placeAll = true;
        }
    }

    /// <summary>Deletes the selected links and nodes, or the selected transition, in one undo step.</summary>
    public void DeleteSelection(GraphEditorModel model)
    {
        if (_transition >= 0)
        {
            _ = model.RemoveTransition(_transition);
            _transition = -1;
            return;
        }

        AnodesEditor* previous = Enter();
        var links = new List<ContentGraphLink>();
        int linkCount = Nodes.NumSelectedLinks();
        if (linkCount > 0)
        {
            int[] selectedLinks = new int[linkCount];
            fixed (int* ptr = selectedLinks)
            {
                Nodes.GetSelectedLinks(ptr);
            }

            foreach (int lid in selectedLinks)
            {
                if (_linkById.TryGetValue(lid, out ContentGraphLink? link))
                {
                    links.Add(link);
                }
            }
        }

        _ = model.Remove([.. _selected], links);
        Nodes.ClearLinkSelection();
        Nodes.ClearNodeSelection();
        Nodes.EditorSet(previous);
    }

    /// <summary>Puts a frame around the selected nodes (one undo step).</summary>
    public void FrameSelection(GraphEditorModel model)
    {
        // The frame goes around the nodes as they are drawn: a Sample Texture node with its preview is far taller than a plain one.
        AnodesEditor* previous = Enter();
        int index = model.FrameNodes(_selected, "Frame", sizeOf: DrawnSize);
        Nodes.EditorSet(previous);
        if (index >= 0)
        {
            _contextFrame = model.Document.Groups.Count - 1;
        }
    }

    /// <summary>The size the node was drawn with last frame, in graph units, or null for a node that has not been drawn (yet).</summary>
    private (float Width, float Height)? DrawnSize(string id)
    {
        if (!_nodeIds.TryGetValue(id, out int nid) || !_placed.Contains(id))
        {
            return null;
        }

        float width = 0;
        float height = 0;
        Nodes.GetNodeDimensions(nid, &width, &height);
        return width > 0 && height > 0 ? (width, height) : null;
    }

    // The graph is in the middle of the window when it is first seen, and so is what ShowSelection asks for (what is larger than the window begins in its corner): the nodes have a size once they were drawn.
    private void CenterAsked(GraphEditorModel model)
    {
        if ((_isCentered && !_showSelection) || model.Document.Nodes.Count == 0)
        {
            return;
        }

        bool all = !_isCentered || _selected.Count == 0;
        var min = new Vector2(float.MaxValue);
        var max = new Vector2(float.MinValue);
        foreach (ContentGraphNode node in model.Document.Nodes)
        {
            if (!all && !_selected.Contains(node.Id))
            {
                continue;
            }

            if (DrawnSize(node.Id) is not { } size)
            {
                return;
            }

            min = Vector2.Min(min, new Vector2(node.X, node.Y));
            max = Vector2.Max(max, new Vector2(node.X + size.Width, node.Y + size.Height));
        }

        if (all)
        {
            foreach (GraphGroup group in model.Document.Groups)
            {
                min = Vector2.Min(min, new Vector2(group.X, group.Y));
                max = Vector2.Max(max, new Vector2(group.X + group.Width, group.Y + group.Height));
            }
        }

        _isCentered = true;
        _showSelection = false;
        Vector2 pan = Vector2.Max((_canvasSize - (max - min)) * 0.5f, new Vector2(Gui.Scaled(24f))) - min;
        Nodes.EditorResetPanning(MathF.Round(pan.X), MathF.Round(pan.Y));
    }

    // ---- The grid and the frames --------------------------------------------------------------------------------------------------------

    private void DrawGrid()
    {
        ImDrawList* draw = ImGui.GetWindowDrawList();
        float step = GraphStyle.GridSpacing;
        Vector2 size = Gui.N(ImGui.GetWindowSize());
        int firstX = (int)MathF.Floor(-_panning.X / step);
        int firstY = (int)MathF.Floor(-_panning.Y / step);
        int countX = (int)(size.X / step) + 2;
        int countY = (int)(size.Y / step) + 2;
        Vector2 top = _origin;
        Vector2 bottom = _origin + size;
        for (int i = 0; i < countX; i++)
        {
            int k = firstX + i;
            if (k % GraphStyle.GridMajorEvery == 0)
            {
                float x = _origin.X + _panning.X + (k * step);
                ImGui.ImDrawListAddLine(draw, Gui.V(new Vector2(x, top.Y)), Gui.V(new Vector2(x, bottom.Y)), GraphStyle.GridMajor, 1f, ImDrawFlags.None);
            }
        }

        for (int j = 0; j < countY; j++)
        {
            int k = firstY + j;
            if (k % GraphStyle.GridMajorEvery == 0)
            {
                float y = _origin.Y + _panning.Y + (k * step);
                ImGui.ImDrawListAddLine(draw, Gui.V(new Vector2(top.X, y)), Gui.V(new Vector2(bottom.X, y)), GraphStyle.GridMajor, 1f, ImDrawFlags.None);
            }
        }

        for (int i = 0; i < countX; i++)
        {
            float x = _origin.X + _panning.X + ((firstX + i) * step);
            for (int j = 0; j < countY; j++)
            {
                float y = _origin.Y + _panning.Y + ((firstY + j) * step);
                ImGui.ImDrawListAddRectFilled(draw, Gui.V(new Vector2(x - 1f, y - 1f)), Gui.V(new Vector2(x + 1f, y + 1f)), GraphStyle.GridDot, 0f, ImDrawFlags.None);
            }
        }
    }

    // The frames of the document, drawn into the canvas's background (over the grid, under the links and the nodes). Each has a title band that drags it, with the nodes that are inside it, and a grip in its corner that resizes it.
    private void DrawFrames(EditorContext ctx, GraphEditorModel model)
    {
        ImDrawList* draw = ImGui.GetWindowDrawList();
        float titleHeight = Gui.Scaled(GraphStyle.FrameTitleHeight);
        float grip = Gui.Scaled(16f);
        for (int i = 0; i < model.Document.Groups.Count; i++)
        {
            GraphGroup group = model.Document.Groups[i];
            if (_frameDrag is { } active && active.Index == i)
            {
                group = LiveFrame(active);
            }

            Vector2 min = GridToScreen(new Vector2(group.X, group.Y));
            Vector2 max = min + new Vector2(group.Width, group.Height);
            ImGui.ImDrawListAddRectFilled(draw, Gui.V(min), Gui.V(max), GraphStyle.FrameFill, GraphStyle.FrameRounding, ImDrawFlags.None);
            ImGui.ImDrawListAddRectFilled(draw, Gui.V(min), Gui.V(new Vector2(max.X, min.Y + titleHeight)), GraphStyle.FrameTitleFill, GraphStyle.FrameRounding, ImDrawFlags.RoundTop);
            ImGui.ImDrawListAddRect(draw, Gui.V(min), Gui.V(max), GraphStyle.FrameOutline, GraphStyle.FrameRounding, 1f, ImDrawFlags.None);
            Gui.DrawText(draw, min + new Vector2(Gui.Scaled(10f), (titleHeight - ImGui.GetTextLineHeight()) * 0.5f), GraphStyle.HeaderText, group.Title);
            ImGui.ImDrawListAddTriangleFilled(draw, Gui.V(max + new Vector2(-grip * 0.7f, -3f)), Gui.V(max + new Vector2(-3f, -3f)), Gui.V(max + new Vector2(-3f, -grip * 0.7f)), GraphStyle.FrameOutline);

            Gui.PushId(i);
            ImGui.SetCursorScreenPos(Gui.V(min));
            Gui.InvisibleButton("##frame_title", new Vector2(MathF.Max(1f, max.X - min.X), titleHeight));
            HandleFrameButton(model, i, group, resize: false);
            ImGui.SetCursorScreenPos(Gui.V(max - new Vector2(grip, grip)));
            Gui.InvisibleButton("##frame_size", new Vector2(grip, grip));
            HandleFrameButton(model, i, group, resize: true);
            Gui.PopId();
        }
    }

    private void HandleFrameButton(GraphEditorModel model, int index, GraphGroup group, bool resize)
    {
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.None))
        {
            ImGui.SetMouseCursor(resize ? ImGuiMouseCursor.ResizeNWSE : ImGuiMouseCursor.ResizeAll);
        }

        if (ImGui.IsItemClicked(ImGuiMouseButton.Right) && !resize)
        {
            _contextFrame = index;
            _frameTitle = group.Title;
            _openFrameMenu = true;
        }

        if (ImGui.IsItemActivated() && _frameDrag is null)
        {
            var carried = new List<(string Id, Vector2 Position)>();
            if (!resize)
            {
                foreach (string id in model.NodesInside(group))
                {
                    ContentGraphNode node = model.Document.FindNode(id)!;
                    carried.Add((id, new Vector2(node.X, node.Y)));
                }
            }

            _frameDrag = new FrameDrag(index, group, resize, carried);
        }

        if (_frameDrag is { } drag && drag.Index == index && drag.Resize == resize)
        {
            if (ImGui.IsItemActive())
            {
                Vector2 delta = Gui.N(ImGui.GetMouseDragDelta(ImGuiMouseButton.Left, 0f));
                foreach ((string id, Vector2 start) in drag.Carried)
                {
                    if (_nodeIds.TryGetValue(id, out int nid))
                    {
                        Nodes.SetNodeGridSpacePos(nid, start.X + delta.X, start.Y + delta.Y);
                    }
                }
            }
            else
            {
                // Let go: the frame (and the nodes it carried) move once, as one step.
                Vector2 delta = Gui.N(ImGui.GetMouseDragDelta(ImGuiMouseButton.Left, 0f));
                _ = drag.Resize
                    ? model.SetGroup(index, LiveFrame(drag))
                    : model.MoveGroup(index, delta.X, delta.Y, drag.Carried.Select(c => c.Id));
                _frameDrag = null;
            }
        }
    }

    private static GraphGroup LiveFrame(FrameDrag drag)
    {
        Vector2 delta = Gui.N(ImGui.GetMouseDragDelta(ImGuiMouseButton.Left, 0f));
        return drag.Resize
            ? drag.Start with { Width = MathF.Max(80f, drag.Start.Width + delta.X), Height = MathF.Max(60f, drag.Start.Height + delta.Y) }
            : drag.Start with { X = drag.Start.X + delta.X, Y = drag.Start.Y + delta.Y };
    }

    // ---- A node -------------------------------------------------------------------------------------------------------------------------

    private void DrawNode(EditorContext ctx, GraphEditorModel model, ContentGraphNode node, HashSet<(string Node, string Pin)> linkedIn, HashSet<(string Node, string Pin)> linkedOut)
    {
        int nid = _nodeIds[node.Id];
        GraphNodeKind? nodeKind = kind.Find(node.Type);
        GraphCategoryStyle style = GraphStyle.Category(nodeKind?.Category ?? "");
        string title = hooks.Title?.Invoke(node) ?? nodeKind?.Title ?? node.Type;
        bool selected = _selected.Contains(node.Id);

        var ins = new List<(ContentGraphPin Pin, int Index)>();
        var outs = new List<(ContentGraphPin Pin, int Index)>();
        for (int i = 0; i < node.Pins.Count && i < PinsPerNode; i++)
        {
            (node.Pins[i].Direction == GraphPinDirection.In ? ins : outs).Add((node.Pins[i], i));
        }

        // The width of what is in the node: the widest of the header and of the rows (an input's label and its value, the room between, an output's label), and a minimum.
        float spacing = ImGui.GetStyle()->ItemSpacing.X;
        float iconPoints = IconUi.TextPoints;
        bool measureBold = EditorFonts.PushBold();
        float titleWidth = iconPoints + spacing + TextWidth(title) + Gui.Scaled(8f);
        EditorFonts.Pop(measureBold);
        int rows = Math.Max(ins.Count, outs.Count);
        float rowsWidth = 0f;
        var valueWidths = new float[ins.Count];
        for (int r = 0; r < rows; r++)
        {
            float left = 0f;
            if (r < ins.Count)
            {
                (ContentGraphPin pin, _) = ins[r];
                valueWidths[r] = !linkedIn.Contains((node.Id, pin.Name)) ? hooks.PinValueWidth?.Invoke(node, pin) ?? 0f : 0f;
                left = TextWidth(pin.Name) + (valueWidths[r] > 0f ? spacing + valueWidths[r] : 0f);
            }

            float right = r < outs.Count ? TextWidth(outs[r].Pin.Name) : 0f;
            rowsWidth = MathF.Max(rowsWidth, left + right + (r < ins.Count && r < outs.Count ? Gui.Scaled(22f) : 0f));
        }

        float width = MathF.Max(MathF.Max(titleWidth, rowsWidth), Gui.Scaled(150f));

        Nodes.PushColorStyle((int)AnodesColor.TitleBar, style.Title);
        Nodes.PushColorStyle((int)AnodesColor.TitleBarHovered, style.Hovered);
        Nodes.PushColorStyle((int)AnodesColor.TitleBarSelected, style.Selected);
        Nodes.PushColorStyle((int)AnodesColor.NodeOutline, selected ? GraphStyle.Selection : GraphStyle.NodeOutline);
        Nodes.PushStyleVarFloat((int)AnodesStyleVar.NodeCornerRounding, GraphStyle.NodeRounding);
        Nodes.PushStyleVarVec2((int)AnodesStyleVar.NodePadding, GraphStyle.NodePaddingX, GraphStyle.NodePaddingY);
        Nodes.PushStyleVarFloat((int)AnodesStyleVar.NodeBorderThickness, selected ? GraphStyle.SelectedBorder : 1f);

        Nodes.BeginNode(nid);
        Nodes.BeginNodeTitleBar();
        IconUi.Inline(ctx.Icons, style.Icon, tint: GraphStyle.HeaderText);
        ImGui.PushStyleColorU32(ImGuiCol.Text, GraphStyle.HeaderText);
        bool titleBold = EditorFonts.PushBold();
        Ui.Text(title);
        EditorFonts.Pop(titleBold);
        ImGui.PopStyleColor(1);
        Nodes.EndNodeTitleBar();

        if (rows == 0)
        {
            ImGui.Dummy(Gui.V(new Vector2(width, 2f))); // no pins (a state): it has a width all the same
        }

        ImGui.PushStyleColorU32(ImGuiCol.Text, GraphStyle.PinText);
        for (int r = 0; r < rows; r++)
        {
            bool tall = r < ins.Count && valueWidths[r] > 0f;
            float inWidth = 0f;
            if (r == ins.Count && hooks.HasPicture?.Invoke(node) == true)
            {
                DrawPictureBeside(node, outs, r, width);
            }

            if (r < ins.Count)
            {
                (ContentGraphPin pin, int index) = ins[r];
                bool linked = linkedIn.Contains((node.Id, pin.Name));
                (uint color, uint hover) = GraphStyle.PinColor(pin.Type);
                Nodes.PushColorStyle((int)AnodesColor.Pin, color);
                Nodes.PushColorStyle((int)AnodesColor.PinHovered, hover);
                Nodes.BeginInputAttribute(PinId(nid, index), (int)(linked ? AnodesPinShape.CircleFilled : AnodesPinShape.Circle));
                if (tall)
                {
                    ImGui.AlignTextToFramePadding();
                }

                Ui.Text(pin.Name);
                inWidth = TextWidth(pin.Name);
                if (tall)
                {
                    Gui.SameLine();
                    hooks.DrawPinValue?.Invoke(node, pin);
                    inWidth += spacing + valueWidths[r];
                }

                Nodes.EndInputAttribute();
                Nodes.PopColorStyle();
                Nodes.PopColorStyle();
            }

            if (r < outs.Count)
            {
                (ContentGraphPin pin, int index) = outs[r];
                float outWidth = TextWidth(pin.Name);
                float gap = MathF.Max(Gui.Scaled(12f), width - inWidth - outWidth);
                if (r < ins.Count)
                {
                    Gui.SameLine(0f);
                }

                ImGui.Dummy(Gui.V(new Vector2(gap, tall ? ImGui.GetFrameHeight() : ImGui.GetTextLineHeight())));
                Gui.SameLine(0f);
                bool linked = linkedOut.Contains((node.Id, pin.Name));
                (uint color, uint hover) = GraphStyle.PinColor(pin.Type);
                Nodes.PushColorStyle((int)AnodesColor.Pin, color);
                Nodes.PushColorStyle((int)AnodesColor.PinHovered, hover);
                Nodes.BeginOutputAttribute(PinId(nid, index), (int)(linked ? AnodesPinShape.CircleFilled : AnodesPinShape.Circle));
                if (tall)
                {
                    ImGui.AlignTextToFramePadding();
                }

                Ui.Text(pin.Name);
                Nodes.EndOutputAttribute();
                Nodes.PopColorStyle();
                Nodes.PopColorStyle();
            }
        }

        ImGui.PopStyleColor(1);
        hooks.DrawNodeBody?.Invoke(node, width);

        Nodes.EndNode();
        Nodes.PopStyleVar(3);
        for (int i = 0; i < 4; i++)
        {
            Nodes.PopColorStyle();
        }

        if (!_placed.Contains(node.Id) || _placeAll)
        {
            Nodes.SetNodeGridSpacePos(nid, node.X, node.Y);
            _placed.Add(node.Id);
        }
    }

    // The picture of a node in the room that is left of its outputs from the row `from` down, which has no inputs: the node is no larger for it.
    private void DrawPictureBeside(ContentGraphNode node, List<(ContentGraphPin Pin, int Index)> outs, int from, float width)
    {
        float labels = 0f;
        for (int r = from; r < outs.Count; r++)
        {
            labels = MathF.Max(labels, TextWidth(outs[r].Pin.Name));
        }

        float line = ImGui.GetTextLineHeightWithSpacing();
        float height = ((outs.Count - from) * line) - ImGui.GetStyle()->ItemSpacing.Y;
        float side = MathF.Floor(MathF.Min(height, width - labels - Gui.Scaled(12f)));
        if (side < Gui.Scaled(32f))
        {
            return;
        }

        ImVec2 cursor = ImGui.GetCursorScreenPos();
        hooks.DrawPicture?.Invoke(node, side);
        ImGui.SetCursorScreenPos(cursor);
    }

    private static int PinId(int node, int pinIndex) => (node * PinsPerNode) + pinIndex;

    private bool TryPin(GraphEditorModel model, int attribute, out ContentGraphNode node, out ContentGraphPin pin)
    {
        node = null!;
        pin = null!;
        if (!_nodeById.TryGetValue(attribute / PinsPerNode, out string? id) || model.Document.FindNode(id) is not { } found || attribute % PinsPerNode >= found.Pins.Count)
        {
            return false;
        }

        node = found;
        pin = found.Pins[attribute % PinsPerNode];
        return true;
    }

    private static float TextWidth(string text) => IconUi.TextWidth(text);

    // ---- What happened on the canvas ---------------------------------------------------------------------------------------------------

    // The node editor does not forget that a node was selected when the node goes, and gives its place to the next node that comes, which would then be selected: the ones that are left are selected again.
    private void KeepSelection(GraphEditorModel model)
    {
        if (_selected.TrueForAll(id => model.Document.FindNode(id) is not null))
        {
            return;
        }

        Nodes.ClearNodeSelection();
        foreach (string id in _selected)
        {
            if (model.Document.FindNode(id) is not null)
            {
                Nodes.SelectNode(_nodeIds[id]);
            }
        }
    }

    private void UpdateSelection()
    {
        if (_pendingSelect is { } pending && _nodeIds.TryGetValue(pending, out int pendingId))
        {
            Nodes.ClearNodeSelection();
            Nodes.ClearLinkSelection();
            Nodes.SelectNode(pendingId);
            _pendingSelect = null;
            _transition = -1;
        }

        if (_clearNodes)
        {
            Nodes.ClearNodeSelection();
            _clearNodes = false;
        }

        _selected.Clear();
        int count = Nodes.NumSelectedNodes();
        if (count > 0)
        {
            int[] ids = new int[count];
            fixed (int* ptr = ids)
            {
                Nodes.GetSelectedNodes(ptr);
            }

            foreach (int nid in ids)
            {
                if (_nodeById.TryGetValue(nid, out string? id))
                {
                    _selected.Add(id);
                }
            }

            _transition = -1; // one or the other
        }
    }

    private void HandleLinks(GraphEditorModel model)
    {
        int startAttr = 0;
        int endAttr = 0;
        if (Nodes.IsLinkCreated(&startAttr, &endAttr) && TryPin(model, startAttr, out ContentGraphNode a, out ContentGraphPin pa) && TryPin(model, endAttr, out ContentGraphNode b, out ContentGraphPin pb))
        {
            if (pa.Direction == GraphPinDirection.Out && pb.Direction == GraphPinDirection.In)
            {
                model.TryAddLink(a.Id, pa.Name, b.Id, pb.Name, out _);
            }
            else if (pb.Direction == GraphPinDirection.Out && pa.Direction == GraphPinDirection.In)
            {
                model.TryAddLink(b.Id, pb.Name, a.Id, pa.Name, out _);
            }
        }

        int destroyed = 0;
        if (Nodes.IsLinkDestroyed(&destroyed) && _linkById.TryGetValue(destroyed, out ContentGraphLink? removed))
        {
            model.RemoveLink(removed);
        }

        // A link let go of over no pin: on a node, it goes to the node's first pin that fits; on the empty canvas, the menu of node types opens, with the ones that have such a pin, and the one chosen is linked.
        int dropped = 0;
        if (Nodes.IsLinkDropped(&dropped, false) && TryPin(model, dropped, out ContentGraphNode from, out ContentGraphPin fromPin))
        {
            if (NodeAt(model, Gui.Mouse) is { } target)
            {
                if (target != from.Id)
                {
                    _ = model.LinkToNode(from.Id, fromPin.Name, fromPin.Direction, target);
                }
            }
            else
            {
                Open((from.Id, fromPin.Name, fromPin.Direction), Gui.Mouse);
            }
        }
    }

    // The node under a point of the screen, by the rectangle the canvas has for it, or null.
    private string? NodeAt(GraphEditorModel model, Vector2 screen)
    {
        foreach (ContentGraphNode node in model.Document.Nodes.Reverse())
        {
            if (!_nodeIds.TryGetValue(node.Id, out int nid))
            {
                continue;
            }

            float x = 0f;
            float y = 0f;
            float w = 0f;
            float h = 0f;
            Nodes.GetNodeScreenSpacePos(nid, &x, &y);
            Nodes.GetNodeDimensions(nid, &w, &h);
            if (screen.X >= x && screen.X <= x + w && screen.Y >= y && screen.Y <= y + h)
            {
                return node.Id;
            }
        }

        return null;
    }

    private void HandleOpeningMenus(GraphEditorModel model)
    {
        Vector2 mouse = Gui.Mouse;
        bool inCanvas = ImGui.IsWindowHovered(ImGuiHoveredFlags.ChildWindows)
            && mouse.X >= _canvasMin.X && mouse.Y >= _canvasMin.Y && mouse.X <= _canvasMin.X + _canvasSize.X && mouse.Y <= _canvasMin.Y + _canvasSize.Y;
        if (!inCanvas || Gui.AnyPopupOpen() || ImGui.IsAnyItemActive())
        {
            return;
        }

        if (ImGui.IsMouseDoubleClickedNil(ImGuiMouseButton.Left) && NodeAt(model, mouse) is { } opened)
        {
            _entered = opened;
        }
        else if (Gui.MouseClicked(ImGuiMouseButton.Right) && _pullingFrom is null && _hoveredTransition < 0)
        {
            if (NodeAt(model, mouse) is { } node && !_openFrameMenu)
            {
                _contextNode = node;
                _openNodeMenu = true;
            }
            else if (!_openFrameMenu)
            {
                Open(null, mouse);
            }
        }
        else if ((Gui.KeyPressed(ImGuiKey.ImGuiKeySpace) || Gui.KeyPressed(ImGuiKey.ImGuiKeyTab)) && !ImGui.GetIONil()->WantTextInput)
        {
            Open(null, mouse);
        }
    }

    private void Open((string Node, string Pin, GraphPinDirection Direction)? anchor, Vector2 screen)
    {
        _anchor = anchor;
        _spawn = ScreenToGrid(screen);
        _search = "";
        _highlight = 0;
        _openAdd = true;
    }

    private void DrawPinTooltip(GraphEditorModel model)
    {
        int hovered = 0;
        if (Nodes.IsPinHovered(&hovered) && TryPin(model, hovered, out _, out ContentGraphPin pin) && ImGui.IsWindowHovered(ImGuiHoveredFlags.ChildWindows))
        {
            Gui.Tooltip(pin.Type.Length > 0 ? $"{pin.Name} ({pin.Type})" : pin.Name);
        }
    }

    // ---- The menus ----------------------------------------------------------------------------------------------------------------------

    private void DrawAddPopup(EditorContext ctx, GraphEditorModel model)
    {
        if (_openAdd)
        {
            _openAdd = false;
            Gui.OpenPopup(AddPopup);
        }

        if (!Gui.BeginPopup(AddPopup))
        {
            return;
        }

        ContentGraphPin? anchorPin = _anchor is { } a ? model.Document.FindNode(a.Node)?.FindPin(a.Pin, a.Direction) : null;
        bool addBold = EditorFonts.PushBold();
        Ui.Text(anchorPin is null ? "Add a node" : $"Add a node for {anchorPin.Name}");
        EditorFonts.Pop(addBold);
        string before = _search;
        _ = EditorUi.SearchField(ctx.Icons, "##node_search", ref _search, Gui.Scaled(280f), focus: ImGui.IsWindowAppearing());
        if (Gui.KeyPressed(ImGuiKey.ImGuiKeyEscape))
        {
            Gui.ClosePopup();
            ImGui.EndPopup();
            return;
        }

        if (before != _search)
        {
            _highlight = 0;
        }

        string query = _search.Trim();
        List<GraphNodeKind> entries = [.. kind.Addable(model.Document, anchorPin).Where(k =>
            query.Length == 0 || k.Title.Contains(query, StringComparison.OrdinalIgnoreCase) || k.Category.Contains(query, StringComparison.OrdinalIgnoreCase) || k.Type.Contains(query, StringComparison.OrdinalIgnoreCase))];
        if (entries.Count > 0)
        {
            if (Gui.KeyPressed(ImGuiKey.ImGuiKeyDownArrow, repeat: true))
            {
                _highlight = (_highlight + 1) % entries.Count;
                _scrollToHighlight = true;
            }
            else if (Gui.KeyPressed(ImGuiKey.ImGuiKeyUpArrow, repeat: true))
            {
                _highlight = (_highlight + entries.Count - 1) % entries.Count;
                _scrollToHighlight = true;
            }

            _highlight = Math.Clamp(_highlight, 0, entries.Count - 1);
        }

        GraphNodeKind? picked = null;
        float rowHeight = ImGui.GetTextLineHeightWithSpacing();
        float listHeight = Math.Min(Gui.Scaled(340f), (entries.Count + entries.Select(e => e.Category).Distinct().Count()) * rowHeight + Gui.Scaled(8f));
        if (entries.Count == 0)
        {
            Ui.Text(anchorPin is null ? "No matching nodes." : "No node has a pin that fits.");
        }
        else
        {
            _ = Gui.BeginChild("##node_list", new Vector2(Gui.Scaled(280f), listHeight));
            string? lastCategory = null;
            for (int i = 0; i < entries.Count; i++)
            {
                GraphNodeKind entry = entries[i];
                if (entry.Category != lastCategory)
                {
                    lastCategory = entry.Category;
                    GraphCategoryStyle category = GraphStyle.Category(entry.Category);
                    IconUi.Inline(ctx.Icons, category.Icon, tint: GraphStyle.WithAlpha(category.Selected, 255));
                    ImGui.PushStyleColorU32(ImGuiCol.Text, GraphStyle.WithAlpha(category.Selected, 255));
                    bool catBold = EditorFonts.PushBold();
                    Ui.Text(entry.Category);
                    EditorFonts.Pop(catBold);
                    ImGui.PopStyleColor(1);
                }

                if (Gui.Selectable($"      {entry.Title}##{entry.Type}", i == _highlight, ImGuiSelectableFlags.None) || (i == _highlight && Gui.KeyPressed(ImGuiKey.ImGuiKeyEnter)))
                {
                    picked = entry;
                }

                if (_scrollToHighlight && i == _highlight)
                {
                    ImGui.SetScrollHereY(0.5f);
                    _scrollToHighlight = false;
                }
            }

            Gui.EndChild();
        }

        if (anchorPin is null && !model.ReadOnly)
        {
            ImGui.Separator();
            if (Gui.SmallButton("Comment frame here"))
            {
                _ = model.AddGroup("Frame", _spawn.X, _spawn.Y, 320f, 200f);
                Gui.ClosePopup();
            }

            if (_selected.Count > 0)
            {
                Gui.SameLine();
                if (Gui.SmallButton("Frame the selected nodes"))
                {
                    FrameSelection(model);
                    Gui.ClosePopup();
                }
            }
        }

        if (picked is not null)
        {
            ContentGraphNode? added = _anchor is { } anchor
                ? model.AddNodeLinked(picked.Type, _spawn.X, _spawn.Y, anchor.Node, anchor.Pin, anchor.Direction)
                : model.AddNode(picked.Type, _spawn.X, _spawn.Y);
            if (added is not null)
            {
                _pendingSelect = added.Id;
            }

            Gui.ClosePopup();
        }

        ImGui.EndPopup();
    }

    private void DrawNodeMenu(EditorContext ctx, GraphEditorModel model)
    {
        if (_openNodeMenu)
        {
            _openNodeMenu = false;
            Gui.OpenPopup(NodePopup);
        }

        if (!Gui.BeginPopup(NodePopup))
        {
            return;
        }

        if (_contextNode is { } nodeId && model.Document.FindNode(nodeId) is { } node)
        {
            if ((node.Inner is not null || hooks.Opens?.Invoke(node) == true) && IconUi.MenuItem(ctx.Icons, IconId.FolderOpen, "Open"))
            {
                _entered = nodeId;
            }

            if (model.IsMachine)
            {
                DrawStateItems(ctx, model, node);
            }

            if (kind.Find(node.Type) is not { Unique: true } && IconUi.MenuItem(ctx.Icons, IconId.Duplicate, "Duplicate", ctx.Shortcut("graph.duplicate"), !model.ReadOnly))
            {
                Duplicate(model, _selected.Contains(nodeId) ? _selected : [nodeId]);
            }

            if (IconUi.MenuItem(ctx.Icons, IconId.Layers, "Put in a frame", enabled: !model.ReadOnly))
            {
                if (!_selected.Contains(nodeId))
                {
                    _selected.Clear();
                    _selected.Add(nodeId);
                }

                FrameSelection(model);
            }

            if (IconUi.MenuItem(ctx.Icons, IconId.Delete, "Delete", ctx.Shortcut("graph.delete"), !model.ReadOnly))
            {
                _ = model.Remove(_selected.Contains(nodeId) ? [.. _selected] : [nodeId], []);
            }
        }

        ImGui.EndPopup();
    }

    private void DrawFrameMenu(EditorContext ctx, GraphEditorModel model)
    {
        if (_openFrameMenu)
        {
            _openFrameMenu = false;
            Gui.OpenPopup(FramePopup);
        }

        if (!Gui.BeginPopup(FramePopup))
        {
            return;
        }

        if (_contextFrame >= 0 && _contextFrame < model.Document.Groups.Count)
        {
            GraphGroup group = model.Document.Groups[_contextFrame];
            if (ImGui.IsWindowAppearing())
            {
                ImGui.SetKeyboardFocusHere(0);
            }

            ImGui.SetNextItemWidth(Gui.Scaled(220f));
            Gui.InputText("##frame_title_edit", ref _frameTitle, ImGuiInputTextFlags.EnterReturnsTrue);
            if (ImGui.IsItemDeactivatedAfterEdit() && _frameTitle != group.Title)
            {
                _ = model.SetGroup(_contextFrame, group with { Title = _frameTitle.Length > GraphDocument.MaxTitleLength ? _frameTitle[..GraphDocument.MaxTitleLength] : _frameTitle });
            }

            if (IconUi.MenuItem(ctx.Icons, IconId.Delete, "Delete the frame", enabled: !model.ReadOnly))
            {
                _ = model.RemoveGroup(_contextFrame);
            }
        }

        ImGui.EndPopup();
    }
}
