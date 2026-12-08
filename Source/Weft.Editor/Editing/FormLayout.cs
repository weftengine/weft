using System;

namespace Weft.Editor.Editing;

/// <summary>Where the field of a form goes (see <see cref="FormLayout.Place"/>).</summary>
/// <param name="Width">The width of the field in points.</param>
/// <param name="LabelAbove">The label does not fit beside the field: it goes on a line of its own above it.</param>
public readonly record struct FieldPlacement(float Width, bool LabelAbove);

/// <summary>
/// How wide the fields of the editor's forms are, so that their labels (which ImGui puts at the right of a field) can be read at any width of a window. Pure arithmetic; <see cref="Gui.FieldLabel"/> measures and draws.
/// </summary>
public static class FormLayout
{
    /// <summary>
    /// A field is as wide as <paramref name="preferred"/> when its label still fits beside it, narrower when that makes the label fit, and takes the whole row (the label above it) when even a field of
    /// <paramref name="minimum"/> would push the label off the window.
    /// </summary>
    /// <param name="available">The width of the row.</param>
    /// <param name="preferred">The width ImGui would give the field.</param>
    /// <param name="labelWidth">The width of the label's text (0 for a field with no label).</param>
    /// <param name="spacing">The room between the field and its label.</param>
    /// <param name="minimum">The narrowest field that is still of use.</param>
    public static FieldPlacement Place(float available, float preferred, float labelWidth, float spacing, float minimum)
    {
        float room = available - (labelWidth > 0f ? labelWidth + spacing : 0f);
        return room >= minimum
            ? new FieldPlacement(Math.Max(minimum, Math.Min(preferred, room)), false)
            : new FieldPlacement(Math.Max(1f, available), labelWidth > 0f);
    }

    /// <summary>
    /// The first width of the folder tree of the asset browser: wide enough for the longest root (<paramref name="widest"/>, with its arrow and icon), at least <paramref name="minimum"/>, and never more than
    /// two fifths of the panel (the person drags the edge for more).
    /// </summary>
    public static float TreeWidth(float widest, float minimum, float panel) => Math.Max(Math.Min(minimum, panel * 0.5f), Math.Min(Math.Max(widest, minimum), panel * 0.4f));
}
