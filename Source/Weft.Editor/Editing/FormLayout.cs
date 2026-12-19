using System;

namespace Weft.Editor.Editing;

/// <summary>Where the label and the field of one row of a form go (see <see cref="FormLayout.Columns"/>), in screen coordinates.</summary>
/// <param name="LabelWidth">The room for the label's text: what does not fit is cut with an ellipsis. Zero for a field with no label.</param>
/// <param name="ValueX">Where the field starts.</param>
/// <param name="ValueWidth">The width of the field, to the right edge of the form.</param>
/// <param name="Stacked">The window is too narrow for two columns: the label goes on a line of its own above the field, which takes the row.</param>
public readonly record struct FormColumns(float LabelWidth, float ValueX, float ValueWidth, bool Stacked);

/// <summary>
/// The columns of the editor's forms: the labels on the left, in a column of the same width for every row of a window (so the fields line up), and the fields on the right, stretched to the edge. Pure arithmetic;
/// <see cref="Gui.BeginField"/> measures and draws.
/// </summary>
public static class FormLayout
{
    /// <summary>The label column is this fraction of the width of the form.</summary>
    public const float LabelFraction = 0.4f;

    /// <summary>
    /// Works out the columns of a row. The label column ends at the same place on every row of a window, whatever the indent of the row (a tree node's children start further right and so have less room for the label).
    /// </summary>
    /// <param name="left">The left edge of the form (the window's content, not indented).</param>
    /// <param name="cursor">Where this row starts (indented, or not).</param>
    /// <param name="right">The right edge of the form.</param>
    /// <param name="fontSize">The height of the text, which the narrowest label column and the narrowest field are made from.</param>
    /// <param name="spacing">The room between the label and the field.</param>
    /// <param name="hasLabel">False for a field with no label: it takes the row.</param>
    public static FormColumns Columns(float left, float cursor, float right, float fontSize, float spacing, bool hasLabel)
    {
        float row = Math.Max(1f, right - cursor);
        if (!hasLabel)
        {
            return new FormColumns(0f, cursor, row, false);
        }

        float column = Math.Clamp((right - left) * LabelFraction, fontSize * 7f, fontSize * 13f);
        float valueX = Math.Max(left + column, cursor + (fontSize * 4f));
        float value = right - valueX;
        return value < fontSize * 6f
            ? new FormColumns(row, cursor, row, true)
            : new FormColumns(Math.Max(0f, valueX - cursor - spacing), valueX, value, false);
    }

    /// <summary>
    /// The first width of the folder tree of the asset browser: wide enough for the longest root (<paramref name="widest"/>, with its arrow and icon), at least <paramref name="minimum"/>, and never more than
    /// two fifths of the panel (the person drags the edge for more).
    /// </summary>
    public static float TreeWidth(float widest, float minimum, float panel) => Math.Max(Math.Min(minimum, panel * 0.5f), Math.Min(Math.Max(widest, minimum), panel * 0.4f));
}
