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
        ImGui.SetNextWindowSize(new ImVec2 { X = 840, Y = 600 }, ImGuiCond.FirstUseEver);
        if (Ui.Begin("Preferences", ref _open, ImGuiWindowFlags.NoDocking))
        {
            fixed (byte* bar = Weft.Interop.Utf8.ToZeroTerminated("##preferences"))
            {
                if (ImGui.BeginTabBar(bar, ImGuiTabBarFlags.None))
                {
                    if (IconUi.TabItem(Icons, IconId.Preferences, "General"))
                    {
                        DrawGeneral();
                        ImGui.EndTabItem();
                    }

                    if (IconUi.TabItem(Icons, IconId.Keys, "Keys"))
                    {
                        DrawKeys();
                        ImGui.EndTabItem();
                    }
                    else if (Capturing)
                    {
                        _editor.Cancel(); // the Keys tab is not shown: nobody sees the key being awaited
                    }

                    ImGui.EndTabBar();
                }
            }

            Ui.Spacing();
            ImGui.PushTextWrapPos(0f);
            Ui.Text(preferences.FilePath is null ? "These preferences are not saved." : preferences.Persistent ? "Saved in " + DisplayPath.Of(preferences.FilePath) : "Not saved in this run: " + DisplayPath.Of(preferences.FilePath) + " could not be read.");
            ImGui.PopTextWrapPos();
        }

        Ui.End();
        if (!_open && Capturing)
        {
            _editor.Cancel();
        }
    }

    private void DrawGeneral()
    {
        Gui.SeparatorText("Camera");
        float speed = (float)preferences.CameraSpeed;
        if (Gui.DragFloat(Gui.Field("Fly speed (m/s)"), ref speed, 0.1f, 0.5f, 200f, "%.1f"))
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
        if (Gui.DragFloat(Gui.Field("Move step (m)"), ref move, 0.01f, 0.001f, 1000f))
        {
            gizmo.MoveStep = move;
        }

        float rotate = gizmo.RotateStep;
        if (Gui.DragFloat(Gui.Field("Rotate step (degrees)"), ref rotate, 0.1f, 0.01f, 180f, "%.2f"))
        {
            gizmo.RotateStep = rotate;
        }

        float scale = gizmo.ScaleStep;
        if (Gui.DragFloat(Gui.Field("Scale step"), ref scale, 0.01f, 0.001f, 100f))
        {
            gizmo.ScaleStep = scale;
        }

        Gui.SeparatorText("Viewport");
        bool helpers = gizmo.ShowHelpers;
        if (Gui.FieldCheckbox("Helpers", ref helpers))
        {
            gizmo.ShowHelpers = helpers;
        }

        bool gameCamera = gizmo.PreferGameCamera;
        if (Gui.FieldCheckbox("Game camera while playing", ref gameCamera))
        {
            gizmo.PreferGameCamera = gameCamera;
        }

        Gui.SeparatorText("Interface");
        float uiScale = (float)preferences.UiScale;
        if (Gui.DragFloat(Gui.Field("Scale"), ref uiScale, 0.01f, 0.5f, 3f, "%.2f"))
        {
            preferences.UiScale = uiScale;
        }

        DrawAppearance();

        Ui.Spacing();
        if (IconUi.Button(Icons, IconId.Undo, "Reset to defaults"))
        {
            preferences.ResetValues();
            preferences.ApplyTo(gizmo);
        }
    }

    private void DrawKeys()
    {
        if (IconUi.Button(Icons, IconId.Undo, "Reset all"))
        {
            _editor.ResetAll();
        }

        Gui.SameLine();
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
        foreach (BindingRow row in _editor.Rows())
        {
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
