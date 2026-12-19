using System;
using System.Collections.Generic;

namespace Weft.Editor.Assets;

/// <summary>
/// Lays out a name under a tile: wrapped on as many lines as there is room for, breaking after a space or a punctuation mark of a file name (<c>.</c>, <c>_</c>, <c>-</c>) where there is one and inside a word where there
/// is none, and ending with an ellipsis when it does not fit. Pure code over a measuring function, so it is tested without a window.
/// </summary>
public static class LabelLayout
{
    /// <summary>What replaces the end of a name that does not fit.</summary>
    public const string Ellipsis = "...";

    /// <summary>
    /// The lines of <paramref name="text"/> in a column <paramref name="width"/> wide, at most <paramref name="maxLines"/> of them; the last one ends with <see cref="Ellipsis"/> when text was left out. Every line is as
    /// wide as the column or narrower (a single character wider than the column still gets a line of its own).
    /// </summary>
    /// <param name="text">The name.</param>
    /// <param name="width">The width of the column, in the unit of <paramref name="measure"/>.</param>
    /// <param name="maxLines">How many lines there are room for (at least one).</param>
    /// <param name="measure">The width of a text.</param>
    public static IReadOnlyList<string> Wrap(string text, float width, int maxLines, Func<string, float> measure)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(measure);
        maxLines = Math.Max(1, maxLines);
        var lines = new List<string>();
        string rest = text.Trim();
        while (rest.Length > 0)
        {
            if (measure(rest) <= width)
            {
                lines.Add(rest);
                break;
            }

            if (lines.Count == maxLines - 1)
            {
                lines.Add(Truncate(rest, width, measure));
                break;
            }

            int fit = Fit(rest, width, measure);
            int cut = BreakAt(rest, fit);
            lines.Add(rest[..cut].TrimEnd());
            rest = rest[cut..].TrimStart();
        }

        return lines;
    }

    // The number of characters at the start of the text that fit the width, at least one (and never half of a surrogate pair).
    private static int Fit(string text, float width, Func<string, float> measure)
    {
        int fit = 1;
        while (fit < text.Length && measure(text[..(fit + 1)]) <= width)
        {
            fit++;
        }

        return fit < text.Length && char.IsLowSurrogate(text[fit]) ? Math.Max(1, fit - 1) : fit;
    }

    // Where to cut a text of which the first fit characters fit: at the space the line ends on, or after the last punctuation mark in the later two thirds of the line, or at fit.
    private static int BreakAt(string text, int fit)
    {
        if (fit < text.Length && text[fit] == ' ')
        {
            return fit;
        }

        for (int i = fit; i > fit / 3 && i > 1; i--)
        {
            if (text[i - 1] is ' ' or '.' or '_' or '-' or '/')
            {
                return i;
            }
        }

        return fit;
    }

    private static string Truncate(string text, float width, Func<string, float> measure)
    {
        int keep = text.Length;
        while (keep > 0 && measure(text[..keep].TrimEnd() + Ellipsis) > width)
        {
            keep--;
        }

        if (keep > 0 && keep < text.Length && char.IsHighSurrogate(text[keep - 1]))
        {
            keep--;
        }

        return text[..keep].TrimEnd() + Ellipsis;
    }
}
