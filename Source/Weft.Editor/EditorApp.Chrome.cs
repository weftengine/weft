using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using Weft.DevTools;
using Weft.Editor.Icons;
using Weft.Editor.Panels;
using Weft.Editor.Editing;
using Weft.Editor.Themes;
using Weft.Native.CImGui;
using Weft.Native.ImGuizmo;

namespace Weft.Editor;

// The bars around the panels: the toolbar under the menu bar, and the status bar at the bottom.
public static unsafe partial class EditorApp
{
    private sealed partial class Frames
    {
        private const ImGuiWindowFlags BarFlags = ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoNavFocus | ImGuiWindowFlags.NoDocking;

        // A bar over the whole width of the window; the panels get what is left. True when it is there to draw in: End is called in every case.
        private static bool BeginBar(string id, ImGuiDir side, float height, ImVec4 ground, ImGuiViewport* main)
        {
            ImGui.PushStyleColorVec4(ImGuiCol.WindowBg, ground);
            ImGui.PushStyleVarVec2(ImGuiStyleVar.WindowPadding, new ImVec2 { X = Gui.Scaled(6f), Y = MathF.Floor((height - ImGui.GetFrameHeight()) * 0.5f) });
            ImGui.PushStyleVarFloat(ImGuiStyleVar.WindowBorderSize, 0f);
            bool open;
            fixed (byte* name = Weft.Interop.Utf8.ToZeroTerminated(id))
            {
                open = ImGui.BeginViewportSideBar(name, main, side, height, BarFlags);
            }

            ImGui.PopStyleVar(2);
            ImGui.PopStyleColor(1);
            if (open)
            {
                Vector2 at = Gui.N(ImGui.GetWindowPos());
                Vector2 size = Gui.N(ImGui.GetWindowSize());
                float y = side == ImGuiDir.Up ? at.Y + size.Y - 1f : at.Y;
                ImGui.ImDrawListAddLine(ImGui.GetWindowDrawList(), new ImVec2 { X = at.X, Y = y }, new ImVec2 { X = at.X + size.X, Y = y }, ImGui.GetColorU32Col(ImGuiCol.Border, 1f), 1f, ImDrawFlags.None);
            }

            return open;
        }

        /// <summary>Weft's mark and name in the middle of the menu bar, in a quiet color and on no ground of its own; nothing when the menus or the scene's name come too near.</summary>
        private void DrawBrand(float menusEnd, float nameStart)
        {
            float side = Gui.Scaled(64f);
            float gap = Gui.Scaled(12f);
            float x = MathF.Round((ImGui.GetWindowWidth() - side) * 0.5f);
            IconPicture picture = _icons.Get(IconId.WeftWordmark, side, IconUi.Density);
            if (!picture.IsAvailable || x < menusEnd + gap || x + side > nameStart - gap)
            {
                return;
            }

            Vector2 bar = Gui.N(ImGui.GetWindowPos());
            float y = MathF.Round((ImGui.GetWindowHeight() - side) * 0.5f); // the drawing is a band in the middle of a square, which is higher than the bar
            IconUi.Draw(ImGui.GetWindowDrawList(), picture, new Vector2(bar.X + x, bar.Y + y), side, ImGui.GetColorU32U32(EditorTheme.TextMuted, 0.75f));
        }

        /// <summary>The scene (or the prefab) that is edited, at the right end of the menu bar, with a star while it has changes that are not saved. Where it starts, or the end of the bar when there is no room.</summary>
        private static float DrawSceneName(EditorProject project)
        {
            bool dirty = project.InPrefabMode ? (project.ActiveStage?.Dirty ?? false) : project.SceneDirty;
            string name = project.InPrefabMode
                ? "Prefab: " + string.Join(" > ", project.PrefabStages.Select(s => s.DisplayName))
                : project.ScenePath is { } path ? Weft.Content.FileSystem.VfsPath.FileName(path) : "Unsaved scene";
            string shown = dirty ? name + " *" : name;
            float x = ImGui.GetWindowWidth() - IconUi.TextWidth(shown) - Gui.Scaled(10f);
            if (x < ImGui.GetCursorPosX() + Gui.Scaled(16f))
            {
                return ImGui.GetWindowWidth();
            }

            ImGui.SetCursorPosX(x);
            ImGui.PushStyleColorU32(ImGuiCol.Text, project.InPrefabMode ? EditorTheme.PrefabText.ToAbgr() : dirty ? IconUi.TextTint : EditorTheme.TextMuted);
            Ui.Text(shown);
            ImGui.PopStyleColor(1);
            Gui.Tooltip(project.InPrefabMode ? project.ActiveStage?.Path ?? name : project.ScenePath ?? "This scene has no file yet: File > Save as.");
            return x;
        }

        /// <summary>The toolbar: save, undo and redo; the tools of the viewport with their axes, pivot and snap steps; play in the middle; the search and the windows of the project at the right.</summary>
        private void DrawToolbar(EditorProject project, ImGuiViewport* main)
        {
            if (BeginBar("##toolbar", ImGuiDir.Up, ImGui.GetFrameHeight() + Gui.Scaled(10f), EditorTheme.ToolbarBg, main))
            {
                bool held = project.Debugging.Holding;
                DrawFileTools(project, held);
                EditorUi.ToolbarSeparator();
                Gui.Disabled(held, () => DrawViewportTools(project));
                DrawPlayControls(project);
                Gui.Disabled(held, DrawProjectTools);
            }

            ImGui.End();
        }

        private void DrawFileTools(EditorProject project, bool held)
        {
            bool editing = !project.IsPlaying && !held;
            bool canSave = !held && (project.InPrefabMode ? (project.ActiveStage?.CanSave ?? false) : (!_dialogFlow.Busy || project.ScenePath is not null));
            Gui.Disabled(!canSave, () =>
            {
                if (EditorUi.ToolButton(_icons, IconId.Save, "tb_save", project.InPrefabMode ? "Save the prefab" : "Save the scene", ctx.Shortcut("file.save")))
                {
                    _ = Save(project);
                }
            });
            Gui.SameLine(0f);
            Gui.Disabled(!editing || project.UndoName is null, () =>
            {
                if (EditorUi.ToolButton(_icons, IconId.Undo, "tb_undo", project.UndoName is { } undo ? $"Undo {undo}" : "Undo", ctx.Shortcut("edit.undo")))
                {
                    project.Undo();
                }
            });
            Gui.SameLine(0f);
            Gui.Disabled(!editing || project.RedoName is null, () =>
            {
                if (EditorUi.ToolButton(_icons, IconId.Redo, "tb_redo", project.RedoName is { } redo ? $"Redo {redo}" : "Redo", ctx.Shortcut("edit.redo")))
                {
                    project.Redo();
                }
            });
        }

        private void DrawViewportTools(EditorProject project)
        {
            GizmoSettings g = ctx.Gizmo;
            TerrainTool terrain = project.TerrainTool;
            bool brush = !project.IsPlaying && terrain.Available && terrain.Active;
            foreach ((IconId icon, string name, string action, AgzOperation operation) in s_tools)
            {
                if (EditorUi.ToolButton(_icons, icon, "tb_" + action, name, ctx.Shortcut(action), !brush && g.Operation == (int)operation))
                {
                    g.Operation = (int)operation;
                    if (brush)
                    {
                        terrain.Active = false;
                        terrain.Cancel();
                    }
                }

                Gui.SameLine(0f);
            }

            if (!project.IsPlaying && terrain.Available)
            {
                if (EditorUi.ToolButton(_icons, IconId.Terrain, "tb_terrain", "Shape and paint the terrain", null, brush))
                {
                    terrain.Active = !terrain.Active;
                    if (!terrain.Active)
                    {
                        terrain.Cancel();
                    }
                }

                Gui.SameLine(0f);
            }

            EditorUi.ToolbarSeparator();
            if (EditorUi.ToolButton(_icons, g.World ? IconId.World : IconId.Local, "tb_space", g.World ? "The tools go along the axes of the world. Click for the object's own" : "The tools go along the object's own axes. Click for the world's", text: g.World ? "World" : "Local"))
            {
                g.World = !g.World;
            }

            Gui.SameLine(Gui.Scaled(2f));
            if (EditorUi.ToolButton(_icons, IconId.Target, "tb_pivot", "What several entities turn and grow around", text: g.Pivot.ToString(), menu: true))
            {
                Gui.OpenMenu("tb_pivot_menu");
            }

            if (Gui.BeginPopup("tb_pivot_menu"))
            {
                foreach ((PivotMode pivot, string what) in s_pivots)
                {
                    if (Gui.MenuItem(what, null, g.Pivot == pivot))
                    {
                        g.Pivot = pivot;
                    }
                }

                Gui.EndPopup();
            }

            EditorUi.ToolbarSeparator();
            if (EditorUi.ToolButton(_icons, IconId.Snap, "tb_snap", g.Snap ? "Moves in steps. Click to move freely" : "Moves freely. Click to move in steps", null, g.Snap))
            {
                g.Snap = !g.Snap;
            }

            Gui.SameLine(Gui.Scaled(2f));
            float step = g.Step;
            (float least, float most) = GizmoSettings.StepRange(g.Operation);
            (float pace, string format, string of) = (AgzOperation)g.Operation switch
            {
                AgzOperation.Rotate => (0.5f, "%.4g°", "rotation"),
                AgzOperation.Scale => (0.005f, "x %.4g", "scale"),
                _ => (0.01f, "%.4g m", "movement"),
            };
            ImGui.SetNextItemWidth(Gui.Scaled(58f));
            if (Gui.DragFloat("##tb_step", ref step, pace, least, most, format))
            {
                g.Step = step;
            }

            Gui.Tooltip($"The step of a {of}. Drag it, or Ctrl+click to type");
        }

        private static readonly (IconId Icon, string Name, string Action, AgzOperation Operation)[] s_tools =
        [
            (IconId.Move, "Move", "gizmo.move", AgzOperation.Translate),
            (IconId.Rotate, "Rotate", "gizmo.rotate", AgzOperation.Rotate),
            (IconId.Scale, "Scale", "gizmo.scale", AgzOperation.Scale),
        ];

        private static readonly (PivotMode Pivot, string What)[] s_pivots =
        [
            (PivotMode.Center, "The middle of them all"),
            (PivotMode.Active, "The one selected last"),
            (PivotMode.Individual, "Each around itself"),
        ];

        /// <summary>Play with its menu, Pause, Step and Stop, in the middle of the toolbar where there is room. The ground of the one that says what the game does now is lit: green while it plays, amber while it stands still.</summary>
        private void DrawPlayControls(EditorProject project)
        {
            float button = IconUi.TextPoints + Gui.Scaled(10f);
            float total = (button * 4f) + Gui.Scaled(16f);
            Gui.SameLine(0f);
            ImGui.SetCursorPosX(MathF.Max(ImGui.GetCursorPosX() + Gui.Scaled(16f), MathF.Round((ImGui.GetWindowWidth() - total) * 0.5f)));

            bool playing = project.IsPlaying;
            bool paused = project.IsPaused;
            bool held = project.Debugging.Holding; // stopped in the debugger
            string? toggle = ctx.Shortcut("play.toggle");
            uint green = EditorTheme.Good.ToAbgr();
            uint amber = EditorTheme.Slot(ThemeSlot.StatusChanged);

            Gui.Disabled(!playing && project.ImportBusy, () => // Play waits for an import to end
            {
                bool running = playing && !paused;
                string name = held ? "Continue (the debugger has stopped the game)" : !playing ? "Play" : paused ? "Go on" : "The game plays";
                Lit(held || running, held ? EditorTheme.PausedAmber : EditorTheme.PlayingGreen);
                if (EditorUi.ToolButton(_icons, IconId.Play, "play", name, playing ? null : toggle, tint: held || running ? 0u : green) && (held || !running))
                {
                    if (held)
                    {
                        project.Debugging.Continue();
                    }
                    else if (!playing)
                    {
                        TogglePlay(project);
                    }
                    else
                    {
                        project.IsPaused = false;
                    }
                }
            });
            Gui.SameLine(0f);
            Gui.Disabled(playing || project.ImportBusy, DrawPlayMenu);
            Gui.SameLine(0f);
            Gui.Disabled(!playing || held, () =>
            {
                Lit(paused && !held, EditorTheme.PausedAmber);
                if (EditorUi.ToolButton(_icons, IconId.Pause, "pause", paused ? "Go on" : "Pause", tint: playing && !paused ? amber : 0u) && playing)
                {
                    project.IsPaused = !paused;
                }
            });
            Gui.SameLine(0f);
            Gui.Disabled(!(playing && paused) || held, () =>
            {
                if (EditorUi.ToolButton(_icons, IconId.Step, "step", "One frame") && playing && paused)
                {
                    project.Step(1f / 60f);
                }
            });
            Gui.SameLine(0f);
            Gui.Disabled(!playing, () =>
            {
                if (EditorUi.ToolButton(_icons, IconId.Stop, "stop", "Stop", playing ? toggle : null, tint: playing ? EditorTheme.Error.ToAbgr() : 0u) && playing)
                {
                    TogglePlay(project);
                }
            });
        }

        // The ground of the tool button that is drawn next.
        private static void Lit(bool on, ImVec4 color)
        {
            if (!on)
            {
                return;
            }

            Vector2 at = Gui.CursorScreen;
            Vector2 size = new(IconUi.TextPoints + Gui.Scaled(10f), ImGui.GetFrameHeight());
            ImGui.ImDrawListAddRectFilled(ImGui.GetWindowDrawList(), Gui.V(at), Gui.V(at + size), ImGui.GetColorU32Vec4(color), ImGui.GetStyle()->FrameRounding, ImDrawFlags.None);
        }

        private void DrawProjectTools()
        {
            const string search = "Search";
            string keys = ctx.Shortcut("edit.search") ?? "";
            float field = Gui.Scaled(170f);
            float button = IconUi.TextPoints + Gui.Scaled(10f);
            float width = field + Gui.Scaled(6f) + (button * 3f) + Gui.Scaled(6f);
            Gui.SameLine(0f);
            float x = ImGui.GetWindowWidth() - width;
            if (x < ImGui.GetCursorPosX() + Gui.Scaled(12f))
            {
                field = 0f; // no room for the field: only the buttons
                x = MathF.Max(ImGui.GetCursorPosX() + Gui.Scaled(12f), ImGui.GetWindowWidth() - (button * 4f) - Gui.Scaled(6f));
            }

            ImGui.SetCursorPosX(x);
            if (field == 0f)
            {
                if (EditorUi.ToolButton(_icons, IconId.Search, "tb_search", "Search entities, assets and commands", keys))
                {
                    _quickSearch.Open();
                }

                Gui.SameLine(0f);
            }
            else
            {
                // It looks like the field it opens.
                float height = ImGui.GetFrameHeight();
                Vector2 at = Gui.CursorScreen;
                if (Gui.InvisibleButton("##tb_search", new Vector2(field, height)))
                {
                    _quickSearch.Open();
                }

                bool hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.None);
                Gui.Tooltip("Search entities, assets and commands");
                ImDrawList* draw = ImGui.GetWindowDrawList();
                float round = ImGui.GetStyle()->FrameRounding;
                ImGui.ImDrawListAddRectFilled(draw, Gui.V(at), Gui.V(at + new Vector2(field, height)), ImGui.GetColorU32Col(hovered ? ImGuiCol.FrameBgHovered : ImGuiCol.FrameBg, 1f), round, ImDrawFlags.None);
                ImGui.ImDrawListAddRect(draw, Gui.V(at), Gui.V(at + new Vector2(field, height)), ImGui.GetColorU32Col(ImGuiCol.Border, 1f), round, 1f, ImDrawFlags.None);
                float points = MathF.Round(IconUi.TextPoints * 0.86f);
                IconUi.Draw(draw, IconUi.Pick(_icons, IconId.Search, points), new Vector2(at.X + Gui.Scaled(6f), at.Y + ((height - points) * 0.5f)), points, EditorTheme.TextMuted);
                float y = at.Y + ImGui.GetStyle()->FramePadding.Y;
                DrawText(draw, new Vector2(at.X + points + Gui.Scaled(10f), y), search);
                DrawText(draw, new Vector2(at.X + field - IconUi.TextWidth(keys) - Gui.Scaled(6f), y), keys);
                Gui.SameLine(Gui.Scaled(6f));
            }

            if (EditorUi.ToolButton(_icons, IconId.Settings, "tb_settings", "Project settings", active: _settings.IsOpen))
            {
                _settings.Show();
            }

            Gui.SameLine(0f);
            if (EditorUi.ToolButton(_icons, IconId.Export, "tb_export", "Export the game", active: _export?.IsOpen ?? false))
            {
                _export?.Show();
            }

            Gui.SameLine(0f);
            if (EditorUi.ToolButton(_icons, IconId.Preferences, "tb_prefs", "Preferences of the editor"))
            {
                _prefsWindow.Show();
            }

            static void DrawText(ImDrawList* draw, Vector2 at, string text)
            {
                fixed (byte* bytes = Weft.Interop.Utf8.ToZeroTerminated(text))
                {
                    ImGui.ImDrawListAddTextVec2(draw, Gui.V(at), EditorTheme.TextMuted, bytes, null);
                }
            }
        }

        /// <summary>The status bar: what the editor is doing now at the left, and at the right what is selected, where the camera is and what a frame costs, each in a place of its own.</summary>
        private void DrawStatusBar(EditorProject project, ImGuiViewport* main, float delta)
        {
            if (BeginBar("##status_bar", ImGuiDir.Down, ImGui.GetFrameHeight() + Gui.Scaled(2f), EditorTheme.StatusBarBg, main))
            {
                DrawActivity(project);
                ConsoleModel log = _console.Follow(ctx);
                DrawLogCount(IconId.Error, "sb_errors", log.ErrorCount, "error");
                DrawLogCount(IconId.Warning, "sb_warnings", log.WarningCount, "warning");

                float limit = ImGui.GetCursorPosX() + Gui.Scaled(20f);

                // A new number every quarter of a second can be read; one for each frame cannot.
                _statusFrames++;
                _statusTime += delta;
                if (_statusTime >= 0.25f)
                {
                    _statusFps = (int)MathF.Round(_statusFrames / _statusTime);
                    _statusCost = _cpuMilliseconds;
                    _statusFrames = 0;
                    _statusTime = 0f;
                }

                Weft.Core.Numerics.Double3 camera = ctx.Camera.Position;
                float x = ImGui.GetWindowWidth() - Gui.Scaled(8f);
                x = Cell($"{_statusFps} FPS, {_statusCost:0.0} ms", "999 FPS, 99.9 ms", "Frames in a second, and the time the processor takes for one", x, limit);
                x = Cell($"{camera.X:0.0}  {camera.Y:0.0}  {camera.Z:0.0}", "-1000.0  100.0  -1000.0", "Where the camera is, in metres", x, limit);
                Selection selection = project.Selected;
                string selected = selection.Count switch
                {
                    0 => "Nothing selected",
                    1 when project.Selection is { } one => project.World.GetName(one) ?? $"#{one.Id & 0xFFFFFFFF}",
                    _ => $"{selection.Count} selected",
                };
                _ = Cell(selected, "", "What is selected", x, limit);
            }

            ImGui.End();
        }

        private int _statusFrames;
        private float _statusTime;
        private int _statusFps;
        private double _statusCost;

        // One place of the status bar, right of the line before it: as wide as its widest text, so what is beside it does not move. Returns where the next one ends; one that would reach the texts at the left is left out.
        private static float Cell(string text, string widest, string tooltip, float right, float limit)
        {
            float width = MathF.Max(IconUi.TextWidth(text), IconUi.TextWidth(widest)) + Gui.Scaled(8f);
            float left = MathF.Round(right - width);
            if (left < limit)
            {
                return right;
            }

            Gui.SameLine(0f);
            ImGui.SetCursorPosX(left);
            Vector2 at = Gui.CursorScreen;
            ImGui.ImDrawListAddLine(ImGui.GetWindowDrawList(), new ImVec2 { X = at.X - Gui.Scaled(8f), Y = at.Y + 3f }, new ImVec2 { X = at.X - Gui.Scaled(8f), Y = at.Y + ImGui.GetFrameHeight() - 3f }, EditorTheme.Slot(ThemeSlot.ScrollbarGrab), 1f, ImDrawFlags.None);
            ImGui.AlignTextToFramePadding();
            EditorUi.Muted(text);
            Gui.Tooltip(tooltip);
            return left - Gui.Scaled(16f);
        }

        // The errors or the warnings of the console, which may be behind another tab: nothing when there are none.
        private void DrawLogCount(IconId icon, string id, int count, string noun)
        {
            if (count == 0)
            {
                return;
            }

            Gui.SameLine(Gui.Scaled(14f));
            if (EditorUi.ToolButton(_icons, icon, id, $"{Plural.Of(count, noun)} in the console: show it", text: count > 999 ? "999+" : count.ToString(CultureInfo.InvariantCulture)))
            {
                ShowPanel("Console");
            }
        }

        private void DrawActivity(EditorProject project)
        {
            bool held = project.Debugging.Holding;
            string? importing = _drops.Status ?? project.AutoImport.Status;
            (string text, uint color) = held ? ($"Stopped in the Luau debugger ({project.Debugging.PauseReason})", ImGui.GetColorU32Vec4(EditorTheme.PausedAmber))
                : importing is not null ? (importing, EditorTheme.AccentPacked)
                : project.NavigationBaker.IsBusy ? ("Baking the navigation...", EditorTheme.AccentPacked)
                : _dialogFlow.Busy ? ("Waiting for the file dialog...", EditorTheme.AccentPacked)
                : project.IsPlaying ? project.IsPaused ? ("The game is paused", ImGui.GetColorU32Vec4(EditorTheme.PausedAmber)) : ("The game plays", ImGui.GetColorU32Vec4(EditorTheme.PlayingGreen))
                : ("Ready", 0u);
            if (color != 0u)
            {
                float side = Gui.Scaled(8f);
                Vector2 at = Gui.CursorScreen;
                float y = at.Y + ((ImGui.GetFrameHeight() - side) * 0.5f);
                ImGui.Dummy(new ImVec2 { X = side, Y = ImGui.GetFrameHeight() });
                ImGui.ImDrawListAddRectFilled(ImGui.GetWindowDrawList(), new ImVec2 { X = at.X, Y = y }, new ImVec2 { X = at.X + side, Y = y + side }, color, 1f, ImDrawFlags.None);
                Gui.SameLine();
            }

            ImGui.AlignTextToFramePadding();
            Ui.Text(text);
            if ((_drops.Progress ?? project.AutoImport.Progress) is { } progress)
            {
                Gui.SameLine(Gui.Scaled(10f));
                ImGui.SetCursorPosY(ImGui.GetCursorPosY() + Gui.Scaled(4f));
                Ui.ProgressBar(progress, new Vector2(Gui.Scaled(140f), ImGui.GetFrameHeight() - Gui.Scaled(8f)), "");
            }
        }
    }
}
