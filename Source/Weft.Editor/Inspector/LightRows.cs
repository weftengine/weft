using System;
using System.Runtime.InteropServices;
using Weft.Content;
using Weft.Reflection;
using Weft.Rendering;

namespace Weft.Editor.Inspector;

/// <summary>
/// How the inspector draws a <see cref="Light"/> and a <see cref="SkyEnvironment"/>, past the generic rows: only the fields that the chosen kind has (a range for a light that is somewhere, a cone for a spot light, a map and its
/// turn for a sky that is a picture), numbers with their unit, and angles in degrees where the components have radians.
/// </summary>
internal static class LightRows
{
    private const double Degrees = 180.0 / Math.PI;

    /// <summary>Registers the visibility rules and the drawers of the two components in <paramref name="table"/>.</summary>
    public static void RegisterIn(DrawerTable table)
    {
        const string light = nameof(Light);
        table.RegisterVisibility(light, nameof(Light.Range), (project, entity) => KindOf(project, entity) != LightKind.Directional);
        table.RegisterVisibility(light, nameof(Light.SourceRadius), (project, entity) => KindOf(project, entity) != LightKind.Directional);
        table.RegisterVisibility(light, nameof(Light.InnerCone), (project, entity) => KindOf(project, entity) == LightKind.Spot);
        table.RegisterVisibility(light, nameof(Light.OuterCone), (project, entity) => KindOf(project, entity) == LightKind.Spot);
        table.RegisterField(light, nameof(Light.Intensity), DrawIntensity);
        table.RegisterField(light, nameof(Light.Range), DrawRange);
        table.RegisterField(light, nameof(Light.InnerCone), static (in FieldEdit edit) => DrawNumber(in edit, "%.1f°", 0.5, Degrees, 0, 90));
        table.RegisterField(light, nameof(Light.OuterCone), static (in FieldEdit edit) => DrawNumber(in edit, "%.1f°", 0.5, Degrees, 0, 90));
        table.RegisterField(light, nameof(Light.SourceRadius), static (in FieldEdit edit) => DrawNumber(in edit, "%.2f m", 0.01, 1, 0, double.NaN));

        const string sky = nameof(SkyEnvironment);
        table.RegisterVisibility(sky, nameof(SkyEnvironment.Map), (project, entity) => SourceOf(project, entity) == SkySource.EnvironmentMap);
        table.RegisterVisibility(sky, nameof(SkyEnvironment.Rotation), (project, entity) => SourceOf(project, entity) == SkySource.EnvironmentMap);
        table.RegisterVisibility(sky, nameof(SkyEnvironment.GroundAlbedo), (project, entity) => SourceOf(project, entity) == SkySource.Atmosphere);
        table.RegisterField(sky, nameof(SkyEnvironment.Rotation), static (in FieldEdit edit) => DrawNumber(in edit, "%.1f°", 0.5, Degrees, double.NaN, double.NaN));
    }

    private static bool Alive(EditorProject project, Entity entity) => entity.Id != 0 && project.World.IsAlive(entity);

    private static LightKind KindOf(EditorProject project, Entity entity) =>
        Alive(project, entity) && project.World.TryGet(entity, out Light light) ? (LightKind)light.Kind : LightKind.Point;

    private static SkySource SourceOf(EditorProject project, Entity entity) =>
        Alive(project, entity) && project.World.TryGet(entity, out SkyEnvironment sky) ? (SkySource)sky.Source : SkySource.Atmosphere;

    private static bool DrawIntensity(in FieldEdit edit)
    {
        bool sun = KindOf(edit.Project, edit.Entity) == LightKind.Directional;
        float now = MemoryMarshal.Read<float>(edit.Bytes);
        return DrawNumber(in edit, sun ? "%.0f lx" : now < 10f ? "%.2f cd" : "%.0f cd", Math.Max(0.01, Math.Abs(now) * 0.01), 1, 0, double.NaN); // a candle and the sun are both a drag away
    }

    private static bool DrawRange(in FieldEdit edit)
    {
        bool changed = DrawNumber(in edit, "%.1f m", 0.1, 1, 0, double.NaN);
        if (!edit.Mixed && MemoryMarshal.Read<float>(edit.Bytes) <= 0f && Alive(edit.Project, edit.Entity) && edit.Project.World.TryGet(edit.Entity, out Light light) && light.Range <= 0f)
        {
            edit.Ui.Text($"0: as far as it is bright enough to see, {light.Reach():0} m.");
        }

        return changed;
    }

    // One number, times what it is shown as.
    private static bool DrawNumber(in FieldEdit edit, string format, double speed, double times, double min, double max)
    {
        Span<double> shown = [MemoryMarshal.Read<float>(edit.Bytes) * times];
        if (!edit.Ui.Drag(edit.Label, shown, speed, min, max, format, edit.Mixed))
        {
            return false;
        }

        float next = (float)(shown[0] / times);
        MemoryMarshal.Write(edit.Bytes, in next);
        return true;
    }
}
