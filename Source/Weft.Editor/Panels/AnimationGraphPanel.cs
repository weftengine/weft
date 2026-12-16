using System;
using System.Collections.Generic;
using System.Linq;
using Weft.Content.Animation;
using Weft.Content.Graphs;
using Weft.DevTools;
using Weft.Editor.Graphs;
using Weft.Native.CImGui;
using Weft.Native.ImNodes;

namespace Weft.Editor.Panels;

/// <summary>
/// Interactive ImNodes editor for <c>.wgph</c> animation graphs (blend trees and state machines).
/// </summary>
public sealed unsafe class AnimationGraphPanel
{
    private GraphEditorModel? _model;
    private readonly Dictionary<string, int> _nodeIds = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Node, string Pin, Weft.Content.Graphs.GraphPinDirection Dir), int> _pinIds = [];
    private readonly Dictionary<int, (string Node, string Pin, Weft.Content.Graphs.GraphPinDirection Dir)> _pinById = [];
    private readonly Dictionary<int, Weft.Content.Graphs.GraphLink> _linkById = [];
    private bool _placeNodes;

    /// <summary>Whether the Animation Graph window is open.</summary>
    public bool Open { get; set; }

    /// <summary>Path of the currently open <c>.wgph</c> file, or null.</summary>
    public string? CurrentPath => _model?.Path;

    /// <summary>Opens <paramref name="path"/> in the Animation Graph Editor.</summary>
    public void OpenGraph(EditorProject project, string path)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(path);
        _model = new GraphEditorModel(project.Session.World.Files!, path, AnimationGraphRegistry.CreateNode);
        _placeNodes = true;
        Open = true;
    }

    /// <summary>Draws the Animation Graph Editor window when <see cref="Open"/> is true.</summary>
    public void Draw(EditorContext ctx)
    {
        if (!Open)
        {
            return;
        }

        bool open = Open;
        if (!Ui.Begin("Animation graph", ref open))
        {
            Open = open;
            Ui.End();
            return;
        }

        Open = open;
        if (_model is null)
        {
            Ui.Text("Select an animation .wgph graph in the Asset Browser to edit it.");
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

        DrawToolbar();
        Ui.Separator();
        DrawCanvas();

        if (_model.LastAnimationCompile is { Success: false } failed)
        {
            Ui.Separator();
            foreach (string diag in failed.Diagnostics)
            {
                Ui.TextColored(new System.Numerics.Vector4(1f, 0.4f, 0.4f, 1f), diag);
            }
        }

        Ui.End();
    }

    private void DrawToolbar()
    {
        GraphEditorModel model = _model!;
        if (Gui.Button(model.Dirty ? "Save*" : "Save"))
        {
            model.Save();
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
        if (Gui.Button("Add Node"))
        {
            Gui.OpenPopup("AddAnimNodePopup");
        }

        if (Gui.BeginPopup("AddAnimNodePopup"))
        {
            foreach (IGrouping<string, AnimationNodeDef> group in AnimationGraphRegistry.All.Where(d => d.Type != "output.pose").GroupBy(d => d.Category))
            {
                if (Gui.BeginMenu(group.Key))
                {
                    foreach (AnimationNodeDef def in group)
                    {
                        if (Gui.MenuItem(def.DisplayName))
                        {
                            model.AddNode(def.Type, 180f, 180f);
                            _placeNodes = true;
                        }
                    }

                    ImGui.EndMenu();
                }
            }

            ImGui.EndPopup();
        }

        Ui.SameLine();
        Ui.Text(model.Path);
    }

    private void DrawCanvas()
    {
        GraphEditorModel model = _model!;
        _nodeIds.Clear();
        _pinIds.Clear();
        _pinById.Clear();
        _linkById.Clear();

        int nextId = 1;
        foreach (Weft.Content.Graphs.GraphNode node in model.Document.Nodes)
        {
            _nodeIds[node.Id] = nextId++;
            foreach (Weft.Content.Graphs.GraphPin pin in node.Pins)
            {
                int pid = nextId++;
                var key = (node.Id, pin.Name, pin.Direction);
                _pinIds[key] = pid;
                _pinById[pid] = key;
            }
        }

        Nodes.BeginNodeEditor();

        foreach (Weft.Content.Graphs.GraphNode node in model.Document.Nodes)
        {
            int nid = _nodeIds[node.Id];
            Nodes.BeginNode(nid);
            Nodes.BeginNodeTitleBar();
            AnimationNodeDef? def = AnimationGraphRegistry.Find(node.Type);
            Ui.Text(def?.DisplayName ?? node.Type);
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

            foreach (GraphProperty prop in node.Properties)
            {
                if (prop.IsRef)
                {
                    continue;
                }

                string val = prop.Value;
                ImGui.SetNextItemWidth(140f);
                if (Gui.InputText($"{prop.Name}##{node.Id}_{prop.Name}", ref val))
                {
                    model.SetProperty(node.Id, GraphProperty.Text(prop.Name, val));
                }
            }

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
            if (_pinIds.TryGetValue((link.FromNode, link.FromPin, Weft.Content.Graphs.GraphPinDirection.Out), out int fromPid)
                && _pinIds.TryGetValue((link.ToNode, link.ToPin, Weft.Content.Graphs.GraphPinDirection.In), out int toPid))
            {
                int lid = nextLinkId++;
                _linkById[lid] = link;
                Nodes.Link(lid, fromPid, toPid);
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

        int destroyedLinkId = 0;
        if (Nodes.IsLinkDestroyed(&destroyedLinkId) && _linkById.TryGetValue(destroyedLinkId, out Weft.Content.Graphs.GraphLink? removed))
        {
            model.RemoveLink(removed);
        }
    }
}
