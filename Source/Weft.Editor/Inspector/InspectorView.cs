using System;
using System.Collections.Generic;
using System.Linq;
using Weft.Ecs;
using Weft.Reflection;

namespace Weft.Editor.Inspector;

/// <summary>
/// Draws the fields of one component through an <see cref="IInspectorUi"/>: fields grouped under their category (in the order the categories first appear), hidden ones left out, read-only ones greyed,
/// each drawn by the drawer the <see cref="DrawerTable"/> picks, a tooltip from the field's doc, and a right-click <i>Reset to default</i>. What a drawer changed is written to every selected entity
/// by <see cref="InspectorEditor"/>, as one undo step per gesture: the history is sealed when the widget was let go of (or changed without being held, a checkbox or a pick).
/// </summary>
public sealed class InspectorView(EditorProject project, DrawerTable? drawers = null)
{
    private readonly InspectorEditor _editor = new(project);
    private readonly DrawerTable _drawers = drawers ?? InspectorDrawers.Shared;

    /// <summary>
    /// Draws <paramref name="info"/> of <paramref name="active"/>, editing it on all of <paramref name="targets"/>. With <paramref name="locked"/> (the game is playing) everything is greyed and
    /// nothing is written. When <paramref name="prefab"/> is given, overridden fields are highlighted and their context menu offers revert/apply actions.
    /// </summary>
    public void DrawComponent(
        IInspectorUi ui,
        IReadOnlyList<Entity> targets,
        Entity active,
        Entity component,
        ComponentInfo info,
        bool locked,
        PrefabEntityInfo? prefab = null,
        Action<PrefabOverride>? onRevertField = null,
        Action<PrefabOverride>? onApplyField = null)
    {
        if (_drawers.FindComponent(info.Name) is { } whole)
        {
            DrawWhole(ui, targets, active, component, info, locked, whole);
            return;
        }

        // A heading over all the fields there are would only say the name of the component again.
        bool grouped = info.Fields.Where(f => f.Meta?.Hidden != true).Select(f => f.Meta?.Category).Distinct().Skip(1).Any();
        string? category = null;
        foreach (FieldDef field in info.Fields.OrderBy(f => CategoryOrder(info, f)))
        {
            InspectorMeta? meta = field.Meta;
            if (meta?.Hidden == true || !_drawers.IsVisible(info, field, project, active))
            {
                continue;
            }

            if (meta?.Category is { } fieldCategory && fieldCategory != category)
            {
                category = fieldCategory;
                if (grouped)
                {
                    ui.Heading(FieldLabels.Humanize(fieldCategory));
                }
            }

            if (!_editor.Read(active, targets, component, info, out byte[] bytes, out bool[] mixed))
            {
                return;
            }

            byte[] original = (byte[])bytes.Clone();
            int index = IndexOf(info, field);
            int size = field.Kind.SizeOf();
            bool editable = !locked && meta?.ReadOnly != true;
            DrawerChoice choice = _drawers.Find(info, field);
            PrefabOverride? fieldOverride = targets.Count == 1 ? prefab?.FieldOverride(info.Name, field.Name) : null;
            bool overridden = fieldOverride is not null;

            ui.PushId(field.Name);
            ui.BeginOverridden(overridden);
            ui.BeginResettable(editable && (mixed[index] || !InspectorEditor.IsDefault(info, field, bytes.AsSpan(field.Offset, size))));
            ui.BeginDisabled(!editable);
            bool changed = choice.Field!(new FieldEdit(info, field, bytes.AsSpan(field.Offset, size), mixed[index], project, ui, FieldLabels.Humanize(field.Name), active));
            bool done = ui.ItemDeactivatedAfterEdit || (changed && !ui.ItemActive);
            ui.EndDisabled();
            bool reset = ui.EndResettable();
            ui.EndOverridden(overridden);
            if (reset)
            {
                _editor.ResetField(targets, component, info, field);
            }

            if (editable)
            {
                if (prefab is not null)
                {
                    if (ui.BeginFieldContextMenu())
                    {
                        if (fieldOverride is not null)
                        {
                            if (ui.ContextMenuOption("Revert to prefab"))
                            {
                                onRevertField?.Invoke(fieldOverride);
                            }

                            if (ui.ContextMenuOption("Apply to prefab", prefab.CanApplyToSource))
                            {
                                onApplyField?.Invoke(fieldOverride);
                            }
                        }

                        if (ui.ContextMenuOption("Reset to default"))
                        {
                            _editor.ResetField(targets, component, info, field);
                        }

                        ui.EndFieldContextMenu();
                    }
                }
                else if (ui.ContextMenuItem("Reset to default"))
                {
                    _editor.ResetField(targets, component, info, field);
                }
            }

            ui.PopId();

            if (changed && editable)
            {
                _editor.WriteChange(targets, component, info, [field], original, bytes, _drawers);
            }

            if (done)
            {
                _editor.Seal();
            }

            if (field.Doc is { } doc)
            {
                ui.Tooltip(doc);
            }
        }
    }

    private void DrawWhole(IInspectorUi ui, IReadOnlyList<Entity> targets, Entity active, Entity component, ComponentInfo info, bool locked, ComponentDrawer drawer)
    {
        if (!_editor.Read(active, targets, component, info, out byte[] bytes, out bool[] mixed))
        {
            return;
        }

        byte[] original = (byte[])bytes.Clone();
        ui.PushId(info.Name);
        ui.BeginDisabled(locked);
        bool changed = drawer(new ComponentEdit(info, bytes, mixed, project, ui));
        bool done = ui.ItemDeactivatedAfterEdit || (changed && !ui.ItemActive);
        ui.EndDisabled();
        ui.PopId();

        if (changed && !locked)
        {
            // Only the fields whose bytes the drawer changed are written, so the other entities keep their own values for the rest.
            List<FieldDef> edited = [.. info.Fields.Where(f => !bytes.AsSpan(f.Offset, f.Kind.SizeOf()).SequenceEqual(original.AsSpan(f.Offset, f.Kind.SizeOf())))];
            if (edited.Count > 0)
            {
                _editor.WriteChange(targets, component, info, edited, original, bytes, _drawers);
            }
        }

        if (done)
        {
            _editor.Seal();
        }
    }

    private static int IndexOf(ComponentInfo info, FieldDef field)
    {
        for (int i = 0; i < info.Fields.Count; i++)
        {
            if (ReferenceEquals(info.Fields[i], field))
            {
                return i;
            }
        }

        return 0;
    }

    private static int CategoryOrder(ComponentInfo info, FieldDef field)
    {
        // The index of the first field that has the same category (uncategorised fields keep their place at the front).
        string? category = field.Meta?.Category;
        if (category is null)
        {
            return -1;
        }

        for (int i = 0; i < info.Fields.Count; i++)
        {
            if (info.Fields[i].Meta?.Category == category)
            {
                return i;
            }
        }

        return 0;
    }
}
