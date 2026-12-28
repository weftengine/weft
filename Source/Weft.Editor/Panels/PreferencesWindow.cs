using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Weft.DevTools;
using Weft.Editor.Editing;
using Weft.Editor.Icons;
using Weft.Editor.Input;
using Weft.Interop;
using Weft.Native.CImGui;

namespace Weft.Editor.Panels;

/// <summary>
/// <b>Edit &gt; Preferences</b>: a floating window with three pages. <i>Interface</i> (its size, the theme and the accent) and <i>Viewport</i> (camera speed, gizmo space and snap steps) edit the values that are kept in <c>preferences.xml</c>, <i>Shortcuts</i> lists
/// every action with its chord and rebinds it (<see cref="KeyBindingEditor"/> does the work; this class only draws it). It works with or without an open project.
/// </summary>
public sealed unsafe partial class PreferencesWindow(EditorPreferences preferences, Keymap keymap, GizmoSettings gizmo, IKeyState keys)
{
    private static Vector4 Red => EditorTheme.Error.ToVector4();
    private static Vector4 Grey => EditorTheme.TextMutedColor.ToVector4();

    private readonly KeyBindingEditor _editor = new(keymap);
    private bool _open;
    private int _section;
    private string _keyFilter = "";

    /// <summary>The editor's icons for the tabs and the buttons; null for text alone.</summary>
    public EditorIcons? Icons { get; init; }

    /// <summary>The window is shown.</summary>
    public bool IsOpen => _open;

    /// <summary>Shows the window (focused when it is already open).</summary>
    public void Show() => _open = true;

    /// <summary>True while the Keys tab waits for a key: the editor's own shortcuts are off meanwhile (<see cref="Keymap.Suspended"/>).</summary>
    public bool Capturing => _editor.Capturing is not null;

    /// <summary>Draws the window if it is open and takes the key it waits for; call it every frame.</summary>
    public void Draw()
    {
        if (!_open)
        {
            if (Capturing)
            {
                _editor.Cancel();
            }

            return;
        }

        _ = _editor.Poll(keys);
        EditorUi.PlaceDialog(720f, 540f);
        if (Ui.Begin("Preferences", ref _open, ImGuiWindowFlags.NoDocking))
        {
            float footerH = ImGui.GetFrameHeightWithSpacing() + Gui.Scaled(10f);
            float bodyH = MathF.Max(Gui.Scaled(120f), Gui.Available.Y - footerH);
            EditorUi.BeginPageList("##prefs_nav", bodyH);
            DrawNavItem(IconId.Preferences, "Interface", 0);
            DrawNavItem(IconId.Camera, "Viewport", 1);
            DrawNavItem(IconId.Keys, "Shortcuts", 2);
            EditorUi.EndPageList();

            if (_section != 2 && Capturing)
            {
                _editor.Cancel();
            }

            if (Gui.BeginChild("##prefs_body", new Vector2(0f, bodyH), ImGuiChildFlags.AlwaysUseWindowPadding, ImGuiWindowFlags.None))
            {
                switch (_section)
                {
                    case 0:
                        DrawAppearanceSection();
                        break;
                    case 1:
                        DrawViewportSection();
                        break;
                    case 2:
                        DrawKeys();
                        break;
                }
            }

            Gui.EndChild();

            Ui.Separator();
            if (IconUi.Button(Icons, IconId.Undo, "Reset to defaults"))
            {
                preferences.ResetValues();
                preferences.ApplyTo(gizmo);
            }

            Gui.SameLine(Gui.Scaled(12f));
            ImGui.AlignTextToFramePadding();
            ImGui.PushStyleColorU32(ImGuiCol.Text, EditorTheme.TextMuted);
            EditorUi.CutText(preferences.FilePath is null ? "These preferences are not saved." : preferences.Persistent ? "Saved in " + DisplayPath.Of(preferences.FilePath) : "Not saved in this run: " + DisplayPath.Of(preferences.FilePath) + " could not be read.");
            ImGui.PopStyleColor(1);
        }

        if (!Capturing)
        {
            EditorUi.EscapeCloses(ref _open);
        }

        Ui.End();
        if (!_open && Capturing)
        {
            _editor.Cancel();
        }
    }

    private void DrawNavItem(IconId icon, string label, int index)
    {
        if (EditorUi.PageRow(Icons, icon, label, _section == index))
        {
            _section = index;
        }
    }

    private void DrawAppearanceSection()
    {
        float uiScale = (float)preferences.UiScale;
        if (Gui.DragFloat(Gui.Field("Size of the interface"), ref uiScale, 0.01f, 0.5f, 3f, "%.2f x"))
        {
            preferences.UiScale = uiScale;
        }

        DrawAppearance();
    }

    private void DrawViewportSection()
    {
        Gui.SeparatorText("Camera");
        float speed = (float)preferences.CameraSpeed;
        if (Gui.DragFloat(Gui.Field("Fly speed"), ref speed, 0.1f, 0.5f, 200f, "%.1f m/s"))
        {
            preferences.CameraSpeed = speed;
        }

        Gui.Tooltip("How fast WASD flies while the right mouse button is held. Shift is three times as fast.");

        Gui.SeparatorText("Gizmo");
        bool world = gizmo.World;
        if (Gui.FieldCheckbox("World space", ref world))
        {
            gizmo.World = world;
        }

        int pivot = (int)gizmo.Pivot;
        if (Ui.Combo(Gui.Field("Pivot"), ref pivot, "Center", "Active", "Individual"))
        {
            gizmo.Pivot = (PivotMode)pivot;
        }

        bool snap = gizmo.Snap;
        if (Gui.FieldCheckbox("Snap", ref snap))
        {
            gizmo.Snap = snap;
        }

        float move = gizmo.MoveStep;
        if (Gui.DragFloat(Gui.Field("Move step"), ref move, 0.01f, 0.001f, 1000f, "%.4g m"))
        {
            gizmo.MoveStep = move;
        }

        float rotate = gizmo.RotateStep;
        if (Gui.DragFloat(Gui.Field("Rotate step"), ref rotate, 0.1f, 0.01f, 180f, "%.4g°"))
        {
            gizmo.RotateStep = rotate;
        }

        float scale = gizmo.ScaleStep;
        if (Gui.DragFloat(Gui.Field("Scale step"), ref scale, 0.01f, 0.001f, 100f, "x %.4g"))
        {
            gizmo.ScaleStep = scale;
        }

        Gui.SeparatorText("Viewport");
        bool grid = gizmo.ShowGrid;
        if (Gui.FieldCheckbox("Grid", ref grid))
        {
            gizmo.ShowGrid = grid;
        }

        bool helpers = gizmo.ShowHelpers;
        if (Gui.FieldCheckbox("Icons and outlines", ref helpers))
        {
            gizmo.ShowHelpers = helpers;
        }

        bool gameCamera = gizmo.PreferGameCamera;
        if (Gui.FieldCheckbox("Game camera while playing", ref gameCamera))
        {
            gizmo.PreferGameCamera = gameCamera;
        }
    }

    private void DrawKeys()
    {
        float resetW = IconUi.ButtonWidth(Icons, IconId.Undo, "Reset all");
        float searchW = MathF.Max(Gui.Scaled(120f), Gui.Available.X - resetW - Gui.Scaled(12f));
        _ = EditorUi.SearchField(Icons, "##key_filter", ref _keyFilter, searchW, "Filter");
        Gui.SameLine(Gui.Scaled(8f));
        if (IconUi.Button(Icons, IconId.Undo, "Reset all"))
        {
            _editor.ResetAll();
        }

        if (_editor.Notice is { } notice)
        {
            ImGui.PushTextWrapPos(0f);
            Ui.TextColored(Red, notice);
            ImGui.PopTextWrapPos();
        }

        // A table for each place, under its name: the place is said once, and the names have the room.
        string keyFilter = _keyFilter.Trim();
        IEnumerable<BindingRow> shown = _editor.Rows().Where(row => keyFilter.Length == 0
            || row.Action.Label.Contains(keyFilter, StringComparison.OrdinalIgnoreCase)
            || row.Action.Id.Contains(keyFilter, StringComparison.OrdinalIgnoreCase)
            || row.Chords.Contains(keyFilter, StringComparison.OrdinalIgnoreCase));
        foreach (IGrouping<KeyContext, BindingRow> place in shown.GroupBy(row => row.Action.Context))
        {
            Ui.Spacing();
            string name = Keymap.Describe(place.Key);
            Gui.SeparatorText(name);
            if (!Ui.BeginTable("##keys_" + name, 3))
            {
                continue;
            }

            Column("Action", ImGuiTableColumnFlags.WidthStretch, 1f);
            Column("Shortcut", ImGuiTableColumnFlags.WidthStretch, 0.8f);
            Column("##buttons", ImGuiTableColumnFlags.WidthFixed, 0f);
            foreach (BindingRow row in place)
            {
                DrawBinding(row);
            }

            Ui.EndTable();
        }
    }

    // The name of an action, its shortcut as a field that a click begins to change, and the buttons to take it away and to have the first one back.
    private void DrawBinding(BindingRow row)
    {
        Gui.PushId(row.Action.Id);
        Ui.Row();
        ImGui.TableNextColumn();
        ImGui.AlignTextToFramePadding();
        EditorUi.CutText(row.Action.Label);
        ImGui.TableNextColumn();
        bool waits = _editor.Capturing == row.Action.Id;
        if (EditorUi.FieldButton("rebind", waits ? "Press a key..." : row.Chords, waits ? EditorTheme.AccentPacked : row.Conflicts.Count > 0 ? EditorTheme.Error.ToAbgr() : 0))
        {
            if (waits)
            {
                _editor.Cancel();
            }
            else
            {
                _editor.Begin(row.Action.Id);
            }
        }

        Gui.Tooltip(waits ? "Press the new shortcut. Escape gives up." : string.Join('\n', [.. row.Conflicts, "Click, then press the new shortcut"]));

        ImGui.TableNextColumn();
        if (EditorUi.ToolButton(Icons, IconId.Close, "clear", "No shortcut"))
        {
            _editor.Clear(row.Action.Id);
        }

        Gui.SameLine(0f);
        Gui.Disabled(row.IsDefault, () =>
        {
            if (EditorUi.ToolButton(Icons, IconId.Undo, "reset", "Back to the shortcut it had"))
            {
                _editor.Reset(row.Action.Id);
            }
        });
        Gui.PopId();
    }

    private static void Column(string label, ImGuiTableColumnFlags flags, float width)
    {
        fixed (byte* text = Utf8.ToZeroTerminated(label))
        {
            ImGui.TableSetupColumn(text, flags, width, 0);
        }
    }
}
