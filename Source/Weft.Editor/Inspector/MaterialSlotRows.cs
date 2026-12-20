using System;
using System.Collections.Generic;
using System.Globalization;
using Weft.Reflection;
using Weft.Rendering;

namespace Weft.Editor.Inspector;

/// <summary>
/// How the inspector draws <see cref="MaterialSlots"/>: not its sixteen numbers, but one material picker for each material slot of the model that the entity's <see cref="ModelRenderer"/> draws,
/// labelled with the slot's name from the model file, an empty one saying which material the model has there (<c>glass (own)</c>). The component's fields are <c>Slot0</c> to <c>Slot15</c>; a field
/// beyond the model's slots is not drawn. A model with no slots (or no model) is said in a line where the first row would be.
/// </summary>
internal static class MaterialSlotRows
{
    private const string Component = nameof(MaterialSlots);

    /// <summary>Registers the visibility and the drawer of every slot field in <paramref name="table"/>.</summary>
    public static void RegisterIn(DrawerTable table)
    {
        for (int i = 0; i < MaterialSlots.Capacity; i++)
        {
            int slot = i;
            string field = "Slot" + slot.ToString(CultureInfo.InvariantCulture);
            table.RegisterVisibility(Component, field, (project, entity) => slot == 0 || slot < Names(project, entity).Count);
            table.RegisterField(Component, field, (in FieldEdit edit) => Draw(in edit, slot));
        }
    }

    /// <summary>The names of the materials of the model the entity draws; empty when it draws none (or the model does not load).</summary>
    private static IReadOnlyList<string> Names(EditorProject project, Entity entity)
    {
        if (entity.Id == 0 || !project.World.IsAlive(entity) || !project.World.TryGet(entity, out ModelRenderer renderer))
        {
            return [];
        }

        return project.Session.Models.MaterialNamesOf(renderer.Model) ?? [];
    }

    /// <summary>The label of slot <paramref name="slot"/>: its name, or <c>2: name</c> (<c>Slot 2</c> for no name) when the name is empty or another slot has it too.</summary>
    internal static string LabelOf(IReadOnlyList<string> names, int slot)
    {
        string name = names[slot];
        if (name.Length == 0)
        {
            return "Slot " + slot.ToString(CultureInfo.InvariantCulture);
        }

        for (int i = 0; i < names.Count; i++)
        {
            if (i != slot && string.Equals(names[i], name, StringComparison.Ordinal))
            {
                return slot.ToString(CultureInfo.InvariantCulture) + ": " + name;
            }
        }

        return name;
    }

    private static bool Draw(in FieldEdit edit, int slot)
    {
        IReadOnlyList<string> names = Names(edit.Project, edit.Entity);
        if (names.Count == 0)
        {
            edit.Ui.Text(edit.Entity.Id != 0 && edit.Project.World.Has<ModelRenderer>(edit.Entity)
                ? "The model has no material slots (or it does not load)."
                : "Needs a Model renderer with a model: its material slots are listed here.");
            return false;
        }

        string label = LabelOf(names, slot);
        var row = new FieldEdit(edit.Component, edit.Field, edit.Bytes, edit.Mixed, edit.Project, edit.Ui, label, edit.Entity, $"{label} (model's own)");
        bool changed = BuiltInDrawers.AssetReference(in row);
        if (slot == MaterialSlots.Capacity - 1 && names.Count > MaterialSlots.Capacity)
        {
            edit.Ui.Text($"The model has {names.Count} material slots; only the first {MaterialSlots.Capacity} can be replaced.");
        }

        return changed;
    }
}
