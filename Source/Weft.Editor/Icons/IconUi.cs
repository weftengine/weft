using System;
using System.Numerics;
using Weft.Interop;
using Weft.Native.CImGui;

namespace Weft.Editor.Icons;

/// <summary>
/// The ImGui calls that draw <see cref="EditorIcons"/> in buttons, menu items, tabs, tree nodes and rows. ImGui has no icons in widgets, so each of these makes room for the picture with spaces at the start of the label and
/// draws the picture over them (the widget keeps its own hit area, highlight and shortcut text). When there is no picture (no icons, no GPU) the widget is the plain one, with its text only. The size of a picture is
/// the height of a line of text (<see cref="TextPoints"/>), in points; the picture is the one for that many pixels on the display (<see cref="Density"/>), so it is sharp on a high-density screen.
/// <para>
/// A widget's ImGui ID is made from its whole label, after <c>###</c> (<see cref="Compose"/>), so it is the same with and without a picture: a picture that becomes available while a widget is held does not change which widget it is.
/// </para>
/// </summary>
public static unsafe class IconUi
{
    /// <summary>The room between a picture and the text after it, in points.</summary>
    private const float Space = 4f;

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

        // The corner is put on a whole pixel of the display, so a picture of the right size is not smeared over two.
        float density = Density;
        min = new Vector2(MathF.Round(min.X * density), MathF.Round(min.Y * density)) / density;
        ImGui.ImDrawListAddImage(draw, new ImTextureRef { TexID = picture.Texture }, Gui.V(min), Gui.V(min + new Vector2(points, points)), new ImVec2 { X = 0, Y = 0 }, new ImVec2 { X = 1, Y = 1 }, tint);
    }

    /// <summary>The color of the text of the widgets (for an interface icon), with the style's alpha.</summary>
    public static uint TextTint => ImGui.GetColorU32Col(ImGuiCol.Text, 1f);

    /// <summary>White with the style's alpha: the tint of a file-type icon.</summary>
    public static uint WhiteTint => ImGui.GetColorU32U32(0xFFFFFFFF, 1f);

    /// <summary>The tint <paramref name="id"/> is drawn with: the text color for an interface icon (it is white), none for a file-type icon (it has its own colors).</summary>
    public static uint TintOf(IconId id) => IconCatalog.Entry(id).Set == IconSet.Interface ? TextTint : WhiteTint;

    /// <summary>
    /// Spaces that are about as wide as an icon of <paramref name="points"/> points and a small gap: put at the start of a label, they leave room for the picture.
    /// </summary>
    public static string Gap(float points)
    {
        // The width of one space is measured over many: the measure of a text is rounded up to whole points, which for one narrow space would be a large error.
        return new string(' ', Spaces(points, TextWidth("                                ") / 32f));
    }

    /// <summary>How many spaces of <paramref name="spaceWidth"/> points make room for an icon of <paramref name="points"/> points and the gap after it; at least one.</summary>
    internal static int Spaces(float points, float spaceWidth) => Math.Max(1, (int)Math.Ceiling((points + Space) / Math.Max(1f, spaceWidth)));

    /// <summary>The part of an ImGui label that is shown: what comes before <c>##</c>.</summary>
    internal static string Visible(string label)
    {
        int hidden = label.IndexOf("##", StringComparison.Ordinal);
        return hidden < 0 ? label : label[..hidden];
    }

    /// <summary>
    /// The label to give ImGui: <paramref name="lead"/> (the room for a picture, or nothing), the visible text of <paramref name="label"/>, and an ID made from <paramref name="label"/> alone, whatever the lead.
    /// </summary>
    internal static string Compose(string lead, string label) => lead + Visible(label) + "###" + label;

    /// <summary>What an icon-only button says: its name, with its shortcut when it has one.</summary>
    internal static string Describe(string name, string? shortcut) => string.IsNullOrEmpty(shortcut) ? name : $"{name} ({shortcut})";

    /// <summary>The width of <paramref name="text"/> in the current font, in points.</summary>
    public static float TextWidth(string text)
    {
        fixed (byte* bytes = Utf8.ToZeroTerminated(text))
        {
            return ImGui.CalcTextSize(bytes, null, false, -1f).X;
        }
    }

    /// <summary>A button with an icon before its label (<paramref name="size"/> as for <see cref="Gui.Button"/>: zero is as big as its content). True when it was pressed.</summary>
    /// <param name="icons">The icons; null for the plain text button.</param>
    /// <param name="icon">The icon.</param>
    /// <param name="label">The text of the button (it may end with <c>##id</c>).</param>
    /// <param name="size">The size of the button.</param>
    public static bool Button(EditorIcons? icons, IconId icon, string label, Vector2 size = default)
    {
        float points = TextPoints;
        IconPicture picture = Pick(icons, icon, points);
        if (!picture.IsAvailable)
        {
            return Gui.Button(Compose("", label), size);
        }

        string gap = Gap(points);
        bool pressed = Gui.Button(Compose(gap, label), size);
        DrawInButton(picture, icon, points, gap + Visible(label));
        return pressed;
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
            return Gui.SmallButton(Compose("", label));
        }

        string gap = Gap(points);
        bool pressed = Gui.SmallButton(Compose(gap, label));
        DrawInButton(picture, icon, points, gap + Visible(label));
        return pressed;
    }

    /// <summary>The width of a button with an icon before <paramref name="label"/> (for a layout that leaves room for it).</summary>
    public static float ButtonWidth(EditorIcons? icons, IconId icon, string label)
    {
        float points = TextPoints;
        string lead = Pick(icons, icon, points).IsAvailable ? Gap(points) : "";
        return TextWidth(lead + Visible(label)) + (ImGui.GetStyle()->FramePadding.X * 2f);
    }

    // The button centres its text (the room for the picture is part of it): the picture goes where that text starts.
    private static void DrawInButton(IconPicture picture, IconId icon, float points, string text)
    {
        Vector2 min = Gui.N(ImGui.GetItemRectMin());
        Vector2 size = Gui.N(ImGui.GetItemRectSize());
        ImGuiStyle* style = ImGui.GetStyle();
        float x = Math.Max(style->FramePadding.X, (size.X - TextWidth(text)) * style->ButtonTextAlign.X);
        Draw(ImGui.GetWindowDrawList(), picture, new Vector2(min.X + x, min.Y + ((size.Y - points) * 0.5f)), points, TintOf(icon));
    }

    /// <summary>
    /// A button that shows its icon only, with a tooltip that names it and its shortcut. With no picture it is a text button that says the same. True when it was pressed.
    /// </summary>
    /// <param name="icons">The icons; null for the text button.</param>
    /// <param name="icon">The icon.</param>
    /// <param name="id">The ImGui ID of the button, which stays when its icon and its name change (Play becomes Stop).</param>
    /// <param name="name">What the button does.</param>
    /// <param name="shortcut">Its keys, or null.</param>
    /// <param name="small">As high as a line of text (a menu bar), not as a field.</param>
    public static bool IconButton(EditorIcons? icons, IconId icon, string id, string name, string? shortcut = null, bool small = false)
    {
        float points = TextPoints;
        IconPicture picture = Pick(icons, icon, points);
        string said = Describe(name, shortcut);
        if (!picture.IsAvailable)
        {
            return small ? Gui.SmallButton(said + "###" + id) : Gui.Button(said + "###" + id);
        }

        // A small one is a small button (which sits on the line's text baseline) as wide as the room for its picture; the other is as high as a field, and a bit wider than that.
        float frame = ImGui.GetFrameHeight();
        bool pressed = small ? Gui.SmallButton(Gap(points) + "###" + id) : Gui.Button("###" + id, new Vector2(frame + 6f, frame));
        Vector2 min = Gui.N(ImGui.GetItemRectMin());
        Vector2 size = Gui.N(ImGui.GetItemRectSize());
        Draw(ImGui.GetWindowDrawList(), picture, min + ((size - new Vector2(points, points)) * 0.5f), points, TintOf(icon));
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.DelayShort | ImGuiHoveredFlags.AllowWhenDisabled) && ImGui.BeginTooltip())
        {
            Weft.DevTools.Ui.Text(said);
            ImGui.EndTooltip();
        }

        return pressed;
    }

    /// <summary>A menu item with an icon at its left. True when it was chosen.</summary>
    public static bool MenuItem(EditorIcons? icons, IconId icon, string label, string? shortcut = null, bool enabled = true, bool selected = false)
    {
        float points = TextPoints;
        IconPicture picture = Pick(icons, icon, points);
        if (!picture.IsAvailable)
        {
            return Gui.MenuItem(Compose("", label), shortcut, selected, enabled);
        }

        Vector2 at = Gui.CursorScreen;
        bool pressed = Gui.MenuItem(Compose(Gap(points), label), shortcut, selected, enabled);
        uint tint = enabled ? TintOf(icon) : ImGui.GetColorU32U32(TintOf(icon), ImGui.GetStyle()->DisabledAlpha);
        Draw(ImGui.GetWindowDrawList(), picture, at, points, tint);
        return pressed;
    }

    /// <summary>A submenu with an icon at its left. Like <see cref="Gui.BeginMenu"/>: call <see cref="Gui.EndMenu"/> when it returns true.</summary>
    public static bool BeginMenu(EditorIcons? icons, IconId icon, string label, bool enabled = true)
    {
        float points = TextPoints;
        IconPicture picture = Pick(icons, icon, points);
        if (!picture.IsAvailable)
        {
            return Gui.BeginMenu(Compose("", label), enabled);
        }

        Vector2 at = Gui.CursorScreen;
        ImDrawList* draw = ImGui.GetWindowDrawList(); // the menu that holds the entry: after BeginMenu the current window is the submenu
        uint tint = enabled ? TintOf(icon) : ImGui.GetColorU32U32(TintOf(icon), ImGui.GetStyle()->DisabledAlpha);
        bool open = Gui.BeginMenu(Compose(Gap(points), label), enabled);
        Draw(draw, picture, at, points, tint);
        return open;
    }

    /// <summary>A tab with an icon before its label. Like <c>ImGui.BeginTabItem</c>: call <c>EndTabItem</c> when it returns true.</summary>
    public static bool TabItem(EditorIcons? icons, IconId icon, string label)
    {
        float points = TextPoints;
        IconPicture picture = Pick(icons, icon, points);
        bool open;
        fixed (byte* text = Utf8.ToZeroTerminated(Compose(picture.IsAvailable ? Gap(points) : "", label)))
        {
            open = ImGui.BeginTabItem(text, null, ImGuiTabItemFlags.None);
        }

        if (picture.IsAvailable)
        {
            Vector2 min = Gui.N(ImGui.GetItemRectMin());
            float height = ImGui.GetItemRectSize().Y;
            Draw(ImGui.GetWindowDrawList(), picture, new Vector2(min.X + ImGui.GetStyle()->FramePadding.X, min.Y + ((height - points) * 0.5f)), points, TintOf(icon));
        }

        return open;
    }

    /// <summary>A tree node with an icon before its label. Like <see cref="Gui.TreeNode"/>: call <c>TreePop</c> when it returns true (and the node pushes).</summary>
    public static bool TreeNode(EditorIcons? icons, IconId icon, string label, ImGuiTreeNodeFlags flags)
    {
        float points = TextPoints;
        IconPicture picture = Pick(icons, icon, points);
        if (!picture.IsAvailable)
        {
            return Gui.TreeNode(Compose("", label), flags);
        }

        Vector2 at = Gui.CursorScreen;
        bool open = Gui.TreeNode(Compose(Gap(points), label), flags);
        Vector2 min = Gui.N(ImGui.GetItemRectMin());
        float height = ImGui.GetItemRectSize().Y;

        // Where ImGui starts the text of a node: after the arrow, and a framed node has one padding more.
        float x = at.X + ImGui.GetTreeNodeToLabelSpacing() + ((flags & ImGuiTreeNodeFlags.Framed) != 0 ? ImGui.GetStyle()->FramePadding.X : 0f);
        Draw(ImGui.GetWindowDrawList(), picture, new Vector2(x, min.Y + ((height - points) * 0.5f)), points, TintOf(icon));
        return open;
    }

    /// <summary>
    /// A selectable row with an icon before its text: <paramref name="indent"/> (spaces for a nested row) comes first, then the icon, then <paramref name="label"/>. True when it was clicked.
    /// </summary>
    public static bool Selectable(EditorIcons? icons, IconId icon, string indent, string label, bool selected, ImGuiSelectableFlags flags)
    {
        float points = TextPoints;
        IconPicture picture = Pick(icons, icon, points);
        if (!picture.IsAvailable)
        {
            return Gui.Selectable(Compose(indent, label), selected, flags);
        }

        Vector2 at = Gui.CursorScreen;
        bool pressed = Gui.Selectable(Compose(indent + Gap(points), label), selected, flags);
        Draw(ImGui.GetWindowDrawList(), picture, new Vector2(at.X + TextWidth(indent), at.Y + ((ImGui.GetTextLineHeight() - points) * 0.5f)), points, TintOf(icon));
        return pressed;
    }

    /// <summary>
    /// An icon as an item of its own, and the next item on the same line: in front of a line of text, or of a field (<paramref name="field"/>, then it is as high as one). Nothing, and no room, when there is no picture.
    /// </summary>
    public static void Inline(EditorIcons? icons, IconId icon, bool field = false, uint? tint = null)
    {
        float points = TextPoints;
        IconPicture picture = Pick(icons, icon, points);
        if (!picture.IsAvailable)
        {
            return;
        }

        float height = field ? ImGui.GetFrameHeight() : points;
        Vector2 at = Gui.CursorScreen;
        ImGui.Dummy(Gui.V(new Vector2(points, height)));
        Draw(ImGui.GetWindowDrawList(), picture, new Vector2(at.X, at.Y + ((height - points) * 0.5f)), points, tint ?? TintOf(icon));
        Gui.SameLine(ImGui.GetStyle()->ItemInnerSpacing.X);
    }
}
