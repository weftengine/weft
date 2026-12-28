using System;
using System.Diagnostics;
using System.Linq;
using Weft.DevTools;
using Weft.Editor.Icons;
using Weft.Editor.Inspector;
using Weft.Editor.Settings;
using Weft.Native.CImGui;

namespace Weft.Editor.Panels;

/// <summary>
/// <b>Project &gt; Settings</b>: a floating window around <see cref="GameSettingsView"/>, which draws the project's <see cref="GameSettingsForm"/> (the fields of <c>game.wgam</c>, with their problems, <i>Apply</i>, <i>Revert</i>
/// and <i>Reload</i>). It opens by itself when a move of files changed the entry scene or the icon (the form was offered the new paths) and, while open, looks at the file on disk once a second so that a change made
/// by another program is said before it can be overwritten. Not on the scene's undo history: the file is written when <i>Apply</i> is pressed. Everything it decides is in the form and the view, which the tests drive without a window;
/// this class is only the ImGui window.
/// </summary>
public sealed unsafe class ProjectSettingsWindow
{
    private const double CheckEverySeconds = 1.0;
    private const float DefaultWidth = 700f;
    private const float DefaultHeight = 480f;
    private const float MinWidth = 420f;
    private const float MinHeight = 260f;
    private const string BodyId = "##project_settings_body";
    private const string FooterId = "##project_settings_footer";

    /// <summary>The most the window may measure in a viewport of this size (points): 90% of its width and 80% of its height.</summary>
    public static (float Width, float Height) Limits(float viewportWidth, float viewportHeight) => (viewportWidth * 0.9f, viewportHeight * 0.8f);

    /// <summary>The size the window opens at in a viewport of this size (points): 700 by 480, or what <see cref="Limits"/> allows when that is less.</summary>
    public static (float Width, float Height) DefaultSize(float viewportWidth, float viewportHeight)
    {
        var (maxWidth, maxHeight) = Limits(viewportWidth, viewportHeight);
        return (Math.Min(DefaultWidth, maxWidth), Math.Min(DefaultHeight, maxHeight));
    }

    private readonly ImGuiInspectorUi _ui = new();
    private readonly GameSettingsView _view = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _checkedAt = double.NegativeInfinity;
    private GameSettingsPage _page = GameSettingsView.Pages[0];
    private bool _open;
    private bool _opening;

    /// <summary>The window is shown.</summary>
    public bool IsOpen => _open;

    /// <summary>Shows the window (focused when it is open already).</summary>
    public void Show()
    {
        _opening |= !_open;   // what is shown is what the file has now, unless there are edits in the form
        _open = true;
    }

    /// <summary>Draws the window if it is open, and opens it when the form has been offered the paths of a move; call it every frame while a project is open.</summary>
    public void Draw(EditorContext ctx)
    {
        GameSettingsForm form = ctx.Project.GameSettings;
        if (form.TakeOfferNotice())
        {
            _open = true;
            _page = GameSettingsView.PageOf(form.Field(form.OfferedMoves[0].FieldId).Section);     // where the field is that a move changed
        }

        if (_opening && _open)
        {
            _opening = false;
            form.ReloadIfClean();
        }

        if (!_open)
        {
            return;
        }

        // A size of its own that fits the editor's window: 700 by 480 points at most 90% of its width and 80% of its height (a saved layout that is larger is brought down to this too). The window keeps its size while
        // its fields change; what does not fit scrolls inside it, and the buttons stay at the bottom.
        ImGuiViewport* main = ImGui.GetMainViewport();
        var (maxWidth, maxHeight) = Limits(main->Size.X, main->Size.Y);
        ImGui.SetNextWindowSizeConstraints(new ImVec2 { X = Math.Min(MinWidth, maxWidth), Y = Math.Min(MinHeight, maxHeight) }, new ImVec2 { X = maxWidth, Y = maxHeight }, null, null);
        var (width, height) = DefaultSize(main->Size.X, main->Size.Y);
        ImGui.SetNextWindowSize(new ImVec2 { X = width, Y = height }, ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowPos(new ImVec2 { X = main->Pos.X + (main->Size.X / 2f), Y = main->Pos.Y + (main->Size.Y / 2f) }, ImGuiCond.FirstUseEver, new ImVec2 { X = 0.5f, Y = 0.5f });
        if (Ui.Begin("Project settings", ref _open, ImGuiWindowFlags.NoDocking))
        {
            double now = _clock.Elapsed.TotalSeconds;
            if (!form.DiskChanged && now - _checkedAt >= CheckEverySeconds)
            {
                _checkedAt = now;
                _ = form.ChangedOnDisk();
            }

            _ui.Icons = ctx.Icons;
            bool footer = GameSettingsView.HasFooter(form);
            float footerHeight = footer ? ImGui.GetFrameHeightWithSpacing() + (ImGui.GetTextLineHeightWithSpacing() * GameSettingsView.FooterTextLines) + ImGui.GetStyle()->ItemSpacing.Y : 0f;
            if (footer)
            {
                EditorUi.BeginPageList("##project_settings_pages", Gui.Available.Y - footerHeight);
                foreach (GameSettingsPage page in GameSettingsView.Pages)
                {
                    // A page with a problem says so in the list: it may be what holds back Apply while another page is shown.
                    bool wrong = form.Fields.Any(f => f.Problem is not null && page.Sections.Contains(f.Section));
                    if (EditorUi.PageRow(ctx.Icons, wrong ? IconId.Error : page.Icon, page.Name, page == _page))
                    {
                        _page = page;
                    }
                }

                EditorUi.EndPageList();
            }

            ImGui.PushTextWrapPos(0f);   // the explanations and the paths wrap at the window's edge
            if (Gui.BeginChild(BodyId, new System.Numerics.Vector2(0f, -footerHeight), ImGuiChildFlags.AlwaysUseWindowPadding, ImGuiWindowFlags.None))
            {
                _view.DrawBody(_ui, form, ctx.Project.Catalog, ctx.Project.AssetsVersion, _page);
            }

            ImGui.EndChild();
            if (footer)
            {
                ImGui.Separator();
                if (Gui.BeginChild(FooterId, default))
                {
                    GameSettingsView.DrawFooter(_ui, form);
                }

                ImGui.EndChild();
            }

            ImGui.PopTextWrapPos();
        }

        EditorUi.EscapeCloses(ref _open);
        Ui.End();
    }
}
