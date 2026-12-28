using System;
using System.Collections.Generic;
using System.Linq;
using Weft.DevTools;
using Weft.Editor.Editing;
using Weft.Editor.Icons;
using Weft.Editor.Panels;
using Weft.Editor.Search;
using Weft.Native.CImGui;
using Weft.Reflection;
using Weft.Graphics;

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

        // The panel's tab in front; with the viewport alone the others come back first.
        private void ShowPanel(string name)
        {
            if (_maximized && name != "Viewport")
            {
                _maximized = false;
                (_restoreFrames, _shownNext) = (2, name);
                return;
            }

            FocusPanel(name);
        }

        /// <summary>The place the panels are docked in. While the viewport is alone it is only kept alive: nothing in it is drawn, and every panel is where it was afterwards.</summary>
        private void LayPanels(ImGuiViewport* main)
        {
            uint dock = ImGui.DockSpaceOverViewport(0, main, _maximized ? ImGuiDockNodeFlags.KeepAliveOnly : ImGuiDockNodeFlags.None, null);
            if (_layout is { } layout && !_maximized)
            {
                PanelLayouts.Build(layout, dock, main->WorkSize);
                _layout = null;
                ctx.LayoutVersion++;
                _selectAssetsFrames = 4;
            }
        }

        private void DrawPanels(Frame? frame, float density, float delta, double now)
        {
            if (_maximized)
            {
                _viewport.Draw(ctx, frame, density, delta, alone: true);
                if (_toggleMaximized)
                {
                    (_maximized, _toggleMaximized, _restoreFrames, _shownNext) = (false, false, 2, "Viewport");
                }

                return;
            }

            _hierarchy.Draw(ctx);
            _inspector.Draw(ctx);
            _viewport.Draw(ctx, frame, density, delta);
            _assets.Draw(ctx, now);
            if (_selectAssetsFrames > 0)
            {
                // A fresh layout opens on the last tab docked in a node. One tab a frame comes to the front.
                switch (--_selectAssetsFrames)
                {
                    case 1: FocusPanel("Viewport"); break;
                    case 0: FocusPanel("Assets"); break;
                }
            }

            _console.Draw(ctx);
            ProfilerPanel.Draw(ctx);
            _graph.Draw(ctx);
            _materialGraph.Draw(ctx);
            _animationGraph.Draw(ctx);
            _skeleton.Draw(ctx);
            _curve.Draw(ctx);
            _engineObjects.Draw(ctx);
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
                _front.AddRange(s_panels.Select(p => p.Panel).Where(IsInFront));
                (_maximized, _toggleMaximized) = (true, false);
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
            foreach ((string panel, IconId icon) in s_panels)
            {
                if (IconUi.MenuItem(_icons, icon, panel))
                {
                    ShowPanel(panel);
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
        }

        private static readonly (string Panel, IconId Icon)[] s_panels =
        [
            ("Viewport", IconId.Frame),
            ("Hierarchy", IconId.Hierarchy),
            ("Inspector", IconId.Inspector),
            ("Assets", IconId.Folder),
            ("Console", IconId.Console),
            ("Profiler", IconId.Speed),
            ("Render graph", IconId.Layers),
        ];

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
            foreach ((string panel, IconId icon) in s_panels)
            {
                yield return Command(panel, "Window", icon, () => ShowPanel(panel));
            }

            yield return Command("Engine objects", "Window", IconId.Data, _engineObjects.Toggle);
            foreach (PanelLayout layout in PanelLayouts.All)
            {
                yield return Command("Layout: " + layout.Name, "Window > Layout", IconId.Layout, () => Arrange(layout));
            }
        }

        private SearchItem Command(string title, string menu, IconId icon, Action run, string? action = null) =>
            new(SearchKind.Command, title, menu, icon, run, action is null ? null : ctx.Shortcut(action));
    }
}
