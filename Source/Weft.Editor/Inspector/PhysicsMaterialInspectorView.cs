using System;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.PhysicsMaterials;
using Weft.Core.Assets;
using Weft.Editor.Assets;

namespace Weft.Editor.Inspector;

/// <summary>
/// Draws the <c>.wphy</c> physics material inspector through <see cref="IInspectorUi"/> so tests can drive it without ImGui.
/// </summary>
public static class PhysicsMaterialInspectorView
{
    /// <summary>Draws the physics material editor for <paramref name="model"/>.</summary>
    public static void Draw(
        IInspectorUi ui,
        PhysicsMaterialInspectorModel model,
        AssetCatalog catalog,
        AssetDatabase? assets,
        Action<string>? navigateToAsset = null)
    {
        ArgumentNullException.ThrowIfNull(ui);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(catalog);

        if (model.LoadProblem is { } loadProblem)
        {
            ui.ErrorText(loadProblem);
            if (ui.Button("Reload"))
            {
                model.Reload();
            }

            return;
        }

        if (model.ReadOnly)
        {
            ui.Text("This physics material is read-only (in a package or mod).");
        }

        if (model.SaveProblem is { } saveProblem)
        {
            ui.ErrorText(saveProblem);
        }

        ui.BeginDisabled(model.ReadOnly);
        ui.Heading("Physics material");

        ui.PushId("parent");
        DrawParentSlot(ui, model, catalog.PickerFor("physicsmaterial"), assets, navigateToAsset);
        ui.PopId();

        DrawFloat(ui, model, "Friction", "friction", model.Friction, 0.01, 0, PhysicsMaterialAsset.MaxFriction, "%.3f", model.HasParent && model.IsFrictionOverridden, model.SetFriction, model.ResetFriction);
        DrawFloat(ui, model, "Restitution", "restitution", model.Restitution, 0.01, 0, 1, "%.3f", model.HasParent && model.IsRestitutionOverridden, model.SetRestitution, model.ResetRestitution);
        DrawFloat(ui, model, "Density (kg/m³)", "density", model.Density, 10, 0.001, PhysicsMaterialAsset.MaxDensity, "%.1f", model.HasParent && model.IsDensityOverridden, model.SetDensity, model.ResetDensity);

        bool surfaceOverridden = model.HasParent && model.IsSurfaceOverridden;
        ui.PushId("surface");
        ui.BeginOverridden(surfaceOverridden);
        string surface = model.Surface;
        if (ui.TextInput("Surface", ref surface, multiline: false))
        {
            model.SetSurface(surface);
        }

        ui.EndOverridden(surfaceOverridden);
        if (surfaceOverridden && ui.ContextMenuItem("Reset to inherited"))
        {
            model.ResetSurface();
        }

        ui.PopId();
        ui.EndDisabled();
    }

    private static void DrawFloat(
        IInspectorUi ui,
        PhysicsMaterialInspectorModel model,
        string label,
        string id,
        float value,
        double speed,
        double min,
        double max,
        string format,
        bool overridden,
        Action<float> apply,
        Action reset)
    {
        ui.PushId(id);
        ui.BeginOverridden(overridden);
        Span<double> values = [value];
        if (ui.Drag(label, values, speed, min, max, format, mixed: false))
        {
            apply((float)values[0]);
        }

        ui.EndOverridden(overridden);
        if (overridden && ui.ContextMenuItem("Reset to inherited"))
        {
            reset();
        }

        ui.PopId();
    }

    private static void DrawParentSlot(
        IInspectorUi ui,
        PhysicsMaterialInspectorModel model,
        AssetPicker picker,
        AssetDatabase? assets,
        Action<string>? navigateToAsset)
    {
        AssetRef reference = model.Parent;
        string? resolved = !reference.IsEmpty ? assets?.Resolve(reference) : null;
        bool broken = !reference.IsEmpty && resolved is null;
        string text = reference.IsEmpty
            ? "None"
            : resolved is not null
                ? VfsPath.FileName(resolved)
                : reference.ToString();
        string? detail = resolved is not null ? resolved : (broken ? $"Missing: {reference}" : null);
        var view = new AssetFieldView(text, detail, broken, Mixed: false, CanShow: resolved is not null);

        AssetFieldResult result = ui.AssetReference("Parent", view, picker);
        switch (result.Action)
        {
            case AssetFieldAction.Pick or AssetFieldAction.Drop when result.Path is { } pickedPath:
                AssetRef nextRef = assets?.RefOf(pickedPath) ?? AssetRef.FromPath(pickedPath);
                model.SetParent(nextRef);
                break;
            case AssetFieldAction.Clear:
                model.SetParent(default);
                break;
            case AssetFieldAction.Show when resolved is not null:
                navigateToAsset?.Invoke(resolved);
                break;
        }
    }
}
