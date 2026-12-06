using System;
using System.Numerics;
using Weft.Interop;
using Weft.Native.CImGui;

namespace Weft.Editor.Icons;

/// <summary>
/// The ImGui calls that draw <see cref="EditorIcons"/> in buttons, menu items, tree nodes and rows. ImGui has no icons in widgets, so each of these makes room for the picture with spaces at the start of the label and
/// draws the picture over them (the widget keeps its own hit area, highlight and shortcut text). When there is no picture (no icons, no GPU) the widget is the plain one, with its text only. The size of a picture is
/// the height of a line of text (<see cref="TextPoints"/>), in points; the picture is the one for that many pixels on the display (<see cref="Density"/>), so it is sharp on a high-density screen.
/// </summary>
public static unsafe class IconUi
{
    /// <summary>The height of an icon next to text: the font's size in points.</summary>
    public static float TextPoints => ImGui.GetFontSize();

    /// <summary>The display's pixels to the point (1 when the window is not high-density).</summary>
    public static float Density
    {
        get
        {
            float scale = ImGui.GetIONil()->DisplayFramebufferScale.X;
            return scale > 0f ? scale : 1f;
        }
    }

    /// <summary>The picture of <paramref name="id"/> for an icon <paramref name="points"/> points high, or <see cref="IconPicture.None"/> when there are no icons or the picture is not there.</summary>
    public static IconPicture Pick(EditorIcons? icons, IconId id, float points) => icons is null ? IconPicture.None : icons.Get(id, points, Density);

    /// <summary>
    /// Draws <paramref name="picture"/> in a square of <paramref name="points"/> points at <paramref name="min"/>, in <paramref name="draw"/>. An interface icon is white and is tinted with <paramref name="tint"/>
    /// (the text color, say); a file-type icon is drawn as it is (<c>0xFFFFFFFF</c>). Nothing is drawn for a picture that is not available.
    /// </summary>
    /// <param name="draw">The draw list of the window being drawn.</param>
    /// <param name="picture">The picture.</param>
    /// <param name="min">The top left corner on the screen, in points.</param>
    /// <param name="points">The side of the square in points.</param>
    /// <param name="tint">The color the picture is multiplied by (0xAABBGGRR).</param>
    public static void Draw(ImDrawList* draw, IconPicture picture, Vector2 min, float points, uint tint)
    {
        if (!picture.IsAvailable)
        {
            return;
        }

        ImGui.ImDrawListAddImage(draw, new ImTextureRef { TexID = picture.Texture }, Gui.V(min), Gui.V(min + new Vector2(points, points)), new ImVec2 { X = 0, Y = 0 }, new ImVec2 { X = 1, Y = 1 }, tint);
    }

    /// <summary>The color of the text of the widgets (for an interface icon), with the style's alpha.</summary>
    public static uint TextTint => ImGui.GetColorU32Col(ImGuiCol.Text, 1f);

    /// <summary>White with the style's alpha: the tint of a file-type icon.</summary>
    public static uint WhiteTint => ImGui.GetColorU32U32(0xFFFFFFFF, 1f);

    /// <summary>
    /// Spaces that are about as wide as an icon of <paramref name="points"/> points and a small gap: put at the start of a label, they leave room for the picture.
    /// </summary>
    public static string Gap(float points)
    {
        float space = Math.Max(1f, TextWidth(" "));
        return new string(' ', Math.Max(1, (int)Math.Ceiling((points + 4f) / space)));
    }

    /// <summary>The width of <paramref name="text"/> in the current font, in points.</summary>
    public static float TextWidth(string text)
    {
        fixed (byte* bytes = Utf8.ToZeroTerminated(text))
        {
            return ImGui.CalcTextSize(bytes, null, false, -1f).X;
        }
    }

    /// <summary>A small button with an icon before its label. True when it was pressed.</summary>
    /// <param name="icons">The icons; null for the plain text button.</param>
    /// <param name="icon">The icon.</param>
    /// <param name="label">The text of the button (it may end with <c>##id</c>).</param>
    public static bool SmallButton(EditorIcons? icons, IconId icon, string label)
    {
        float points = TextPoints;
        IconPicture picture = Pick(icons, icon, points);
        if (!picture.IsAvailable)
        {
            return Gui.SmallButton(label);
        }

        bool pressed = Gui.SmallButton(Gap(points) + label);
        Vector2 min = Gui.N(ImGui.GetItemRectMin());
        float height = ImGui.GetItemRectSize().Y;
        Draw(ImGui.GetWindowDrawList(), picture, new Vector2(min.X + ImGui.GetStyle()->FramePadding.X, min.Y + ((height - points) * 0.5f)), points, TextTint);
        return pressed;
    }

    /// <summary>A menu item with an icon at its left (an interface icon, or a file-type one: it is drawn as it is when <paramref name="colored"/>). True when it was chosen.</summary>
    public static bool MenuItem(EditorIcons? icons, IconId icon, string label, string? shortcut = null, bool enabled = true, bool colored = false)
    {
        float points = TextPoints;
        IconPicture picture = Pick(icons, icon, points);
        if (!picture.IsAvailable)
        {
            return Gui.MenuItem(label, shortcut, false, enabled);
        }

        Vector2 at = Gui.CursorScreen;
        bool pressed = Gui.MenuItem(Gap(points) + label, shortcut, false, enabled);
        float alpha = enabled ? 1f : ImGui.GetStyle()->DisabledAlpha;
        uint tint = ImGui.GetColorU32U32(colored ? 0xFFFFFFFF : TextTint, alpha);
        Draw(ImGui.GetWindowDrawList(), picture, at, points, tint);
        return pressed;
    }

    /// <summary>A tree node with a file-type icon before its label. Like <see cref="Gui.TreeNode"/>: call <c>TreePop</c> when it returns true (and the node pushes).</summary>
    public static bool TreeNode(EditorIcons? icons, IconId icon, string label, ImGuiTreeNodeFlags flags)
    {
        float points = TextPoints;
        IconPicture picture = Pick(icons, icon, points);
        if (!picture.IsAvailable)
        {
            return Gui.TreeNode(label, flags);
        }

        bool open = Gui.TreeNode(Gap(points) + label, flags);
        Vector2 min = Gui.N(ImGui.GetItemRectMin());
        float height = ImGui.GetItemRectSize().Y;
        Draw(ImGui.GetWindowDrawList(), picture, new Vector2(min.X + ImGui.GetTreeNodeToLabelSpacing(), min.Y + ((height - points) * 0.5f)), points, WhiteTint);
        return open;
    }

    /// <summary>
    /// A selectable row with a file-type icon before its text: <paramref name="indent"/> (spaces for a nested row) comes first, then the icon, then <paramref name="label"/>. True when it was clicked.
    /// </summary>
    public static bool Selectable(EditorIcons? icons, IconId icon, string indent, string label, bool selected, ImGuiSelectableFlags flags)
    {
        float points = TextPoints;
        IconPicture picture = Pick(icons, icon, points);
        if (!picture.IsAvailable)
        {
            return Gui.Selectable(indent + label, selected, flags);
        }

        Vector2 at = Gui.CursorScreen;
        bool pressed = Gui.Selectable(indent + Gap(points) + label, selected, flags);
        Draw(ImGui.GetWindowDrawList(), picture, new Vector2(at.X + TextWidth(indent), at.Y + ((ImGui.GetTextLineHeight() - points) * 0.5f)), points, WhiteTint);
        return pressed;
    }
}
