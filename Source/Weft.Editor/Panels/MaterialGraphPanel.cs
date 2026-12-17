using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Graphs;
using Weft.Content.Materials;
using Weft.Core.Assets;
using Weft.DevTools;
using Weft.Editor.Assets;
using Weft.Editor.Graphs;
using Weft.Host.Editing;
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
    private static readonly string[] s_textureSlots = ["baseColor", "metallicRoughness", "normal", "occlusion", "emissive"];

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
    private string? _pickingTextureNodeId;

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
        DrawTexturePickerPopup(ctx, _model);
        HandleShortcuts(ctx);

        Ui.End();
    }

    private void SaveAndReload(EditorContext ctx)
    {
        if (_model is { } model && model.Save())
        {
            ctx.Project.Session.Materials.ReloadByShader(model.Path);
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
            Ui.TextColored(new Vector4(1f, 0.4f, 0.4f, 1f), $"Slang: {err.Diagnostics.Count} error(s)");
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

        bool hasOutput = model.Document.Nodes.Any(n => n.Type == "output.surface");
        IEnumerable<MaterialNodeDef> available = MaterialGraphRegistry.All.Where(d => d.Type != "output.surface" || !hasOutput);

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
            if (node.Type != "output.surface" && Gui.MenuItem("Duplicate"))
            {
                DuplicateNode(model, node);
            }

            if (Gui.MenuItem("Delete"))
            {
                model.RemoveNode(node.Id);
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

        PushEditorColors();
        Nodes.BeginNodeEditor();
        foreach (ContentGraphNode node in model.Document.Nodes)
        {
            int nid = _nodeIds[node.Id];
            MaterialNodeDef? def = MaterialGraphRegistry.Find(node.Type);
            (uint titleCol, uint titleHover, uint titleSel) = CategoryColors(def?.Category ?? "");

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
                (uint pinCol, uint pinHover) = PinColor(def?.Pins.FirstOrDefault(p => p.Name == pin.Name)?.Type ?? MaterialValueType.Float);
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

            DrawNodeProperties(ctx, model, node);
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
        PopEditorColors();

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

        foreach (ContentGraphNode node in model.Document.Nodes)
        {
            if (_nodeIds.TryGetValue(node.Id, out int nid))
            {
                float gx = 0f;
                float gy = 0f;
                Nodes.GetNodeGridSpacePos(nid, &gx, &gy);
                if (MathF.Abs(gx - node.X) > 0.5f || MathF.Abs(gy - node.Y) > 0.5f)
                {
                    model.MoveNode(node.Id, gx, gy);
                }
            }
        }
    }

    private void HandleShortcuts(EditorContext ctx)
    {
        if (!ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows) || ImGui.IsAnyItemActive())
        {
            return;
        }

        GraphEditorModel model = _model!;
        bool ctrl = Gui.Ctrl;
        bool shift = Gui.Shift;

        if (ctrl && Gui.KeyPressed(ImGuiKey.ImGuiKeyS))
        {
            SaveAndReload(ctx);
        }
        else if ((ctrl && shift && Gui.KeyPressed(ImGuiKey.ImGuiKeyZ)) || (ctrl && Gui.KeyPressed(ImGuiKey.ImGuiKeyY)))
        {
            if (model.CanRedo)
            {
                model.Redo();
                _placeNodes = true;
            }
        }
        else if (ctrl && Gui.KeyPressed(ImGuiKey.ImGuiKeyZ))
        {
            if (model.CanUndo)
            {
                model.Undo();
                _placeNodes = true;
            }
        }
        else if (ctrl && Gui.KeyPressed(ImGuiKey.ImGuiKeyD))
        {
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
                    if (_nodeById.TryGetValue(nid, out string? id)
                        && model.Document.Nodes.FirstOrDefault(n => n.Id == id) is { } node
                        && node.Type != "output.surface")
                    {
                        DuplicateNode(model, node);
                    }
                }
            }
        }
        else if (Gui.KeyPressed(ImGuiKey.ImGuiKeyDelete) || Gui.KeyPressed(ImGuiKey.ImGuiKeyBackspace))
        {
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
                        model.RemoveLink(link);
                    }
                }

                Nodes.ClearLinkSelection();
            }

            int nodeCount = Nodes.NumSelectedNodes();
            if (nodeCount > 0)
            {
                int[] selectedNodes = new int[nodeCount];
                fixed (int* ptr = selectedNodes)
                {
                    Nodes.GetSelectedNodes(ptr);
                }

                foreach (int nid in selectedNodes)
                {
                    if (_nodeById.TryGetValue(nid, out string? id))
                    {
                        model.RemoveNode(id);
                    }
                }

                Nodes.ClearNodeSelection();
            }
        }
    }

    private void DuplicateNode(GraphEditorModel model, ContentGraphNode source)
    {
        ContentGraphNode copy = model.AddNode(source.Type, source.X + 40f, source.Y + 40f);
        foreach (GraphProperty prop in source.Properties)
        {
            model.SetProperty(copy.Id, prop);
        }

        _placeNodes = true;
    }

    private void DrawTexturePickerPopup(EditorContext ctx, GraphEditorModel model)
    {
        if (!Gui.BeginPopup("PickNodeTexture"))
        {
            return;
        }

        AssetPicker picker = ctx.Project.Catalog.PickerFor("texture");
        if (ImGui.IsWindowAppearing())
        {
            ImGui.SetKeyboardFocusHere(0);
        }

        ImGui.SetNextItemWidth(Gui.Scaled(260f));
        string filter = picker.Filter;
        if (Gui.InputText("##tex_filter", ref filter))
        {
            picker.Filter = filter;
        }

        IReadOnlyList<CatalogEntry> results = picker.Results;
        if (results.Count == 0)
        {
            Ui.Text(picker.Loading ? "Listing textures..." : "No matching textures.");
        }
        else if (Gui.BeginChild("##tex_list", Gui.Scaled(260f, 220f)))
        {
            for (int i = 0; i < results.Count; i++)
            {
                CatalogEntry entry = results[i];
                if (Gui.Selectable($"{entry.Name}##{i}", false))
                {
                    if (_pickingTextureNodeId is { } nodeId)
                    {
                        AssetDatabase? assets = ctx.Project.Session.World.Assets;
                        AssetRef nextRef = assets?.RefOf(entry.Path) ?? AssetRef.FromPath(entry.Path);
                        model.SetProperty(nodeId, GraphProperty.Asset("texture", nextRef));
                    }

                    Gui.ClosePopup();
                }

                Gui.Tooltip(entry.Path);
            }

            Gui.EndChild();
        }

        ImGui.EndPopup();
    }

    private void DrawNodeProperties(EditorContext ctx, GraphEditorModel model, ContentGraphNode node)
    {
        foreach (GraphProperty prop in node.Properties)
        {
            if (prop.IsRef)
            {
                continue;
            }

            string id = $"##{node.Id}_{prop.Name}";
            if (node.Type == "const.float" && prop.Name == "value")
            {
                float v = ParseFloats(prop.Value, 1, 0.5f)[0];
                ImGui.SetNextItemWidth(Gui.Scaled(100f));
                if (Gui.DragFloat(id, ref v, 0.01f, float.MinValue, float.MaxValue, "%.3f"))
                {
                    model.SetProperty(node.Id, GraphProperty.Text(prop.Name, v.ToString("R", CultureInfo.InvariantCulture)));
                }
            }
            else if (node.Type == "const.vec2" && prop.Name == "value")
            {
                float[] v = ParseFloats(prop.Value, 2, 0f);
                ImGui.SetNextItemWidth(Gui.Scaled(140f));
                fixed (byte* label = Weft.Interop.Utf8.ToZeroTerminated(id))
                fixed (byte* fmt = Weft.Interop.Utf8.ToZeroTerminated("%.3f"))
                fixed (float* ptr = v)
                {
                    if (ImGui.DragFloat2(label, ptr, 0.01f, 0f, 0f, fmt, ImGuiSliderFlags.ColorMarkers))
                    {
                        model.SetProperty(node.Id, GraphProperty.Text(prop.Name, FormatFloats(v)));
                    }
                }
            }
            else if (node.Type == "const.vec3" && prop.Name == "value")
            {
                float[] v = ParseFloats(prop.Value, 3, 0f);
                ImGui.SetNextItemWidth(Gui.Scaled(180f));
                fixed (byte* label = Weft.Interop.Utf8.ToZeroTerminated(id))
                fixed (byte* fmt = Weft.Interop.Utf8.ToZeroTerminated("%.3f"))
                fixed (float* ptr = v)
                {
                    if (ImGui.DragFloat3(label, ptr, 0.01f, 0f, 0f, fmt, ImGuiSliderFlags.ColorMarkers))
                    {
                        model.SetProperty(node.Id, GraphProperty.Text(prop.Name, FormatFloats(v)));
                    }
                }
            }
            else if (node.Type == "const.color" && prop.Name == "value")
            {
                float[] v = ParseFloats(prop.Value, 4, 1f);
                ImGui.SetNextItemWidth(Gui.Scaled(180f));
                fixed (byte* label = Weft.Interop.Utf8.ToZeroTerminated(id))
                fixed (float* ptr = v)
                {
                    if (ImGui.ColorEdit4(label, ptr, ImGuiColorEditFlags.Float | ImGuiColorEditFlags.AlphaPreviewHalf))
                    {
                        model.SetProperty(node.Id, GraphProperty.Text(prop.Name, FormatFloats(v)));
                    }
                }
            }
            else if (node.Type == "texture.sample" && prop.Name == "slot")
            {
                int selected = Math.Max(0, Array.IndexOf(s_textureSlots, prop.Value));
                ImGui.SetNextItemWidth(Gui.Scaled(140f));
                if (Ui.Combo(id, ref selected, s_textureSlots))
                {
                    model.SetProperty(node.Id, GraphProperty.Text(prop.Name, s_textureSlots[selected]));
                }
            }
            else
            {
                string text = prop.Value;
                ImGui.SetNextItemWidth(Gui.Scaled(120f));
                if (Gui.InputText(id, ref text))
                {
                    model.SetProperty(node.Id, GraphProperty.Text(prop.Name, text));
                }
            }
        }

        if (node.Type == "texture.sample")
        {
            GraphProperty? texProp = node.FindProperty("texture");
            bool hasTex = texProp is { IsRef: true, Ref.IsEmpty: false };
            string? resolved = hasTex ? ctx.Project.Session.World.Assets?.Resolve(texProp!.Ref) : null;
            string display = !hasTex
                ? "None (uses slot)"
                : resolved is not null
                    ? VfsPath.FileName(resolved)
                    : texProp!.Ref.ToString();

            if (Gui.Button($"{display}##tex_{node.Id}", new Vector2(Gui.Scaled(140f), 0f)))
            {
                _pickingTextureNodeId = node.Id;
                ctx.Project.Catalog.PickerFor("texture").Open();
                Gui.OpenPopup("PickNodeTexture");
            }

            if (resolved is not null)
            {
                Gui.Tooltip(resolved);
            }

            if (Gui.BeginDropTarget())
            {
                if (Gui.AcceptText("ASSET") is { } dropped && AssetKinds.TypeOfPath(dropped) == "texture")
                {
                    AssetDatabase? assets = ctx.Project.Session.World.Assets;
                    AssetRef nextRef = assets?.RefOf(dropped) ?? AssetRef.FromPath(dropped);
                    model.SetProperty(node.Id, GraphProperty.Asset("texture", nextRef));
                }

                Gui.EndDropTarget();
            }

            if (hasTex)
            {
                Ui.SameLine();
                if (Gui.SmallButton($"x##clrtex_{node.Id}"))
                {
                    model.RemoveProperty(node.Id, "texture");
                }
            }
        }
    }

    private static float[] ParseFloats(string raw, int count, float fallback)
    {
        float[] result = new float[count];
        Array.Fill(result, fallback);
        string[] parts = raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < Math.Min(count, parts.Length); i++)
        {
            if (float.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed))
            {
                result[i] = parsed;
            }
        }

        return result;
    }

    private static string FormatFloats(float[] values) =>
        string.Join(' ', values.Select(v => v.ToString("R", CultureInfo.InvariantCulture)));

    private static void PushEditorColors()
    {
        Nodes.PushColorStyle((int)AnodesColor.GridBackground, Abgr(0x14, 0x15, 0x18));
        Nodes.PushColorStyle((int)AnodesColor.GridLine, Abgr(0x22, 0x24, 0x2B));
        Nodes.PushColorStyle((int)AnodesColor.GridLinePrimary, Abgr(0x2E, 0x31, 0x3A));
        Nodes.PushColorStyle((int)AnodesColor.NodeBackground, Abgr(0x20, 0x22, 0x28));
        Nodes.PushColorStyle((int)AnodesColor.NodeBackgroundHovered, Abgr(0x26, 0x29, 0x31));
        Nodes.PushColorStyle((int)AnodesColor.NodeBackgroundSelected, Abgr(0x28, 0x2C, 0x35));
        Nodes.PushColorStyle((int)AnodesColor.NodeOutline, Abgr(0x38, 0x3C, 0x47));
        Nodes.PushColorStyle((int)AnodesColor.Link, Abgr(0x6C, 0x9E, 0xF8));
        Nodes.PushColorStyle((int)AnodesColor.LinkHovered, Abgr(0x8A, 0xB4, 0xFA));
        Nodes.PushColorStyle((int)AnodesColor.LinkSelected, Abgr(0xFF, 0xFF, 0xFF));
    }

    private static void PopEditorColors()
    {
        for (int i = 0; i < 10; i++)
        {
            Nodes.PopColorStyle();
        }
    }

    private static (uint Title, uint Hovered, uint Selected) CategoryColors(string category) => category switch
    {
        "Output" => (Abgr(0x7A, 0x28, 0x28), Abgr(0x91, 0x32, 0x32), Abgr(0xA8, 0x3B, 0x3B)),
        "Constants" => (Abgr(0x28, 0x60, 0x60), Abgr(0x31, 0x73, 0x73), Abgr(0x3B, 0x88, 0x88)),
        "Inputs" => (Abgr(0x33, 0x60, 0x30), Abgr(0x3D, 0x73, 0x39), Abgr(0x47, 0x86, 0x42)),
        "Textures" => (Abgr(0x8A, 0x50, 0x20), Abgr(0xA1, 0x5E, 0x27), Abgr(0xB8, 0x6D, 0x2E)),
        "Math" => (Abgr(0x29, 0x48, 0x70), Abgr(0x32, 0x57, 0x87), Abgr(0x3B, 0x66, 0x9E)),
        _ => (Abgr(0x36, 0x3B, 0x46), Abgr(0x42, 0x48, 0x56), Abgr(0x4E, 0x55, 0x65)),
    };

    private static (uint Pin, uint Hovered) PinColor(MaterialValueType type) => type switch
    {
        MaterialValueType.Float => (Abgr(0x9B, 0xB1, 0xC9), Abgr(0xBD, 0xCF, 0xE3)),
        MaterialValueType.Vec2 => (Abgr(0x52, 0xB7, 0x88), Abgr(0x74, 0xD1, 0xA6)),
        MaterialValueType.Vec3 => (Abgr(0xE9, 0xC4, 0x6A), Abgr(0xF5, 0xD7, 0x8C)),
        MaterialValueType.Vec4 => (Abgr(0xC7, 0x7D, 0xFF), Abgr(0xDA, 0xA3, 0xFF)),
        _ => (Abgr(0x9B, 0xB1, 0xC9), Abgr(0xBD, 0xCF, 0xE3)),
    };

    private static uint Abgr(byte r, byte g, byte b, byte a = 0xFF) =>
        ((uint)a << 24) | ((uint)b << 16) | ((uint)g << 8) | r;
}
