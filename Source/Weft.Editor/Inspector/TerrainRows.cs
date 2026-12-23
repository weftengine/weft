using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Weft.Content.Terrain;
using Weft.Ecs;
using Weft.Editor.Editing;
using Weft.Rendering;

namespace Weft.Editor.Inspector;

/// <summary>
/// How the inspector draws <see cref="Terrain"/>, past the generic rows: under the terrain file the brush (<i>Sculpt</i> switches the tool on, then what it does, its radius, strength and falloff, and for
/// painting which layer), a line that says what the ground has and what is unsaved, and <i>Import heightmap...</i> and <i>Export heightmap...</i>. The brush is the editor's (<see cref="TerrainTool"/>), not a field of the
/// component: nothing here is written to the scene, and an import is a step of the history.
/// </summary>
internal static class TerrainRows
{
    private const string TerrainName = nameof(Terrain);

    private static readonly (TerrainBrushMode Mode, string Label)[] s_modes =
    [
        (TerrainBrushMode.Raise, "Raise"),
        (TerrainBrushMode.Lower, "Lower"),
        (TerrainBrushMode.Smooth, "Smooth"),
        (TerrainBrushMode.Flatten, "Flatten"),
        (TerrainBrushMode.Paint, "Paint layer"),
        (TerrainBrushMode.DigHole, "Cut holes"),
        (TerrainBrushMode.FillHole, "Fill holes"),
    ];

    /// <summary>Registers the drawer of the terrain component in <paramref name="table"/>.</summary>
    public static void RegisterIn(DrawerTable table) => table.RegisterField(TerrainName, nameof(Terrain.Asset), DrawAsset);

    private static bool DrawAsset(in FieldEdit edit)
    {
        bool changed = BuiltInDrawers.AssetReference(in edit);
        EditorProject project = edit.Project;
        if (edit.Mixed || edit.Entity.Id == 0 || !project.World.IsAlive(edit.Entity) || project.IsPlaying)
        {
            return changed;
        }

        TerrainTool tool = project.TerrainTool;
        if (!tool.TryGround(edit.Entity, out TerrainData data, out _, out _))
        {
            return changed;
        }

        IInspectorUi ui = edit.Ui;
        ui.Heading("Terrain tool");
        bool active = tool.Active && project.Selected.Active == edit.Entity;
        ui.PushId("terrain-tool");
        if (ui.Toggle("Sculpt", ref active, mixed: false))
        {
            tool.Active = active;
            if (!active)
            {
                tool.Cancel();
            }
        }

        ui.Tooltip("While it is on, dragging over the terrain in the viewport sculpts or paints it with the brush below, instead of selecting and moving. Each stroke is one step to undo; Save writes the maps. Right button flies as always.");
        TerrainBrush brush = tool.Brush;
        int mode = Array.FindIndex(s_modes, m => m.Mode == brush.Mode);
        int picked = ui.Combo("Brush", s_modes[Math.Max(mode, 0)].Label, [.. s_modes.Select(static m => m.Label)], Math.Max(mode, 0));
        if (picked >= 0)
        {
            brush.Mode = s_modes[picked].Mode;
        }

        ui.Tooltip("Raise and Lower move the ground; Smooth averages it with its neighbours; Flatten pulls it to the height under the start of the stroke; Paint layer paints the layer below; Cut holes and Fill holes cut the ground away and close it again.");
        brush.Radius = Number(ui, "Radius", brush.Radius, 0.25f, 500f, 0.25, "%.2f m", "How far the brush reaches, in metres on the ground.");
        brush.Strength = Number(ui, "Strength", brush.Strength, 0.01f, 1f, 0.005, "%.2f", "How much one dab does at the centre. Raising and lowering change the height by this much of 1/512 of the height range a dab; the other brushes go this share of the way to their goal.");
        brush.Falloff = Number(ui, "Falloff", brush.Falloff, 0f, 1f, 0.005, "%.2f", "0 is a disc with a hard edge; 1 fades smoothly from the centre to the radius.");
        if (brush.Mode == TerrainBrushMode.Paint)
        {
            int layers = Math.Max(data.LayerCount, 1);
            brush.Layer = Math.Clamp(brush.Layer, 0, layers - 1);
            List<string> names = [];
            for (int i = 0; i < layers; i++)
            {
                names.Add(LayerName(project, data, i));
            }

            int layer = ui.Combo("Layer", names[brush.Layer], names, brush.Layer);
            if (layer >= 0)
            {
                brush.Layer = layer;
            }

            ui.Tooltip(data.LayerCount == 0
                ? "The terrain has no layers yet: add <Layer material=\"...\"/> lines to its .wter file."
                : "The layer that painting raises. Its weight goes up and the other layers' weights go down together, so they always add up to 1.");
        }

        ui.PopId();
        ui.Text(Summary(data));
        ui.PushId("terrain-files");
        if (ui.Button("Import heightmap..."))
        {
            project.RequestTerrainFile(TerrainFileRequest.Import, edit.Entity);
        }

        ui.Tooltip("Replaces the heights with a grey PNG (16 bits is best; 8 bits works), stretched to the terrain's samples. Black is the lowest height and white the highest. One step to undo.");
        ui.SameLine();
        if (ui.Button("Export heightmap..."))
        {
            project.RequestTerrainFile(TerrainFileRequest.Export, edit.Entity);
        }

        ui.Tooltip("Writes the heights as a 16-bit grey PNG, which other terrain tools read.");
        ui.PopId();
        if (tool.Problem is { } problem)
        {
            ui.ErrorText(problem);
        }
        else if (tool.Status is { } status)
        {
            ui.Text(status);
        }

        return changed;
    }

    private static float Number(IInspectorUi ui, string label, float value, float min, float max, double speed, string format, string tooltip)
    {
        Span<double> values = [value];
        bool changed = ui.Drag(label, values, speed, min, max, format, mixed: false);
        ui.Tooltip(tooltip);
        return changed ? (float)Math.Clamp(values[0], min, max) : value;
    }

    private static string LayerName(EditorProject project, TerrainData data, int index)
    {
        if (index >= data.Asset.Layers.Count)
        {
            return $"{index}: the ground";
        }

        string? path = project.Session.Terrain.MaterialPathOf(data, index);
        string file = path is null ? data.Asset.Layers[index].Material.ToString() : path[(path.LastIndexOf('/') + 1)..];
        return index.ToString(CultureInfo.InvariantCulture) + ": " + file;
    }

    /// <summary>The line under the brush: how big the terrain is, how many layers it has, and whether it has changes that are not saved.</summary>
    internal static string Summary(TerrainData data) =>
        $"{data.Size:0.#} m, {data.Samples} x {data.Samples} heights, {data.LayerCount} layer(s)" + (data.IsModified ? ", unsaved changes (Save writes the maps)" : "");
}
