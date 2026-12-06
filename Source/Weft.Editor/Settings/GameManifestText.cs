using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Xml;
using Weft.Content.Assets;

namespace Weft.Editor.Settings;

/// <summary>One change to the text of a <c>game.wgam</c>: an attribute of the root or of one of its child elements, set to a value or taken out.</summary>
/// <param name="Element">The child element (<c>Window</c>, <c>EntryScene</c>, <c>Icon</c>), or empty for the root <c>&lt;Game&gt;</c>.</param>
/// <param name="Attribute">The attribute's name.</param>
/// <param name="Value">The new value (not escaped), or null to take the attribute out (for <c>EntryScene</c> and <c>Icon</c>: the whole element).</param>
internal readonly record struct ManifestEdit(string Element, string Attribute, string? Value);

/// <summary>
/// Changes a <c>game.wgam</c> <em>as text</em>, with <see cref="RootTag"/> and <see cref="RootChildren"/>: only the characters of the attributes that change are touched, so the comments, the order of the
/// attributes, the indentation, the quotes, the line endings, the byte order mark and anything this code knows nothing about stay as the person wrote them. Writing the document again from the parsed manifest
/// would lose all of that. What this class produces is always checked by whoever calls it (it parses the result with the manifest's own parser), so a surprise in the text is a refusal, never a damaged file.
/// </summary>
internal static class GameManifestText
{
    /// <summary>
    /// The text with <paramref name="edits"/> made, or null when the text is not a document this code can edit (it does not start with a well-shaped <c>&lt;Game&gt;</c> tag). A root attribute that is not there is added
    /// after the last one; a child element that is not there is added as the last element of the root, on a line of its own indented like the one before it; an attribute that is not on its element is added after the last.
    /// </summary>
    public static string? TryApply(string text, IReadOnlyList<ManifestEdit> edits)
    {
        foreach (ManifestEdit edit in edits.Where(e => e.Element.Length == 0))
        {
            if (!RootTag.TryFind(text, out RootTag.Tag? tag))
            {
                return null;
            }

            if (edit.Value is null)
            {
                text = RootTag.Remove(text, tag, edit.Attribute);
            }
            else
            {
                char quote = tag.Find(edit.Attribute) is { } existing ? text[existing.ValueStart - 1] : '"';
                text = RootTag.Set(text, tag, edit.Attribute, Escape(edit.Value, quote));
            }
        }

        foreach (IGrouping<string, ManifestEdit> group in edits.Where(e => e.Element.Length > 0).GroupBy(e => e.Element))
        {
            if (!ApplyToChild(ref text, group.Key, [.. group]))
            {
                return null;
            }
        }

        return text;
    }

    /// <summary>The value as it goes between quotes: <c>&amp;</c>, <c>&lt;</c> and the quote itself escaped, and a line break or tab kept as a character reference (the reader would turn a raw one into a space).</summary>
    public static string Escape(string value, char quote = '"')
    {
        var text = new StringBuilder(value.Length);
        foreach (char c in value)
        {
            _ = c switch
            {
                '&' => text.Append("&amp;"),
                '<' => text.Append("&lt;"),
                '\n' => text.Append("&#10;"),
                '\r' => text.Append("&#13;"),
                '\t' => text.Append("&#9;"),
                '"' when quote == '"' => text.Append("&quot;"),
                '\'' when quote == '\'' => text.Append("&apos;"),
                _ => text.Append(c),
            };
        }

        return text.ToString();
    }

    /// <summary>The first character of <paramref name="value"/> that XML cannot hold, or null when it holds them all.</summary>
    public static char? FirstInvalidChar(string value)
    {
        for (int i = 0; i < value.Length; i++)
        {
            if (char.IsHighSurrogate(value[i]) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
            {
                i++;
            }
            else if (!XmlConvert.IsXmlChar(value[i]))
            {
                return value[i];
            }
        }

        return null;
    }

    // One element of the root at a time: the file is scanned again after each change, because every offset after the change moved.
    private static bool ApplyToChild(ref string text, string element, List<ManifestEdit> edits)
    {
        if (!RootChildren.TryScan(text, out RootChildren.Layout? layout))
        {
            return false;
        }

        RootChildren.Child? child = layout.Children.FirstOrDefault(c => c.Name == element);
        if (child is null)
        {
            ManifestEdit[] given = [.. edits.Where(e => e.Value is not null)];
            if (given.Length > 0)
            {
                string attributes = string.Concat(given.Select(e => $" {e.Attribute}=\"{Escape(e.Value!)}\""));
                text = RootChildren.Append(text, layout, $"<{element}{attributes}/>");
            }

            return true;
        }

        foreach (ManifestEdit edit in edits)
        {
            if (edit.Value is null)
            {
                text = RootChildren.Remove(text, child);   // a path that is cleared takes its element with it
                return true;
            }

            if (child.Find(edit.Attribute) is { } attribute)
            {
                text = RootChildren.SetValue(text, attribute, Escape(edit.Value, text[attribute.ValueStart - 1]));
            }
            else
            {
                int at = child.Attributes.Count > 0 ? child.Attributes[^1].End : child.Start + 1 + child.Name.Length;
                text = text.Insert(at, $" {edit.Attribute}=\"{Escape(edit.Value)}\"");
            }

            if (!RootChildren.TryScan(text, out layout) || layout.Children.FirstOrDefault(c => c.Name == element) is not { } next)
            {
                return false;
            }

            child = next;
        }

        return true;
    }
}
