using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Weft.DevTools;
using Weft.Editor.Assets;
using Weft.Editor.Editing;
using Weft.Interop;
using Weft.Native.CImGui;

namespace Weft.Editor;

/// <summary>The ImGui calls the editor's panels make, with C# strings and numerics types instead of pointers and <c>ImVec2</c>s. <see cref="Ui"/> has the basic ones; these are the rest.</summary>
public static unsafe class Gui
{
    public static ImVec2 V(Vector2 v) => new() { X = v.X, Y = v.Y };

    public static Vector2 N(ImVec2 v) => new(v.X, v.Y);

    public static Vector2 Mouse => N(ImGui.GetMousePos());

    /// <summary>The time in seconds, on one clock for every window: ImGui's own starts with each of its contexts.</summary>
    public static double Now => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    /// <summary>The pointer is in the window, or a button that went down there is still held.</summary>
    public static bool IsMouseKnown => ImGui.IsMousePosValid(null);

    public static Vector2 Available => N(ImGui.GetContentRegionAvail());

    public static Vector2 CursorScreen => N(ImGui.GetCursorScreenPos());

    /// <summary>The horizontal space between two widgets on a line.</summary>
    public static float ItemSpacing => ImGui.GetStyle()->ItemSpacing.X;

    // ---- Widgets ----

    /// <summary>What the windows of the panels that are always there begin with. A window that appears takes the focus, and so the front of its tabs: when all of them appear at once (the editor starts, a project opens) the last one would hide the tab that was left in front.</summary>
    public const ImGuiWindowFlags PanelFlags = ImGuiWindowFlags.NoFocusOnAppearing;

    public static bool Button(string label, Vector2 size = default)
    {
        fixed (byte* text = Utf8.ToZeroTerminated(label))
        {
            return ImGui.Button(text, V(size));
        }
    }

    public static bool InvisibleButton(string id, Vector2 size, ImGuiButtonFlags flags = ImGuiButtonFlags.None)
    {
        fixed (byte* text = Utf8.ToZeroTerminated(id))
        {
            return ImGui.InvisibleButton(text, V(size), flags);
        }
    }

    public static bool BeginChild(string id, Vector2 size = default)
    {
        fixed (byte* text = Utf8.ToZeroTerminated(id))
        {
            return ImGui.BeginChildStr(text, V(size), ImGuiChildFlags.None, ImGuiWindowFlags.None);
        }
    }

    /// <summary>A child window with the given flags (a border, its own padding, no scrollbar).</summary>
    public static bool BeginChild(string id, Vector2 size, ImGuiChildFlags childFlags, ImGuiWindowFlags windowFlags)
    {
        fixed (byte* text = Utf8.ToZeroTerminated(id))
        {
            return ImGui.BeginChildStr(text, V(size), childFlags, windowFlags);
        }
    }

    public static void EndChild() => ImGui.EndChild();

    public static bool SmallButton(string label)
    {
        fixed (byte* text = Utf8.ToZeroTerminated(label))
        {
            return ImGui.SmallButton(text);
        }
    }

    public static bool Selectable(string label, bool selected, ImGuiSelectableFlags flags = ImGuiSelectableFlags.None)
    {
        fixed (byte* text = Utf8.ToZeroTerminated(label))
        {
            return ImGui.SelectableBool(text, selected, flags, default);
        }
    }

    /// <summary>A row of a list of the size <paramref name="size"/>, for a list that draws what is in it itself.</summary>
    public static bool Selectable(string label, Vector2 size, bool selected = false)
    {
        fixed (byte* text = Utf8.ToZeroTerminated(label))
        {
            return ImGui.SelectableBool(text, selected, ImGuiSelectableFlags.None, V(size));
        }
    }

    /// <summary>Text drawn on its own, outside the layout.</summary>
    public static void DrawText(ImDrawList* draw, Vector2 at, uint color, string text)
    {
        fixed (byte* bytes = Utf8.ToZeroTerminated(text))
        {
            ImGui.ImDrawListAddTextVec2(draw, V(at), color, bytes, null);
        }
    }

    /// <summary>A tree node; call <see cref="TreePop"/> when it returns true and has no <see cref="ImGuiTreeNodeFlags.NoTreePushOnOpen"/>.</summary>
    public static bool TreeNode(string label, ImGuiTreeNodeFlags flags)
    {
        fixed (byte* text = Utf8.ToZeroTerminated(label))
        {
            return ImGui.TreeNodeExStr(text, flags);
        }
    }

    public static void TreePop() => ImGui.TreePop();

    /// <summary>A text field that edits <paramref name="value"/>, however long it is. True when it changed.</summary>
    public static bool InputText(string label, ref string value, ImGuiInputTextFlags flags = ImGuiInputTextFlags.None, string? hint = null)
    {
        // Room for the text and for what is typed or pasted into it in this frame.
        int capacity = Encoding.UTF8.GetByteCount(value) + 4096;
        byte[] buffer = new byte[capacity];
        Encoding.UTF8.GetBytes(value, 0, value.Length, buffer, 0);
        bool changed;
        fixed (byte* text = Utf8.ToZeroTerminated(label))
        fixed (byte* data = buffer)
        fixed (byte* hintText = hint is null ? null : Utf8.ToZeroTerminated(hint))
        {
            changed = hint is null ? ImGui.InputText(text, data, (nuint)capacity, flags, null, null) : ImGui.InputTextWithHint(text, hintText, data, (nuint)capacity, flags, null, null);
        }

        // With EnterReturnsTrue the result is "Enter was pressed", but the text is edited all the same: the value follows what is typed, so that a dialog that shows a problem with it, or whose button takes it, sees it before Enter.
        if (changed || ((flags & ImGuiInputTextFlags.EnterReturnsTrue) != 0 && ImGui.IsItemActive()))
        {
            int length = Array.IndexOf(buffer, (byte)0);
            value = Encoding.UTF8.GetString(buffer, 0, length < 0 ? capacity : length);
        }

        return changed;
    }

    /// <summary>Edits a number with a drag field. A number that is typed is kept in the range too, and one that is not finite after that (<c>nan</c>, or <c>inf</c> with no limit) changes nothing.</summary>
    public static bool DragFloat(string label, ref float value, float speed, float min, float max, string format = "%.3f")
    {
        float before = value;
        fixed (byte* text = Utf8.ToZeroTerminated(label))
        fixed (byte* fmt = Utf8.ToZeroTerminated(format))
        fixed (float* v = &value)
        {
            if (!ImGui.DragFloat(text, v, speed, min, max, fmt, ImGuiSliderFlags.ClampOnInput))
            {
                return false;
            }
        }

        if (float.IsFinite(value))
        {
            return true;
        }

        value = before;
        return false;
    }

    /// <summary>Edits <paramref name="values"/> (1 to 4 numbers) with drag fields as doubles. <paramref name="min"/> and <paramref name="max"/> both NaN: no limits; both given: a slider. A number that is typed is kept in the limits too, and one that is not finite after that (<c>nan</c>, or <c>inf</c> with no limit) changes nothing.</summary>
    public static bool DragDoubles(string label, Span<double> values, double speed, double min, double max, string format = "%.3f")
    {
        double[] before = values.ToArray();
        bool changed;
        bool slider = !double.IsNaN(min) && !double.IsNaN(max) && values.Length == 1;
        fixed (byte* text = Utf8.ToZeroTerminated(label))
        fixed (byte* fmt = Utf8.ToZeroTerminated(format))
        fixed (double* v = values)
        {
            double lo = double.IsNaN(min) ? double.MinValue : min;
            double hi = double.IsNaN(max) ? double.MaxValue : max;
            void* pMin = double.IsNaN(min) && double.IsNaN(max) ? null : &lo;
            void* pMax = double.IsNaN(min) && double.IsNaN(max) ? null : &hi;
            ImGuiSliderFlags dragFlags = ImGuiSliderFlags.ClampOnInput | (values.Length is 3 or 4 ? ImGuiSliderFlags.ColorMarkers : ImGuiSliderFlags.None);
            changed = slider
                ? ImGui.SliderScalar(text, ImGuiDataType.Double, v, &lo, &hi, fmt, ImGuiSliderFlags.ClampOnInput)
                : ImGui.DragScalarN(text, ImGuiDataType.Double, v, values.Length, (float)speed, pMin, pMax, fmt, dragFlags);
        }

        foreach (double value in values)
        {
            if (changed && !double.IsFinite(value))
            {
                before.CopyTo(values);
                return false;
            }
        }

        return changed;
    }

    public static bool Checkbox(string label, ref bool value) => EditorUi.Checkbox(label, ref value);

    /// <summary>
    /// A field of a form: draws <paramref name="label"/> in the left column, sets the width of the next widget to the room that is left on the right (less <paramref name="reserve"/> for something beside it, a Browse
    /// button) and returns the label to give the widget (only its ID: the text is already drawn). See <see cref="BeginField"/>.
    /// </summary>
    public static string Field(string label, float reserve = 0f)
    {
        float width = BeginField(label);
        ImGui.SetNextItemWidth(Math.Max(1f, width - reserve));
        return "###" + label;
    }

    /// <summary>A checkbox in the field column of a form, with its label in the label column like every other field.</summary>
    public static bool FieldCheckbox(string label, ref bool value, bool mixed = false)
    {
        _ = BeginField(label);
        return EditorUi.Checkbox("###" + label, ref value, mixed);
    }

    /// <summary>
    /// Draws the label of a form's row in the left column (the same width for every row of a window, cut with an ellipsis and given a tooltip with the whole text when it does not fit) and puts the cursor at the start of the
    /// field column. Returns the width of the field, which takes the rest of the row. In a window too narrow for two columns the label goes above the field instead (<see cref="FormLayout.Columns"/>). A label with
    /// nothing before its <c>##</c> has no column: the field takes the row.
    /// </summary>
    public static float BeginField(string label)
    {
        string shown = Icons.IconUi.Visible(label);
        Vector2 cursor = CursorScreen;
        ImVec2 window = ImGui.GetWindowPos();
        float left = window.X + ImGui.GetCursorStartPos().X;
        FormColumns columns = FormLayout.Columns(left, cursor.X, cursor.X + Available.X, ImGui.GetFontSize(), ImGui.GetStyle()->ItemSpacing.X, shown.Length > 0);
        if (shown.Length == 0)
        {
            return columns.ValueWidth;
        }

        if (!columns.Stacked)
        {
            ImGui.AlignTextToFramePadding();
        }

        bool reset = s_offerReset;
        float room = Math.Max(1f, columns.LabelWidth - (reset ? ImGui.GetFrameHeight() : 0f));
        bool clipped = TextWidth(shown) > room;
        Ui.Text(clipped ? LabelLayout.Wrap(shown, room, 1, TextWidth)[0] : shown);
        if (clipped)
        {
            Tooltip(shown);
        }

        if (reset)
        {
            DrawReset(cursor.X + columns.LabelWidth + (ItemSpacing * 0.5f), cursor.Y);
        }

        if (!columns.Stacked)
        {
            ImGui.SameLine(columns.ValueX - (window.X - ImGui.GetScrollX()), 0f);
        }

        return columns.ValueWidth;
    }

    private static bool s_offerReset;
    private static bool s_resetPressed;
    private static Icons.EditorIcons? s_resetIcons;

    /// <summary>The next row of a form (<see cref="BeginField"/>) has an arrow at the end of its label that puts the value back, when <paramref name="offer"/> is true; <see cref="TakeReset"/> says whether it was pressed.</summary>
    public static void OfferReset(Icons.EditorIcons? icons, bool offer) => (s_offerReset, s_resetIcons, s_resetPressed) = (offer, icons, false);

    /// <summary>The arrow of the row after <see cref="OfferReset"/> was pressed. No row after this one has an arrow.</summary>
    public static bool TakeReset()
    {
        bool pressed = s_resetPressed;
        (s_offerReset, s_resetIcons, s_resetPressed) = (false, null, false);
        return pressed;
    }

    // The arrow stands in the last bit of the label column: the field beside it is where it is in every other row.
    private static void DrawReset(float right, float top)
    {
        s_offerReset = false;
        float side = ImGui.GetFrameHeight();
        float points = MathF.Round(Icons.IconUi.TextPoints * 0.86f);
        Vector2 back = CursorScreen;
        Vector2 at = new(right - side, top);
        ImGui.SetCursorScreenPos(V(at));
        s_resetPressed = InvisibleButton("##reset", new Vector2(side, side));
        bool hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.None);
        Icons.IconPicture picture = Icons.IconUi.Pick(s_resetIcons, Icons.IconId.Undo, points);
        Icons.IconUi.Draw(ImGui.GetWindowDrawList(), picture, at + new Vector2((side - points) * 0.5f, (side - points) * 0.5f), points, hovered ? Icons.IconUi.TextTint : EditorTheme.TextMuted);
        Tooltip("Reset to default");
        ImGui.SetCursorScreenPos(V(back));
    }

    private static float TextWidth(string text) => Icons.IconUi.TextWidth(text);

    /// <summary>A size written for an interface scale of 1, made to follow the scale of the text (the interface scale of the preferences), so that what holds text does not cut it.</summary>
    public static float Scaled(float size) => size * ImGui.GetStyle()->FontScaleMain;

    /// <summary><see cref="Scaled(float)"/> for a width and a height; a zero stays a zero.</summary>
    public static Vector2 Scaled(float width, float height) => new(Scaled(width), Scaled(height));

    public static void Label(string text) => Ui.Text(text);

    public static void SeparatorText(string text)
    {
        fixed (byte* bytes = Utf8.ToZeroTerminated(text))
        {
            ImGui.SeparatorText(bytes);
        }
    }

    public static void Disabled(bool disabled, Action body)
    {
        ImGui.BeginDisabled(disabled);
        try
        {
            body();
        }
        finally
        {
            ImGui.EndDisabled();
        }
    }

    public static void PushId(string id)
    {
        fixed (byte* text = Utf8.ToZeroTerminated(id))
        {
            ImGui.PushIDStr(text);
        }
    }

    public static void PushId(int id) => ImGui.PushIDInt(id);

    public static void PopId() => ImGui.PopID();

    public static void Tooltip(string text)
    {
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.DelayNormal) && ImGui.BeginTooltip())
        {
            Ui.Text(text);
            ImGui.EndTooltip();
        }
    }

    public static void SameLine(float spacing = -1f) => ImGui.SameLine(0f, spacing);

    // ---- Menus and popups ----

    public static bool BeginMainMenuBar() => ImGui.BeginMainMenuBar();

    public static void EndMainMenuBar() => ImGui.EndMainMenuBar();

    public static bool BeginMenu(string label, bool enabled = true)
    {
        fixed (byte* text = Utf8.ToZeroTerminated(label))
        {
            return ImGui.BeginMenu(text, enabled);
        }
    }

    public static void EndMenu() => ImGui.EndMenu();

    public static bool MenuItem(string label, string? shortcut = null, bool selected = false, bool enabled = true)
    {
        fixed (byte* text = Utf8.ToZeroTerminated(label))
        fixed (byte* keys = shortcut is null ? null : Utf8.ToZeroTerminated(shortcut))
        {
            return ImGui.MenuItemBool(text, keys, selected, enabled);
        }
    }

    public static void OpenPopup(string id)
    {
        if (s_menu == id)
        {
            s_menu = ""; // at the pointer this time
        }

        fixed (byte* text = Utf8.ToZeroTerminated(id))
        {
            ImGui.OpenPopupStr(text, ImGuiPopupFlags.None);
        }
    }

    // Where the menu that OpenMenu opened last goes, and by which of its corners.
    private static string s_menu = "";
    private static ImVec2 s_menuAt;
    private static ImVec2 s_menuCorner;

    /// <summary>Opens a popup under the widget that was drawn last, as the menu of a button is, where <see cref="OpenPopup"/> opens it at the pointer. It goes up from the widget near the bottom of the window, and to the left near its right edge.</summary>
    public static void OpenMenu(string id)
    {
        ImVec2 min = ImGui.GetItemRectMin();
        ImVec2 max = ImGui.GetItemRectMax();
        ImGuiViewport* main = ImGui.GetMainViewport();
        bool up = max.Y > main->Pos.Y + (main->Size.Y * 0.62f);
        bool left = max.X > main->Pos.X + (main->Size.X * 0.75f);
        OpenPopup(id);
        s_menu = id;
        s_menuAt = new ImVec2 { X = left ? max.X : min.X, Y = up ? min.Y - 1f : max.Y + 1f };
        s_menuCorner = new ImVec2 { X = left ? 1f : 0f, Y = up ? 1f : 0f };
    }

    public static bool BeginPopup(string id)
    {
        if (id == s_menu)
        {
            ImGui.SetNextWindowPos(s_menuAt, ImGuiCond.Appearing, s_menuCorner);
        }

        fixed (byte* text = Utf8.ToZeroTerminated(id))
        {
            return ImGui.BeginPopup(text, ImGuiWindowFlags.None);
        }
    }

    /// <summary>The popup that a right click on the last item (or, with <paramref name="id"/> null, the window's empty space) opens.</summary>
    public static bool BeginContextMenu(string? id = null, bool onItem = true)
    {
        fixed (byte* text = id is null ? null : Utf8.ToZeroTerminated(id))
        {
            return onItem ? ImGui.BeginPopupContextItem(text, ImGuiPopupFlags.MouseButtonRight) : ImGui.BeginPopupContextWindow(text, ImGuiPopupFlags.MouseButtonRight | ImGuiPopupFlags.NoOpenOverItems);
        }
    }

    public static void EndPopup() => ImGui.EndPopup();

    /// <summary>Closes the popup being drawn. The keyboard focus rectangle is hidden too: a dialog closed with Enter would otherwise leave it on the button that opened it, where a mouse user does not expect one.</summary>
    public static void ClosePopup()
    {
        ImGui.CloseCurrentPopup();
        ImGui.SetNavCursorVisible(false);
    }

    // ---- Drag and drop: a payload is bytes with a type name ----

    public static bool BeginDragSource()
    {
        return ImGui.BeginDragDropSource(ImGuiDragDropFlags.None);
    }

    public static void EndDragSource() => ImGui.EndDragDropSource();

    public static void SetPayload(string type, ReadOnlySpan<byte> data)
    {
        fixed (byte* name = Utf8.ToZeroTerminated(type))
        fixed (byte* bytes = data)
        {
            ImGui.SetDragDropPayload(name, bytes, (nuint)data.Length, ImGuiCond.None);
        }
    }

    // The type of what ImGui drags itself: a window by its tab or its title bar.
    private const string WindowPayload = "_IMWINDOW";

    /// <summary>What is being dragged in the window that is drawn now, or was let go in this frame: its type and its bytes. False when nothing is, or when it is a window of ImGui (<see cref="IsWindowDragged"/>).</summary>
    public static bool DraggedPayload(out string type, out byte[] data)
    {
        ImGuiPayload* payload = ImGui.GetDragDropPayload();
        (type, data) = ("", []);
        if (payload is null || payload->DataFrameCount == -1)
        {
            return false;
        }

        type = Marshal.PtrToStringUTF8((nint)payload->DataType) ?? "";
        if (type == WindowPayload)
        {
            return false;
        }

        data = new ReadOnlySpan<byte>(payload->Data, payload->DataSize).ToArray();
        return true;
    }

    /// <summary>The ImGui window that is current (between its Begin and End) is dragged by its tab or its title bar, alone or with the ones it is docked with.</summary>
    public static bool IsWindowDragged()
    {
        ImGuiPayload* payload = ImGui.GetDragDropPayload();
        return payload is not null && payload->DataFrameCount != -1 && payload->DataSize == sizeof(void*) && Marshal.PtrToStringUTF8((nint)payload->DataType) == WindowPayload
            && ImGui.IsWindowChildOf(ImGui.GetCurrentWindow(), *(ImGuiWindow**)payload->Data, false, true);
    }

    /// <summary>Offers a payload that came from outside of the ImGui context to the targets under the pointer. The frame after the last one it is offered in delivers it, without a mouse button.</summary>
    public static void OfferPayload(string type, ReadOnlySpan<byte> data)
    {
        if (ImGui.BeginDragDropSource(ImGuiDragDropFlags.SourceExtern | ImGuiDragDropFlags.SourceNoPreviewTooltip | ImGuiDragDropFlags.PayloadAutoExpire))
        {
            SetPayload(type, data);
            ImGui.EndDragDropSource();
        }
    }

    // ---- The arrangement of ImGui's windows ----

    /// <summary>Where every window of the context is and what it is docked in, as text.</summary>
    public static string Arrangement()
    {
        nuint length;
        byte* text = ImGui.SaveIniSettingsToMemory(&length);
        return Encoding.UTF8.GetString(text, (int)length);
    }

    /// <summary>Puts the windows where <see cref="Arrangement"/> says. Between frames.</summary>
    public static void Arrange(string arrangement)
    {
        byte[] text = Encoding.UTF8.GetBytes(arrangement);
        fixed (byte* bytes = text)
        {
            ImGui.LoadIniSettingsFromMemory(bytes, (nuint)text.Length);
        }
    }

    public static bool BeginDropTarget() => ImGui.BeginDragDropTarget();

    public static void EndDropTarget() => ImGui.EndDragDropTarget();

    /// <summary>The payload of this type that was dropped on the target, or null (it also says whether one is hovering with <paramref name="preview"/>).</summary>
    public static byte[]? AcceptPayload(string type)
    {
        fixed (byte* name = Utf8.ToZeroTerminated(type))
        {
            ImGuiPayload* payload = ImGui.AcceptDragDropPayload(name, ImGuiDragDropFlags.None);
            return payload is null || payload->Delivery == false ? null : new ReadOnlySpan<byte>(payload->Data, payload->DataSize).ToArray();
        }
    }

    public static void PayloadText(string type, string text) => SetPayload(type, Encoding.UTF8.GetBytes(text));

    /// <summary>
    /// The payload of this type while it hovers over the target (<paramref name="dropped"/> false) and when it is let go (true), or null when there is none. ImGui draws no rectangle around the target:
    /// the caller shows where it would land.
    /// </summary>
    public static byte[]? PeekPayload(string type, out bool dropped)
    {
        fixed (byte* name = Utf8.ToZeroTerminated(type))
        {
            ImGuiPayload* payload = ImGui.AcceptDragDropPayload(name, ImGuiDragDropFlags.AcceptBeforeDelivery | ImGuiDragDropFlags.AcceptNoDrawDefaultRect);
            dropped = payload is not null && payload->Delivery == true;
            return payload is null ? null : new ReadOnlySpan<byte>(payload->Data, payload->DataSize).ToArray();
        }
    }

    public static string? AcceptText(string type) => AcceptPayload(type) is { } bytes ? Encoding.UTF8.GetString(bytes) : null;

    public static void PayloadId(string type, ulong id) => SetPayload(type, BitConverter.GetBytes(id));

    public static ulong? AcceptId(string type) => AcceptPayload(type) is { Length: 8 } bytes ? BitConverter.ToUInt64(bytes) : null;

    // ---- Input ----

    public static bool KeyPressed(ImGuiKey key, bool repeat = false) => ImGui.IsKeyPressedBool(key, repeat);

    public static bool KeyDown(ImGuiKey key) => ImGui.IsKeyDownNil(key);

    public static bool Ctrl => ImGui.IsKeyDownNil(ImGuiKey.ImGuiKeyLeftCtrl) || ImGui.IsKeyDownNil(ImGuiKey.ImGuiKeyRightCtrl);

    public static bool Shift => ImGui.IsKeyDownNil(ImGuiKey.ImGuiKeyLeftShift) || ImGui.IsKeyDownNil(ImGuiKey.ImGuiKeyRightShift);

    public static bool MouseDown(ImGuiMouseButton button) => ImGui.IsMouseDownNil(button);

    public static bool MouseClicked(ImGuiMouseButton button) => ImGui.IsMouseClickedBool(button, false);

    public static bool MouseDoubleClicked(ImGuiMouseButton button) => ImGui.IsMouseDoubleClickedNil(button);

    public static bool MouseReleased(ImGuiMouseButton button) => ImGui.IsMouseReleasedNil(button);

    /// <summary>A field is being typed in.</summary>
    public static bool WantsTextInput => ImGui.GetIONil()->WantTextInput;

    /// <summary>What is remembered from frame to frame, for each window of the editor (each ImGui context has its own popups, keyboard and count of frames).</summary>
    internal sealed class WindowState
    {
        public bool KeyboardNavigation;
        public bool PopupWasOpen;
        public bool PopupJustClosed;
        public int OverDialog = -2;
        public int EscapeTaken = -2;
    }

    private static readonly System.Collections.Generic.Dictionary<nint, WindowState> s_states = [];

    /// <summary>The state of the window that is being drawn.</summary>
    internal static WindowState State
    {
        get
        {
            var context = (nint)ImGui.GetCurrentContext();
            if (!s_states.TryGetValue(context, out WindowState? state))
            {
                s_states[context] = state = new WindowState();
            }

            return state;
        }
    }

    /// <summary>Forgets the state of a window: the next context may be made at the same address.</summary>
    internal static void Forget(ImGuiContext* context) => _ = s_states.Remove((nint)context);

    /// <summary>
    /// Makes this frame's press of the left button one that nothing answers: no widget is clicked and no window comes to the front. For the second click of a double click on something that the first one has closed, which would
    /// land on what was behind it. Call it right after the frame began.
    /// </summary>
    public static void SwallowClick()
    {
        ImGuiIO* io = ImGui.GetIONil();
        io->MouseClicked[0] = false;
        io->MouseDoubleClicked[0] = false;
        io->MouseClickedCount[0] = 0;
        io->MouseDownDuration[0] = MathF.Max(io->MouseDownDuration[0], 1e-6f);
    }

    /// <summary>The person is navigating with the keyboard (see <see cref="HideNavCursorWhileMouseIsUsed"/>).</summary>
    public static bool KeyboardNavigation => State.KeyboardNavigation;

    /// <summary>
    /// Hides the rectangle ImGui draws on the widget the keyboard would act on, unless the person is navigating with the keyboard: that is from the frame a key that moves through the widgets goes down (Tab, the arrows, Enter, Space) until the
    /// mouse is used (a click, a drag, a move of the pointer, the wheel). So a mouse user never sees it, whatever ImGui does behind them (a drag and drop, a popup closing and handing the focus back, a click that leaves it on a row),
    /// and a keyboard user does. Call once per frame, after the frame began.
    /// </summary>
    public static void HideNavCursorWhileMouseIsUsed()
    {
        ImGuiIO* io = ImGui.GetIONil();
        bool mouse = io->MouseDelta.X != 0f || io->MouseDelta.Y != 0f || io->MouseWheel != 0f || MouseDown(ImGuiMouseButton.Left) || MouseDown(ImGuiMouseButton.Right) || MouseDown(ImGuiMouseButton.Middle);
        bool keys = KeyPressed(ImGuiKey.ImGuiKeyTab, true) || KeyPressed(ImGuiKey.ImGuiKeyLeftArrow, true) || KeyPressed(ImGuiKey.ImGuiKeyRightArrow, true) || KeyPressed(ImGuiKey.ImGuiKeyUpArrow, true)
            || KeyPressed(ImGuiKey.ImGuiKeyDownArrow, true) || KeyPressed(ImGuiKey.ImGuiKeyEnter) || KeyPressed(ImGuiKey.ImGuiKeySpace);
        if (keys)
        {
            State.KeyboardNavigation = true;
        }
        else if (mouse)
        {
            State.KeyboardNavigation = false;
        }

        if (!State.KeyboardNavigation)
        {
            ImGui.SetNavCursorVisible(false);
        }
    }

    public static bool AnyPopupOpen() => ImGui.IsPopupOpenStr(null, ImGuiPopupFlags.AnyPopup);


    /// <summary>
    /// A popup was open until this frame: the key that closed it (Escape, which ImGui answers when the frame begins) is spent, and is not also a shortcut of the panel under it. Kept by <see cref="NotePopups"/>.
    /// </summary>
    public static bool PopupJustClosed => State.PopupJustClosed;

    /// <summary>Remembers whether a popup is open, for <see cref="PopupJustClosed"/>. Call once per frame, after the frame began.</summary>
    public static void NotePopups()
    {
        bool open = AnyPopupOpen();
        WindowState state = State;
        state.PopupJustClosed = state.PopupWasOpen && !open;
        state.PopupWasOpen = open;
    }

    /// <summary>
    /// Begins the dialog <paramref name="title"/> that <see cref="OpenPopup"/> opened, as large as what is in it and in the middle of the window: true while it is open (then <see cref="EndPopup"/>). Escape closes it, which ImGui
    /// does for menus only: <paramref name="escaped"/> is then called, for a dialog that has more to do than to close.
    /// </summary>
    public static bool Modal(string title, Action? escaped = null)
    {
        // ImGui puts it there once, before the dialog has the size of what is in it.
        ImGuiViewport* main = ImGui.GetMainViewport();
        ImGui.SetNextWindowPos(new ImVec2 { X = main->Pos.X + (main->Size.X * 0.5f), Y = main->Pos.Y + (main->Size.Y * 0.5f) }, ImGuiCond.Always, new ImVec2 { X = 0.5f, Y = 0.5f });
        fixed (byte* name = Weft.Interop.Utf8.ToZeroTerminated(title))
        {
            if (!ImGui.BeginPopupModal(name, null, ImGuiWindowFlags.AlwaysAutoResize))
            {
                return false;
            }
        }

        // A list that is open over the dialog takes the key for itself, and ImGui has closed it by now.
        int frame = ImGui.GetFrameCount();
        if (ImGui.IsPopupOpenStr(null, ImGuiPopupFlags.AnyPopupId))
        {
            State.OverDialog = frame;
        }

        if (!KeyPressed(ImGuiKey.ImGuiKeyEscape) || frame - State.OverDialog is 0 or 1)
        {
            return true;
        }

        ClosePopup();
        EndPopup();
        escaped?.Invoke();
        return false;
    }
}
