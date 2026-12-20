using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Ecs;
using Weft.Editor.Inspector;
using Weft.Host.Editing;
using Weft.Reflection;
using Weft.Rendering;

namespace Weft.Editor.Editing;

/// <summary>
/// What dropping a material (a <c>.wmat</c> dragged from the Assets panel) on a point of the viewport would do: the entity and the material slot of the mesh under the pointer, or the whole model when Shift is
/// held, or why it cannot be done. <see cref="Hint"/> says it in a line for the person who is dragging.
/// </summary>
/// <param name="Entity">The entity under the pointer; none when the pointer is over nothing.</param>
/// <param name="Slot">The material slot of the mesh under the pointer; -1 when the drop is for every slot, or refused.</param>
/// <param name="Whole">The drop is for every material of the model (<see cref="ModelRenderer.Material"/>), not for one slot.</param>
/// <param name="Part">The mesh under the pointer (null when there is none); the viewport outlines its box.</param>
/// <param name="Hint">The first line of what the drop does (<c>Floor &gt; Wood</c>), or why it cannot be done.</param>
/// <param name="Detail">A second line that says how to do the other thing (Shift), or null.</param>
/// <param name="Refused">The drop would change nothing.</param>
public readonly record struct MaterialDropPlan(Entity Entity, int Slot, bool Whole, ModelPart? Part, string Hint, string? Detail, bool Refused);

/// <summary>
/// Dropping a material on a mesh of the viewport: finds the mesh under the pointer (<see cref="Picking.PickPart"/>), says what the drop would do (<see cref="Plan"/>) and does it (<see cref="Apply"/>) as one
/// undoable step. The slot of the mesh gets the material in the entity's <see cref="MaterialSlots"/> (added when it has none), or with Shift the whole model gets it in <see cref="ModelRenderer.Material"/>.
/// Like any edit of a component of a prefab instance, it is an override of the instance.
/// </summary>
public static class MaterialDrop
{
    /// <summary>The kind of file that is a material.</summary>
    private const string MaterialType = "material";

    /// <summary>True when <paramref name="path"/> is a material file: what a drag of an asset has to be for this to apply.</summary>
    public static bool IsMaterial(string path) => AssetFormats.Find(path) is { AssetType: MaterialType };

    /// <summary>
    /// What a drop would do for what the pointer is over. <paramref name="hit"/> is what <see cref="Picking.PickPart"/> found (null: nothing), <paramref name="whole"/> says that the whole model is meant (Shift).
    /// </summary>
    public static MaterialDropPlan Plan(EditorProject project, PartHit? hit, bool whole)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (hit is not { } found)
        {
            return Refuse(default, "Drop the material on a model.");
        }

        World world = project.World;
        string name = world.GetName(found.Entity) is { Length: > 0 } named ? named : "Entity";
        if (found.Part is not { } part || !world.TryGet(found.Entity, out ModelRenderer renderer))
        {
            return Refuse(found.Entity, $"{name} has no model to put a material on.");
        }

        if (whole)
        {
            return new MaterialDropPlan(found.Entity, -1, true, part, $"{name} > all materials", "Without Shift: only this material", false);
        }

        IReadOnlyList<string> names = project.Session.Models.MaterialNamesOf(renderer.Model) ?? [];
        string slot = part.Slot < names.Count ? MaterialSlotRows.LabelOf(names, part.Slot) : "Slot " + part.Slot.ToString(CultureInfo.InvariantCulture);
        if (part.Slot >= MaterialSlots.Capacity)
        {
            return new MaterialDropPlan(found.Entity, -1, false, part, $"{name} > {slot}: only the first {MaterialSlots.Capacity.ToString(CultureInfo.InvariantCulture)} materials of a model can be replaced one by one.", "Shift: all materials", true);
        }

        return new MaterialDropPlan(found.Entity, part.Slot, false, part, $"{name} > {slot}", "Shift: all materials", false);
    }

    private static MaterialDropPlan Refuse(Entity entity, string why) => new(entity, -1, false, null, why, null, true);

    /// <summary>
    /// Does what <paramref name="plan"/> says with the material file <paramref name="path"/>, as one step of the history, and selects the entity. False, with <paramref name="error"/> saying why, when nothing
    /// was done: the plan is refused, the file is not a material or does not load. A drop that changes nothing (the material is already there) is true.
    /// </summary>
    public static bool Apply(EditorProject project, in MaterialDropPlan plan, string path, out string? error)
    {
        ArgumentNullException.ThrowIfNull(project);
        error = null;
        if (plan.Refused)
        {
            error = plan.Hint;
            return false;
        }

        World world = project.World;
        if (!world.IsAlive(plan.Entity) || !world.Has<ModelRenderer>(plan.Entity))
        {
            error = "The model is gone.";
            return false;
        }

        if (!IsMaterial(path))
        {
            error = $"{VfsPath.FileName(path)} is not a material.";
            return false;
        }

        uint handle = world.AssetHandleOf(MaterialType, project.Catalog.RefOf(path));
        if (handle == 0)
        {
            error = $"{path} could not be used as a material: it is not there or does not load (the console says why).";
            return false;
        }

        string name = world.GetName(plan.Entity) ?? "entity";
        string material = Path.GetFileNameWithoutExtension(path);
        var editor = new InspectorEditor(project);
        byte[] value = BitConverter.GetBytes(handle);
        Entity[] target = [plan.Entity];
        if (plan.Whole)
        {
            Entity id = world.Component<ModelRenderer>();
            ComponentInfo info = world.GetComponentInfo(id)!;
            editor.WriteField(target, id, info, info.FindField(nameof(ModelRenderer.Material))!, value, $"Set {material} on all of {name}");
        }
        else
        {
            Entity id = world.Component<MaterialSlots>();
            ComponentInfo info = world.GetComponentInfo(id)!;
            FieldDef field = info.FindField("Slot" + plan.Slot.ToString(CultureInfo.InvariantCulture))!;
            string step = $"Set {material} on {name}";
            if (world.Has(plan.Entity, id))
            {
                editor.WriteField(target, id, info, field, value, step);
            }
            else
            {
                // The component starts from its defaults with the slot set, in the same step as the edit: one undo takes both back.
                byte[] initial = (byte[])(ComponentDefaults.ValueFor(info) ?? new byte[info.Size]).Clone();
                value.CopyTo(initial, field.Offset);
                project.History.Execute(new CompositeCommand(step, [new AddComponentCommand(project.WorldRef, plan.Entity, id, initial)]));
            }
        }

        project.History.Seal();

        // The Inspector follows the selection that changed last, and the drag selected the material file in the Assets panel: an entity that was selected already is cleared and selected again, so that
        // the Inspector shows its components (the slot that was just set) and not the file.
        if (project.Selected.Count == 1 && project.Selection == plan.Entity)
        {
            project.Selected.Clear();
        }

        project.Selection = plan.Entity;
        return true;
    }
}
