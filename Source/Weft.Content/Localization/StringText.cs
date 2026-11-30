using System;
using System.Collections.Generic;
using System.Globalization;

namespace Weft.Content.Localization;

/// <summary>The rules of the text of a string table that are not the schema's: which characters it may hold and what a placeholder is.</summary>
internal static class StringText
{
    /// <summary>Refuses the control characters (a line break and a tab are allowed), the characters XML cannot hold and a surrogate that has no pair: a damaged or hostile document, which a cooked one can be without the XML parser's checks.</summary>
    public static void CheckCharacters(string text, string what)
    {
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                i++;
                continue;
            }

            if (char.IsSurrogate(c) || c is '\uFFFE' or '\uFFFF' || (char.IsControl(c) && c is not ('\n' or '\t')))
            {
                throw new ArgumentException($"{what} has a character that is not allowed in a string (U+{(int)c:X4} at position {i}).");
            }
        }
    }

    /// <summary>
    /// The placeholders of <paramref name="text"/>, each once, in alphabetical order. <c>{name}</c> is one; <c>{{</c> and <c>}}</c> are a brace as text.
    /// </summary>
    /// <exception cref="ArgumentException">A brace is not closed or not opened, or a placeholder has no name or a name that is not one.</exception>
    public static string[] Placeholders(string text, string what)
    {
        List<string>? names = null;
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c == '{')
            {
                if (i + 1 < text.Length && text[i + 1] == '{')
                {
                    i += 2;
                    continue;
                }

                int close = text.IndexOf('}', i + 1);
                int open = text.IndexOf('{', i + 1);
                if (close < 0 || (open >= 0 && open < close))
                {
                    throw new ArgumentException($"{what}: the brace at position {i} is never closed (write {{{{ for a brace that is text).");
                }

                string name = text.Substring(i + 1, close - i - 1);
                if (name.Length == 0)
                {
                    throw new ArgumentException($"{what}: the placeholder at position {i} has no name.");
                }

                if (!IsName(name))
                {
                    throw new ArgumentException($"{what}: '{Shorten(name)}' at position {i + 1} is not a placeholder name (a letter or an underscore, then letters, digits and underscores, at most {StringEntry.MaxPlaceholderLength}).");
                }

                names ??= [];
                if (!names.Contains(name))
                {
                    names.Add(name);
                }

                i = close + 1;
            }
            else if (c == '}')
            {
                if (i + 1 < text.Length && text[i + 1] == '}')
                {
                    i += 2;
                    continue;
                }

                throw new ArgumentException($"{what}: the closing brace at position {i} has no opening brace (write }}}} for a brace that is text).");
            }
            else
            {
                i++;
            }
        }

        if (names is null)
        {
            return [];
        }

        names.Sort(StringComparer.Ordinal);
        return [.. names];
    }

    private static bool IsName(string name)
    {
        if (name.Length > StringEntry.MaxPlaceholderLength || !IsLetterOrUnderscore(name[0]))
        {
            return false;
        }

        foreach (char c in name)
        {
            if (!IsLetterOrUnderscore(c) && c is not (>= '0' and <= '9'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsLetterOrUnderscore(char c) => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or '_';

    /// <summary>The start of a text a message quotes, so that a hostile one does not make a message of a megabyte.</summary>
    public static string Shorten(string text) => text.Length <= 40 ? Escape(text) : Escape(text[..40]) + "...";

    private static string Escape(string text)
    {
        var builder = new System.Text.StringBuilder(text.Length);
        foreach (char c in text)
        {
            if (char.IsControl(c))
            {
                builder.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:X4}");
            }
            else
            {
                builder.Append(c);
            }
        }

        return builder.ToString();
    }
}
