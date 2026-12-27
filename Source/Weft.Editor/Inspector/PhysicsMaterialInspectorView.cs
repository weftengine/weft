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
            if (model.HasPendingEdit && ui.Button("Write it again"))
            {
                model.Commit();
            }
        }

        ui.BeginDisabled(model.ReadOnly);
        ui.Heading("Physics material");

        AssetFileFields.Slot(ui, "Parent", model.Parent, catalog.PickerFor("physicsmaterial"), assets, overridden: false, model.SetParent, () => model.SetParent(default), navigateToAsset);

        AssetFileFields.Float(ui, model, "Friction", "friction", model.Friction, 0.01, 0, PhysicsMaterialAsset.MaxFriction, "%.3f", model.HasParent && model.IsFrictionOverridden, model.SetFriction, model.ResetFriction);
        AssetFileFields.Float(ui, model, "Restitution", "restitution", model.Restitution, 0.01, 0, 1, "%.3f", model.HasParent && model.IsRestitutionOverridden, model.SetRestitution, model.ResetRestitution);
        AssetFileFields.Float(ui, model, "Density (kg/m³)", "density", model.Density, 10, 0.001, PhysicsMaterialAsset.MaxDensity, "%.1f", model.HasParent && model.IsDensityOverridden, model.SetDensity, model.ResetDensity);

        AssetFileFields.Text(ui, model, "Surface", "surface", model.Surface, model.HasParent && model.IsSurfaceOverridden, model.SetSurface, model.ResetSurface);
        ui.EndDisabled();
    }
}
