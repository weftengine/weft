using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Weft.Editor.Inspector;

/// <summary>
/// The text the editor shows for a name that comes from code or data: <c>max_speed</c> and <c>MaxSpeed</c> read <c>Max speed</c>. Only what is shown changes: the name that is saved, scripted or searched
/// stays what it is (the real name is in a tooltip where it matters).
/// </summary>
public static class FieldLabels
{
    // What names spell as words and people write in capitals.
    private static readonly HashSet<string> s_abbreviations = new(StringComparer.Ordinal) { "ik", "gi", "gtao", "taa", "ev100", "iso", "gt7", "aces", "pbr", "uv", "hdr", "rgb", "rgba", "uid", "ui", "fov", "lod" };

    /// <summary>
    /// A name as words, first letter in uppercase. A leading underscore is dropped; a text with spaces is already a sentence (only its first letter is raised); <c>snake_case</c>,
    /// <c>PascalCase</c> and <c>camelCase</c> are split into words and lowercased, except acronyms (<c>UVScale</c> gives <c>UV scale</c>) and digits stay with their word (<c>Lod2Bias</c> gives <c>Lod2 bias</c>).
    /// Abbreviations that names spell as words are written as abbreviations: <c>IkGoal</c> gives <c>IK goal</c>, <c>GiVolume</c> gives <c>GI volume</c>, <c>MinEv100</c> gives <c>Min EV100</c>.
    /// A text that does not start with a letter (<c>[3]</c>, <c>(none)</c>) is left alone. Text after a <c>##</c> (an ImGui id) is kept as it is.
    /// </summary>
    /// <param name="name">The name, as the code or the data spells it.</param>
    /// <returns>The name to show.</returns>
    public static string Humanize(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return name;
        }

        int hidden = name.IndexOf("##", StringComparison.Ordinal);
        if (hidden >= 0)
        {
            return Humanize(name[..hidden]) + name[hidden..];
        }

        string trimmed = name.TrimStart('_');
        if (trimmed.Length == 0)
        {
            return name;
        }

        if (!char.IsLetter(trimmed[0]))
        {
            return trimmed;
        }

        if (trimmed.Contains(' ', StringComparison.Ordinal))
        {
            return Raise(trimmed);
        }

        // Split into words: at an underscore, between a lowercase letter and an uppercase one, and before the last capital of an acronym that a lowercase letter follows (UVScale: UV, Scale).
        var words = new List<string>();
        var word = new StringBuilder();
        for (int i = 0; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            if (c == '_')
            {
                Flush(words, word);
                continue;
            }

            if (word.Length > 0 && char.IsUpper(c))
            {
                char before = trimmed[i - 1];
                bool nextLower = i + 1 < trimmed.Length && char.IsLower(trimmed[i + 1]);
                if (char.IsLower(before) || (char.IsUpper(before) && nextLower) || (char.IsDigit(before) && nextLower))
                {
                    Flush(words, word);
                }
            }

            word.Append(c);
        }

        Flush(words, word);

        for (int i = 0; i < words.Count; i++)
        {
            string lower = words[i].ToLowerInvariant();
            words[i] = s_abbreviations.Contains(lower) ? words[i].ToUpperInvariant() : IsAcronym(words[i]) ? words[i] : lower;
        }

        return Raise(string.Join(' ', words));
    }

    /// <summary>The name of a component as words: that it is a component is not said (<c>CameraComponent</c> reads <c>Camera</c>).</summary>
    /// <param name="name">The component's name in the registry.</param>
    /// <returns>The name to show.</returns>
    public static string HumanizeComponent(string name)
    {
        const string suffix = "Component";
        return Humanize(name.Length > suffix.Length && name.EndsWith(suffix, StringComparison.Ordinal) ? name[..^suffix.Length] : name);
    }

    /// <summary>
    /// The name of an enum value as the registry gives it (<paramref name="name"/>: one member, or members joined by <c>|</c> for a combination of flags) as words: <c>CastsShadows|Receives</c> reads <c>Casts shadows, Receives</c>.
    /// </summary>
    /// <param name="name">The name, from <c>EnumInfo.GetName</c> or a member.</param>
    /// <returns>The name to show.</returns>
    public static string HumanizeEnum(string name) => string.IsNullOrEmpty(name) || !name.Contains('|', StringComparison.Ordinal) ? Humanize(name) : string.Join(", ", name.Split('|').Select(Humanize));

    private static void Flush(List<string> words, StringBuilder word)
    {
        if (word.Length > 0)
        {
            words.Add(word.ToString());
            word.Clear();
        }
    }

    // A word with capitals and no lowercase letter (UV, FPS, X): kept as written.
    private static bool IsAcronym(string word)
    {
        bool upper = false;
        foreach (char c in word)
        {
            if (char.IsLower(c))
            {
                return false;
            }

            upper |= char.IsUpper(c);
        }

        return upper;
    }

    private static string Raise(string text) => char.IsLower(text[0]) ? char.ToUpperInvariant(text[0]) + text[1..] : text;
}
