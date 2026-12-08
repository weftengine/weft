using System.Diagnostics;
using Weft.DevTools;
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
public sealed class ProjectSettingsWindow
{
    private const double CheckEverySeconds = 1.0;

    private readonly ImGuiInspectorUi _ui = new();
    private readonly GameSettingsView _view = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _checkedAt = double.NegativeInfinity;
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

        ImGui.SetNextWindowSize(new ImVec2 { X = 640, Y = 720 }, ImGuiCond.FirstUseEver);
        if (Ui.Begin("Project settings", ref _open, ImGuiWindowFlags.NoDocking))
        {
            double now = _clock.Elapsed.TotalSeconds;
            if (!form.DiskChanged && now - _checkedAt >= CheckEverySeconds)
            {
                _checkedAt = now;
                _ = form.ChangedOnDisk();
            }

            _ui.Icons = ctx.Icons;
            ImGui.PushTextWrapPos(0f);   // the explanations and the paths wrap at the window's edge
            _view.Draw(_ui, form, ctx.Project.Catalog, ctx.Project.AssetsVersion);
            ImGui.PopTextWrapPos();
        }

        Ui.End();
    }
}
