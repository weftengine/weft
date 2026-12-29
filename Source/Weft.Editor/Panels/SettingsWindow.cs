using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using Weft.DevTools;
using Weft.Editor.Editing;
using Weft.Editor.Icons;
using Weft.Editor.Input;
using Weft.Editor.Inspector;
using Weft.Editor.Settings;
using Weft.Editor.Themes;
using Weft.Native.CImGui;

namespace Weft.Editor.Panels;

/// <summary>
/// The <b>Settings</b>: one window for the editor's own (its interface, the viewport, the shortcuts), which apply at once and are kept in <c>preferences.xml</c>, and for the project's (<see cref="GameSettingsForm"/>, the fields of
/// <c>game.wgam</c>), which are written with <i>Apply</i>. A tree of pages is at the left with a search over it that finds the settings of every page; a page has its settings in sections that fold, and a setting that is not what it
/// was at first has an arrow that puts it back. It can float or be docked with the panels, and works without a project, with the editor's half alone.
/// <para>
/// It opens by itself when a move of files changed the entry scene or the icon (the form was offered the new paths) and, while open, looks at the file on disk once a second so that a change made by another program is said before
/// it can be overwritten. What the project's fields decide is in the form and <see cref="GameSettingsView"/>, and what a shortcut does is in <see cref="KeyBindingEditor"/>.
/// </para>
/// </summary>
public sealed unsafe partial class SettingsWindow
{
    private const double CheckEverySeconds = 1.0;
    private const float DefaultWidth = 860f;
    private const float DefaultHeight = 560f;
    private const float MinWidth = 460f;
    private const float MinHeight = 260f;

    /// <summary>A page of the tree.</summary>
    /// <param name="Name">What it is called.</param>
    /// <param name="Icon">Its icon.</param>
    /// <param name="Project">The page of the project's settings it is, or null for one of the editor.</param>
    private sealed record Page(string Name, IconId Icon, GameSettingsPage? Project = null);

    /// <summary>A setting of the editor: how it is drawn, and whether it is what it was at first.</summary>
    private sealed record Setting(Page Page, string Section, string Label, string Help, Action Draw, Func<bool> IsDefault, Action Reset);

    private static readonly Page s_interface = new("Interface", IconId.Preferences);
    private static readonly Page s_viewport = new("Viewport", IconId.Camera);
    private static readonly Page s_shortcuts = new("Shortcuts", IconId.Keys);
    private static readonly Page[] s_editorPages = [s_interface, s_viewport, s_shortcuts];
    private static readonly Page[] s_projectPages = [.. GameSettingsView.Pages.Select(page => new Page(page.Name, page.Icon, page))];

    private readonly EditorPreferences _preferences;
    private readonly GizmoSettings _gizmo;
    private readonly IKeyState _keys;
    private readonly KeyBindingEditor _bindings;
    private readonly List<Setting> _settings = [];
    private readonly ImGuiInspectorUi _ui = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private GameSettingsView _view = new();
    private GameSettingsForm? _viewFor;
    private double _checkedAt = double.NegativeInfinity;
    private Page _page = s_interface;
    private string _search = "";
    private bool _open;
    private bool _opening;

    /// <summary>Makes the window over the preferences and the settings that are kept in them.</summary>
    public SettingsWindow(EditorPreferences preferences, Keymap keymap, GizmoSettings gizmo, IKeyState keys)
    {
        _preferences = preferences ?? throw new ArgumentNullException(nameof(preferences));
        _gizmo = gizmo ?? throw new ArgumentNullException(nameof(gizmo));
        _keys = keys ?? throw new ArgumentNullException(nameof(keys));
        _bindings = new KeyBindingEditor(keymap);
        Describe();
    }

    /// <summary>The editor's icons for the pages and the buttons; null for text alone.</summary>
    public EditorIcons? Icons { get; init; }

    /// <summary>The window is shown.</summary>
    public bool IsOpen => _open;

    /// <summary>True while a shortcut waits for its key: the editor's own shortcuts are off meanwhile (<see cref="Keymap.Suspended"/>).</summary>
    public bool Capturing => _bindings.Capturing is not null;

    /// <summary>The most the window may measure in a viewport of this size (points) while it floats: 90% of its width and 80% of its height.</summary>
    public static (float Width, float Height) Limits(float viewportWidth, float viewportHeight) => (viewportWidth * 0.9f, viewportHeight * 0.8f);

    /// <summary>The size the window opens at in a viewport of this size (points): 860 by 560, or what <see cref="Limits"/> allows when that is less.</summary>
    public static (float Width, float Height) DefaultSize(float viewportWidth, float viewportHeight)
    {
        var (maxWidth, maxHeight) = Limits(viewportWidth, viewportHeight);
        return (Math.Min(DefaultWidth, maxWidth), Math.Min(DefaultHeight, maxHeight));
    }

    /// <summary>Shows the window on the page it was on last.</summary>
    public void Show()
    {
        _opening |= !_open;   // what is shown of the project is what the file has now, unless there are edits in the form
        _open = true;
    }

    /// <summary>Shows the window on the settings of the editor.</summary>
    public void ShowEditor() => Show(_page.Project is null ? _page : s_interface);

    /// <summary>Shows the window on the settings of the project.</summary>
    public void ShowProject() => Show(_page.Project is null ? s_projectPages[0] : _page);

    private void Show(Page page)
    {
        _page = page;
        _search = "";
        Show();
        fixed (byte* name = "Settings\0"u8)
        {
            ImGui.SetWindowFocusStr(name);     // it may be a tab behind another one
        }
    }

    /// <summary>
    /// Draws the window if it is open, and opens it when the form of the project has been offered the paths of a move; call it every frame.
    /// </summary>
    /// <param name="ctx">The open project's, or null while there is none.</param>
    public void Draw(EditorContext? ctx)
    {
        GameSettingsForm? form = ctx?.Project.GameSettings;
        if (!ReferenceEquals(_viewFor, form))
        {
            _viewFor = form;
            _view = new GameSettingsView();     // what it remembers is of the project
            if (form is null && _page.Project is not null)
            {
                _page = s_interface;
            }
        }

        if (form is not null && form.TakeOfferNotice())
        {
            GameSettingsPage moved = GameSettingsView.PageOf(form.Field(form.OfferedMoves[0].FieldId).Section);
            Show(s_projectPages.First(page => page.Project == moved));     // where the field is that a move changed
        }

        if (!_open)
        {
            _bindings.Cancel();
            return;
        }

        if (_opening)
        {
            _opening = false;
            form?.ReloadIfClean();
        }

        _ = _bindings.Poll(_keys);

        // Floating, it fits the editor's window: what does not fit scrolls in it, and the buttons stay at the bottom.
        ImGuiViewport* main = ImGui.GetMainViewport();
        var (maxWidth, maxHeight) = Limits(main->Size.X, main->Size.Y);
        ImGui.SetNextWindowSizeConstraints(new ImVec2 { X = Math.Min(MinWidth, maxWidth), Y = Math.Min(MinHeight, maxHeight) }, new ImVec2 { X = maxWidth, Y = maxHeight }, null, null);
        EditorUi.PlaceDialog(DefaultWidth, DefaultHeight);
        if (Ui.Begin("Settings", ref _open, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
        {
            _ui.Icons = Icons;
            if (form is not null)
            {
                Watch(form);
            }

            string search = _search.Trim();
            bool project = form is not null && (search.Length > 0 ? form.IsDirty : _page.Project is not null);
            bool footer = !project || GameSettingsView.HasFooter(form!);
            float footerHeight = !footer ? 0f : ImGui.GetFrameHeightWithSpacing() + (ImGui.GetStyle()->ItemSpacing.Y * 2f) + 1f + (project ? ImGui.GetTextLineHeightWithSpacing() * GameSettingsView.FooterTextLines : 0f);
            float height = MathF.Max(Gui.Scaled(80f), Gui.Available.Y - footerHeight);
            DrawTree(form, height);
            if (Gui.BeginChild("##settings_page", new Vector2(0f, height), ImGuiChildFlags.AlwaysUseWindowPadding, ImGuiWindowFlags.None))
            {
                ImGui.PushTextWrapPos(0f);   // the explanations and the paths wrap at the window's edge
                DrawPages(ctx, form, _search.Trim());
                ImGui.PopTextWrapPos();
            }

            Gui.EndChild();
            if (footer)
            {
                Ui.Separator();
                DrawFooter(project ? form : null);
            }
        }

        if (!Capturing && !ImGui.IsWindowDocked())
        {
            EditorUi.EscapeCloses(ref _open);
        }

        Ui.End();
        if (!_open || (_page != s_shortcuts && _search.Length == 0))
        {
            _bindings.Cancel();
        }
    }

    private void Watch(GameSettingsForm form)
    {
        double now = _clock.Elapsed.TotalSeconds;
        if (!form.DiskChanged && now - _checkedAt >= CheckEverySeconds)
        {
            _checkedAt = now;
            _ = form.ChangedOnDisk();
        }
    }

    // ---- The tree -----------------------------------------------------------------------------------------------------------------

    private void DrawTree(GameSettingsForm? form, float height)
    {
        EditorUi.BeginPageList("##settings_tree", height);
        _ = EditorUi.SearchField(Icons, "##settings_search", ref _search, Gui.Available.X, "Search the settings");
        Ui.Spacing();
        string search = _search.Trim();
        DrawBranch("Editor", IconId.Preferences, s_editorPages, null, search);
        if (form is not null)
        {
            DrawBranch("Project", IconId.Settings, s_projectPages, form, search);
        }

        EditorUi.EndPageList();
    }

    private void DrawBranch(string name, IconId icon, Page[] pages, GameSettingsForm? form, string search)
    {
        Page[] found = search.Length == 0 ? pages : [.. pages.Where(page => Finds(page, form, search))];
        if (found.Length == 0 || !IconUi.TreeNode(Icons, icon, name, ImGuiTreeNodeFlags.DefaultOpen | ImGuiTreeNodeFlags.SpanFullWidth))
        {
            return;
        }

        ImGui.Indent(Gui.Scaled(22f));
        foreach (Page page in found)
        {
            // A page with a problem says so in the tree: it may be what holds back Apply while another page is shown. One with edits has the star of a scene that is not saved.
            GameField[] fields = form is null || page.Project is null ? [] : [.. form.Fields.Where(f => page.Project.Sections.Contains(f.Section))];
            bool wrong = fields.Any(f => f.Problem is not null);
            string label = page.Name + (fields.Any(f => f.IsDirty) ? " *" : "") + "###" + page.Name;
            if (EditorUi.PageRow(Icons, wrong ? IconId.Error : page.Icon, label, search.Length == 0 && page == _page))
            {
                _page = page;
                _search = "";
            }
        }

        ImGui.Unindent(Gui.Scaled(22f));
        ImGui.TreePop();
    }

    // ---- The pages ----------------------------------------------------------------------------------------------------------------

    /// <summary>Every word of <paramref name="search"/> is in one of <paramref name="texts"/>; true for no words.</summary>
    internal static bool Finds(string search, params ReadOnlySpan<string> texts)
    {
        foreach (string word in search.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            bool found = false;
            foreach (string text in texts)
            {
                found |= text.Contains(word, StringComparison.OrdinalIgnoreCase);
            }

            if (!found)
            {
                return false;
            }
        }

        return true;
    }

    private bool Finds(Page page, GameSettingsForm? form, string search) =>
        page.Project is { } project ? form is not null && form.Fields.Any(field => project.Sections.Contains(field.Section) && Finds(search, project.Name, field.Section, field.Label))
        : page == s_shortcuts ? FoundBindings(search).Any()
        : _settings.Any(setting => setting.Page == page && Finds(search, page.Name, setting.Section, setting.Label));

    // The page that is chosen, or while something is searched for, what is found on each.
    private void DrawPages(EditorContext? ctx, GameSettingsForm? form, string search)
    {
        if (search.Length == 0)
        {
            DrawPage(ctx, form, _page, "");
            return;
        }

        bool any = false;
        foreach (Page page in form is null ? s_editorPages : s_editorPages.Concat(s_projectPages))
        {
            if (Finds(page, form, search))
            {
                any = true;
                DrawPage(ctx, form, page, search);
            }
        }

        if (!any)
        {
            EditorUi.Muted("No setting has that in its name.");
        }
    }

    private void DrawPage(EditorContext? ctx, GameSettingsForm? form, Page page, string search)
    {
        if (page.Project is { } project)
        {
            DrawProjectPage(ctx!, form!, project, search);
        }
        else if (page == s_shortcuts)
        {
            DrawShortcuts(search);
        }
        else
        {
            foreach (IGrouping<string, Setting> section in _settings.Where(s => s.Page == page && Finds(search, page.Name, s.Section, s.Label)).GroupBy(s => s.Section))
            {
                if (!Section(page.Name, section.Key, search))
                {
                    continue;
                }

                foreach (Setting setting in section)
                {
                    Gui.OfferReset(Icons, !setting.IsDefault());
                    setting.Draw();
                    if (setting.Help.Length > 0)
                    {
                        Gui.Tooltip(setting.Help);
                    }

                    if (Gui.TakeReset())
                    {
                        setting.Reset();
                    }
                }

                Ui.Spacing();
            }
        }
    }

    private void DrawProjectPage(EditorContext ctx, GameSettingsForm form, GameSettingsPage page, string search)
    {
        if (search.Length == 0)
        {
            _view.DrawHead(_ui, form, ctx.Project.AssetsVersion);
        }

        if (!GameSettingsView.HasFooter(form))
        {
            return;
        }

        foreach (string section in page.Sections)
        {
            if (!form.Fields.Any(f => f.Section == section && Finds(search, page.Name, section, f.Label)) || !Section(page.Name, section, search))
            {
                continue;
            }

            _view.DrawFields(_ui, form, ctx.Project.Catalog, f => f.Section == section && Finds(search, page.Name, section, f.Label));
            Ui.Spacing();
        }
    }

    // The bar of a section; among the results of a search it has the page before it.
    private static bool Section(string page, string section, string search) =>
        EditorUi.Section((search.Length == 0 || section == page ? section : page + " / " + section) + "###" + page + "/" + section);

    // ---- The footer ---------------------------------------------------------------------------------------------------------------

    private void DrawFooter(GameSettingsForm? form)
    {
        if (form is not null)
        {
            GameSettingsView.DrawFooter(_ui, form);
            return;
        }

        if (IconUi.Button(Icons, IconId.Undo, "Reset to defaults"))
        {
            _preferences.ResetValues();
            _preferences.ApplyTo(_gizmo);
        }

        Gui.Tooltip("The interface and the viewport; the shortcuts have a button of their own.");
        Gui.SameLine(Gui.Scaled(12f));
        ImGui.AlignTextToFramePadding();
        ImGui.PushStyleColorU32(ImGuiCol.Text, EditorTheme.TextMuted);
        EditorUi.CutText(_preferences.FilePath is null ? "These settings are not saved." : _preferences.Persistent ? "Saved in " + DisplayPath.Of(_preferences.FilePath) : "Not saved in this run: " + DisplayPath.Of(_preferences.FilePath) + " could not be read.");
        ImGui.PopStyleColor(1);
    }

    // ---- The settings of the editor -------------------------------------------------------------------------------------------------

    private void Describe()
    {
        var first = new GizmoSettings();
        const string look = "Look";
        Add(s_interface, look, "Theme", "Dark is a neutral grey, Slate a bluer one. The change applies at once.", DrawTheme, () => _preferences.Theme == ThemePreset.Dark.Name, () => _preferences.Theme = ThemePreset.Dark.Name);
        Add(s_interface, look, "Accent", "", DrawAccent, () => _preferences.Accent.ToHex() == ThemePreset.DefaultAccent.ToHex(), _preferences.ResetAccent);
        Number(s_interface, look, "Size of the interface", "The size of the texts, the icons and the room between them.", () => (float)_preferences.UiScale, v => _preferences.UiScale = v, 1f, 0.01f, 0.5f, 3f, "%.2f x");
        Toggle(s_interface, "Graph editors", "Map of the graph", "Draws a small map of the whole graph in the corner of the graph editors.", () => _preferences.GraphMinimap, v => _preferences.GraphMinimap = v, false);

        Number(s_interface, "Unsaved work", "Keep a copy every", "The copy is offered back when the editor did not close as it should. 0 is never.", () => (float)_preferences.AutosaveMinutes, v => _preferences.AutosaveMinutes = MathF.Round(v), 2f, 0.1f, 0f, 60f, "%.0f min");

        Number(s_viewport, "Camera", "Fly speed", "How fast WASD flies while the right mouse button is held. Shift is three times as fast.", () => (float)_preferences.CameraSpeed, v => _preferences.CameraSpeed = v, 6f, 0.1f, GizmoSettings.MinCameraSpeed, GizmoSettings.MaxCameraSpeed, "%.1f m/s");
        const string tools = "Move, rotate and scale";
        Toggle(s_viewport, tools, "World axes", "The tools go along the axes of the world, not those of what is selected.", () => _gizmo.World, v => _gizmo.World = v, first.World);
        Add(s_viewport, tools, "Turn around", "What several selected entities turn and scale around.", DrawPivot, () => _gizmo.Pivot == first.Pivot, () => _gizmo.Pivot = first.Pivot);
        Toggle(s_viewport, tools, "Snap", "The tools go in steps.", () => _gizmo.Snap, v => _gizmo.Snap = v, first.Snap);
        Number(s_viewport, tools, "Move step", "", () => _gizmo.MoveStep, v => _gizmo.MoveStep = v, first.MoveStep, 0.01f, 0.001f, 1000f, "%.4g m");
        Number(s_viewport, tools, "Rotate step", "", () => _gizmo.RotateStep, v => _gizmo.RotateStep = v, first.RotateStep, 0.1f, 0.01f, 180f, "%.4g°");
        Number(s_viewport, tools, "Scale step", "", () => _gizmo.ScaleStep, v => _gizmo.ScaleStep = v, first.ScaleStep, 0.01f, 0.001f, 100f, "x %.4g");
        const string shown = "What is drawn";
        Toggle(s_viewport, shown, "Grid", "The grid on the ground.", () => _gizmo.ShowGrid, v => _gizmo.ShowGrid = v, first.ShowGrid);
        Toggle(s_viewport, shown, "Icons and outlines", "The marks of lights and cameras, and the outlines of what is selected.", () => _gizmo.ShowHelpers, v => _gizmo.ShowHelpers = v, first.ShowHelpers);
        Toggle(s_viewport, shown, "Game camera while playing", "Play shows what the game's main camera sees.", () => _gizmo.PreferGameCamera, v => _gizmo.PreferGameCamera = v, first.PreferGameCamera);
    }

    private void Add(Page page, string section, string label, string help, Action draw, Func<bool> isDefault, Action reset) =>
        _settings.Add(new Setting(page, section, label, help, draw, isDefault, reset));

    private void Toggle(Page page, string section, string label, string help, Func<bool> get, Action<bool> set, bool first) =>
        Add(page, section, label, help, () =>
        {
            bool value = get();
            if (Gui.FieldCheckbox(label, ref value))
            {
                set(value);
            }
        }, () => get() == first, () => set(first));

    private void Number(Page page, string section, string label, string help, Func<float> get, Action<float> set, float first, float speed, float min, float max, string format) =>
        Add(page, section, label, help, () =>
        {
            float value = get();
            if (Gui.DragFloat(Gui.Field(label), ref value, speed, min, max, format))
            {
                set(value);
            }
        }, () => get() == first, () => set(first));

    private void DrawPivot()
    {
        int pivot = (int)_gizmo.Pivot;
        if (Ui.Combo(Gui.Field("Turn around"), ref pivot, "The middle of them all", "The one selected last", "Each around itself"))
        {
            _gizmo.Pivot = (PivotMode)pivot;
        }
    }
}
