using System;
using System.Numerics;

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
        Action reset)
    {
        ui.PushId(id);
        ui.BeginOverridden(overridden);
        Span<double> values = [value];
        bool changed = ui.Drag(label, values, speed, min, max, format, mixed: false);
        float number = (float)values[0];
        Gesture(ui, model, changed, () => apply(number));
        ui.EndOverridden(overridden);
        Reset(ui, "reset", overridden, reset);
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
        Action reset)
    {
        ui.PushId(id);
        ui.BeginOverridden(overridden);
        Span<float> rgb = [value.X, value.Y, value.Z];
        bool changed = ui.Color(label, rgb, mixed: false);
        var color = new Vector3(rgb[0], rgb[1], rgb[2]);
        Gesture(ui, model, changed, () => apply(color));
        ui.EndOverridden(overridden);
        Reset(ui, "reset", overridden, reset);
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
        Action reset)
    {
        ui.PushId(id);
        ui.BeginOverridden(overridden);
        bool changed = ui.TextInput(label, ref value, multiline: false);
        string text = value;
        Gesture(ui, model, changed, () => apply(text));
        ui.EndOverridden(overridden);
        Reset(ui, "reset", overridden, reset);
        ui.PopId();
    }

    /// <summary>The context menu entry of a field that overrides its parent's value. <paramref name="id"/> keeps the menu apart from those of the other fields: menus with the same id are one popup, with an entry of each.</summary>
    public static void Reset(IInspectorUi ui, string id, bool overridden, Action reset)
    {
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
