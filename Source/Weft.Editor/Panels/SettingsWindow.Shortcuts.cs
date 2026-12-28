using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Weft.DevTools;
using Weft.Editor.Icons;
using Weft.Editor.Input;
using Weft.Interop;
using Weft.Native.CImGui;

namespace Weft.Editor.Panels;

// The shortcuts: every action with its keys, under the place they work in, changed with a click on them (KeyBindingEditor does the work).
public sealed unsafe partial class SettingsWindow
{
    private static Vector4 Red => EditorTheme.Error.ToVector4();

    private IEnumerable<BindingRow> FoundBindings(string search) =>
        _bindings.Rows().Where(row => Finds(search, s_shortcuts.Name, Keymap.Describe(row.Action.Context), row.Action.Label, row.Chords));

    private void DrawShortcuts(string search)
    {
        if (_bindings.Notice is { } notice)
        {
            Ui.TextColored(Red, notice);
        }

        foreach (IGrouping<KeyContext, BindingRow> place in FoundBindings(search).GroupBy(row => row.Action.Context))
        {
            string name = Keymap.Describe(place.Key);
            if (!Section(s_shortcuts.Name, name, search))
            {
                continue;
            }

            if (Ui.BeginTable("##keys_" + name, 3))
            {
                Column("Action", ImGuiTableColumnFlags.WidthStretch, 1f);
                Column("Shortcut", ImGuiTableColumnFlags.WidthStretch, 0.8f);
                Column("##buttons", ImGuiTableColumnFlags.WidthFixed, 0f);
                foreach (BindingRow row in place)
                {
                    DrawBinding(row);
                }

                Ui.EndTable();
            }

            Ui.Spacing();
        }

        if (search.Length == 0 && IconUi.Button(Icons, IconId.Undo, "Reset the shortcuts"))
        {
            _bindings.ResetAll();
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
        bool waits = _bindings.Capturing == row.Action.Id;
        if (EditorUi.FieldButton("rebind", waits ? "Press a key..." : row.Chords, waits ? EditorTheme.AccentPacked : row.Conflicts.Count > 0 ? EditorTheme.Error.ToAbgr() : 0))
        {
            if (waits)
            {
                _bindings.Cancel();
            }
            else
            {
                _bindings.Begin(row.Action.Id);
            }
        }

        Gui.Tooltip(waits ? "Press the new shortcut. Escape gives up." : string.Join('\n', [.. row.Conflicts, "Click, then press the new shortcut"]));

        ImGui.TableNextColumn();
        if (EditorUi.ToolButton(Icons, IconId.Close, "clear", "No shortcut"))
        {
            _bindings.Clear(row.Action.Id);
        }

        Gui.SameLine(0f);
        Gui.Disabled(row.IsDefault, () =>
        {
            if (EditorUi.ToolButton(Icons, IconId.Undo, "reset", "Back to the shortcut it had"))
            {
                _bindings.Reset(row.Action.Id);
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
