using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Weft.Core.Logging;
using Weft.DevTools;
using Weft.Editor.Icons;
using Weft.Editor.Windows;
using Weft.Graphics;
using Weft.Host;
using Weft.Native.CImGui;
using Weft.Platform;

namespace Weft.Editor;

// The windows of the editor besides the main one: panels that a person moved out of it, to another screen for example.
public static unsafe partial class EditorApp
{
    private sealed partial class Frames
    {
        private readonly EditorWindow _main;
        private readonly List<EditorWindow> _windows = [];   // the others
        private readonly PanelPlaces _places;
        private readonly Dictionary<string, Vector2> _panelSizes = [];
        private readonly List<IDisposable> _deferred = [];
        private EditorWindow _drawing;       // the one whose interface is being drawn
        private EditorWindow _active;        // the one with the keyboard
        private EditorWindow _dialogsIn;     // the one the dialogs of the editor open in
        private Action? _move;               // what a person chose to do with a panel, done before the next frame
        private bool _popupOpen;             // in any of them, in the last frame

        private EditorWindow WindowOf(string panel)
        {
            int number = _places.WindowOf(panel);
            return _windows.Find(w => w.Number == number) ?? _main;
        }

        /// <summary>
        /// Frees something when no window shows it any more. The windows are drawn after the frame that draws what is in them, and may show it for one frame longer: it goes with the frame after this one.
        /// </summary>
        private void Defer(IDisposable resource) => _deferred.Add(resource);

        private void GiveDeferredTo(Frame frame)
        {
            foreach (IDisposable resource in _deferred)
            {
                frame.Defer(resource);
            }

            _deferred.Clear();
        }

        // Only while the GPU is idle.
        private void FreeDeferred()
        {
            foreach (IDisposable resource in _deferred)
            {
                resource.Dispose();
            }

            _deferred.Clear();
        }

        // ---- Opening and closing ----

        /// <summary>Opens the windows that panels were moved to and closes those that have none left. Between frames: a window has its ImGui context.</summary>
        private void SyncWindows(EditorProject? project)
        {
            _move?.Invoke();
            _move = null;
            HandOver();
            foreach (EditorWindow window in _windows.ToArray())
            {
                if (window.Window.CloseRequested)
                {
                    window.Window.ClearCloseRequest();
                    if (!window.HasDialog) // a question that waits for its answer
                    {
                        _main.Show = _places.PanelsIn(window.Number).FirstOrDefault(IsShown);
                        _places.Close(window.Number);
                    }
                }

                if (project is null || !_places.PanelsIn(window.Number).Any(IsShown))
                {
                    CloseWindow(window);
                }
                else
                {
                    RememberPlace(window);
                }
            }

            foreach (int number in project is null ? [] : _places.Windows)
            {
                if (_windows.Exists(w => w.Number == number) || !_places.PanelsIn(number).Any(IsShown))
                {
                    continue;
                }

                try
                {
                    OpenWindow(number);
                }
                catch (Exception e) when (e is PlatformException or GraphicsException)
                {
                    _places.Close(number);
                    Say($"The window could not be opened, so its panels stay in the main one:\n{e.Message}");
                }
            }

            _active = _windows.Find(w => w.Window.HasFocus) ?? _main;
            if (!_dialogsIn.HasPopup)
            {
                _dialogsIn = _active;
            }

            _popupOpen = false;
        }

        private bool IsShown(string panel) => _panels.Find(p => p.Name == panel) is { } entry && entry.Shown();

        private static string LayoutFile(int number) => Path.Combine(EditorFolder, $"imgui-{number}.ini");

        private void OpenWindow(int number)
        {
            WindowPlace place = _places.PlaceOf(number);
            var window = new Window("Weft Editor", place.Width, place.Height, WindowOptions.Resizable | WindowOptions.HighPixelDensity | GraphicsDevice.RequiredWindowOptions());
            ImGuiHost? host = null;
            EditorWindow opened;
            try
            {
                _ = EngineIcon.Apply(window);
                host = new ImGuiHost(_main.Host);
                EditorTheme.Apply();
                host.EnableDocking();
                opened = new EditorWindow(number, window, _device, host, ownsWindow: true);
            }
            catch
            {
                host?.Dispose();
                window.Dispose();
                _main.Host.MakeCurrent();
                throw;
            }

            if (place.At is { } at && IsOnAScreen(at.X, at.Y))
            {
                window.MoveTo(at.X, at.Y);
            }

            if (place.Maximized)
            {
                window.Maximize();
            }

            string layout = LayoutFile(number);
            if (!File.Exists(layout))
            {
                opened.ToDock.UnionWith(_places.PanelsIn(number));
            }

            opened.KeepLayoutIn(layout);
            _windows.Add(opened);
            _main.Host.MakeCurrent();
        }

        // A window that was on a screen which is not there any more opens where the system puts it.
        private static bool IsOnAScreen(int x, int y)
        {
            int count;
            uint* displays = Weft.Native.Sdl.SDL.GetDisplays(&count);
            if (displays is null)
            {
                return false;
            }

            bool found = false;
            for (int i = 0; i < count && !found; i++)
            {
                Weft.Native.Sdl.Rect bounds = default;
                found = Weft.Native.Sdl.SDL.GetDisplayBounds(displays[i], &bounds) && x + 40 >= bounds.X && y + 10 >= bounds.Y && x + 40 < bounds.X + bounds.W && y + 10 < bounds.Y + bounds.H;
            }

            Weft.Native.Sdl.SDL.Free(displays);
            return found;
        }

        private void CloseWindow(EditorWindow window)
        {
            _ = _windows.Remove(window);
            if (_dialogsIn == window)
            {
                _dialogsIn = _main;
            }

            _drawing = _active = _main;
            window.Dispose();
            _main.Host.MakeCurrent();
            if (!_places.Windows.Contains(window.Number))
            {
                try
                {
                    File.Delete(LayoutFile(window.Number)); // the next window with this number is another one
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    Log.Warn("Editor", $"The arrangement of a closed window could not be removed: {e.Message}");
                }
            }
        }

        // The editor ends: the windows are there again the next time.
        private void CloseWindows()
        {
            FreeDeferred();
            foreach (EditorWindow window in _windows.ToArray())
            {
                CloseWindow(window);
            }
        }

        private void RememberPlace(EditorWindow window)
        {
            if (window.IsVisible)
            {
                WindowPlace old = _places.PlaceOf(window.Number);
                (int width, int height) = window.Window.LogicalSize;
                bool maximized = window.Window.IsMaximized;
                _places.SetPlace(window.Number, maximized || width < PanelPlaces.MinSize || height < PanelPlaces.MinSize ? old with { Maximized = maximized } : new WindowPlace(width, height, window.Window.Position));
            }
        }

        // ---- Moving panels ----

        private void MoveToNewWindow(string panel) => _move = () => PutInNewWindow(panel, NewPlace(panel));

        private void MoveToWindow(string panel, int number) => _move = () => PutInWindow(panel, number);

        // The size the panel has where it is.
        private WindowPlace NewPlace(string panel)
        {
            Vector2 size = Vector2.Max(_panelSizes.GetValueOrDefault(panel, new Vector2(900f, 650f)), new Vector2(480f, 360f));
            return new WindowPlace((int)size.X, (int)size.Y);
        }

        // Between frames.
        private int PutInNewWindow(string panel, WindowPlace place)
        {
            int number = _places.MoveToNew(panel, place);
            File.Delete(LayoutFile(number));
            return number;
        }

        // Between frames.
        private void PutInWindow(string panel, int number)
        {
            if (!_places.Move(panel, number))
            {
                return;
            }

            EditorWindow window = WindowOf(panel);
            if (window != _main) // where the panel still has its place
            {
                _ = window.ToDock.Add(panel);
            }

            window.Show = panel;
            window.Window.Raise();
        }

        private void MoveAllBack() => _move = _places.Clear;

        /// <summary>What can be done with the panel's place: in the menu of its tab.</summary>
        private void DrawPlaceMenu(string panel)
        {
            int here = _places.WindowOf(panel);
            if (IconUi.MenuItem(_icons, IconId.Frame, "Open in a window of its own", enabled: here == PanelPlaces.Main || _places.PanelsIn(here).Count > 1))
            {
                MoveToNewWindow(panel);
            }

            foreach (EditorWindow window in _windows)
            {
                if (window.Number != here && IconUi.MenuItem(_icons, IconId.Layout, $"Move to the window of {_places.PanelsIn(window.Number)[0]}"))
                {
                    MoveToWindow(panel, window.Number);
                }
            }

            if (here != PanelPlaces.Main && IconUi.MenuItem(_icons, IconId.Undo, "Move back to the main window"))
            {
                MoveToWindow(panel, PanelPlaces.Main);
            }
        }

        private void DrawPlacesMenu()
        {
            if (IconUi.BeginMenu(_icons, IconId.Frame, "In a window of its own"))
            {
                foreach (PanelEntry panel in _panels)
                {
                    bool out_ = _places.WindowOf(panel.Name) != PanelPlaces.Main;
                    if (panel.Shown() && IconUi.MenuItem(_icons, panel.Icon, panel.Name, selected: out_))
                    {
                        if (out_)
                        {
                            MoveToWindow(panel.Name, PanelPlaces.Main);
                        }
                        else
                        {
                            MoveToNewWindow(panel.Name);
                        }
                    }
                }

                Gui.EndMenu();
            }

            if (IconUi.MenuItem(_icons, IconId.Undo, "Bring every panel back", enabled: _places.Windows.Count > 0))
            {
                MoveAllBack();
            }
        }

        // ---- A frame ----

        private void BeginWindow(EditorWindow window, float delta)
        {
            _drawing = window;
            window.Host.BeginFrame(Math.Max(delta, 1e-4f));
            Gui.HideNavCursorWhileMouseIsUsed();
            Gui.NotePopups();
            if (window == _dialogsIn)
            {
                _quickSearch.SwallowSecondClick();
            }

            ApplyUiScale();
            EditorTheme.Sync(_prefs);
            if (window.Theme != EditorTheme.Version)
            {
                window.Theme = EditorTheme.Version;
                EditorTheme.ApplyColors();
            }

            window.OfferIncoming();
        }

        private void EndWindow(EditorWindow window)
        {
            window.HasDialog = ImGui.GetTopMostPopupModal() != null;
            window.HasPopup = Gui.AnyPopupOpen();
            _popupOpen |= window.HasPopup;
            FollowDrag(window);
            window.Host.EndFrame();
        }

        /// <summary>The windows in the order they are drawn: the one with the dialogs first, as a dialog may make a new session, which the viewport's picture is then made for in the same frame.</summary>
        private IEnumerable<EditorWindow> InDrawingOrder()
        {
            yield return _dialogsIn;
            foreach (EditorWindow window in _windows.Prepend(_main))
            {
                if (window != _dialogsIn)
                {
                    yield return window;
                }
            }
        }

        /// <summary>The interface of a window besides the main one: its panels, in a dock space that takes all of it.</summary>
        private void DrawOther(EditorWindow window, EditorProject project, Frame frame, float delta, double now)
        {
            window.SetTitle(string.Join(", ", _places.PanelsIn(window.Number).Where(IsShown)) + " - Weft Editor");
            KeyboardOf(window, project, () =>
            {
                uint dock = ImGui.DockSpaceOverViewport(0, ImGui.GetMainViewport(), AloneIn(window) ? ImGuiDockNodeFlags.KeepAliveOnly : ImGuiDockNodeFlags.None, null);
                DrawDialogs(window, project);
                DrawPanels(window, dock, frame, delta, now);
                DrawBlockers(window, project);
            });
        }

        /// <summary>
        /// Draws a window, after the shortcuts that were pressed in it. A panel in a window without the keyboard goes on being the focused one there, in ImGui's eyes: what it says about the keyboard does not count then.
        /// </summary>
        private void KeyboardOf(EditorWindow window, EditorProject project, Action draw)
        {
            if (window == _active)
            {
                Shortcuts(project);
                ctx.GraphFocused = false;   // set again by the graph editor that has the keyboard
                draw();
                return;
            }

            bool graph = ctx.GraphFocused;
            draw();
            ctx.GraphFocused = graph;
            if (WindowOf("Viewport") == window)
            {
                ctx.ViewportFocused = false;
            }
        }

        // The editor's dialogs, in the window that is being worked in.
        private void DrawDialogs(EditorWindow window, EditorProject project)
        {
            if (window == _dialogsIn)
            {
                _packageDialogs.Draw(project.Browser);
                _newProject.Draw();
                _quickSearch.Draw(_icons);
                DrawModals(project);
            }
        }

        // What must not be changed now: while the game is stopped in the debugger, or a dialog in another window waits for its answer.
        private void DrawBlockers(EditorWindow window, EditorProject project)
        {
            EditorWindow? asking = _windows.Prepend(_main).FirstOrDefault(w => w != window && w.HasDialog);
            if ((project.Debugging.Holding || asking is not null) && DrawBlocker() && Gui.MouseClicked(ImGuiMouseButton.Left))
            {
                asking?.Window.Raise();
            }
        }

        // False when the main window, which waits for the screen, was not shown.
        private bool PresentWindows()
        {
            bool shown = _main.Present(_imgui);
            foreach (EditorWindow window in _windows)
            {
                _ = window.Present(_imgui);
            }

            _main.Host.MakeCurrent();
            return shown;
        }
    }
}
