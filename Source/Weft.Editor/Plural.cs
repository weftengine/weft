using System.Globalization;

namespace Weft.Editor;

/// <summary>Counts in the editor's texts, in the form that goes with the number: "1 file", "2 files".</summary>
public static class Plural
{
    /// <summary>
    /// <paramref name="count"/> and the noun in the form that goes with it, such as <c>1 file</c> or <c>0 files</c>.
    /// </summary>
    /// <param name="count">The number.</param>
    /// <param name="singular">The noun for one, such as <c>file</c>.</param>
    /// <param name="plural">The noun for any other number; <paramref name="singular"/> with an <c>s</c> when null.</param>
    public static string Of(int count, string singular, string? plural = null) =>
        string.Create(CultureInfo.InvariantCulture, $"{count} {(count == 1 ? singular : plural ?? singular + "s")}");

    /// <summary>The noun with the article that goes with its first letter: "a model", "an animation clip".</summary>
    public static string A(string noun) => noun is ['a' or 'e' or 'i' or 'o' or 'A' or 'E' or 'I' or 'O', ..] ? "an " + noun : "a " + noun;
}
