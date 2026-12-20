using System.Numerics;
using Weft.DevTools;
using Weft.Editor.Themes;
using Weft.Interop;
using Weft.Native.CImGui;

namespace Weft.Editor.Panels;

// The theme and the accent of the editor. Both apply as soon as they change (EditorTheme.Sync, once a frame), so the whole editor is the preview; the small sample at the end shows a few widgets in the colours.
public sealed unsafe partial class PreferencesWindow
{
    /// <summary>The accents offered as swatches: the editor's blue first. Any other colour is one click away under Custom.</summary>
    internal static readonly (string Name, uint Rgb)[] AccentSwatches =
    [
        ("Blue", 0x4C8BF5),
        ("Violet", 0x8E6CF0),
        ("Teal", 0x1FAFA0),
        ("Green", 0x3DB86A),
        ("Amber", 0xE8A020),
        ("Orange", 0xF0733A),
        ("Rose", 0xE05C8A),
    ];

    private const string CustomPopup = "##accent_custom";

    private bool _sampleCheck = true;
    private bool _sampleToggle = true;
    private float _sampleSlider = 0.6f;
    private int _sampleCombo;

    private void DrawAppearance()
    {
        int theme = 0;
        for (int i = 0; i < ThemePreset.All.Count; i++)
        {
            if (ThemePreset.All[i].Name == preferences.Theme)
            {
                theme = i;
            }
        }

        string[] names = [.. System.Linq.Enumerable.Select(ThemePreset.All, t => t.Name)];
        if (Ui.Combo(Gui.Field("Theme"), ref theme, names))
        {
            preferences.Theme = names[theme];
        }

        Gui.Tooltip("Dark is the editor's first look, Slate a cooler dark and Light a light theme. The change applies at once.");

        DrawAccent();
        DrawSample();
    }

    private void DrawAccent()
    {
        _ = Gui.BeginField("Accent");
        ThemeColor chosen = preferences.Accent;
        float side = ImGui.GetFrameHeight();
        bool onSwatch = false;
        for (int i = 0; i < AccentSwatches.Length; i++)
        {
            (string name, uint rgb) = AccentSwatches[i];
            ThemeColor color = ThemeColor.Hex(rgb);
            bool selected = color.ToHex() == chosen.ToHex();
            onSwatch |= selected;
            if (i > 0)
            {
                Gui.SameLine(Gui.Scaled(4f));
            }

            if (Swatch("##accent_" + name, color, side, selected))
            {
                preferences.Accent = color;
            }

            Gui.Tooltip($"{name} ({color.ToHex()})");
        }

        Gui.SameLine(Gui.Scaled(10f));
        if (Swatch("##accent_custom_button", chosen, side, !onSwatch))
        {
            Gui.OpenPopup(CustomPopup);
        }

        Gui.Tooltip("Custom accent: pick any colour.");
        DrawCustomPicker(chosen);

        Gui.SameLine();
        Gui.Disabled(chosen.ToHex() == ThemePreset.DefaultAccent.ToHex(), () =>
        {
            if (Gui.Button("Reset##accent"))
            {
                preferences.ResetAccent();
            }
        });
        Gui.Tooltip("Back to the editor's blue.");

        ThemePalette palette = EditorTheme.Palette;
        if (palette.Accent.ToHex() != chosen.ToHex())
        {
            ImGui.PushStyleColorVec4(ImGuiCol.Text, EditorTheme.TextMutedVec);
            ImGui.PushTextWrapPos(0f);
            Ui.Text($"On the {palette.Name} theme the accent is shown as {palette.Accent.ToHex()} so that it stays visible.");
            ImGui.PopTextWrapPos();
            ImGui.PopStyleColor(1);
        }
    }

    // A square of one colour, outlined while it is the one in use. True when it is clicked.
    private static bool Swatch(string id, ThemeColor color, float side, bool selected)
    {
        bool pressed;
        fixed (byte* label = Utf8.ToZeroTerminated(id))
        {
            pressed = ImGui.ColorButton(label, color.ToImVec4(), ImGuiColorEditFlags.NoAlpha | ImGuiColorEditFlags.NoTooltip, Gui.V(new Vector2(side, side)));
        }

        if (selected)
        {
            ImDrawList* draw = ImGui.GetWindowDrawList();
            Vector2 min = Gui.N(ImGui.GetItemRectMin());
            Vector2 max = Gui.N(ImGui.GetItemRectMax());
            ImGui.ImDrawListAddRect(draw, Gui.V(min - new Vector2(2f)), Gui.V(max + new Vector2(2f)), EditorTheme.Text.ToAbgr(), 3f, 2f, ImDrawFlags.None);
        }

        return pressed;
    }

    private void DrawCustomPicker(ThemeColor chosen)
    {
        if (!Gui.BeginPopup(CustomPopup))
        {
            return;
        }

        float[] rgb = [chosen.R, chosen.G, chosen.B];
        fixed (byte* label = Utf8.ToZeroTerminated("##accent_picker"))
        fixed (float* ptr = rgb)
        {
            ImGuiColorEditFlags flags = ImGuiColorEditFlags.NoAlpha | ImGuiColorEditFlags.Float | ImGuiColorEditFlags.DisplayHex | ImGuiColorEditFlags.DisplayRGB | ImGuiColorEditFlags.PickerHueBar;
            if (ImGui.ColorPicker3(label, ptr, flags))
            {
                preferences.Accent = ThemeColor.Clamped(rgb[0], rgb[1], rgb[2]);
            }
        }

        ImGui.EndPopup();
    }

    // A few real widgets in the colours of the theme and accent: a selected row, a button, a toggle that is on, a checkbox, a slider, a combo, disabled and muted text and the two kinds of message.
    private void DrawSample()
    {
        Gui.SeparatorText("Preview");
        if (!Gui.BeginChild("##theme_sample", new Vector2(0f, Gui.Scaled(112f)), ImGuiChildFlags.Borders, ImGuiWindowFlags.None))
        {
            Gui.EndChild();
            return;
        }

        EditorTheme.PushRow(true);
        _ = Gui.Selectable("A selected row", true);
        EditorTheme.PopRow();
        _ = Gui.Button("Button");
        Gui.SameLine();
        if (_sampleToggle)
        {
            EditorTheme.PushAccentButton();
        }

        if (Gui.Button("Toggle"))
        {
            _sampleToggle = !_sampleToggle;
        }

        if (_sampleToggle)
        {
            EditorTheme.PopAccentButton();
        }

        Gui.SameLine();
        _ = Gui.Checkbox("Checkbox", ref _sampleCheck);
        ImGui.SetNextItemWidth(Gui.Scaled(160f));
        _ = Ui.SliderFloat("##sample_slider", ref _sampleSlider, 0f, 1f);
        Gui.SameLine();
        ImGui.SetNextItemWidth(Gui.Scaled(120f));
        _ = Ui.Combo("##sample_combo", ref _sampleCombo, "First", "Second");
        ImGui.BeginDisabled(true);
        Ui.Text("Disabled text");
        ImGui.EndDisabled();
        Gui.SameLine();
        Ui.TextColored(EditorTheme.TextMutedColor.ToVector4(), "Muted text");
        Gui.SameLine();
        Ui.TextColored(EditorTheme.Error.ToVector4(), "An error");
        Gui.SameLine();
        Ui.TextColored(EditorTheme.Warning.ToVector4(), "A warning");
        Gui.EndChild();
    }
}
