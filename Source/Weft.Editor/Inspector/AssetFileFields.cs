using System;
using System.Numerics;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Core.Assets;
using Weft.Editor.Assets;

namespace Weft.Editor.Inspector;

/// <summary>
/// The fields the inspectors of single asset files (<see cref="MaterialInspectorView"/>, <see cref="PhysicsMaterialInspectorView"/>) draw the same way: a field that is dragged or typed in writes the
/// file when the gesture ends (<see cref="AssetFileModel.Commit"/>), not on every frame of it, and a field that overrides its parent's value says so and offers to reset it.
/// </summary>
internal static class AssetFileFields
{
    /// <summary>A number field. <paramref name="apply"/> changes the model's document (inside <see cref="AssetFileModel.Preview"/>); the file is written when the drag is let go.</summary>
    public static void Float(
        IInspectorUi ui,
        AssetFileModel model,
        string label,
        string id,
        float value,
        double speed,
        double min,
        double max,
        string format,
        bool overridden,
        Action<float> apply,
        Action reset,
        bool? changed = null)
    {
        ui.PushId(id);
        Begin(ui, overridden, changed ?? overridden);
        Span<double> values = [value];
        bool edited = ui.Drag(label, values, speed, min, max, format, mixed: false);
        float number = (float)values[0];
        Gesture(ui, model, edited, () => apply(number));
        End(ui, "reset", overridden, reset);
        ui.PopId();
    }

    /// <summary>A colour field, written when the picker's gesture ends.</summary>
    public static void Color(
        IInspectorUi ui,
        AssetFileModel model,
        string label,
        string id,
        Vector3 value,
        bool overridden,
        Action<Vector3> apply,
        Action reset,
        bool? changed = null)
    {
        ui.PushId(id);
        Begin(ui, overridden, changed ?? overridden);
        Span<float> rgb = [value.X, value.Y, value.Z];
        bool edited = ui.Color(label, rgb, mixed: false);
        var color = new Vector3(rgb[0], rgb[1], rgb[2]);
        Gesture(ui, model, edited, () => apply(color));
        End(ui, "reset", overridden, reset);
        ui.PopId();
    }

    /// <summary>A one-line text field, written when it is left (Enter, or another widget taking the focus).</summary>
    public static void Text(
        IInspectorUi ui,
        AssetFileModel model,
        string label,
        string id,
        string value,
        bool overridden,
        Action<string> apply,
        Action reset,
        bool? changed = null)
    {
        ui.PushId(id);
        Begin(ui, overridden, changed ?? overridden);
        bool edited = ui.TextInput(label, ref value, multiline: false);
        string text = value;
        Gesture(ui, model, edited, () => apply(text));
        End(ui, "reset", overridden, reset);
        ui.PopId();
    }

    /// <summary>A field that holds a reference to another asset: its file's name, a mark when it is missing, a picker and a drop target. <paramref name="setRef"/> takes what is chosen, and <paramref name="resetRef"/> is called when it is cleared.</summary>
    public static void Slot(
        IInspectorUi ui,
        string label,
        AssetRef reference,
        AssetPicker picker,
        AssetDatabase? assets,
        bool overridden,
        Action<AssetRef> setRef,
        Action resetRef,
        Action<string>? navigateToAsset)
    {
        string? resolved = !reference.IsEmpty ? assets?.Resolve(reference) : null;
        bool broken = !reference.IsEmpty && resolved is null;
        string text = reference.IsEmpty
            ? "None"
            : resolved is not null
                ? VfsPath.FileName(resolved)
                : reference.ToString();
        string? detail = resolved is not null ? resolved : (broken ? $"Missing: {reference}" : null);
        var view = new AssetFieldView(text, detail, broken, Mixed: false, CanShow: resolved is not null);

        Begin(ui, overridden, overridden);
        AssetFieldResult result = ui.AssetReference(label, view, picker);
        End(ui, label, overridden, resetRef);

        switch (result.Action)
        {
            case AssetFieldAction.Pick or AssetFieldAction.Drop when result.Path is { } pickedPath:
                AssetRef nextRef = assets?.RefOf(pickedPath) ?? AssetRef.FromPath(pickedPath);
                setRef(nextRef);
                break;
            case AssetFieldAction.Clear:
                resetRef();
                break;
            case AssetFieldAction.Show when resolved is not null:
                navigateToAsset?.Invoke(resolved);
                break;
        }
    }

    /// <summary>Begins a field: with the mark of one that overrides its parent's value, and with an arrow that puts it back when it has been <paramref name="changed"/>.</summary>
    public static void Begin(IInspectorUi ui, bool overridden, bool changed)
    {
        ui.BeginResettable(changed);
        ui.BeginOverridden(overridden);
    }

    /// <summary>
    /// Ends a field: <paramref name="reset"/> is called when its arrow was pressed, or <i>Reset to inherited</i> chosen in the menu of one that overrides its parent's value. <paramref name="id"/> keeps the menu apart from those of the
    /// other fields: menus with the same id are one popup, with an entry of each.
    /// </summary>
    public static void End(IInspectorUi ui, string id, bool overridden, Action reset)
    {
        ui.EndOverridden(overridden);
        if (ui.EndResettable())
        {
            reset();
            return;
        }

        if (!overridden)
        {
            return;
        }

        ui.PushId(id);
        bool chosen = ui.ContextMenuItem("Reset to inherited");
        ui.PopId();
        if (chosen)
        {
            reset();
        }
    }

    // The widget just drawn changed: show it at once (in memory), and write the file when the gesture is over (the widget is let go of, or the change came without a hold, like a typed number).
    private static void Gesture(IInspectorUi ui, AssetFileModel model, bool changed, Action edit)
    {
        if (changed)
        {
            model.Preview(edit);
        }

        if (ui.ItemDeactivatedAfterEdit || (changed && !ui.ItemActive))
        {
            model.Commit();
        }
    }
}
