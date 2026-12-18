using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Weft.Content.Graphs;
using Weft.Content.Materials;
using Weft.DevTools;
using Weft.Editor.Assets;
using Weft.Editor.Graphs;
using Weft.Editor.Input;
using Weft.Native.CImGui;
using Weft.Native.ImNodes;
using ContentGraphNode = Weft.Content.Graphs.GraphNode;
using ContentGraphPin = Weft.Content.Graphs.GraphPin;
using ContentGraphLink = Weft.Content.Graphs.GraphLink;

namespace Weft.Editor.Panels;

/// <summary>
/// Interactive ImNodes editor for <c>.wgph</c> material graphs: add/remove/move/duplicate nodes, link pins, edit typed node properties, undo/redo, keybinds, and save + compile to Slang.
/// </summary>
public sealed unsafe class MaterialGraphPanel
{
    private GraphEditorModel? _model;
    private readonly Dictionary<string, int> _nodeIds = new(StringComparer.Ordinal);
    private readonly Dictionary<int, string> _nodeById = [];
    private readonly Dictionary<(string Node, string Pin, GraphPinDirection Dir), int> _pinIds = [];
    private readonly Dictionary<int, (string Node, string Pin, GraphPinDirection Dir)> _pinById = [];
    private readonly Dictionary<int, ContentGraphLink> _linkById = [];
    private readonly Dictionary<string, Vector2> _pendingScreenPositions = new(StringComparer.Ordinal);
    private bool _placeNodes;
    private string _nodeSearch = "";
    private Vector2? _spawnScreenPos;
    private string? _contextNodeId;
    private (string NodeId, MaterialPropertyDef Property)? _pickingAsset;
    private bool _openAssetPicker;

    /// <summary>Whether the Material Graph window is open.</summary>
    public bool Open { get; set; }

    /// <summary>Path of the currently open <c>.wgph</c> file, or null.</summary>
    public string? CurrentPath => _model?.Path;

    /// <summary>Opens <paramref name="path"/> in the Material Graph Editor.</summary>
    public void OpenGraph(EditorProject project, string path)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(path);
        _model = new GraphEditorModel(project.Session.World.Files!, path);
        _placeNodes = true;
        _pendingScreenPositions.Clear();
        Open = true;
    }

    /// <summary>Draws the Material Graph Editor window when <see cref="Open"/> is true.</summary>
    public void Draw(EditorContext ctx)
    {
        ctx.GraphFocused = false;   // set again by HandleShortcuts when this window has the keyboard
        if (!Open)
        {
            return;
        }

        bool open = Open;
        if (!Ui.Begin("Material graph", ref open))
        {
            Open = open;
            Ui.End();
            return;
        }

        Open = open;
        if (_model is null)
        {
            Ui.Text("Select a .wgph material graph in the Asset Browser to edit it.");
            Ui.End();
            return;
        }

        if (_model.LoadProblem is { } loadProblem)
        {
            Ui.TextColored(new Vector4(1f, 0.35f, 0.35f, 1f), loadProblem);
            if (Gui.Button("Reload"))
            {
                _model.Reload();
                _placeNodes = true;
            }

            Ui.End();
            return;
        }

        DrawToolbar(ctx);
        Ui.Separator();

        if (_model.LastCompile is { Success: false } failed)
        {
            ImGui.PushTextWrapPos(0f);
            foreach (string diag in failed.Diagnostics)
            {
                Ui.TextColored(new Vector4(1f, 0.4f, 0.4f, 1f), diag);
            }

            ImGui.PopTextWrapPos();
            Ui.Separator();
        }

        DrawCanvas(ctx);
        DrawAddNodePopup(_model);
        DrawNodeContextMenu(_model);
        DrawAssetPickerPopup(ctx, _model);
        HandleShortcuts(ctx);

        Ui.End();
    }

    private void SaveAndReload(EditorContext ctx)
    {
        if (_model is { } model && model.Save())
        {
            ctx.Project.Session.Materials.Reload(model.Path);
        }
    }

    private void DrawToolbar(EditorContext ctx)
    {
        GraphEditorModel model = _model!;
        if (Gui.Button(model.Dirty ? "Save*" : "Save"))
        {
            SaveAndReload(ctx);
        }

        Ui.SameLine();
        ImGui.BeginDisabled(!model.CanUndo);
        if (Gui.Button("Undo"))
        {
            model.Undo();
            _placeNodes = true;
        }

        ImGui.EndDisabled();
        Ui.SameLine();
        ImGui.BeginDisabled(!model.CanRedo);
        if (Gui.Button("Redo"))
        {
            model.Redo();
            _placeNodes = true;
        }

        ImGui.EndDisabled();
        Ui.SameLine();
        if (Gui.Button("Add node"))
        {
            _nodeSearch = "";
            _spawnScreenPos = null;
            Gui.OpenPopup("AddMaterialNode");
        }

        Ui.SameLine();
        if (model.LastCompile is { Success: true })
        {
            Ui.TextColored(new Vector4(0.4f, 0.9f, 0.4f, 1f), "Slang: OK");
        }
        else if (model.LastCompile is { Success: false } err)
        {
            Ui.TextColored(new Vector4(1f, 0.4f, 0.4f, 1f), $"Slang: {Plural.Of(err.Diagnostics.Count, "error")}");
            Gui.Tooltip(string.Join('\n', err.Diagnostics));
        }
    }

    private void DrawAddNodePopup(GraphEditorModel model)
    {
        if (!Gui.BeginPopup("AddMaterialNode"))
        {
            return;
        }

        if (ImGui.IsWindowAppearing())
        {
            ImGui.SetKeyboardFocusHere(0);
        }

        ImGui.SetNextItemWidth(Gui.Scaled(220f));
        Gui.InputText("##node_search", ref _nodeSearch);

        bool hasOutput = model.Document.Nodes.Any(n => n.Type == MaterialGraphRegistry.SurfaceOutput);
        IEnumerable<MaterialNodeDef> available = MaterialGraphRegistry.All.Where(d => d.Type != MaterialGraphRegistry.SurfaceOutput || !hasOutput);

        MaterialNodeDef? picked = null;
        if (!string.IsNullOrWhiteSpace(_nodeSearch))
        {
            string query = _nodeSearch.Trim();
            List<MaterialNodeDef> matches = available
                .Where(d => d.Label.Contains(query, StringComparison.OrdinalIgnoreCase)
                         || d.Category.Contains(query, StringComparison.OrdinalIgnoreCase)
                         || d.Type.Contains(query, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (matches.Count == 0)
            {
                Ui.Text("No matching nodes.");
            }
            else
            {
                for (int i = 0; i < matches.Count; i++)
                {
                    MaterialNodeDef def = matches[i];
                    if (Gui.MenuItem($"{def.Label}   [{def.Category}]") || (i == 0 && Gui.KeyPressed(ImGuiKey.ImGuiKeyEnter)))
                    {
                        picked = def;
                    }
                }
            }
        }
        else
        {
            foreach (IGrouping<string, MaterialNodeDef> group in available.GroupBy(d => d.Category))
            {
                if (Gui.BeginMenu(group.Key))
                {
                    foreach (MaterialNodeDef def in group)
                    {
                        if (Gui.MenuItem(def.Label))
                        {
                            picked = def;
                        }
                    }

                    ImGui.EndMenu();
                }
            }
        }

        if (picked is not null)
        {
            ContentGraphNode added = model.AddNode(picked.Type, 120f, 120f);
            if (_spawnScreenPos is { } pos)
            {
                _pendingScreenPositions[added.Id] = pos;
            }
            else
            {
                _placeNodes = true;
            }

            _spawnScreenPos = null;
            Gui.ClosePopup();
        }

        ImGui.EndPopup();
    }

    private void DrawNodeContextMenu(GraphEditorModel model)
    {
        if (!Gui.BeginPopup("NodeContextMenu"))
        {
            return;
        }

        if (_contextNodeId is { } nodeId && model.Document.Nodes.FirstOrDefault(n => n.Id == nodeId) is { } node)
        {
            if (node.Type != MaterialGraphRegistry.SurfaceOutput && Gui.MenuItem("Duplicate"))
            {
                DuplicateNodes(model, [node.Id]);
            }

            if (Gui.MenuItem("Delete") && model.RemoveNode(node.Id))
            {
                _placeNodes = true;
            }
        }

        ImGui.EndPopup();
    }

    private void DrawCanvas(EditorContext ctx)
    {
        GraphEditorModel model = _model!;
        _nodeIds.Clear();
        _nodeById.Clear();
        _pinIds.Clear();
        _pinById.Clear();
        _linkById.Clear();

        int nextNodeId = 1;
        int nextPinId = 1;
        foreach (ContentGraphNode node in model.Document.Nodes)
        {
            int nid = nextNodeId++;
            _nodeIds[node.Id] = nid;
            _nodeById[nid] = node.Id;
            foreach (ContentGraphPin pin in node.Pins)
            {
                int pid = nextPinId++;
                _pinIds[(node.Id, pin.Name, pin.Direction)] = pid;
                _pinById[pid] = (node.Id, pin.Name, pin.Direction);
            }
        }

        Vector2 canvasMin = Gui.CursorScreen;
        Vector2 canvasSize = Gui.Available;

        MaterialGraphStyle.PushEditorColors();
        Nodes.BeginNodeEditor();
        foreach (ContentGraphNode node in model.Document.Nodes)
        {
            int nid = _nodeIds[node.Id];
            MaterialNodeDef? def = MaterialGraphRegistry.Find(node.Type);
            (uint titleCol, uint titleHover, uint titleSel) = MaterialGraphStyle.CategoryColors(def?.Category ?? "");

            Nodes.PushColorStyle((int)AnodesColor.TitleBar, titleCol);
            Nodes.PushColorStyle((int)AnodesColor.TitleBarHovered, titleHover);
            Nodes.PushColorStyle((int)AnodesColor.TitleBarSelected, titleSel);

            Nodes.BeginNode(nid);
            Nodes.BeginNodeTitleBar();
            Ui.Text(def?.Label ?? node.Type);
            Nodes.EndNodeTitleBar();

            foreach (ContentGraphPin pin in node.Pins)
            {
                int pid = _pinIds[(node.Id, pin.Name, pin.Direction)];
                (uint pinCol, uint pinHover) = MaterialGraphStyle.PinColor(def?.Pins.FirstOrDefault(p => p.Name == pin.Name)?.Type ?? MaterialValueType.Float);
                Nodes.PushColorStyle((int)AnodesColor.Pin, pinCol);
                Nodes.PushColorStyle((int)AnodesColor.PinHovered, pinHover);

                if (pin.Direction == GraphPinDirection.In)
                {
                    Nodes.BeginInputAttribute(pid, (int)AnodesPinShape.CircleFilled);
                    Ui.Text(pin.Name);
                    Nodes.EndInputAttribute();
                }
                else
                {
                    Nodes.BeginOutputAttribute(pid, (int)AnodesPinShape.QuadFilled);
                    Ui.Text(pin.Name);
                    Nodes.EndOutputAttribute();
                }

                Nodes.PopColorStyle();
                Nodes.PopColorStyle();
            }

            MaterialGraphProperties.Draw(ctx, model, node, (n, property) => BeginPickAsset(ctx, n, property));
            Nodes.EndNode();

            Nodes.PopColorStyle();
            Nodes.PopColorStyle();
            Nodes.PopColorStyle();

            if (_pendingScreenPositions.Remove(node.Id, out Vector2 screenPos))
            {
                Nodes.SetNodeScreenSpacePos(nid, screenPos.X, screenPos.Y);
            }
            else if (_placeNodes)
            {
                Nodes.SetNodeGridSpacePos(nid, node.X, node.Y);
            }
        }

        _placeNodes = false;

        int nextLinkId = 1;
        foreach (ContentGraphLink link in model.Document.Links)
        {
            if (_pinIds.TryGetValue((link.FromNode, link.FromPin, GraphPinDirection.Out), out int fromId)
                && _pinIds.TryGetValue((link.ToNode, link.ToPin, GraphPinDirection.In), out int toId))
            {
                int lid = nextLinkId++;
                _linkById[lid] = link;
                Nodes.Link(lid, fromId, toId);
            }
        }

        Nodes.Minimap(0.18f, (int)AnodesMiniMapLocation.BottomRight);
        Nodes.EndNodeEditor();
        MaterialGraphStyle.PopEditorColors();

        Vector2 mouse = Gui.Mouse;
        bool inCanvas = ImGui.IsWindowHovered(ImGuiHoveredFlags.ChildWindows)
            && mouse.X >= canvasMin.X && mouse.Y >= canvasMin.Y
            && mouse.X <= canvasMin.X + canvasSize.X && mouse.Y <= canvasMin.Y + canvasSize.Y;
        if (inCanvas && !Gui.AnyPopupOpen() && Gui.MouseClicked(ImGuiMouseButton.Right))
        {
            int hoveredNode = 0;
            if (Nodes.IsNodeHovered(&hoveredNode) && _nodeById.TryGetValue(hoveredNode, out string? hoveredId))
            {
                _contextNodeId = hoveredId;
                Gui.OpenPopup("NodeContextMenu");
            }
            else
            {
                _nodeSearch = "";
                _spawnScreenPos = mouse;
                Gui.OpenPopup("AddMaterialNode");
            }
        }

        int startAttr = 0;
        int endAttr = 0;
        if (Nodes.IsLinkCreated(&startAttr, &endAttr)
            && _pinById.TryGetValue(startAttr, out (string Node, string Pin, GraphPinDirection Dir) a)
            && _pinById.TryGetValue(endAttr, out (string Node, string Pin, GraphPinDirection Dir) b))
        {
            if (a.Dir == GraphPinDirection.Out && b.Dir == GraphPinDirection.In)
            {
                model.TryAddLink(a.Node, a.Pin, b.Node, b.Pin, out _);
            }
            else if (b.Dir == GraphPinDirection.Out && a.Dir == GraphPinDirection.In)
            {
                model.TryAddLink(b.Node, b.Pin, a.Node, a.Pin, out _);
            }
        }

        int destroyedLink = 0;
        if (Nodes.IsLinkDestroyed(&destroyedLink) && _linkById.TryGetValue(destroyedLink, out ContentGraphLink? removed))
        {
            model.RemoveLink(removed);
        }

        // The canvas moves a dragged node itself; the model hears of it once, when the button is released.
        var positions = new List<(string NodeId, float X, float Y)>(model.Document.Nodes.Count);
        foreach (ContentGraphNode node in model.Document.Nodes)
        {
            if (_nodeIds.TryGetValue(node.Id, out int nid))
            {
                float gx = 0f;
                float gy = 0f;
                Nodes.GetNodeGridSpacePos(nid, &gx, &gy);
                positions.Add((node.Id, gx, gy));
            }
        }

        GraphNodeDrag.Settle(model, positions, Gui.MouseDown(ImGuiMouseButton.Left));
    }

    // The shortcuts go through the editor's keymap (rebindable in Preferences, shown there). This window takes the keyboard while it is focused: the editor's own undo and save, which share these
    // chords, do not fire then (KeyContext.Graph).
    private void HandleShortcuts(EditorContext ctx)
    {
        bool focused = ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows);
        ctx.GraphFocused = focused;
        if (!focused || ImGui.IsAnyItemActive())
        {
            return;
        }

        GraphEditorModel model = _model!;
        if (ctx.Pressed("graph.save", KeyContext.Graph))
        {
            SaveAndReload(ctx);
        }
        else if (ctx.Pressed("graph.redo", KeyContext.Graph))
        {
            if (model.Redo())
            {
                _placeNodes = true;
            }
        }
        else if (ctx.Pressed("graph.undo", KeyContext.Graph))
        {
            if (model.Undo())
            {
                _placeNodes = true;
            }
        }
        else if (ctx.Pressed("graph.duplicate", KeyContext.Graph))
        {
            DuplicateNodes(model, SelectedNodeIds());
        }
        else if (ctx.Pressed("graph.delete", KeyContext.Graph))
        {
            DeleteSelection(model);
        }
    }

    private List<string> SelectedNodeIds()
    {
        var ids = new List<string>();
        int count = Nodes.NumSelectedNodes();
        if (count > 0)
        {
            int[] selected = new int[count];
            fixed (int* ptr = selected)
            {
                Nodes.GetSelectedNodes(ptr);
            }

            foreach (int nid in selected)
            {
                if (_nodeById.TryGetValue(nid, out string? id))
                {
                    ids.Add(id);
                }
            }
        }

        return ids;
    }

    // The selected links and nodes go in one undo step.
    private void DeleteSelection(GraphEditorModel model)
    {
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

        if (model.Remove(SelectedNodeIds(), links))
        {
            _placeNodes = true;   // the canvas knows a node by its place in the list, which changed: put each node back where the model has it
        }

        Nodes.ClearLinkSelection();
        Nodes.ClearNodeSelection();
    }

    // The output node is not copied: a graph has exactly one.
    private void DuplicateNodes(GraphEditorModel model, IEnumerable<string> nodeIds)
    {
        string[] ids = [.. nodeIds.Where(id => model.Document.FindNode(id) is { } n && n.Type != MaterialGraphRegistry.SurfaceOutput)];
        if (model.DuplicateNodes(ids, 40f, 40f).Count > 0)
        {
            _placeNodes = true;
        }
    }

    private void BeginPickAsset(EditorContext ctx, ContentGraphNode node, MaterialPropertyDef property)
    {
        _pickingAsset = (node.Id, property);
        ctx.Project.Catalog.PickerFor(property.AssetType!).Open();
        _openAssetPicker = true;   // the popup is opened outside the canvas, where it is drawn: inside it the canvas's id scope would give it another id
    }

    // The popup of an asset property of a node (the texture of a Sample Texture node): the files of the property's asset type.
    private void DrawAssetPickerPopup(EditorContext ctx, GraphEditorModel model)
    {
        if (_openAssetPicker)
        {
            _openAssetPicker = false;
            Gui.OpenPopup("PickNodeAsset");
        }

        if (!Gui.BeginPopup("PickNodeAsset"))
        {
            return;
        }

        if (_pickingAsset is not { } picking)
        {
            ImGui.EndPopup();
            return;
        }

        AssetPicker picker = ctx.Project.Catalog.PickerFor(picking.Property.AssetType!);
        if (ImGui.IsWindowAppearing())
        {
            ImGui.SetKeyboardFocusHere(0);
        }

        ImGui.SetNextItemWidth(Gui.Scaled(260f));
        string filter = picker.Filter;
        if (Gui.InputText("##asset_filter", ref filter))
        {
            picker.Filter = filter;
        }

        IReadOnlyList<CatalogEntry> results = picker.Results;
        string what = picker.Label.ToLowerInvariant();
        if (results.Count == 0)
        {
            Ui.Text(picker.Loading ? $"Listing {what} files..." : $"No matching {what} files.");
        }
        else if (Gui.BeginChild("##asset_list", Gui.Scaled(260f, 220f)))
        {
            for (int i = 0; i < results.Count; i++)
            {
                CatalogEntry entry = results[i];
                if (Gui.Selectable($"{entry.Name}##{i}", false))
                {
                    model.SetProperty(picking.NodeId, GraphProperty.Asset(picking.Property.Name, MaterialGraphProperties.RefOf(ctx, entry.Path)));
                    Gui.ClosePopup();
                }

                Gui.Tooltip(entry.Path);
            }

            Gui.EndChild();
        }

        ImGui.EndPopup();
    }
}
