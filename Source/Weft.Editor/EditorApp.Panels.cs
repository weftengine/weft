using System;
using System.Collections.Generic;
using System.Linq;
using Weft.DevTools;
using Weft.Editor.Editing;
using Weft.Editor.Icons;
using Weft.Editor.Panels;
using Weft.Editor.Search;
using Weft.Editor.Windows;
using Weft.Native.CImGui;
using Weft.Reflection;
using Weft.Graphics;
using Weft.Native.ImGuizmo;

namespace Weft.Editor;

// Where the panels are: the arrangements of the Window menu, the viewport alone, and the quick search, which finds the panels too.
public static unsafe partial class EditorApp
{
    private sealed partial class Frames
    {
        private PanelLayout? _layout;        // the arrangement to build at the next frame
        private int _selectAssetsFrames;     // frames to wait before the Assets tab is selected: the windows are docked a frame or two after the layout is built
        private bool _maximized;             // the viewport takes the room of all the panels
        private bool _toggleMaximized;       // it is to, or no longer, from the next frame on
        private string _shownNext = "Viewport"; // the panel that has the keyboard then
        private int _restoreFrames;          // frames to wait before the tabs of _front are selected again
        private readonly List<string> _front = []; // the panels whose tabs were in front when the viewport was made to be alone

        private static void FocusPanel(string name)
        {
            fixed (byte* bytes = Weft.Interop.Utf8.ToZeroTerminated(name))
            {
                ImGui.SetWindowFocusStr(bytes);
            }
        }

        // The panel's tab in front; with the viewport alone the others come back first. A panel in another window than the one being drawn is brought to the front when that is drawn.
        private void ShowPanel(string name)
        {
            EditorWindow window = WindowOf(name);
            if (window != _drawing)
            {
                window.Show = name;
                window.Window.Raise();
                return;
            }

            if (AloneIn(window) && name != "Viewport")
            {
                _maximized = false;
                (_restoreFrames, _shownNext) = (2, name);
                return;
            }

            FocusPanel(name);
        }

        /// <summary>The place the main window's panels are docked in. While the viewport is alone it is only kept alive: nothing in it is drawn, and every panel is where it was afterwards.</summary>
        private uint LayPanels(ImGuiViewport* main)
        {
            bool alone = AloneIn(_main);
            uint dock = ImGui.DockSpaceOverViewport(0, main, alone ? ImGuiDockNodeFlags.KeepAliveOnly : ImGuiDockNodeFlags.None, null);
            if (_layout is { } layout && !alone)
            {
                PanelLayouts.Build(layout, dock, main->WorkSize);
                _layout = null;
                ctx.LayoutVersion++;
                _selectAssetsFrames = 4;
            }

            return dock;
        }

        // The viewport has taken the room of the panels of this window.
        private bool AloneIn(EditorWindow window) => _maximized && WindowOf("Viewport") == window;

        /// <summary>A panel of the editor.</summary>
        /// <param name="Name">What its tab, the Window menu and the preferences call it.</param>
        /// <param name="Icon">Its icon in the menus.</param>
        /// <param name="Draw">Draws it.</param>
        /// <param name="Shown">It is there: the windows of documents and the engine objects are closed until something opens them.</param>
        /// <param name="Asked">It has something to show and wants to be in front, where its window has to come forward for that; null for a panel that never does.</param>
        private sealed record PanelEntry(string Name, IconId Icon, Action<PanelFrame> Draw, Func<bool> Shown, Func<bool>? Asked = null);

        private readonly record struct PanelFrame(Frame Frame, float Density, float Delta, double Now);

        // In the order they are drawn. The first seven are always there, and in the Window menu.
        private List<PanelEntry> AllPanels()
        {
            static bool Always() => true;
            return
            [
                new("Viewport", IconId.Frame, f => _viewport.Draw(ctx, f.Frame, f.Density, f.Delta), Always),
                new("Hierarchy", IconId.Hierarchy, _ => _hierarchy.Draw(ctx), Always),
                new("Inspector", IconId.Inspector, _ => _inspector.Draw(ctx), Always),
                new("Assets", IconId.Folder, f => _assets.Draw(ctx, f.Now), Always),
                new("Console", IconId.Console, _ => _console.Draw(ctx), Always),
                new("Profiler", IconId.Speed, _ => ProfilerPanel.Draw(ctx), Always),
                new("Render graph", IconId.Layers, _ => _graph.Draw(ctx), Always),
                new("Visual shader", IconId.VisualShader, _ => _materialGraph.Draw(ctx), () => _materialGraph.Open, () => _materialGraph.WantsFocus),
                new("Animation graph", IconId.Animation, _ => _animationGraph.Draw(ctx), () => _animationGraph.Open, () => _animationGraph.WantsFocus),
                new("Skeleton", IconId.Bone, _ => _skeleton.Draw(ctx), () => _skeleton.Open, () => _skeleton.WantsFocus),
                new("Curve", IconId.Curve, _ => _curve.Draw(ctx), () => _curve.Open, () => _curve.WantsFocus),
                new("Engine objects", IconId.Data, _ => _engineObjects.Draw(ctx), () => _engineObjects.IsOpen),
            ];
        }

        private const int FixedPanels = 7;

        private readonly List<PanelEntry> _panels;
        private uint _viewportDock;

        /// <summary>Draws the panels that are in a window.</summary>
        /// <param name="window">The window, whose frame is open.</param>
        /// <param name="dock">Its dock space.</param>
        /// <param name="frame">The frame that the scene is drawn in.</param>
        /// <param name="delta">The time since the last frame, in seconds.</param>
        /// <param name="now">The time, in seconds.</param>
        private void DrawPanels(EditorWindow window, uint dock, Frame frame, float delta, double now)
        {
            var shared = new PanelFrame(frame, window.Window.PixelDensity, delta, now);
            bool viewportHere = WindowOf("Viewport") == window;
            if (viewportHere)
            {
                Gizmo.BeginFrame();
            }

            if (viewportHere && _maximized)
            {
                _viewport.Draw(ctx, frame, shared.Density, delta, alone: true);
                if (_toggleMaximized)
                {
                    (_maximized, _toggleMaximized, _restoreFrames, _shownNext) = (false, false, 2, "Viewport");
                }

                return;
            }

            // What the windows of documents open beside: the viewport, or in the middle of a window that has it not (which ImGui finds in the dock space).
            foreach (PanelEntry panel in _panels)
            {
                if (WindowOf(panel.Name) != window || !panel.Shown())
                {
                    continue;
                }

                ctx.CentralDockId = viewportHere && _viewportDock != 0 && panel.Name != "Viewport" ? _viewportDock : dock;
                DrawPanel(window, panel, shared, dock);
                if (panel.Name == "Viewport")
                {
                    _viewportDock = ctx.CentralDockId;
                }
            }

            if (window == _main && _selectAssetsFrames > 0)
            {
                // A fresh layout opens on the last tab docked in a node. One tab a frame comes to the front.
                switch (--_selectAssetsFrames)
                {
                    case 1: FocusPanel("Viewport"); break;
                    case 0: FocusPanel("Assets"); break;
                }
            }

            if (window.Show is { } shown)
            {
                window.Show = null;
                FocusPanel(shown);
            }

            if (!viewportHere)
            {
                return;
            }

            if (_restoreFrames > 0 && --_restoreFrames == 0)
            {
                // Panels that were not drawn for a while come back as new tabs, the last one in front. ImGui brings one tab a frame in front, the one that is focused last.
                if (_front.Find(panel => !IsInFront(panel)) is { } hidden)
                {
                    _ = _front.Remove(hidden);
                    FocusPanel(hidden);
                    _restoreFrames = 1;
                }
                else
                {
                    FocusPanel(_shownNext);
                }
            }

            if (_toggleMaximized)
            {
                _front.Clear();
                _front.AddRange(_panels.Take(FixedPanels).Select(p => p.Name).Where(p => WindowOf(p) == window && IsInFront(p)));
                (_maximized, _toggleMaximized) = (true, false);
            }
        }

        private void DrawPanel(EditorWindow window, PanelEntry panel, in PanelFrame frame, uint dock)
        {
            bool document = panel.Asked is not null;
            ctx.TabMenu = document ? () => TabMenu(panel) : null;   // the name of its window changes with the document: it asks for the menu itself
            if (panel.Asked?.Invoke() == true && window != _main)
            {
                window.Window.Raise();
            }

            if (window.ToDock.Remove(panel.Name))
            {
                EditorUi.DockNext = dock;
                ImGui.SetNextWindowDockID(dock, ImGuiCond.Always);
            }

            panel.Draw(frame);
            EditorUi.DockNext = 0;
            if (!document && panel.Shown())
            {
                _ = Ui.Begin(panel.Name);
                TabMenu(panel);
                Ui.End();
            }
        }

        // The menu of the tab of the panel, or of its title bar while it floats: right after the panel's window was begun.
        private void TabMenu(PanelEntry panel)
        {
            if (Gui.IsWindowDragged())
            {
                _draggedPanels.Add(panel.Name);
            }
            else
            {
                _panelSizes[panel.Name] = Gui.N(ImGui.GetWindowSize());
            }

            if (Gui.BeginContextMenu("##tab_menu"))
            {
                DrawPlaceMenu(panel.Name);
                if (panel.Name == "Viewport")
                {
                    Ui.Separator();
                    if (IconUi.MenuItem(_icons, IconId.Maximize, "Viewport alone", ctx.Shortcut("view.maximize")))
                    {
                        ToggleMaximized();
                    }
                }

                Gui.EndPopup();
            }
        }

        // The panel, which was drawn in this frame, is not behind another tab.
        private static bool IsInFront(string panel)
        {
            bool front = Ui.Begin(panel);
            Ui.End();
            return front;
        }

        private void ToggleMaximized() => _toggleMaximized = true;

        private void DrawWindowMenu()
        {
            foreach (PanelEntry panel in _panels.Take(FixedPanels))
            {
                if (IconUi.MenuItem(_icons, panel.Icon, panel.Name))
                {
                    ShowPanel(panel.Name);
                }
            }

            if (IconUi.MenuItem(_icons, IconId.Data, "Engine objects", selected: _engineObjects.IsOpen))
            {
                _engineObjects.Toggle();
            }

            Ui.Separator();
            if (IconUi.MenuItem(_icons, IconId.Maximize, "Viewport alone", ctx.Shortcut("view.maximize"), selected: _maximized))
            {
                ToggleMaximized();
            }

            DrawPlacesMenu();
            Ui.Separator();
            if (IconUi.BeginMenu(_icons, IconId.Layout, "Layout"))
            {
                foreach (PanelLayout layout in PanelLayouts.All)
                {
                    if (Gui.MenuItem(layout.Name))
                    {
                        Arrange(layout);
                    }

                    Gui.Tooltip(layout.Description);
                }

                Gui.EndMenu();
            }
        }

        private void Arrange(PanelLayout layout)
        {
            _layout = layout;
            _maximized = false;
            MoveAllBack();
        }

        // ---- What the quick search finds ----

        private IEnumerable<SearchItem> Searchable(SearchKind kind) => kind switch
        {
            SearchKind.Entity => SearchableEntities(),
            SearchKind.Asset => SearchableAssets(),
            _ => SearchableCommands(),
        };

        private IEnumerable<SearchItem> SearchableEntities()
        {
            EditorProject project = ctx.Project;
            foreach (Entity entity in project.World.UserEntities())
            {
                string number = $"#{entity.Id & 0xFFFFFFFF}";
                string? name = project.World.GetName(entity);
                yield return new SearchItem(SearchKind.Entity, name ?? number, name is null ? "" : number, IconCatalog.ForEntity(project.World, entity), () =>
                {
                    project.Selected.Set(entity);
                    ctx.FrameSelection();
                });
            }
        }

        private IEnumerable<SearchItem> SearchableAssets()
        {
            EditorProject project = ctx.Project;
            foreach (Assets.CatalogEntry asset in project.Catalog.AllEntries())
            {
                string path = asset.Path;
                int slash = path.LastIndexOf('/');
                yield return new SearchItem(SearchKind.Asset, asset.Name, slash > 0 ? path[..(path[slash - 1] == '/' ? slash + 1 : slash)] : "", IconCatalog.ForPath(path), () =>
                {
                    ShowPanel("Assets");
                    if (project.Browser.Reveal(path))
                    {
                        _ = project.Browser.Open(path, ctx.OpenHandlers);
                    }
                });
            }
        }

        private IEnumerable<SearchItem> SearchableCommands()
        {
            EditorProject project = ctx.Project;
            bool editing = !project.IsPlaying;
            if (!_dialogFlow.Busy)
            {
                yield return Command("New scene", "File", IconId.NewFile, () => NewScene(project), "file.new");
                yield return Command("Open scene...", "File", IconId.FolderOpen, () => _dialogFlow.OpenScene(), "file.open");
            }

            yield return Command("Save", "File", IconId.Save, () => _ = Save(project), "file.save");
            yield return Command(editing ? "Play" : "Stop", "Toolbar", editing ? IconId.Play : IconId.Stop, () => TogglePlay(project), "play.toggle");
            if (editing)
            {
                yield return Command("Undo", "Edit", IconId.Undo, () => project.Undo(), "edit.undo");
                yield return Command("Redo", "Edit", IconId.Redo, () => project.Redo(), "edit.redo");
                yield return Command("Create an empty entity", "Entity", IconId.EntityEmpty, () => project.CreateEmpty(default));
                yield return Command("Create a point light", "Entity > Light", IconId.Light, () => project.CreatePointLight(default));
                yield return Command("Create a spot light", "Entity > Light", IconId.SpotLight, () => project.CreateSpotLight(default));
                yield return Command("Create a sun", "Entity > Light", IconId.Sun, () => project.CreateSun(default));
                yield return Command("Create a sky", "Entity > Light", IconId.Sky, () => project.CreateSky(default));
                yield return Command("Create fog", "Entity > Light", IconId.Sky, () => project.CreateFog(default));
                yield return Command("Create a camera", "Entity", IconId.Camera, () => project.CreateCamera(default));
                yield return Command("Create a terrain", "Entity", IconId.Terrain, () => project.CreateTerrain(default));
                foreach (PhysicsPreset preset in Enum.GetValues<PhysicsPreset>())
                {
                    yield return Command("Create: " + PhysicsPresets.LabelOf(preset), "Entity > Physics", IconId.Body, () => project.CreatePhysics(preset, default));
                }

                yield return Command("Create a navigation volume", "Entity > Navigation", IconId.Navigation, () => project.CreateNavigationVolume(default));
                yield return Command("Bake the navigation", "Navigation", IconId.Navigation, () => _ = project.NavigationBaker.StartAll());
            }

            yield return Command("Settings of the project", "Project", IconId.Settings, _settings.ShowProject);
            yield return Command("Export the game", "Project", IconId.Export, () => _export?.Show());
            yield return Command("New project", "File", IconId.New, ShowNewProject);
            yield return Command("Settings of the editor", "Edit", IconId.Preferences, _settings.ShowEditor);
            yield return Command("Viewport alone", "Window", IconId.Maximize, ToggleMaximized, "view.maximize");
            foreach (PanelEntry panel in _panels.Where(p => p.Shown()))
            {
                yield return Command(panel.Name, "Window", panel.Icon, () => ShowPanel(panel.Name));
                if (_places.WindowOf(panel.Name) == PanelPlaces.Main)
                {
                    yield return Command($"{panel.Name} in a window of its own", "Window", panel.Icon, () => MoveToNewWindow(panel.Name));
                }
            }

            if (_places.Windows.Count > 0)
            {
                yield return Command("Bring every panel back", "Window", IconId.Undo, MoveAllBack);
            }

            if (!_engineObjects.IsOpen)
            {
                yield return Command("Engine objects", "Window", IconId.Data, _engineObjects.Toggle);
            }

            foreach (PanelLayout layout in PanelLayouts.All)
            {
                yield return Command("Layout: " + layout.Name, "Window > Layout", IconId.Layout, () => Arrange(layout));
            }
        }

        private SearchItem Command(string title, string menu, IconId icon, Action run, string? action = null) =>
            new(SearchKind.Command, title, menu, icon, run, action is null ? null : ctx.Shortcut(action));
    }
}
