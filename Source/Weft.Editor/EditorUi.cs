using System;
using System.Globalization;
using System.Numerics;
using Weft.DevTools;
using Weft.Editor.Icons;
using Weft.Interop;
using Weft.Native.CImGui;

namespace Weft.Editor;

/// <summary>
/// The controls that the editor draws itself, because Dear ImGui has none like them: number fields with a mark of the axis, a slider beside its number, a small square checkbox, a search field with a cross, flat tool
/// buttons, toggles with a count. Every color comes from <see cref="EditorTheme"/>, so they follow the theme and the accent.
/// </summary>
public static unsafe class EditorUi
{
    private static readonly string[] s_axisLabels = ["X", "Y", "Z", "W"];

    // ---- Checkboxes ---------------------------------------------------------------------------------------------------------------

    /// <summary>A square checkbox, smaller than a field and in the middle of its row, with what comes before <c>##</c> in <paramref name="label"/> after it. True when it changed.</summary>
    /// <param name="label">The text and the ID.</param>
    /// <param name="value">On or off.</param>
    /// <param name="mixed">The things that are edited together do not agree: the box shows a dash.</param>
    public static bool Checkbox(string label, ref bool value, bool mixed = false)
    {
        ImGuiStyle* style = ImGui.GetStyle();
        const float pad = 1f;
        ImGui.AlignTextToFramePadding(); // the row is as high as a field, and text beside the box stands on the same line
        ImVec2 at = ImGui.GetCursorPos();
        ImGui.SetCursorPos(new ImVec2 { X = at.X, Y = at.Y + style->FramePadding.Y - pad });
        ImGui.PushStyleVarVec2(ImGuiStyleVar.FramePadding, new ImVec2 { X = style->FramePadding.X, Y = pad });
        if (mixed)
        {
            ImGui.PushItemFlag(ImGuiItemFlags.MixedValue, true);
        }

        bool changed = Ui.Checkbox(label, ref value);
        if (mixed)
        {
            ImGui.PopItemFlag();
        }

        if (!value || mixed)
        {
            // The well of an empty box is nearly the panel's own grey: a lighter outline says that there is one.
            ImVec2 corner = ImGui.GetItemRectMin();
            float side = ImGui.GetFrameHeight();
            ImGui.ImDrawListAddRect(ImGui.GetWindowDrawList(), corner, new ImVec2 { X = corner.X + side, Y = corner.Y + side }, ImGui.GetColorU32Col(ImGuiCol.TextDisabled, 0.7f), style->FrameRounding, 1f, ImDrawFlags.None);
        }

        ImGui.PopStyleVar(1);
        return changed;
    }

    // ---- Numbers ------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// A form's row of 1 to 4 numbers that are dragged or typed: a vector has a thin mark in the color of the axis at the left of each number, and its letter when there is room; one number with both limits has a slider
    /// beside it. A number that is not finite changes nothing. True when one changed.
    /// </summary>
    /// <param name="label">The label, in the label column (<see cref="Gui.BeginField"/>).</param>
    /// <param name="values">The numbers.</param>
    /// <param name="speed">How much a number changes for a pixel.</param>
    /// <param name="min">The smallest, or NaN.</param>
    /// <param name="max">The largest, or NaN.</param>
    /// <param name="format">How a number is written (<c>%.3f</c>); zeros at the end are left out while it is not being dragged.</param>
    /// <param name="mixed">The things that are edited together do not agree.</param>
    /// <param name="anyActive">One of the numbers is being dragged or typed.</param>
    /// <param name="anyDeactivated">One of them was let go of after a change.</param>
    public static bool NumberFields(string label, Span<double> values, double speed, double min, double max, string format, bool mixed, out bool anyActive, out bool anyDeactivated)
    {
        anyActive = false;
        anyDeactivated = false;
        float total = Gui.BeginField(label);
        int count = values.Length;
        bool slider = count == 1 && !double.IsNaN(min) && !double.IsNaN(max) && total > Gui.Scaled(130f);
        float gap = Gui.Scaled(3f);
        float width = slider ? Gui.Scaled(62f) : MathF.Floor((total - (gap * (count - 1))) / count);
        bool changed = false;
        Gui.PushId(label);
        if (mixed)
        {
            ImGui.PushItemFlag(ImGuiItemFlags.MixedValue, true);
        }

        // The letters of the axes are for a row in which no number reaches them: the colours say it too.
        bool letters = count > 1 && width >= Gui.Scaled(64f);
        for (int i = 0; letters && i < count; i++)
        {
            int decimals = Decimals(ShortFormat(values[i], format));
            string number = values[i].ToString("F" + decimals.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
            letters = (width - IconUi.TextWidth(number)) * 0.5f >= Gui.Scaled(16f);
        }

        for (int i = 0; i < count; i++)
        {
            if (i > 0)
            {
                Gui.SameLine(gap);
            }

            // The last one takes what is left of the row, so the fields of a form end at the same place.
            float own = i == count - 1 && !slider ? total - ((width + gap) * i) : width;
            changed |= Number(i, ref values[i], own, speed, min, max, format, count > 1, letters);
            anyActive |= ImGui.IsItemActive();
            anyDeactivated |= ImGui.IsItemDeactivatedAfterEdit();
        }

        if (slider)
        {
            Gui.SameLine(Gui.Scaled(6f));
            changed |= Track("##track", ref values[0], total - width - Gui.Scaled(6f), min, max, Decimals(format), mixed);
            anyActive |= ImGui.IsItemActive();
            anyDeactivated |= ImGui.IsItemDeactivatedAfterEdit();
        }

        if (mixed)
        {
            ImGui.PopItemFlag();
        }

        Gui.PopId();
        return changed;
    }

    private static bool Number(int index, ref double value, float width, double speed, double min, double max, string format, bool axis, bool letters)
    {
        Vector2 at = Gui.CursorScreen;
        float height = ImGui.GetFrameHeight();
        double before = value;
        double v = value;
        bool limited = !double.IsNaN(min) || !double.IsNaN(max);
        double lo = double.IsNaN(min) ? double.MinValue : min;
        double hi = double.IsNaN(max) ? double.MaxValue : max;
        bool changed;
        ImGui.SetNextItemWidth(MathF.Max(1f, width));
        fixed (byte* id = Utf8.ToZeroTerminated("##n" + index.ToString(CultureInfo.InvariantCulture)))
        {
            // While it is dragged it is written in full: ImGui rounds what it drags to what is written, and the text would jump about.
            bool held = ImGui.GetActiveID() == ImGui.GetIDStr(id);
            fixed (byte* written = Utf8.ToZeroTerminated(held ? format : ShortFormat(value, format)))
            {
                changed = ImGui.DragScalar(id, ImGuiDataType.Double, &v, (float)speed, limited ? &lo : null, limited ? &hi : null, written, ImGuiSliderFlags.ClampOnInput);
            }
        }

        if (axis)
        {
            uint color = index switch { 0 => EditorTheme.AxisX, 1 => EditorTheme.AxisY, 2 => EditorTheme.AxisZ, _ => EditorTheme.AxisW };
            ImDrawList* draw = ImGui.GetWindowDrawList();
            float mark = MathF.Max(2f, MathF.Round(Gui.Scaled(3f)));
            ImGui.ImDrawListAddRectFilled(draw, Gui.V(at), new ImVec2 { X = at.X + mark, Y = at.Y + height }, color, ImGui.GetStyle()->FrameRounding, ImDrawFlags.RoundLeft);
            if (letters)
            {
                fixed (byte* letter = Utf8.ToZeroTerminated(s_axisLabels[index]))
                {
                    ImGui.ImDrawListAddTextVec2(draw, new ImVec2 { X = at.X + mark + Gui.Scaled(4f), Y = at.Y + ImGui.GetStyle()->FramePadding.Y }, EditorTheme.TextMuted, letter, null);
                }
            }
        }

        if (!changed || !double.IsFinite(v))
        {
            return false;
        }

        value = v;
        return v != before;
    }

    /// <summary>A slider with no number: a thin line with a knob, <paramref name="width"/> wide and as high as a field. True when it changed.</summary>
    public static bool Slider(string id, ref double value, float width, double min, double max) => Track(id, ref value, width, min, max, 0, mixed: false);

    // A thin line with a knob: where the number is between its limits. A click or a drag anywhere on it sets the number.
    private static bool Track(string id, ref double value, float width, double min, double max, int decimals, bool mixed)
    {
        Vector2 at = Gui.CursorScreen;
        float height = ImGui.GetFrameHeight();
        float knob = Gui.Scaled(5f);
        width = MathF.Max(knob * 4f, width);
        _ = Gui.InvisibleButton(id, new Vector2(width, height));
        bool held = ImGui.IsItemActive();
        bool hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.None);
        bool changed = false;
        float left = at.X + knob;
        float room = width - (knob * 2f);
        if (held && max > min)
        {
            double t = Math.Clamp((Gui.Mouse.X - left) / room, 0f, 1f);
            double picked = Math.Clamp(Math.Round(min + (t * (max - min)), decimals), min, max);
            if (picked != value || mixed)
            {
                value = picked;
                changed = true;
                ImGui.MarkItemEdited(ImGui.GetItemID());
            }
        }

        float place = max > min ? (float)Math.Clamp((value - min) / (max - min), 0.0, 1.0) : 0f;
        float y = MathF.Round(at.Y + (height * 0.5f));
        float x = MathF.Round(left + (room * place));
        float half = MathF.Max(1f, Gui.Scaled(1.5f));
        ImDrawList* draw = ImGui.GetWindowDrawList();
        ImGui.ImDrawListAddRectFilled(draw, new ImVec2 { X = left, Y = y - half }, new ImVec2 { X = left + room, Y = y + half }, ImGui.GetColorU32Col(ImGuiCol.FrameBg, 1f), half, ImDrawFlags.None);
        if (!mixed)
        {
            ImGui.ImDrawListAddRectFilled(draw, new ImVec2 { X = left, Y = y - half }, new ImVec2 { X = x, Y = y + half }, ImGui.GetColorU32U32(EditorTheme.AccentPacked, 1f), half, ImDrawFlags.None);
            uint fill = held ? ImGui.GetColorU32U32(EditorTheme.AccentPacked, 1f) : ImGui.GetColorU32Col(hovered ? ImGuiCol.ScrollbarGrabActive : ImGuiCol.ScrollbarGrabHovered, 1f);
            ImGui.ImDrawListAddRectFilled(draw, new ImVec2 { X = x - (knob * 0.7f), Y = y - (knob * 1.3f) }, new ImVec2 { X = x + (knob * 0.7f), Y = y + (knob * 1.3f) }, fill, 2f, ImDrawFlags.None);
            ImGui.ImDrawListAddRect(draw, new ImVec2 { X = x - (knob * 0.7f), Y = y - (knob * 1.3f) }, new ImVec2 { X = x + (knob * 0.7f), Y = y + (knob * 1.3f) }, ImGui.GetColorU32Col(ImGuiCol.Border, 1f), 2f, 1f, ImDrawFlags.None);
        }

        return changed;
    }

    /// <summary>How many digits after the point <paramref name="format"/> writes (<c>%.3f</c>: 3); 3 for a format that does not say.</summary>
    internal static int Decimals(string format)
    {
        int point = format.IndexOf("%.", StringComparison.Ordinal);
        return point >= 0 && point + 3 < format.Length && char.IsAsciiDigit(format[point + 2]) && format[point + 3] == 'f' ? format[point + 2] - '0' : 3;
    }

    /// <summary><paramref name="format"/> with no more digits after the point than <paramref name="value"/> needs, but one at least where the format has any: 1.500 is written 1.5, and 2.000 is written 2.0.</summary>
    internal static string ShortFormat(double value, string format)
    {
        int most = Decimals(format);
        string full = "%." + most.ToString(CultureInfo.InvariantCulture) + "f";
        if (most < 2 || !double.IsFinite(value) || !format.Contains(full, StringComparison.Ordinal))
        {
            return format;
        }

        string text = Math.Abs(value).ToString("F" + most.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
        int needed = most;
        while (needed > 1 && text[^(most - needed + 1)] == '0')
        {
            needed--;
        }

        return format.Replace(full, "%." + needed.ToString(CultureInfo.InvariantCulture) + "f", StringComparison.Ordinal);
    }

    // ---- Text fields --------------------------------------------------------------------------------------------------------------

    /// <summary>A field to search with: a magnifier at its left, a hint while it is empty, and a cross that empties it. True when the text changed.</summary>
    /// <param name="icons">The icons, or null.</param>
    /// <param name="id">The ID.</param>
    /// <param name="text">What is searched for.</param>
    /// <param name="width">The width of the whole field.</param>
    /// <param name="hint">What is searched, shown while the field is empty.</param>
    /// <param name="focus">Type in it at once.</param>
    public static bool SearchField(EditorIcons? icons, string id, ref string text, float width, string hint = "Search", bool focus = false)
    {
        ImGuiStyle* style = ImGui.GetStyle();
        float points = MathF.Round(IconUi.TextPoints * 0.86f);
        float height = ImGui.GetFrameHeight();
        float cross = text.Length > 0 ? height : 0f;
        Vector2 at = Gui.CursorScreen;
        ImDrawList* draw = ImGui.GetWindowDrawList();

        // The box is drawn here, under a text field with none of its own, so that the cross stands in it and is a button.
        ImGui.ImDrawListAddRectFilled(draw, Gui.V(at), new ImVec2 { X = at.X + width, Y = at.Y + height }, ImGui.GetColorU32Col(ImGuiCol.FrameBg, 1f), style->FrameRounding, ImDrawFlags.None);
        IconUi.Draw(draw, IconUi.Pick(icons, IconId.Search, points), new Vector2(at.X + style->FramePadding.X, at.Y + ((height - points) * 0.5f)), points, EditorTheme.TextMuted);
        ImGui.BeginGroup();
        ImGui.PushStyleColorU32(ImGuiCol.FrameBg, 0);
        ImGui.PushStyleColorU32(ImGuiCol.FrameBgHovered, 0);
        ImGui.PushStyleColorU32(ImGuiCol.FrameBgActive, 0);
        ImGui.PushStyleVarFloat(ImGuiStyleVar.FrameBorderSize, 0f);
        ImGui.PushStyleVarVec2(ImGuiStyleVar.FramePadding, new ImVec2 { X = style->FramePadding.X + points + Gui.Scaled(4f), Y = style->FramePadding.Y });
        ImGui.SetNextItemWidth(MathF.Max(1f, width - cross));
        if (focus)
        {
            ImGui.SetKeyboardFocusHere(0);
        }

        bool changed = Gui.InputText(id, ref text, hint: hint);
        bool typing = ImGui.IsItemActive();
        ImGui.PopStyleVar(2);
        ImGui.PopStyleColor(3);
        if (cross > 0f)
        {
            Gui.SameLine(0f);
            if (Gui.InvisibleButton(id + "_clear", new Vector2(cross, height)))
            {
                text = "";
                changed = true;
            }

            bool over = ImGui.IsItemHovered(ImGuiHoveredFlags.None);
            Vector2 min = Gui.N(ImGui.GetItemRectMin());
            IconUi.Draw(draw, IconUi.Pick(icons, IconId.Close, points), min + ((new Vector2(cross, height) - new Vector2(points, points)) * 0.5f), points * 0.9f, over ? IconUi.TextTint : EditorTheme.TextMuted);
        }

        ImGui.EndGroup();
        ImGui.ImDrawListAddRect(draw, Gui.V(at), new ImVec2 { X = at.X + width, Y = at.Y + height }, typing ? EditorTheme.AccentPacked : ImGui.GetColorU32Col(ImGuiCol.Border, 1f), style->FrameRounding, 1f, ImDrawFlags.None);
        return changed;
    }

    /// <summary>
    /// The field that the list of a popup is searched with: it is typed in as soon as the popup is there, and Escape closes the popup, where in a field alone it would only leave the field. True when the text changed.
    /// </summary>
    /// <param name="icons">The icons, or null.</param>
    /// <param name="filter">What is searched for.</param>
    /// <param name="width">The width of the field.</param>
    /// <param name="hint">What is searched, shown while the field is empty.</param>
    /// <param name="take">Enter was pressed with something typed: the first row that matches is chosen, which the list shows highlighted.</param>
    public static bool PopupSearch(EditorIcons? icons, ref string filter, float width, string hint, out bool take)
    {
        bool changed = SearchField(icons, "##filter", ref filter, width, hint, focus: ImGui.IsWindowAppearing());
        if (Gui.KeyPressed(ImGuiKey.ImGuiKeyEscape) && ImGui.IsWindowFocused(ImGuiFocusedFlags.ChildWindows))
        {
            Gui.ClosePopup();
        }

        take = filter.Length > 0 && (Gui.KeyPressed(ImGuiKey.ImGuiKeyEnter) || Gui.KeyPressed(ImGuiKey.ImGuiKeyKeypadEnter));
        return changed;
    }

    // ---- Small texts --------------------------------------------------------------------------------------------------------------

    /// <summary>A short word with an icon, as high as a field: how something is (<i>Compiles</i>, <i>2 errors</i>). Both have the color <paramref name="color"/>, 0 for grey.</summary>
    public static void State(EditorIcons? icons, IconId icon, string text, uint color = 0)
    {
        uint tint = color == 0 ? EditorTheme.TextMuted : color;
        float points = IconUi.TextPoints;
        IconPicture picture = IconUi.Pick(icons, icon, points);
        float lead = picture.IsAvailable ? points + Gui.Scaled(4f) : 0f;
        Vector2 min = Gui.CursorScreen;
        float height = ImGui.GetFrameHeight();
        ImGui.Dummy(new ImVec2 { X = lead + IconUi.TextWidth(text), Y = height });
        ImDrawList* draw = ImGui.GetWindowDrawList();
        IconUi.Draw(draw, picture, new Vector2(min.X, min.Y + ((height - points) * 0.5f)), points, tint);
        fixed (byte* bytes = Utf8.ToZeroTerminated(text))
        {
            ImGui.ImDrawListAddTextVec2(draw, new ImVec2 { X = min.X + lead, Y = min.Y + ((height - ImGui.GetTextLineHeight()) * 0.5f) }, tint, bytes, null);
        }
    }

    /// <summary>The bar of a part of a panel that opens and closes, as wide as the panel; <paramref name="open"/> is how it starts. True while it is open.</summary>
    public static bool Section(string label, bool open = true)
    {
        EditorTheme.PushPanelHeader();
        bool bold = EditorFonts.PushBold();
        bool shown = Ui.CollapsingHeader(label, open);
        EditorFonts.Pop(bold);
        EditorTheme.PopRow();
        return shown;
    }

    // ---- Windows with pages ---------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Begins the list of the pages of a window, at its left: a <see cref="PageRow"/> for each, then <see cref="EndPageList"/>, after which the page is drawn beside it.
    /// </summary>
    /// <param name="id">The ID.</param>
    /// <param name="height">Its height in pixels, which the page has too.</param>
    public static void BeginPageList(string id, float height)
    {
        ImGui.PushStyleColorVec4(ImGuiCol.ChildBg, EditorTheme.ToolbarBg);
        _ = Gui.BeginChild(id, new Vector2(Gui.Scaled(175f), height), ImGuiChildFlags.AlwaysUseWindowPadding, ImGuiWindowFlags.None);
    }

    /// <summary>A row of the list of pages. True when it was clicked.</summary>
    /// <param name="icons">The icons, or null.</param>
    /// <param name="icon">What the page is about; <see cref="IconId.Error"/> for one that has a problem to look at.</param>
    /// <param name="label">Its name.</param>
    /// <param name="active">It is the page that is shown.</param>
    public static bool PageRow(EditorIcons? icons, IconId icon, string label, bool active)
    {
        EditorTheme.PushRow(active);
        bool clicked = IconUi.Selectable(icons, icon, "", label, active, ImGuiSelectableFlags.None);
        EditorTheme.PopRow();
        return clicked;
    }

    /// <summary>Ends the list of pages and puts the page beside it.</summary>
    public static void EndPageList()
    {
        Gui.EndChild();
        ImGui.PopStyleColor(1);
        Gui.SameLine(Gui.Scaled(10f));
    }

    // ---- Dialogs ------------------------------------------------------------------------------------------------------------------

    /// <summary>The dock node that the panel being drawn goes into instead of where <see cref="PlaceDialog"/> puts it: it has just come to this window of the editor. 0 for none.</summary>
    public static uint DockNext { get; set; }

    /// <summary>Puts the window that begins next in the middle of the editor's the first time it is opened, <paramref name="width"/> by <paramref name="height"/> points at a scale of 1 and never larger than the editor's window; 0 by 0 for one that goes by what is in it.</summary>
    public static void PlaceDialog(float width, float height)
    {
        ImGuiViewport* main = ImGui.GetMainViewport();
        if (DockNext != 0)
        {
            ImGui.SetNextWindowDockID(DockNext, ImGuiCond.Always); // a position would undock it again
            return;
        }

        ImGui.SetNextWindowPos(new ImVec2 { X = main->Pos.X + (main->Size.X * 0.5f), Y = main->Pos.Y + (main->Size.Y * 0.45f) }, ImGuiCond.FirstUseEver, new ImVec2 { X = 0.5f, Y = 0.5f });
        if (width > 0f)
        {
            ImGui.SetNextWindowSize(new ImVec2 { X = MathF.Min(Gui.Scaled(width), main->Size.X * 0.9f), Y = MathF.Min(Gui.Scaled(height), main->Size.Y * 0.85f) }, ImGuiCond.FirstUseEver);
        }
    }

    /// <summary>Escape closes the window that is being drawn while it is the one in use, unless a field of it is being typed in or a menu is open.</summary>
    public static void EscapeCloses(ref bool open)
    {
        // The Escape that ends the typing or closes the menu has done so by now: it counts for that, not for the window.
        int frame = ImGui.GetFrameCount();
        if (ImGui.IsAnyItemActive() || Gui.AnyPopupOpen())
        {
            Gui.State.EscapeTaken = frame;
        }
        else if (open && frame - Gui.State.EscapeTaken is not (0 or 1) && ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows) && Gui.KeyPressed(ImGuiKey.ImGuiKeyEscape))
        {
            open = false;
        }
    }

    /// <summary>A text that is cut with dots at the end of its row, and has the whole of it as its tooltip then.</summary>
    public static void CutText(string text)
    {
        float room = Gui.Available.X;
        bool cut = IconUi.TextWidth(text) > room;
        Ui.Text(cut ? Assets.LabelLayout.Wrap(text, room, 1, IconUi.TextWidth) is [var line, ..] ? line : "" : text);
        if (cut)
        {
            Gui.Tooltip(text);
        }
    }

    /// <summary>Grey text, for what is only good to know.</summary>
    public static void Muted(string text)
    {
        ImGui.PushStyleColorU32(ImGuiCol.Text, EditorTheme.TextMuted);
        Ui.Text(text);
        ImGui.PopStyleColor(1);
    }

    // ---- Buttons ------------------------------------------------------------------------------------------------------------------

    /// <summary>A button that is a field with a value in it, as wide as what is left of the row: what it holds is changed with a click and not typed (a shortcut). True when it was pressed.</summary>
    /// <param name="id">The ID, which stays when the text changes.</param>
    /// <param name="text">What is in the field.</param>
    /// <param name="color">The color of the text; 0 for the usual one.</param>
    public static bool FieldButton(string id, string text, uint color = 0)
    {
        ImGui.PushStyleColorU32(ImGuiCol.Button, ImGui.GetColorU32Col(ImGuiCol.FrameBg, 1f));
        ImGui.PushStyleColorU32(ImGuiCol.ButtonHovered, ImGui.GetColorU32Col(ImGuiCol.FrameBgHovered, 1f));
        ImGui.PushStyleColorU32(ImGuiCol.ButtonActive, ImGui.GetColorU32Col(ImGuiCol.FrameBgActive, 1f));
        ImGui.PushStyleColorU32(ImGuiCol.Text, color == 0 ? ImGui.GetColorU32Col(ImGuiCol.Text, 1f) : color);
        ImGui.PushStyleVarVec2(ImGuiStyleVar.ButtonTextAlign, new ImVec2 { X = 0f, Y = 0.5f });
        bool pressed;
        fixed (byte* label = Utf8.ToZeroTerminated(text + "###" + id))
        {
            pressed = ImGui.Button(label, new ImVec2 { X = MathF.Max(1f, Gui.Available.X), Y = 0f });
        }

        ImGui.PopStyleVar(1);
        ImGui.PopStyleColor(4);
        return pressed;
    }

    /// <summary>
    /// A flat button of a toolbar: nothing but its icon (and <paramref name="text"/>) until the pointer is over it, and a ground in the accent color while <paramref name="active"/>. Its tooltip says what it does and its keys.
    /// Put the buttons that belong together side by side with <see cref="Gui.SameLine"/> and no space. True when it was pressed.
    /// </summary>
    /// <param name="icons">The icons, or null: the button then shows its name.</param>
    /// <param name="icon">The icon.</param>
    /// <param name="id">The ID, which stays when the icon and the name change.</param>
    /// <param name="name">What it does.</param>
    /// <param name="shortcut">Its keys, or null.</param>
    /// <param name="active">The tool in use, or a switch that is on.</param>
    /// <param name="text">A text after the icon, or null.</param>
    /// <param name="tint">The color of the icon; 0 for its own.</param>
    /// <param name="menu">It opens a menu: a small arrow at its right.</param>
    public static bool ToolButton(EditorIcons? icons, IconId icon, string id, string name, string? shortcut = null, bool active = false, string? text = null, uint tint = 0, bool menu = false)
    {
        ImGuiStyle* style = ImGui.GetStyle();
        float height = ImGui.GetFrameHeight();
        float points = IconUi.TextPoints;
        IconPicture picture = IconUi.Pick(icons, icon, points);
        if (!picture.IsAvailable)
        {
            text ??= name;
        }

        float lead = picture.IsAvailable ? points : 0f;
        float words = text is null ? 0f : IconUi.TextWidth(text) + (lead > 0f ? Gui.Scaled(5f) : 0f);
        float arrow = menu ? Gui.Scaled(11f) : 0f;
        float pad = Gui.Scaled(5f);
        Vector2 size = new(lead + words + arrow + (pad * 2f), height);
        Vector2 min = Gui.CursorScreen;
        Vector2 max = min + size;
        bool pressed = Gui.InvisibleButton("###" + id, size);
        bool hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.None);
        bool held = ImGui.IsItemActive();
        ImDrawList* draw = ImGui.GetWindowDrawList();
        uint fill = active
            ? ImGui.GetColorU32U32(EditorTheme.Slot(hovered ? Themes.ThemeSlot.RowSelectedHovered : Themes.ThemeSlot.RowSelected), 1f)
            : held ? ImGui.GetColorU32Col(ImGuiCol.ButtonActive, 1f) : hovered ? ImGui.GetColorU32Col(ImGuiCol.ButtonHovered, 1f) : 0u;
        if (fill != 0u)
        {
            ImGui.ImDrawListAddRectFilled(draw, Gui.V(min), Gui.V(max), fill, style->FrameRounding, ImDrawFlags.None);
        }

        float x = min.X + pad;
        if (picture.IsAvailable)
        {
            IconUi.Draw(draw, picture, new Vector2(x, min.Y + ((height - points) * 0.5f)), points, tint == 0u ? IconUi.TintOf(icon) : ImGui.GetColorU32U32(tint, 1f));
            x += points + Gui.Scaled(5f);
        }

        if (text is not null)
        {
            fixed (byte* bytes = Utf8.ToZeroTerminated(text))
            {
                ImGui.ImDrawListAddTextVec2(draw, new ImVec2 { X = x, Y = min.Y + ((height - ImGui.GetTextLineHeight()) * 0.5f) }, IconUi.TextTint, bytes, null);
            }
        }

        if (menu)
        {
            MenuArrow(draw, new Vector2(max.X - pad - Gui.Scaled(4f), min.Y + (height * 0.5f)), EditorTheme.TextMuted);
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.DelayShort | ImGuiHoveredFlags.AllowWhenDisabled) && ImGui.BeginTooltip())
        {
            Ui.Text(IconUi.Describe(name, shortcut));
            ImGui.EndTooltip();
        }

        return pressed;
    }

    /// <summary>The width of a <see cref="ToolButton"/> with this icon and text, for a layout that leaves room for it.</summary>
    public static float ToolButtonWidth(EditorIcons? icons, IconId icon, string? text, bool menu = false)
    {
        float lead = IconUi.Pick(icons, icon, IconUi.TextPoints).IsAvailable ? IconUi.TextPoints : 0f;
        float words = text is null ? 0f : IconUi.TextWidth(text) + (lead > 0f ? Gui.Scaled(5f) : 0f);
        return lead + words + (menu ? Gui.Scaled(11f) : 0f) + Gui.Scaled(10f);
    }

    /// <summary>A narrow flat button with only the arrow of a menu, beside the button whose choices it opens. True when it was pressed.</summary>
    public static bool MenuButton(string id, string name)
    {
        Vector2 at = Gui.CursorScreen;
        Vector2 size = new(Gui.Scaled(14f), ImGui.GetFrameHeight());
        bool pressed = Gui.InvisibleButton("##" + id, size);
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.None))
        {
            ImGui.ImDrawListAddRectFilled(ImGui.GetWindowDrawList(), Gui.V(at), Gui.V(at + size), ImGui.GetColorU32Col(ImGui.IsItemActive() ? ImGuiCol.ButtonActive : ImGuiCol.ButtonHovered, 1f), ImGui.GetStyle()->FrameRounding, ImDrawFlags.None);
        }

        MenuArrow(ImGui.GetWindowDrawList(), at + (size * 0.5f), ImGui.GetColorU32U32(EditorTheme.TextMuted, 1f));
        Gui.Tooltip(name);
        return pressed;
    }

    /// <summary>The small arrow, pointing down, of what opens a menu; <paramref name="center"/> is its middle. With <paramref name="up"/> it points up.</summary>
    public static void MenuArrow(ImDrawList* draw, Vector2 center, uint color, bool up = false)
    {
        float r = Gui.Scaled(3.5f);
        if (up)
        {
            ImGui.ImDrawListAddTriangleFilled(draw, new ImVec2 { X = center.X - r, Y = center.Y + (r * 0.5f) }, new ImVec2 { X = center.X, Y = center.Y - (r * 0.7f) }, new ImVec2 { X = center.X + r, Y = center.Y + (r * 0.5f) }, color);
            return;
        }

        ImGui.ImDrawListAddTriangleFilled(draw, new ImVec2 { X = center.X - r, Y = center.Y - (r * 0.5f) }, new ImVec2 { X = center.X + r, Y = center.Y - (r * 0.5f) }, new ImVec2 { X = center.X, Y = center.Y + (r * 0.7f) }, color);
    }

    /// <summary>The small arrow, pointing right, between two folders of a path.</summary>
    public static void PathArrow(ImDrawList* draw, Vector2 center, uint color)
    {
        float r = Gui.Scaled(3.5f);
        ImGui.ImDrawListAddTriangleFilled(draw, new ImVec2 { X = center.X - (r * 0.5f), Y = center.Y - r }, new ImVec2 { X = center.X - (r * 0.5f), Y = center.Y + r }, new ImVec2 { X = center.X + (r * 0.7f), Y = center.Y }, color);
    }

    /// <summary>
    /// A switch that says how many of its kind there are: the errors of the log, the models of a folder. Its icon is in color while it is on and grey while it is off. True when it was pressed.
    /// </summary>
    public static bool CountToggle(EditorIcons? icons, IconId icon, string id, string name, int count, bool active)
    {
        bool pressed = ToolButton(icons, icon, id, active ? $"Hide {name}" : $"Show {name}", text: count > 9999 ? "9999+" : count.ToString(CultureInfo.InvariantCulture), tint: active ? 0u : EditorTheme.Slot(Themes.ThemeSlot.ScrollbarGrabActive));
        if (active)
        {
            Vector2 min = Gui.N(ImGui.GetItemRectMin());
            Vector2 max = Gui.N(ImGui.GetItemRectMax());
            ImGui.ImDrawListAddRectFilled(ImGui.GetWindowDrawList(), new ImVec2 { X = min.X, Y = max.Y - MathF.Max(1f, Gui.Scaled(2f)) }, Gui.V(max), EditorTheme.AccentPacked, 0f, ImDrawFlags.None);
        }

        return pressed;
    }

    /// <summary>The line between two groups of a toolbar.</summary>
    public static void ToolbarSeparator()
    {
        float height = ImGui.GetFrameHeight();
        Gui.SameLine(Gui.Scaled(5f));
        Vector2 at = Gui.CursorScreen;
        ImGui.Dummy(new ImVec2 { X = 1f, Y = height });
        float x = MathF.Round(at.X);
        ImGui.ImDrawListAddLine(ImGui.GetWindowDrawList(), new ImVec2 { X = x, Y = at.Y + 2f }, new ImVec2 { X = x, Y = at.Y + height - 2f }, EditorTheme.Slot(Themes.ThemeSlot.ScrollbarGrab), 1f, ImDrawFlags.None);
        Gui.SameLine(Gui.Scaled(5f));
    }

    // ---- Rows ---------------------------------------------------------------------------------------------------------------------

    /// <summary>The faint ground of every second row of a list, over the whole width of the window. Call it before the row is drawn.</summary>
    public static void ZebraRow(int index, float height)
    {
        if ((index & 1) == 0)
        {
            return;
        }

        float left = ImGui.GetWindowPos().X;
        float y = Gui.CursorScreen.Y - (ImGui.GetStyle()->ItemSpacing.Y * 0.5f);
        ImGui.ImDrawListAddRectFilled(ImGui.GetWindowDrawList(), new ImVec2 { X = left, Y = y }, new ImVec2 { X = left + ImGui.GetWindowWidth(), Y = y + height }, EditorTheme.RowAlt, 0f, ImDrawFlags.None);
    }
}
