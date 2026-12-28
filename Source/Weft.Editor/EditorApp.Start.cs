using System;
using System.IO;
using System.Linq;
using System.Numerics;
using Weft.DevTools;
using Weft.Editor.Assets;
using Weft.Editor.Icons;
using Weft.Native.CImGui;

namespace Weft.Editor;

// What the editor shows while no project is open.
public static unsafe partial class EditorApp
{
    private sealed partial class Frames
    {
        /// <summary>The start screen: what can be done at the left, the projects opened lately at the right.</summary>
        private void DrawStart()
        {
            DrawStartMenu();
            ImGuiViewport* main = ImGui.GetMainViewport();
            ImGui.SetNextWindowPos(main->WorkPos, ImGuiCond.Always, default);
            ImGui.SetNextWindowSize(main->WorkSize, ImGuiCond.Always);
            ImGui.PushStyleVarVec2(ImGuiStyleVar.WindowPadding, new ImVec2());
            ImGui.PushStyleVarFloat(ImGuiStyleVar.WindowBorderSize, 0f);
            bool open = Ui.Begin(TitleName + "##start", ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoBringToFrontOnFocus);
            ImGui.PopStyleVar(2);
            if (open)
            {
                float left = MathF.Min(Gui.Scaled(260f), main->WorkSize.X * 0.4f);
                ImGui.PushStyleVarVec2(ImGuiStyleVar.WindowPadding, new ImVec2 { X = Gui.Scaled(20f), Y = Gui.Scaled(20f) });
                ImGui.PushStyleColorVec4(ImGuiCol.ChildBg, EditorTheme.ToolbarBg);
                if (Gui.BeginChild("##start_actions", new Vector2(left, 0f), ImGuiChildFlags.AlwaysUseWindowPadding, ImGuiWindowFlags.None))
                {
                    DrawStartActions();
                }

                Gui.EndChild();
                ImGui.PopStyleColor(1);
                Gui.SameLine(0f);
                if (Gui.BeginChild("##start_recent", new Vector2(0f, 0f), ImGuiChildFlags.AlwaysUseWindowPadding, ImGuiWindowFlags.None))
                {
                    DrawRecentProjects();
                }

                Gui.EndChild();
                ImGui.PopStyleVar(1);
            }

            Ui.End();
        }

        private void DrawStartMenu()
        {
            if (!Gui.BeginMainMenuBar())
            {
                return;
            }

            if (Gui.BeginMenu("File"))
            {
                if (IconUi.MenuItem(_icons, IconId.New, "New project..."))
                {
                    ShowNewProject();
                }

                if (IconUi.MenuItem(_icons, IconId.FolderOpen, "Open project...", null, !_dialogFlow.Busy))
                {
                    _dialogFlow.OpenProject();
                }

                DrawRecentMenu();
                Ui.Separator();
                if (IconUi.MenuItem(_icons, IconId.Quit, "Quit"))
                {
                    _quit = true;
                }

                Gui.EndMenu();
            }

            if (Gui.BeginMenu("Edit"))
            {
                if (IconUi.MenuItem(_icons, IconId.Preferences, "Preferences..."))
                {
                    _prefsWindow.Show();
                }

                Gui.EndMenu();
            }

            Gui.EndMainMenuBar();
        }

        private void ShowNewProject() => _newProject.Show(_prefs.Recent.Count > 0 ? _prefs.Recent[0] : null);

        private void DrawStartActions()
        {
            float side = Gui.Scaled(64f);
            IconPicture mark = _icons.Get(IconId.WeftMark, side, IconUi.Density);
            if (mark.IsAvailable)
            {
                Vector2 at = Gui.CursorScreen;
                ImGui.Dummy(new ImVec2 { X = side, Y = side });
                IconUi.Draw(ImGui.GetWindowDrawList(), mark, at, side, IconUi.TextTint);
            }

            bool heading = EditorFonts.PushHeading(20f);
            Ui.Text("Weft Editor");
            EditorFonts.Pop(heading);
            EditorUi.Muted(Weft.Core.EngineVersion.Text);
            ImGui.Dummy(new ImVec2 { X = 0f, Y = Gui.Scaled(12f) });

            Vector2 size = new(Gui.Available.X, Gui.Scaled(28f));
            EditorTheme.PushAccentButton();
            if (IconUi.Button(_icons, IconId.New, "New project...", size))
            {
                ShowNewProject();
            }

            EditorTheme.PopAccentButton();
            Gui.Disabled(_dialogFlow.Busy, () =>
            {
                if (IconUi.Button(_icons, IconId.FolderOpen, "Open a project...", size))
                {
                    _dialogFlow.OpenProject();
                }
            });
            if (IconUi.Button(_icons, IconId.Preferences, "Preferences...", size))
            {
                _prefsWindow.Show();
            }

            ImGui.Dummy(new ImVec2 { X = 0f, Y = Gui.Scaled(8f) });
            ImGui.PushStyleColorU32(ImGuiCol.Text, EditorTheme.TextMuted);
            ImGui.PushTextWrapPos(0f);
            Ui.Text("A project is a folder with a game.wgam file, its packages and its assets.");
            ImGui.PopTextWrapPos();
            ImGui.PopStyleColor(1);
        }

        private void DrawRecentProjects()
        {
            bool bold = EditorFonts.PushBold();
            Ui.Text("Recent projects");
            EditorFonts.Pop(bold);
            Ui.Separator();
            if (_prefs.Recent.Count == 0)
            {
                EditorUi.Muted("The projects you open are listed here.");
                return;
            }

            int index = 0;
            foreach (string folder in _prefs.Recent.ToArray())
            {
                DrawRecentProject(folder, index++);
            }
        }

        private void DrawRecentProject(string folder, int index)
        {
            string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder));
            name = string.IsNullOrEmpty(name) ? folder : name;
            ImGuiStyle* style = ImGui.GetStyle();
            float line = ImGui.GetTextLineHeight();
            float height = (line * 2f) + Gui.Scaled(14f);
            float width = Gui.Available.X;
            Vector2 at = Gui.CursorScreen;
            Gui.PushId(index);
            ImGui.SetNextItemAllowOverlap();
            bool open = Gui.InvisibleButton("##project", new Vector2(width, height));
            bool hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenOverlappedByItem);
            Vector2 next = Gui.CursorScreen;
            ImDrawList* draw = ImGui.GetWindowDrawList();
            if (hovered)
            {
                ImGui.ImDrawListAddRectFilled(draw, Gui.V(at), Gui.V(at + new Vector2(width, height)), ImGui.GetColorU32Col(ImGuiCol.HeaderHovered, 1f), style->FrameRounding, ImDrawFlags.None);
            }

            float side = Gui.Scaled(24f);
            IconUi.Draw(draw, IconUi.Pick(_icons, IconId.Folder, side), new Vector2(at.X + Gui.Scaled(8f), at.Y + ((height - side) * 0.5f)), side, IconUi.TintOf(IconId.Folder));
            float x = at.X + side + Gui.Scaled(18f);
            float room = MathF.Max(1f, width - (x - at.X) - ImGui.GetFrameHeight() - Gui.Scaled(16f));
            Line(draw, new Vector2(x, at.Y + Gui.Scaled(6f)), IconUi.TextTint, name, room);
            Line(draw, new Vector2(x, at.Y + Gui.Scaled(8f) + line), EditorTheme.TextMuted, folder, room);

            bool removed = false;
            if (hovered)
            {
                float button = ImGui.GetFrameHeight();
                ImGui.SetCursorScreenPos(new ImVec2 { X = at.X + width - button - Gui.Scaled(8f), Y = at.Y + ((height - button) * 0.5f) });
                removed = EditorUi.ToolButton(_icons, IconId.Close, "forget", "Take it off this list. The project itself stays");
                ImGui.SetCursorScreenPos(Gui.V(next));
                ImGui.Dummy(new ImVec2());
            }

            Gui.PopId();
            if (removed)
            {
                _prefs.RemoveRecent(folder);
            }
            else if (open)
            {
                OpenRecent(folder);
            }

            static void Line(ImDrawList* draw, Vector2 at, uint color, string text, float room)
            {
                fixed (byte* bytes = Weft.Interop.Utf8.ToZeroTerminated(IconUi.TextWidth(text) > room ? LabelLayout.Wrap(text, room, 1, IconUi.TextWidth)[0] : text))
                {
                    ImGui.ImDrawListAddTextVec2(draw, Gui.V(at), color, bytes, null);
                }
            }
        }
    }
}
