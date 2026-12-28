using System;
using System.Numerics;
using Weft.Core.Logging;
using Weft.DevTools;
using Weft.Editor.Icons;
using Weft.Native.CImGui;
using Weft.Scripting;

namespace Weft.Editor.Panels;

/// <summary>
/// The console: the messages of the engine and the game, the ones of a kind shown or hidden with the buttons that count them, the selected one in full below the list, and a line of Luau for the game that plays. The list stays at the
/// newest message until it is scrolled up.
/// </summary>
public sealed unsafe class ConsolePanel
{
    private readonly CommandHistory _history = new();
    private ConsoleModel? _model;
    private EditorLog? _log;
    private string _command = "";
    private int _commandField;      // the field is another one after the arrows changed its text: ImGui keeps the text of a field that is being typed in
    private bool _focusCommand;
    private float _detailHeight;

    /// <summary>The messages up to now, also while the panel is not drawn: the status bar counts them.</summary>
    public ConsoleModel Follow(EditorContext ctx)
    {
        if (_model is null || !ReferenceEquals(_log, ctx.Log))
        {
            _log = ctx.Log;
            _model = new ConsoleModel(ctx.Log);
        }

        _ = _model.Update();
        return _model;
    }

    /// <summary>Draws the panel.</summary>
    public void Draw(EditorContext ctx)
    {
        ConsoleModel model = Follow(ctx);
        if (!Ui.Begin("Console", Gui.PanelFlags))
        {
            Ui.End();
            return;
        }

        DrawBar(ctx, model);
        float spacing = ImGui.GetStyle()->ItemSpacing.Y;
        float command = ImGui.GetFrameHeight() + spacing;
        ConsoleLine? shown = model.Active >= 0 && model.Active < model.Lines.Count ? model.Lines[model.Active] : null;
        float room = MathF.Max(1f, Gui.Available.Y - command);
        float detail = 0f;
        if (shown is not null)
        {
            detail = Math.Clamp(_detailHeight > 0f ? _detailHeight : ImGui.GetTextLineHeightWithSpacing() * 4f, ImGui.GetTextLineHeightWithSpacing() * 2f, MathF.Max(ImGui.GetTextLineHeightWithSpacing() * 2f, room * 0.7f));
        }

        DrawList(ctx, model, MathF.Max(1f, room - (detail > 0f ? detail + spacing : 0f)));
        if (shown is { } line)
        {
            DrawDetail(line, detail, room);
        }

        DrawCommand(ctx);
        Ui.End();
    }

    private static void DrawBar(EditorContext ctx, ConsoleModel model)
    {
        string filter = model.Filter;
        if (EditorUi.SearchField(ctx.Icons, "##console_filter", ref filter, MathF.Min(Gui.Scaled(220f), MathF.Max(Gui.Scaled(100f), Gui.Available.X * 0.3f)), "Filter"))
        {
            model.Filter = filter;
        }

        Gui.SameLine(Gui.Scaled(4f));
        if (EditorUi.CountToggle(ctx.Icons, IconId.Info, "c_info", "the messages", model.InfoCount, model.Infos))
        {
            model.Infos = !model.Infos;
        }

        Gui.SameLine(0f);
        if (EditorUi.CountToggle(ctx.Icons, IconId.Warning, "c_warn", "the warnings", model.WarningCount, model.Warnings))
        {
            model.Warnings = !model.Warnings;
        }

        Gui.SameLine(0f);
        if (EditorUi.CountToggle(ctx.Icons, IconId.Error, "c_err", "the errors", model.ErrorCount, model.Errors))
        {
            model.Errors = !model.Errors;
        }

        Gui.SameLine(0f);
        if (EditorUi.CountToggle(ctx.Icons, IconId.Debugger, "c_dbg", "what helps to debug the engine", model.DetailCount, model.Details))
        {
            model.Details = !model.Details;
        }

        EditorUi.ToolbarSeparator();
        if (EditorUi.ToolButton(ctx.Icons, IconId.Collapse, "c_repeat", "Put a message that comes several times in a row on one line", active: model.Collapse))
        {
            model.Collapse = !model.Collapse;
        }

        Gui.SameLine(0f);
        if (EditorUi.ToolButton(ctx.Icons, IconId.Delete, "c_clear", "Clear the console"))
        {
            ctx.Log.Clear();
        }

        if (ctx.Drops is { Progress: not null } drops)
        {
            EditorUi.ToolbarSeparator();
            if (EditorUi.ToolButton(ctx.Icons, IconId.Close, "c_cancel", "Cancel the import", text: "Cancel the import"))
            {
                drops.Cancel();
            }
        }
    }

    // The list shows the newest line until it is scrolled up, and again once it is scrolled to its end.
    private bool _following = true;
    private float _scrolled;

    private void DrawList(EditorContext ctx, ConsoleModel model, float height)
    {
        ImGui.PushStyleVarVec2(ImGuiStyleVar.WindowPadding, new ImVec2());
        bool open = Gui.BeginChild("##log", new Vector2(0f, height), ImGuiChildFlags.Borders, ImGuiWindowFlags.None);
        ImGui.PopStyleVar(1);
        if (open)
        {
            float scroll = ImGui.GetScrollY();
            bool atEnd = scroll >= ImGui.GetScrollMaxY() - 1f;
            _following = atEnd || (_following && scroll >= _scrolled - 1f);
            _scrolled = scroll;
            float row = ImGui.GetTextLineHeight() + Gui.Scaled(4f);
            ImGui.PushStyleVarVec2(ImGuiStyleVar.ItemSpacing, new ImVec2());
            ImGuiListClipper* clipper = ImGui.ImGuiListClipperImGuiListClipper();
            ImGui.ImGuiListClipperBegin(clipper, model.Lines.Count, row);
            while (ImGui.ImGuiListClipperStep(clipper))
            {
                for (int i = clipper->DisplayStart; i < clipper->DisplayEnd; i++)
                {
                    DrawRow(ctx, model, i, row);
                }
            }

            ImGui.ImGuiListClipperEnd(clipper);
            ImGui.ImGuiListClipperDestroy(clipper);
            ImGui.PopStyleVar(1);
            if (_following)
            {
                ImGui.SetScrollHereY(1f);
            }

            if (ImGui.IsWindowFocused(ImGuiFocusedFlags.None) && !Gui.WantsTextInput(ctx.Host) && Gui.Ctrl)
            {
                if (Gui.KeyPressed(ImGuiKey.ImGuiKeyC) && model.Selected.Count > 0)
                {
                    ctx.Clipboard.SetText(model.SelectedText());
                }
                else if (Gui.KeyPressed(ImGuiKey.ImGuiKeyA))
                {
                    model.SelectAll();
                }
            }
        }

        Gui.EndChild();
    }

    private static void DrawRow(EditorContext ctx, ConsoleModel model, int index, float row)
    {
        ConsoleLine line = model.Lines[index];
        LogEntry entry = line.Entry;
        Vector2 at = Gui.CursorScreen;
        float width = MathF.Max(1f, Gui.Available.X);
        bool selected = model.IsSelected(index);

        Gui.PushId(index);
        _ = Gui.InvisibleButton("##row", new Vector2(width, row));
        bool hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.None);
        if (ImGui.IsItemClicked(ImGuiMouseButton.Left) || (ImGui.IsItemClicked(ImGuiMouseButton.Right) && !selected))
        {
            model.Select(index, Gui.Ctrl, Gui.Shift);
        }

        if (Gui.BeginContextMenu("##log_menu"))
        {
            if (IconUi.MenuItem(ctx.Icons, IconId.Copy, "Copy", "Ctrl+C"))
            {
                ctx.Clipboard.SetText(model.SelectedText());
            }

            if (Gui.MenuItem("Select all", "Ctrl+A"))
            {
                model.SelectAll();
            }

            if (IconUi.MenuItem(ctx.Icons, IconId.Filter, $"Show only {entry.Category}"))
            {
                model.Filter = entry.Category;
            }

            Gui.EndPopup();
        }

        Gui.PopId();
        ImDrawList* draw = ImGui.GetWindowDrawList();
        uint ground = selected ? EditorTheme.Slot(Themes.ThemeSlot.RowSelected) : hovered ? EditorTheme.Slot(Themes.ThemeSlot.RowHovered) : (index & 1) == 1 ? EditorTheme.RowAlt : 0u;
        if (ground != 0u)
        {
            ImGui.ImDrawListAddRectFilled(draw, Gui.V(at), Gui.V(at + new Vector2(width, row)), ground, 0f, ImDrawFlags.None);
        }

        (IconId icon, uint color) = entry.Level switch
        {
            >= LogLevel.Error => (IconId.Error, EditorTheme.Error.ToAbgr()),
            LogLevel.Warning => (IconId.Warning, EditorTheme.Warning.ToAbgr()),
            LogLevel.Information => (IconId.Info, IconUi.TextTint),
            _ => (IconId.Debugger, EditorTheme.TextMuted),
        };
        float y = at.Y + Gui.Scaled(2f);
        float x = at.X + Gui.Scaled(6f);
        float points = IconUi.TextPoints;
        IconUi.Draw(draw, IconUi.Pick(ctx.Icons, icon, points), new Vector2(x, y), points, IconUi.TintOf(icon));
        x += points + Gui.Scaled(6f);
        string time = entry.Time.ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        Text(draw, new Vector2(x, y), EditorTheme.TextMuted, time);
        x += IconUi.TextWidth("00:00:00") + Gui.Scaled(10f);
        Text(draw, new Vector2(x, y), EditorTheme.TextMuted, entry.Category);
        x += MathF.Max(Gui.Scaled(80f), IconUi.TextWidth(entry.Category) + Gui.Scaled(10f));
        if (line.Count > 1)
        {
            string count = $"{line.Count} x";
            Text(draw, new Vector2(x, y), EditorTheme.AccentPacked, count);
            x += IconUi.TextWidth(count) + Gui.Scaled(8f);
        }

        Text(draw, new Vector2(x, y), color, line.FirstLine);
    }

    private static void Text(ImDrawList* draw, Vector2 at, uint color, string text)
    {
        fixed (byte* bytes = Weft.Interop.Utf8.ToZeroTerminated(text))
        {
            ImGui.ImDrawListAddTextVec2(draw, Gui.V(at), color, bytes, null);
        }
    }

    // The selected message in full: it can be longer than a row, and an error has where it came from under it. The line above it is dragged to make it higher.
    private void DrawDetail(ConsoleLine line, float height, float room)
    {
        float spacing = ImGui.GetStyle()->ItemSpacing.Y;
        Vector2 at = Gui.CursorScreen;
        ImGui.SetCursorScreenPos(new ImVec2 { X = at.X, Y = at.Y - spacing });
        _ = Gui.InvisibleButton("##split", new Vector2(MathF.Max(1f, Gui.Available.X), spacing));
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.None) || ImGui.IsItemActive())
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeNS);
        }

        if (ImGui.IsItemActive())
        {
            _detailHeight = Math.Clamp(height - ImGui.GetIONil()->MouseDelta.Y, ImGui.GetTextLineHeightWithSpacing() * 2f, room * 0.7f);
        }

        ImGui.SetCursorScreenPos(Gui.V(at));
        string text = line.Entry.Message;
        byte[] bytes = Weft.Interop.Utf8.ToZeroTerminated(text);
        fixed (byte* id = Weft.Interop.Utf8.ToZeroTerminated("##message"))
        fixed (byte* data = bytes)
        {
            // A field that cannot be changed: a part of it can be selected and copied.
            _ = ImGui.InputTextMultiline(id, data, (nuint)bytes.Length, new ImVec2 { X = -1f, Y = height }, ImGuiInputTextFlags.ReadOnly, null, null);
        }
    }

    private void DrawCommand(EditorContext ctx)
    {
        EditorProject project = ctx.Project;
        bool ready = project.IsPlaying && !project.Debugging.Holding;
        Gui.Disabled(!ready, () =>
        {
            ImGui.SetNextItemWidth(-1f);
            if (_focusCommand)
            {
                ImGui.SetKeyboardFocusHere(0);
                _focusCommand = false;
            }

            bool enter = Gui.InputText("##command" + _commandField, ref _command, ImGuiInputTextFlags.EnterReturnsTrue, ready ? "A line of Luau for the game: world:lookup(\"Player\")" : "Play the game to run Luau in it");
            bool typing = ImGui.IsItemActive();
            if (enter && _command.Trim() is { Length: > 0 } line)
            {
                Run(project, line);
                _history.Add(line);
                Replace("");
            }
            else if (typing && Gui.KeyPressed(ImGuiKey.ImGuiKeyUpArrow, repeat: true) && _history.Older(_command) is { } older)
            {
                Replace(older);
            }
            else if (typing && Gui.KeyPressed(ImGuiKey.ImGuiKeyDownArrow, repeat: true) && _history.Newer() is { } newer)
            {
                Replace(newer);
            }
        });
    }

    private void Replace(string text)
    {
        _command = text;
        _commandField++;
        _focusCommand = true;
    }

    /// <summary>Runs a line in the game and writes it and what it gave (or why it failed) into the log.</summary>
    internal static void Run(EditorProject project, string line)
    {
        Log.Info("Luau", "> " + line);
        try
        {
            string result = project.Session.RunConsoleLine(line);
            if (result.Length > 0)
            {
                Log.Info("Luau", result);
            }
        }
        catch (ScriptException problem)
        {
            Log.Error("Luau", problem.Message);
        }
    }
}
