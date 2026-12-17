using System;
using System.Collections.Generic;
using System.Linq;
using Weft.Content.Assets;
using Weft.Content.Graphs;
using Weft.Content.Materials;
using Weft.DevTools;
using Weft.Editor.Graphs;
using Weft.Native.CImGui;
using Weft.Native.ImNodes;

namespace Weft.Editor.Panels;


/// <summary>
/// Interactive ImNodes editor for <c>.wgph</c> material graphs: add/remove/move nodes, link pins, edit node properties, undo/redo, and save + compile to Slang.
/// </summary>
public sealed unsafe class MaterialGraphPanel
{
    private GraphEditorModel? _model;
    private readonly Dictionary<string, int> _nodeIds = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Node, string Pin, Weft.Content.Graphs.GraphPinDirection Dir), int> _pinIds = [];
    private readonly Dictionary<int, (string Node, string Pin, Weft.Content.Graphs.GraphPinDirection Dir)> _pinById = [];
    private readonly Dictionary<int, Weft.Content.Graphs.GraphLink> _linkById = [];
    private bool _placeNodes;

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
            Ui.TextColored(new System.Numerics.Vector4(1f, 0.35f, 0.35f, 1f), loadProblem);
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
                Ui.TextColored(new System.Numerics.Vector4(1f, 0.4f, 0.4f, 1f), diag);
            }

            ImGui.PopTextWrapPos();
            Ui.Separator();
        }

        DrawCanvas();

        Ui.End();
    }

    private void DrawToolbar(EditorContext ctx)
    {
        GraphEditorModel model = _model!;
        if (Gui.Button(model.Dirty ? "Save*" : "Save") && model.Save())
        {
            ctx.Project.Session.Materials.ReloadByShader(model.Path);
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
            Gui.OpenPopup("AddMaterialNode");
        }

        if (Gui.BeginPopup("AddMaterialNode"))
        {
            bool hasOutput = model.Document.Nodes.Any(n => n.Type == "output.surface");
            foreach (IGrouping<string, MaterialNodeDef> group in MaterialGraphRegistry.All.Where(d => d.Type != "output.surface" || !hasOutput).GroupBy(d => d.Category))
            {
                if (Gui.BeginMenu(group.Key))
                {
                    foreach (MaterialNodeDef def in group)
                    {
                        if (Gui.MenuItem(def.Label))
                        {
                            model.AddNode(def.Type, 120f, 120f);
                            _placeNodes = true;
                        }
                    }

                    ImGui.EndMenu();
                }
            }

            ImGui.EndPopup();
        }

        Ui.SameLine();
        if (model.LastCompile is { Success: true })
        {
            Ui.TextColored(new System.Numerics.Vector4(0.4f, 0.9f, 0.4f, 1f), "Slang: OK");
        }
        else if (model.LastCompile is { Success: false } err)
        {
            Ui.TextColored(new System.Numerics.Vector4(1f, 0.4f, 0.4f, 1f), $"Slang: {err.Diagnostics.Count} error(s)");
            Gui.Tooltip(string.Join('\n', err.Diagnostics));
        }
    }

    private void DrawCanvas()
    {
        GraphEditorModel model = _model!;
        _nodeIds.Clear();
        _pinIds.Clear();
        _pinById.Clear();
        _linkById.Clear();

        int nextNodeId = 1;
        int nextPinId = 1;
        foreach (Weft.Content.Graphs.GraphNode node in model.Document.Nodes)
        {
            _nodeIds[node.Id] = nextNodeId++;
            foreach (Weft.Content.Graphs.GraphPin pin in node.Pins)
            {
                int pid = nextPinId++;
                _pinIds[(node.Id, pin.Name, pin.Direction)] = pid;
                _pinById[pid] = (node.Id, pin.Name, pin.Direction);
            }
        }

        Nodes.BeginNodeEditor();
        foreach (Weft.Content.Graphs.GraphNode node in model.Document.Nodes)
        {
            int nid = _nodeIds[node.Id];
            MaterialNodeDef? def = MaterialGraphRegistry.Find(node.Type);

            Nodes.BeginNode(nid);
            Nodes.BeginNodeTitleBar();
            Ui.Text(def?.Label ?? node.Type);
            Nodes.EndNodeTitleBar();

            foreach (Weft.Content.Graphs.GraphPin pin in node.Pins)
            {
                int pid = _pinIds[(node.Id, pin.Name, pin.Direction)];
                if (pin.Direction == Weft.Content.Graphs.GraphPinDirection.In)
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
            }

            DrawNodeProperties(model, node);
            Nodes.EndNode();

            if (_placeNodes)
            {
                Nodes.SetNodeGridSpacePos(nid, node.X, node.Y);
            }
        }

        _placeNodes = false;

        int nextLinkId = 1;
        foreach (Weft.Content.Graphs.GraphLink link in model.Document.Links)
        {
            if (_pinIds.TryGetValue((link.FromNode, link.FromPin, Weft.Content.Graphs.GraphPinDirection.Out), out int fromId)
                && _pinIds.TryGetValue((link.ToNode, link.ToPin, Weft.Content.Graphs.GraphPinDirection.In), out int toId))
            {
                int lid = nextLinkId++;
                _linkById[lid] = link;
                Nodes.Link(lid, fromId, toId);
            }
        }

        Nodes.Minimap(0.18f, (int)AnodesMiniMapLocation.BottomRight);
        Nodes.EndNodeEditor();

        int startAttr = 0;
        int endAttr = 0;
        if (Nodes.IsLinkCreated(&startAttr, &endAttr)
            && _pinById.TryGetValue(startAttr, out (string Node, string Pin, Weft.Content.Graphs.GraphPinDirection Dir) a)
            && _pinById.TryGetValue(endAttr, out (string Node, string Pin, Weft.Content.Graphs.GraphPinDirection Dir) b))
        {
            if (a.Dir == Weft.Content.Graphs.GraphPinDirection.Out && b.Dir == Weft.Content.Graphs.GraphPinDirection.In)
            {
                model.TryAddLink(a.Node, a.Pin, b.Node, b.Pin, out _);
            }
            else if (b.Dir == Weft.Content.Graphs.GraphPinDirection.Out && a.Dir == Weft.Content.Graphs.GraphPinDirection.In)
            {
                model.TryAddLink(b.Node, b.Pin, a.Node, a.Pin, out _);
            }
        }

        int destroyedLink = 0;
        if (Nodes.IsLinkDestroyed(&destroyedLink) && _linkById.TryGetValue(destroyedLink, out Weft.Content.Graphs.GraphLink? removed))
        {
            model.RemoveLink(removed);
        }

        foreach (Weft.Content.Graphs.GraphNode node in model.Document.Nodes)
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

    private static void DrawNodeProperties(GraphEditorModel model, Weft.Content.Graphs.GraphNode node)
    {
        foreach (GraphProperty prop in node.Properties)
        {
            if (prop.IsRef)
            {
                continue;
            }

            string text = prop.Value;
            ImGui.SetNextItemWidth(110f);
            if (Gui.InputText($"##{node.Id}_{prop.Name}", ref text))
            {
                model.SetProperty(node.Id, GraphProperty.Text(prop.Name, text));
            }
        }
    }
}
