using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text;
using Weft.Core.Numerics;
using Weft.DevTools;
using Weft.Editor.Icons;
using Weft.Native.CImGui;

namespace Weft.Editor.Curves;

/// <summary>
/// The picture of a curve in the Curve Editor, and what the mouse does in it: a key and the handles of its slopes are dragged, a drag on nothing selects what is in the box, the middle and the right button move the picture and the
/// wheel zooms at the pointer.
/// </summary>
internal sealed unsafe class CurveCanvas
{
    private const float PickPoints = 8f;
    private const float HandlePoints = 56f;
    private const float DragPoints = 3f;
    private const float Margin = 0.12f;

    private CurveFrame? _frame;
    private Grab _grab;
    private int _key = -1; // the key that is held, or whose handle is
    private Vector2 _from; // where the button went down
    private bool _moved;
    private IReadOnlyList<CurveKey> _keys = [];
    private HashSet<int> _held = [];
    private (float Time, float Value) _menuAt;
    private bool _menuOnCurve;

    private enum Grab
    {
        None,
        Keys,
        SlopeBefore,
        SlopeAfter,
        Box,
        Picture,
    }

    /// <summary>What the picture shows and where on the screen it is, or null before it was drawn.</summary>
    public CurveFrame? Frame => _frame;

    /// <summary>Shows the whole curve again when it is drawn next.</summary>
    public void Reset() => _frame = null;

    /// <summary>Shows the selected keys, or the whole curve when there are not two.</summary>
    public void FrameSelection(CurveEditorModel model)
    {
        if (_frame is { } frame && model.Curve is { } curve)
        {
            _frame = CurveFrame.Of(curve, frame.At, frame.Size, Margin, model.Selected.Count > 1 ? model.Selected : null);
        }
    }

    /// <summary>Draws the picture over what is left of the window, and takes the mouse.</summary>
    public void Draw(EditorIcons? icons, CurveEditorModel model)
    {
        Curve curve = model.Curve!;
        Vector2 at = Gui.CursorScreen;
        Vector2 size = Vector2.Max(Gui.Available, new Vector2(16f));
        _ = Gui.InvisibleButton("##curve", size, ImGuiButtonFlags.MouseButtonLeft | ImGuiButtonFlags.MouseButtonMiddle | ImGuiButtonFlags.MouseButtonRight);
        bool hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.None);
        CurveFrame frame = _frame is { } last ? last with { At = at, Size = size } : CurveFrame.Of(curve, at, size, Margin);
        if (_grab == Grab.None)
        {
            Wheel(hovered, ref frame);
        }

        (Grab part, int key) = hovered && _grab == Grab.None ? Under(model, curve, frame) : (_grab, _key);
        Mouse(model, curve, hovered, part, key, ref frame);
        _frame = frame;
        curve = model.Curve!;

        ImDrawList* draw = ImGui.GetWindowDrawList();
        ImGui.PushClipRect(Gui.V(at), Gui.V(at + size), true);
        ImGui.ImDrawListAddRectFilled(draw, Gui.V(at), Gui.V(at + size), EditorTheme.PreviewWell, 0f, ImDrawFlags.None);
        DrawGrid(draw, frame, curve);
        DrawLine(draw, frame, curve, EditorTheme.AccentPacked, Gui.Scaled(2f), outside: true);
        if (_grab == Grab.Keys && _moved)
        {
            key = model.OnlySelected; // it may have passed others
        }

        DrawKeys(draw, frame, model, curve, part, key);
        if (_grab == Grab.Box && _moved)
        {
            var a = Vector2.Min(_from, Gui.Mouse);
            var b = Vector2.Max(_from, Gui.Mouse);
            ImGui.ImDrawListAddRectFilled(draw, Gui.V(a), Gui.V(b), Faded(EditorTheme.AccentPacked, 0.15f), 0f, ImDrawFlags.None);
            ImGui.ImDrawListAddRect(draw, Gui.V(a), Gui.V(b), EditorTheme.AccentPacked, 0f, 1f, ImDrawFlags.None);
        }

        DrawReadout(draw, frame, curve, hovered, part, key);
        ImGui.PopClipRect();
        Menu(icons, model);
    }

    // ---- The mouse -----------------------------------------------------------------------------------------------------------------------

    private static void Wheel(bool hovered, ref CurveFrame frame)
    {
        float wheel = hovered ? ImGui.GetIONil()->MouseWheel + ImGui.GetIONil()->MouseWheelH : 0f; // Shift turns the wheel sideways on some systems
        if (wheel != 0f)
        {
            double by = Math.Pow(1.15, wheel);
            frame = frame.Zoom(Gui.Mouse, Gui.Ctrl ? 1 : by, Gui.Shift ? 1 : by);
        }
    }

    // The key or the handle under the pointer: a handle first, as it is over its key's line.
    private static (Grab Part, int Key) Under(CurveEditorModel model, Curve curve, in CurveFrame frame)
    {
        Vector2 mouse = Gui.Mouse;
        float near = Gui.Scaled(PickPoints);
        (Grab Part, int Key) found = (Grab.None, -1);
        void Try(Vector2 place, Grab part, int index)
        {
            float distance = Vector2.Distance(mouse, place);
            if (distance < near)
            {
                near = distance;
                found = (part, index);
            }
        }

        for (int i = 0; i < curve.Keys.Count; i++)
        {
            Try(frame.ToScreen(curve.Keys[i].Time, curve.Keys[i].Value), Grab.Keys, i);
        }

        foreach (int i in model.Selected)
        {
            if (HasSlope(curve, i, after: false))
            {
                Try(HandleOf(curve, i, after: false, frame), Grab.SlopeBefore, i);
            }

            if (HasSlope(curve, i, after: true))
            {
                Try(HandleOf(curve, i, after: true, frame), Grab.SlopeAfter, i);
            }
        }

        return found;
    }

    private void Mouse(CurveEditorModel model, Curve curve, bool hovered, Grab part, int key, ref CurveFrame frame)
    {
        Vector2 mouse = Gui.Mouse;
        (double time, double value) = frame.ToCurve(mouse);
        if (part is Grab.Keys or Grab.SlopeBefore or Grab.SlopeAfter)
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        }

        if (hovered && _grab == Grab.None)
        {
            if (Gui.MouseDoubleClicked(ImGuiMouseButton.Left) && part == Grab.None)
            {
                if (!model.ReadOnly)
                {
                    Add(model, curve, frame, mouse);
                }

                return;
            }

            if (Gui.MouseClicked(ImGuiMouseButton.Left))
            {
                bool add = Gui.Ctrl || Gui.Shift;
                Begin(part == Grab.None ? Grab.Box : part, key, mouse, curve);
                if (part == Grab.Keys && (add || !model.IsSelected(key)))
                {
                    model.Select(key, add);
                }

                _held = [.. model.Selected];
            }
            else if (Gui.MouseClicked(ImGuiMouseButton.Middle) || Gui.MouseClicked(ImGuiMouseButton.Right))
            {
                Begin(Grab.Picture, key, mouse, curve);
            }
        }

        if (_grab == Grab.None)
        {
            return;
        }

        _moved |= Vector2.Distance(mouse, _from) >= DragPoints;
        if (_moved && !model.ReadOnly)
        {
            Drag(model, curve, frame, mouse, time, value);
        }

        if (_grab == Grab.Picture)
        {
            var delta = Gui.N(ImGui.GetIONil()->MouseDelta);
            if (_moved && delta != Vector2.Zero)
            {
                frame = frame.Pan(delta);
            }

            if (Gui.MouseReleased(ImGuiMouseButton.Right) && !_moved)
            {
                OpenMenu(model, curve, frame, mouse);
            }
        }

        bool down = _grab == Grab.Picture ? Gui.MouseDown(ImGuiMouseButton.Middle) || Gui.MouseDown(ImGuiMouseButton.Right) : Gui.MouseDown(ImGuiMouseButton.Left);
        if (!down)
        {
            End(model, frame, mouse);
        }
    }

    private void Begin(Grab grab, int key, Vector2 mouse, Curve curve)
    {
        _grab = grab;
        _key = key;
        _from = mouse;
        _moved = false;
        _keys = curve.Keys;
    }

    private void End(CurveEditorModel model, in CurveFrame frame, Vector2 mouse)
    {
        if (_grab == Grab.Box)
        {
            bool add = Gui.Ctrl || Gui.Shift;
            if (_moved)
            {
                (double fromTime, double fromValue) = frame.ToCurve(_from);
                (double toTime, double toValue) = frame.ToCurve(mouse);
                model.SelectWithin(fromTime, toTime, fromValue, toValue, add);
            }
            else if (!add)
            {
                model.ClearSelection();
            }
        }
        else if (_grab == Grab.Keys && !_moved && !(Gui.Ctrl || Gui.Shift))
        {
            model.Select(_key); // a click on one of several leaves that one
        }

        model.Commit();
        _grab = Grab.None;
        _key = -1;
    }

    private void Drag(CurveEditorModel model, Curve curve, in CurveFrame frame, Vector2 mouse, double time, double value)
    {
        if (_grab == Grab.Keys)
        {
            // It goes with the pointer as it was taken hold of; with Ctrl the key that is held lies on the grid, and with Shift it keeps its time or its value.
            CurveKey held = _keys[_key];
            Vector2 moved = mouse - _from;
            if (Gui.Shift)
            {
                moved = MathF.Abs(moved.X) > MathF.Abs(moved.Y) ? moved with { Y = 0f } : moved with { X = 0f };
            }

            double toTime = held.Time + (moved.X / frame.Size.X * frame.TimeSpan);
            double toValue = held.Value - (moved.Y / frame.Size.Y * frame.ValueSpan);
            if (Gui.Ctrl)
            {
                (double timeStep, double valueStep) = Steps(frame);
                toTime = Math.Round(toTime / timeStep) * timeStep;
                toValue = Math.Round(toValue / valueStep) * valueStep;
            }

            float byTime = moved.X == 0f ? 0f : CurveFrame.Round(toTime, frame.TimeSpan, frame.Size.X) - held.Time;
            float byValue = moved.Y == 0f ? 0f : CurveFrame.Round(toValue, frame.ValueSpan, frame.Size.Y) - held.Value;
            model.Preview(() => _ = model.Move(_keys, _held, byTime, byValue));
        }
        else if (_grab is Grab.SlopeBefore or Grab.SlopeAfter && _key < curve.Keys.Count)
        {
            CurveKey key = curve.Keys[_key];
            bool after = _grab == Grab.SlopeAfter;
            double away = Math.Max(after ? time - key.Time : key.Time - time, frame.TimeSpan / frame.Size.X * 0.5); // it cannot turn over to the other side
            double rise = after ? value - key.Value : key.Value - value;
            double most = frame.ValueSpan / frame.TimeSpan * 200;
            float slope = CurveFrame.Round(Math.Clamp(rise / away, -most, most), frame.ValueSpan / frame.TimeSpan, 100f);
            bool both = !ImGui.GetIONil()->KeyAlt && _keys[_key].InTangent == _keys[_key].OutTangent; // one that has no corner gets one with Alt
            model.Preview(() => _ = model.SetSlopesOf(_key, both || !after ? slope : null, both || after ? slope : null));
        }
    }

    private static bool OnCurve(Curve curve, in CurveFrame frame, Vector2 place) =>
        MathF.Abs(frame.ToScreen(0, curve.Evaluate(frame.ToCurve(place).Time)).Y - place.Y) < Gui.Scaled(PickPoints);

    private static void Add(CurveEditorModel model, Curve curve, in CurveFrame frame, Vector2 place)
    {
        (double time, double value) = frame.ToCurve(place);
        _ = model.AddKey(CurveFrame.Round(time, frame.TimeSpan, frame.Size.X), OnCurve(curve, frame, place) ? null : CurveFrame.Round(value, frame.ValueSpan, frame.Size.Y));
    }

    // ---- The menu ------------------------------------------------------------------------------------------------------------------------

    private void OpenMenu(CurveEditorModel model, Curve curve, in CurveFrame frame, Vector2 mouse)
    {
        if (_key >= 0 && !model.IsSelected(_key))
        {
            model.Select(_key);
        }

        (double time, double value) = frame.ToCurve(mouse);
        _menuAt = (CurveFrame.Round(time, frame.TimeSpan, frame.Size.X), CurveFrame.Round(value, frame.ValueSpan, frame.Size.Y));
        _menuOnCurve = OnCurve(curve, frame, mouse);
        Gui.OpenPopup("curve menu");
    }

    private void Menu(EditorIcons? icons, CurveEditorModel model)
    {
        if (!Gui.BeginPopup("curve menu"))
        {
            return;
        }

        bool can = !model.ReadOnly;
        bool some = can && model.Selected.Count > 0;
        if (IconUi.MenuItem(icons, IconId.New, "Add a key", enabled: can))
        {
            _ = model.AddKey(_menuAt.Time, _menuOnCurve ? null : _menuAt.Value);
        }

        if (IconUi.MenuItem(icons, IconId.Delete, "Delete", "Delete", enabled: some))
        {
            _ = model.RemoveSelected();
        }

        ImGui.Separator();
        for (int i = 0; i < CurveInspectorView.InterpolationNames.Count; i++)
        {
            bool all = some && Every(model, (CurveInterpolation)i);
            if (Gui.MenuItem(CurveInspectorView.InterpolationNames[i] + " to the next", selected: all, enabled: some))
            {
                _ = model.SetInterpolation((CurveInterpolation)i);
            }
        }

        ImGui.Separator();
        if (Gui.MenuItem("Smooth at the key", enabled: some))
        {
            _ = model.SetSlopes(CurveSlopes.Smooth);
        }

        if (Gui.MenuItem("Level at the key", enabled: some))
        {
            _ = model.SetSlopes(CurveSlopes.Flat);
        }

        if (Gui.MenuItem("Pointed at the key", enabled: some))
        {
            _ = model.SetSlopes(CurveSlopes.Straight);
        }

        Gui.EndPopup();
    }

    private static bool Every(CurveEditorModel model, CurveInterpolation interpolation)
    {
        foreach (int i in model.Selected)
        {
            if (model.Curve!.Keys[i].Interpolation != interpolation)
            {
                return false;
            }
        }

        return true;
    }

    // ---- The picture ---------------------------------------------------------------------------------------------------------------------

    private static (double Time, double Value) Steps(in CurveFrame frame) =>
        (CurveFrame.Step(frame.TimeSpan, frame.Size.X, Gui.Scaled(70f)), CurveFrame.Step(frame.ValueSpan, frame.Size.Y, Gui.Scaled(44f)));

    private static void DrawGrid(ImDrawList* draw, in CurveFrame frame, Curve curve)
    {
        uint line = Faded(EditorTheme.TextMuted, 0.16f);
        uint zero = Faded(EditorTheme.TextMuted, 0.55f);
        Vector2 at = frame.At;
        Vector2 end = at + frame.Size;

        // The part between the first and the last key is a little lighter: outside it, the curve does what is said of it there.
        float from = frame.ToScreen(curve.StartTime, 0).X;
        float to = frame.ToScreen(curve.EndTime, 0).X;
        ImGui.ImDrawListAddRectFilled(draw, new ImVec2 { X = from, Y = at.Y }, new ImVec2 { X = to, Y = end.Y }, Faded(EditorTheme.TextMuted, 0.06f), 0f, ImDrawFlags.None);

        (double timeStep, double valueStep) = Steps(frame);
        float pad = Gui.Scaled(4f);
        float text = ImGui.GetTextLineHeight();
        (long first, int count) = CurveFrame.Lines(frame.Value, frame.ValueSpan, valueStep);
        for (long i = first; i < first + count; i++)
        {
            float y = MathF.Round(frame.ToScreen(0, i * valueStep).Y);
            ImGui.ImDrawListAddLineH(draw, at.X, end.X, y, i == 0 ? zero : line, 1f, ImDrawFlags.None);
            if (y < end.Y - (text * 1.8f))
            {
                Write(draw, new Vector2(at.X + pad, y - text), CurveFrame.Label(i * valueStep, valueStep), EditorTheme.TextMuted);
            }
        }

        (first, count) = CurveFrame.Lines(frame.Time, frame.TimeSpan, timeStep);
        for (long i = first; i < first + count; i++)
        {
            float x = MathF.Round(frame.ToScreen(i * timeStep, 0).X);
            ImGui.ImDrawListAddLineV(draw, x, at.Y, end.Y, i == 0 ? zero : line, 1f, ImDrawFlags.None);
            Write(draw, new Vector2(x + pad, end.Y - text - (pad * 0.5f)), CurveFrame.Label(i * timeStep, timeStep), EditorTheme.TextMuted);
        }
    }

    /// <summary>Draws the line of <paramref name="curve"/> over the width of <paramref name="frame"/>; with <paramref name="outside"/> also, fainter, where it is before and after its keys.</summary>
    internal static void DrawLine(ImDrawList* draw, in CurveFrame frame, Curve curve, uint color, float thickness, bool outside)
    {
        float left = frame.At.X;
        float right = left + frame.Size.X;
        float start = Math.Clamp(frame.ToScreen(curve.StartTime, 0).X, left, right);
        float end = Math.Clamp(frame.ToScreen(curve.EndTime, 0).X, left, right);
        if (outside)
        {
            Strip(draw, frame, curve, left, start, Faded(color, 0.45f), thickness);
            Strip(draw, frame, curve, end, right, Faded(color, 0.45f), thickness);
        }

        Strip(draw, frame, curve, start, end, color, thickness);
    }

    // The curve at every other point across, and at each of its keys: a corner is where it is, and a jump goes straight up.
    private static void Strip(ImDrawList* draw, in CurveFrame frame, Curve curve, float from, float to, uint color, float thickness)
    {
        if (to - from < 0.5f)
        {
            return;
        }

        var points = new List<ImVec2>((int)((to - from) / 2f) + 8);
        IReadOnlyList<CurveKey> keys = curve.Keys;
        int key = 0;
        while (key < keys.Count && frame.ToScreen(keys[key].Time, 0).X <= from)
        {
            key++;
        }

        for (float x = from; ; x = MathF.Min(x + 2f, to))
        {
            for (; key < keys.Count && frame.ToScreen(keys[key].Time, 0).X <= x; key++)
            {
                if (key > 0 && keys[key - 1].Interpolation == CurveInterpolation.Constant)
                {
                    points.Add(Gui.V(frame.ToScreen(keys[key].Time, keys[key - 1].Value)));
                }

                points.Add(Gui.V(frame.ToScreen(keys[key].Time, keys[key].Value)));
            }

            double time = frame.ToCurve(new Vector2(x, 0f)).Time;
            points.Add(Gui.V(new Vector2(x, frame.ToScreen(0, curve.Evaluate(time)).Y)));
            if (x >= to)
            {
                break;
            }
        }

        fixed (ImVec2* all = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(points))
        {
            ImGui.ImDrawListAddPolyline(draw, all, points.Count, color, thickness, ImDrawFlags.None);
        }
    }

    private static bool HasSlope(Curve curve, int key, bool after) =>
        after ? key < curve.Keys.Count - 1 && curve.Keys[key].Interpolation == CurveInterpolation.Cubic : key > 0 && curve.Keys[key - 1].Interpolation == CurveInterpolation.Cubic;

    // The end of a handle, as far from its key on the screen whatever the slope and the zoom.
    private static Vector2 HandleOf(Curve curve, int index, bool after, in CurveFrame frame)
    {
        CurveKey key = curve.Keys[index];
        float slope = after ? key.OutTangent : key.InTangent;
        var way = Vector2.Normalize(new Vector2(1f, (float)Math.Clamp(-slope * (frame.TimeSpan / frame.Size.X) / (frame.ValueSpan / frame.Size.Y), -1e4, 1e4)));
        return frame.ToScreen(key.Time, key.Value) + (way * Gui.Scaled(HandlePoints) * (after ? 1f : -1f));
    }

    private static void DrawKeys(ImDrawList* draw, in CurveFrame frame, CurveEditorModel model, Curve curve, Grab part, int over)
    {
        uint text = EditorTheme.Text.ToAbgr();
        uint handle = Faded(text, 0.7f);
        foreach (int i in model.Selected)
        {
            Vector2 at = frame.ToScreen(curve.Keys[i].Time, curve.Keys[i].Value);
            foreach (bool after in (ReadOnlySpan<bool>)[false, true])
            {
                if (HasSlope(curve, i, after))
                {
                    Vector2 end = HandleOf(curve, i, after, frame);
                    bool marked = over == i && part == (after ? Grab.SlopeAfter : Grab.SlopeBefore);
                    ImGui.ImDrawListAddLine(draw, Gui.V(at), Gui.V(end), handle, 1f, ImDrawFlags.None);
                    ImGui.ImDrawListAddCircleFilled(draw, Gui.V(end), Gui.Scaled(marked ? 5f : 4f), marked ? EditorTheme.AccentPacked : text, 0);
                }
            }
        }

        for (int i = 0; i < curve.Keys.Count; i++)
        {
            Vector2 at = frame.ToScreen(curve.Keys[i].Time, curve.Keys[i].Value);
            float half = Gui.Scaled(over == i && part == Grab.Keys ? 6.5f : 5f);
            bool selected = model.IsSelected(i);
            ImGui.ImDrawListAddNgonFilled(draw, Gui.V(at), half + 1.5f, EditorTheme.PreviewWell, 4);
            ImGui.ImDrawListAddNgonFilled(draw, Gui.V(at), half, selected ? text : EditorTheme.AccentPacked, 4);
        }
    }

    // What the pointer is at, in the corner: the key that is held or under it, else the curve at that time.
    private static void DrawReadout(ImDrawList* draw, in CurveFrame frame, Curve curve, bool hovered, Grab part, int key)
    {
        if (!hovered && part == Grab.None)
        {
            return;
        }

        string text;
        if (part == Grab.Keys && (uint)key < (uint)curve.Keys.Count)
        {
            text = $"{CurveInspectorView.Text(curve.Keys[key].Time)}   {CurveInspectorView.Text(curve.Keys[key].Value)}";
        }
        else if (part is Grab.SlopeBefore or Grab.SlopeAfter && (uint)key < (uint)curve.Keys.Count)
        {
            text = $"Slope {CurveInspectorView.Text(part == Grab.SlopeAfter ? curve.Keys[key].OutTangent : curve.Keys[key].InTangent)}";
        }
        else
        {
            double time = frame.ToCurve(Gui.Mouse).Time;
            double value = curve.Evaluate(time);
            text = $"{CurveFrame.Label(time, frame.TimeSpan / 1000)}   {CurveFrame.Label(value, frame.ValueSpan / 1000)}";
            if (part == Grab.None)
            {
                ImGui.ImDrawListAddCircle(draw, Gui.V(frame.ToScreen(time, value)), Gui.Scaled(3.5f), EditorTheme.Text.ToAbgr(), 0, 1f, ImDrawFlags.None);
            }
        }

        float width = IconUi.TextWidth(text);
        var at = new Vector2(frame.At.X + frame.Size.X - width - Gui.Scaled(10f), frame.At.Y + Gui.Scaled(6f));
        ImGui.ImDrawListAddRectFilled(draw, Gui.V(at - Gui.Scaled(5f, 2f)), Gui.V(at + new Vector2(width, ImGui.GetTextLineHeight()) + Gui.Scaled(5f, 2f)), Faded(EditorTheme.PreviewWell, 0.85f), 2f, ImDrawFlags.None);
        Write(draw, at, text, EditorTheme.Text.ToAbgr());
    }

    /// <summary>Draws <paramref name="curve"/> small, without keys or numbers: what a list and the Inspector show of it.</summary>
    internal static void DrawSmall(ImDrawList* draw, Curve curve, Vector2 at, Vector2 size)
    {
        ImGui.ImDrawListAddRectFilled(draw, Gui.V(at), Gui.V(at + size), EditorTheme.PreviewWell, 0f, ImDrawFlags.None);
        ImGui.PushClipRect(Gui.V(at), Gui.V(at + size), true);
        DrawLine(draw, CurveFrame.Of(curve, at, size, Margin), curve, EditorTheme.AccentPacked, Gui.Scaled(1.5f), outside: false);
        ImGui.PopClipRect();
    }

    internal static void Write(ImDrawList* draw, Vector2 at, string text, uint color)
    {
        fixed (byte* bytes = Encoding.UTF8.GetBytes(text + "\0"))
        {
            ImGui.ImDrawListAddTextVec2(draw, Gui.V(at), color, bytes, null);
        }
    }

    private static uint Faded(uint color, float alpha) => (color & 0x00FFFFFF) | ((uint)(((color >> 24) & 0xFF) * alpha) << 24);
}
