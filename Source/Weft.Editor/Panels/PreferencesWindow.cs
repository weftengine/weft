using System;
using System.Numerics;
using Weft.DevTools;
using Weft.Editor.Editing;
using Weft.Editor.Icons;
using Weft.Editor.Input;
using Weft.Interop;
using Weft.Native.CImGui;

namespace Weft.Editor.Panels;

/// <summary>
/// <b>Edit &gt; Preferences</b>: a floating window with two tabs. <i>General</i> edits the values that are kept in <c>preferences.xml</c> (camera speed, gizmo space and snap steps, the interface scale, the theme and the accent), <i>Keys</i> lists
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
        EditorUi.PlaceDialog(660f, 520f);
        if (Ui.Begin("Preferences", ref _open, ImGuiWindowFlags.NoDocking))
        {
            float footerH = ImGui.GetFrameHeightWithSpacing() + Gui.Scaled(10f);
            float bodyH = MathF.Max(Gui.Scaled(120f), Gui.Available.Y - footerH);
            float sidebarW = Gui.Scaled(175f);

            ImGui.PushStyleColorVec4(ImGuiCol.ChildBg, EditorTheme.ToolbarBg);
            if (Gui.BeginChild("##prefs_nav", new Vector2(sidebarW, bodyH), ImGuiChildFlags.AlwaysUseWindowPadding, ImGuiWindowFlags.None))
            {
                DrawNavItem(IconId.Preferences, "Interface", 0);
                DrawNavItem(IconId.Camera, "Viewport", 1);
                DrawNavItem(IconId.Keys, "Shortcuts", 2);
            }

            Gui.EndChild();
            ImGui.PopStyleColor(1);

            if (_section != 2 && Capturing)
            {
                _editor.Cancel();
            }

            Gui.SameLine(Gui.Scaled(10f));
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
        bool active = _section == index;
        EditorTheme.PushRow(active);
        if (IconUi.Selectable(Icons, icon, "", label + "##prefs_nav_" + index, active, ImGuiSelectableFlags.None))
        {
            _section = index;
        }

        EditorTheme.PopRow();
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

        Ui.Text(_editor.Capturing is { } waiting
            ? $"Press the new shortcut for {keymap.Action(waiting).Label}. Escape gives up."
            : "Click Rebind, then press the new shortcut.");
        if (_editor.Notice is { } notice)
        {
            Ui.TextColored(Red, notice);
        }

        if (!Ui.BeginTable("##keys", 4))
        {
            return;
        }

        // The text columns share what the buttons leave, and a text that is longer than its column goes on the next line instead of being cut.
        Column("Action", ImGuiTableColumnFlags.WidthStretch, 1f);
        Column("Shortcut", ImGuiTableColumnFlags.WidthStretch, 0.95f);
        Column("Where", ImGuiTableColumnFlags.WidthStretch, 1.25f);
        Column("##buttons", ImGuiTableColumnFlags.WidthFixed, 0f);
        ImGui.TableHeadersRow();
        ImGui.PushTextWrapPos(0f);
        string keyFilter = _keyFilter.Trim();
        foreach (BindingRow row in _editor.Rows())
        {
            if (keyFilter.Length > 0
                && !row.Action.Label.Contains(keyFilter, StringComparison.OrdinalIgnoreCase)
                && !row.Action.Id.Contains(keyFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            Gui.PushId(row.Action.Id);
            Ui.Row();
            ImGui.TableNextColumn();
            Ui.Text(row.Action.Label);
            ImGui.TableNextColumn();
            bool waits = _editor.Capturing == row.Action.Id;
            Ui.TextColored(waits ? Grey : row.Conflicts.Count > 0 ? Red : EditorTheme.Text.ToVector4(), waits ? "press a key..." : row.Chords);
            foreach (string conflict in row.Conflicts)
            {
                Ui.TextColored(Red, conflict);
            }

            ImGui.TableNextColumn();
            Ui.Text(Keymap.Describe(row.Action.Context));
            ImGui.TableNextColumn();
            if (IconUi.SmallButton(Icons, waits ? IconId.Close : IconId.Keys, waits ? "Cancel##rebind" : "Rebind##rebind"))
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

            Gui.SameLine();
            if (IconUi.SmallButton(Icons, IconId.Close, "Clear"))
            {
                _editor.Clear(row.Action.Id);
            }

            Gui.SameLine();
            Gui.Disabled(row.IsDefault, () =>
            {
                if (IconUi.SmallButton(Icons, IconId.Undo, "Reset"))
                {
                    _editor.Reset(row.Action.Id);
                }
            });
            Gui.PopId();
        }

        ImGui.PopTextWrapPos();
        Ui.EndTable();
    }

    private static void Column(string label, ImGuiTableColumnFlags flags, float width)
    {
        fixed (byte* text = Utf8.ToZeroTerminated(label))
        {
            ImGui.TableSetupColumn(text, flags, width, 0);
        }
    }
}
