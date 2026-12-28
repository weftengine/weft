using System.Numerics;
using Weft.DevTools;
using Weft.Native.CImGui;

namespace Weft.Editor.Panels;

/// <summary>The window of a document that is edited on its own (a graph, a skeleton): it opens as a tab beside the viewport and takes the focus, and a person puts it where they like from there.</summary>
internal sealed class DocumentWindow(string id)
{
    private bool _dockNext;
    private bool _focusNext;
    private bool _docked;
    private int _layout;

    /// <summary>Puts the window beside the viewport when it is drawn next.</summary>
    public void Dock() => _dockNext = true;

    /// <summary>It is to have the focus when it is drawn next.</summary>
    public bool WantsFocus => _focusNext;

    /// <summary>Gives the window the focus when it is drawn next.</summary>
    public void Focus() => _focusNext = true;

    /// <summary>Begins the window, whose tab says <paramref name="title"/>. False when nothing of it is seen; <c>Ui.End</c> is called in any case.</summary>
    public bool Begin(EditorContext ctx, string title, ref bool open)
    {
        // An arrangement of the panels that was just chosen threw out everything that was docked: this goes back to the viewport's side, unless a person had it float.
        bool docking = (_dockNext || (_docked && _layout != ctx.LayoutVersion)) && ctx.CentralDockId != 0;
        _dockNext = false;
        _layout = ctx.LayoutVersion;
        if (docking)
        {
            // Setting a position would undock the window again (a new window takes the position as its first use): only the size, for when it is floated later.
            ImGui.SetNextWindowDockID(ctx.CentralDockId, ImGuiCond.Always);
            ImGui.SetNextWindowSize(Gui.V(Gui.Scaled(1100f, 720f)), ImGuiCond.FirstUseEver);
        }
        else
        {
            EditorUi.PlaceDialog(1100f, 720f);
        }

        if (_focusNext)
        {
            _focusNext = false;
            ImGui.SetNextWindowFocus();
        }

        bool visible = Ui.Begin($"{title}###{id}", ref open, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        ctx.TabMenu?.Invoke();
        _docked = ImGui.IsWindowDocked();
        return visible;
    }
}
