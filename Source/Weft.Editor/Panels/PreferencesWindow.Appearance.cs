using System.Numerics;
using Weft.DevTools;
using Weft.Editor.Themes;
using Weft.Interop;
using Weft.Native.CImGui;

namespace Weft.Editor.Panels;

// The theme and the accent of the editor. Both apply as soon as they change (EditorTheme.Sync, once a frame), so the whole editor is the preview.
public sealed unsafe partial class PreferencesWindow
{
    /// <summary>The accents offered as swatches: the editor's blue first. Any other colour is one click away under Custom.</summary>
    internal static readonly (string Name, uint Rgb)[] AccentSwatches =
    [
        ("Blue", 0x4A90D9),
        ("Violet", 0x8E6CF0),
        ("Teal", 0x1FAFA0),
        ("Green", 0x3DB86A),
        ("Amber", 0xE8A020),
        ("Orange", 0xF0733A),
        ("Rose", 0xE05C8A),
    ];

    private const string CustomPopup = "##accent_custom";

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

        Gui.Tooltip("Dark is a neutral grey, Slate a bluer one. The change applies at once.");

        DrawAccent();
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
            Gui.OpenMenu(CustomPopup);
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
}
