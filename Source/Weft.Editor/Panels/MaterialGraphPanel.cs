using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Weft.Content.Graphs;
using Weft.Content.Materials;
using Weft.DevTools;
using Weft.Editor.Assets;
using Weft.Editor.Graphs;
using Weft.Editor.Icons;
using Weft.Editor.Preview;
using Weft.Native.CImGui;
using ContentGraphNode = Weft.Content.Graphs.GraphNode;
using ContentGraphPin = Weft.Content.Graphs.GraphPin;

namespace Weft.Editor.Panels;

/// <summary>
/// The editor of <c>.vshd</c> visual shaders: the node canvas (<see cref="GraphCanvas"/>) with the nodes of <see cref="MaterialGraphRegistry"/>, a side panel with the material preview and the properties of the selected node,
/// and the view of the generated code. Saving reloads the materials that use the graph.
/// </summary>
public sealed unsafe class MaterialGraphPanel() : GraphPanelBase("Visual shader", "VisualShader", GraphKind.Material, "Select a .vshd visual shader in the Asset Browser to edit it.")
{
    private readonly GraphPreview _preview = new();
    private (string NodeId, MaterialPropertyDef Property)? _pickingAsset;
    private bool _openAssetPicker;

    /// <inheritdoc/>
    internal override GraphEditorModel CreateModel(EditorProject project, string path) => new(project.Session.World.Files!, path);

    /// <inheritdoc/>
    internal override GraphCanvasHooks CreateHooks() => new()
    {
        PinValueWidth = MaterialGraphProperties.PinValueWidth,
        DrawPinValue = (node, pin) => MaterialGraphProperties.DrawPinValue(Model!, node, pin),
        DrawNodeBody = DrawNodeBody,
    };

    /// <inheritdoc/>
    protected override void OnSaved(EditorContext ctx, GraphEditorModel model) => ctx.Project.Session.Materials.Reload(model.Path);

    /// <inheritdoc/>
    public override void Close()
    {
        _preview.Dispose();
        base.Close();
    }

    /// <inheritdoc/>
    protected override void OnOpened(EditorProject project) => _preview.Invalidate();

    /// <inheritdoc/>
    protected override void DrawToolbarExtras(EditorContext ctx, GraphEditorModel model)
    {
        Ui.SameLine();
        ImGui.BeginDisabled(model.GeneratedCode is null);
        if (IconUi.IconButton(ctx.Icons, IconId.FileShader, "VisualShader_code", "View the generated code"))
        {
            ShowCode();
        }

        ImGui.EndDisabled();
    }

    // The node's own values, under its pins: compact, as wide as the node's rows.
    private void DrawNodeBody(ContentGraphNode node, float width)
    {
        if (!HasBody(node))
        {
            return;
        }

        ImGui.Dummy(Gui.V(new Vector2(0f, 2f)));
        MaterialGraphProperties.Draw(Ctx!, Model!, node, BeginPickAsset, compact: true, width);
    }

    private static bool HasBody(ContentGraphNode node) =>
        node.Properties.Any(p => !p.IsRef && !MaterialGraphProperties.IsPinDefault(p.Name)) || MaterialGraphRegistry.Find(node.Type)?.Properties.Any(p => p.Kind == MaterialPropertyKind.Asset) == true;

    private void BeginPickAsset(ContentGraphNode node, MaterialPropertyDef property)
    {
        _pickingAsset = (node.Id, property);
        Ctx!.Project.Catalog.PickerFor(property.AssetType!).Open();
        _openAssetPicker = true;
    }

    /// <inheritdoc/>
    protected override void DrawOverlays(EditorContext ctx, GraphEditorModel model) => DrawAssetPickerPopup(ctx, model);

    /// <inheritdoc/>
    private protected override void DrawSidePanel(EditorContext ctx, GraphEditorModel model, GraphCanvas canvas)
    {
        DrawPreview(ctx, model);
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();
        if (canvas.SelectedNode is { } id && model.Document.FindNode(id) is { } node)
        {
            DrawNodeProperties(ctx, model, node);
        }
        else if (canvas.SelectedNodes.Count > 1)
        {
            Ui.Text($"{canvas.SelectedNodes.Count} nodes selected");
        }
        else
        {
            DrawGraphProperties(model);
        }
    }

    // ---- The preview --------------------------------------------------------------------------------------------------------------------

    private void DrawPreview(EditorContext ctx, GraphEditorModel model)
    {
        Gui.SeparatorText("Preview");
        string[] shapes = ["Sphere", "Cube", "Plane"];
        for (int i = 0; i < shapes.Length; i++)
        {
            if (i > 0)
            {
                Gui.SameLine();
            }

            bool active = (int)_preview.Shape == i;
            if (active)
            {
                ImGui.PushStyleColorVec4(ImGuiCol.Button, EditorTheme.Accent);
            }

            if (Gui.SmallButton($"{shapes[i]}##shape{i}") && !active)
            {
                _preview.Shape = (PreviewShape)i;
                _preview.Invalidate();
            }

            if (active)
            {
                ImGui.PopStyleColor(1);
            }
        }

        bool settled = !ImGui.IsAnyItemActive() && !Gui.MouseDown(ImGuiMouseButton.Left);
        _preview.Update(ctx, ctx.Project, model, ImGui.GetTime(), settled);

        float side = Math.Min(Gui.Available.X, Gui.Scaled(Thumbnails.ThumbnailGpuSource.PreviewSize));
        Vector2 at = Gui.CursorScreen;
        Gui.InvisibleButton("##preview_image", new Vector2(side, side));
        if (ImGui.IsItemActive())
        {
            ImVec2 delta = ImGui.GetIONil()->MouseDelta;
            _preview.Yaw += delta.X * 0.012f;
            _preview.Pitch = Math.Clamp(_preview.Pitch + (delta.Y * 0.012f), -1.4f, 1.4f);
            _preview.Invalidate();
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.None))
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeAll);
        }

        ImDrawList* draw = ImGui.GetWindowDrawList();
        ImGui.ImDrawListAddRectFilled(draw, Gui.V(at), Gui.V(at + new Vector2(side, side)), GraphStyle.PreviewBackground, 4f, ImDrawFlags.None);
        if (_preview.Texture is { } texture)
        {
            ImGui.ImDrawListAddImage(draw, new ImTextureRef { TexID = texture.Index }, Gui.V(at), Gui.V(at + new Vector2(side, side)), new ImVec2 { X = 0, Y = 0 }, new ImVec2 { X = 1, Y = 1 }, 0xFFFFFFFF);
        }

        string note = _preview.Problem is { } problem ? problem
            : ctx.ThumbnailGpu?.GetPreview() is null ? "No preview: the renderer is not available."
            : _preview.Texture is null ? "Drawing the material..."
            : _preview.Busy ? "Updating..."
            : "Drag to turn the object.";
        ImGui.PushStyleColorVec4(ImGuiCol.Text, *ImGui.GetStyleColorVec4(ImGuiCol.TextDisabled));
        ImGui.PushTextWrapPos(0f);
        Ui.Text(note);
        ImGui.PopTextWrapPos();
        ImGui.PopStyleColor(1);
    }

    // ---- Properties ---------------------------------------------------------------------------------------------------------------------

    private void DrawNodeProperties(EditorContext ctx, GraphEditorModel model, ContentGraphNode node)
    {
        MaterialNodeDef? def = MaterialGraphRegistry.Find(node.Type);
        GraphCategoryStyle style = GraphStyle.Category(def?.Category ?? "");
        IconUi.Inline(ctx.Icons, style.Icon, tint: GraphStyle.WithAlpha(style.Selected, 255));
        Ui.Text(def?.Label ?? node.Type);
        ImGui.PushStyleColorVec4(ImGuiCol.Text, *ImGui.GetStyleColorVec4(ImGuiCol.TextDisabled));
        Ui.Text($"{def?.Category ?? "Unknown"} node, id {node.Id}");
        ImGui.PopStyleColor(1);
        ImGui.Spacing();

        bool any = false;
        if (HasBody(node))
        {
            Gui.SeparatorText("Properties");
            MaterialGraphProperties.Draw(ctx, model, node, BeginPickAsset, compact: false);
            any = true;
        }

        var linked = new HashSet<string>(model.Document.Links.Where(l => l.ToNode == node.Id).Select(l => l.ToPin), StringComparer.Ordinal);
        List<ContentGraphPin> inputs = [.. node.Pins.Where(p => p.Direction == GraphPinDirection.In && !linked.Contains(p.Name) && MaterialGraphProperties.PinValueWidth(node, p) > 0f)];
        if (inputs.Count > 0)
        {
            Gui.SeparatorText("Input values");
            foreach (ContentGraphPin pin in inputs)
            {
                ImGui.AlignTextToFramePadding();
                Ui.Text(pin.Name);
                Gui.SameLine(Gui.Scaled(110f));
                MaterialGraphProperties.DrawPinValue(model, node, pin);
            }

            any = true;
        }

        if (!any)
        {
            Ui.Text("This node has no values of its own.");
        }
    }

    private static void DrawGraphProperties(GraphEditorModel model)
    {
        Gui.SeparatorText("Graph");
        Ui.Text(Weft.Content.FileSystem.VfsPath.FileName(model.Path));
        ImGui.PushStyleColorVec4(ImGuiCol.Text, *ImGui.GetStyleColorVec4(ImGuiCol.TextDisabled));
        Ui.Text(model.Path);
        ImGui.PopStyleColor(1);
        ImGui.Spacing();
        Ui.Text($"{Plural.Of(model.Document.Nodes.Count, "node")}, {Plural.Of(model.Document.Links.Count, "link")}, {Plural.Of(model.Document.Groups.Count, "frame")}");
        Ui.Text(model.ReadOnly ? "Read-only (from a package or a mod)" : model.Dirty ? "Unsaved changes" : "Saved");
        ImGui.Spacing();
        ImGui.PushStyleColorVec4(ImGuiCol.Text, *ImGui.GetStyleColorVec4(ImGuiCol.TextDisabled));
        ImGui.PushTextWrapPos(0f);
        Ui.Text("Select a node to edit its values. Right click, Space or Tab on the canvas adds a node; drag a link off a pin and let go on the canvas to add one that fits it.");
        ImGui.PopTextWrapPos();
        ImGui.PopStyleColor(1);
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
