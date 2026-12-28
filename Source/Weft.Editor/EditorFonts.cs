using Weft.DevTools;
using Weft.Native.CImGui;
using Weft.UI;

namespace Weft.Editor;

/// <summary>
/// The editor's typography: Inter Regular (default) and Inter Bold (section headers, entity titles, active emphasis, start screen headings).
/// Safe to call in headless tests where no fonts were loaded: pushing a null font is a no-op.
/// </summary>
public static unsafe class EditorFonts
{
    private static ImFont* s_bold;
    private static float s_baseSize = EditorApp.FontSize;

    /// <summary>Loads Inter Regular and Bold into <paramref name="host"/> at <paramref name="baseSize"/> points.</summary>
    public static void Load(ImGuiHost host, float baseSize)
    {
        s_baseSize = baseSize;
        host.UseFont(UiSystem.DefaultFontData(), baseSize);
        s_bold = host.AddFont(UiSystem.DefaultBoldFontData(), baseSize);
    }

    /// <summary>Clears cached font pointers when the ImGui context is destroyed.</summary>
    public static void Clear()
    {
        s_bold = null;
    }

    /// <summary>Pushes Inter Bold at the normal UI size (or <paramref name="size"/> points if positive). Returns true when a font was pushed and <see cref="Pop"/> must be called.</summary>
    public static bool PushBold(float size = 0f)
    {
        if (s_bold is null)
        {
            return false;
        }

        ImGui.PushFont(s_bold, size > 0f ? size : s_baseSize);
        return true;
    }

    /// <summary>Pushes Inter Bold at a larger heading size (default 22 pt).</summary>
    public static bool PushHeading(float size = 22f) => PushBold(size);

    /// <summary>Pops a font pushed by <see cref="PushBold"/> or <see cref="PushHeading"/>.</summary>
    public static void Pop(bool pushed)
    {
        if (pushed)
        {
            ImGui.PopFont();
        }
    }
}
