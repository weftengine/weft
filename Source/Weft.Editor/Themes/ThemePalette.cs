using System;
using System.Collections.Generic;

namespace Weft.Editor.Themes;

/// <summary>
/// The colours of one theme with one accent: every <see cref="ThemeSlot"/> has a value. It is plain data (see <see cref="ThemeColor"/>): <see cref="EditorTheme"/> turns it into Dear ImGui's style and into what the panels draw,
/// and the tests measure its contrast. Made by <see cref="ThemePreset.Build"/>.
/// </summary>
public sealed class ThemePalette
{
    private readonly ThemeColor[] _colors;

    internal ThemePalette(string name, bool isLight, ThemeColor requestedAccent, ThemeColor[] colors)
    {
        Name = name;
        IsLight = isLight;
        RequestedAccent = requestedAccent;
        _colors = colors;
    }

    /// <summary>The name of the preset (<c>Dark</c>, <c>Slate</c> or <c>Light</c>).</summary>
    public string Name { get; }

    /// <summary>True for a theme with dark text on light surfaces.</summary>
    public bool IsLight { get; }

    /// <summary>The accent the person chose. <see cref="Accent"/> is this colour, moved lighter or darker where it would not show up on the theme's surfaces.</summary>
    public ThemeColor RequestedAccent { get; }

    /// <summary>The accent as it is used: selection, active toggles, focused tab overlines.</summary>
    public ThemeColor Accent => this[ThemeSlot.Accent];

    internal ThemeColor this[ThemeSlot slot] => _colors[(int)slot];

    internal static int SlotCount { get; } = Enum.GetValues<ThemeSlot>().Length;

    /// <summary>Every slot with its colour, for the tests that look at the whole palette.</summary>
    internal IEnumerable<(ThemeSlot Slot, ThemeColor Color)> All()
    {
        for (int i = 0; i < _colors.Length; i++)
        {
            yield return ((ThemeSlot)i, _colors[i]);
        }
    }
}
