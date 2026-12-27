using System;
using System.Numerics;
using Weft.Native.CImGui;
using Weft.UI;

namespace Weft.Editor.Panels;

/// <summary>While the game plays, its interface sees the pointer over the viewport: position, buttons and the wheel (keys go through the input actions).</summary>
internal sealed class GamePointer
{
    private static readonly ImGuiMouseButton[] s_buttons = [ImGuiMouseButton.Left, ImGuiMouseButton.Right, ImGuiMouseButton.Middle]; // in the order the interface numbers them

    private readonly bool[] _held = new bool[s_buttons.Length];
    private UiSystem? _ui;

    /// <summary>
    /// Gives <paramref name="ui"/> what the pointer does in this frame. A button that went down over the viewport is the game's until it is let go, wherever that is: a slider dragged past the edge follows, as in a window of its own.
    /// </summary>
    /// <param name="ui">The interface of the game that plays.</param>
    /// <param name="at">The pointer, in pixels from the viewport's top left corner.</param>
    /// <param name="hovered">The pointer is over the viewport.</param>
    /// <param name="wheel">How far the wheel turned.</param>
    public void Forward(UiSystem ui, Vector2 at, bool hovered, float wheel)
    {
        if (!ReferenceEquals(_ui, ui))
        {
            _ui = ui; // another run: it has been told of no button
            Array.Clear(_held);
        }

        if (!hovered && !Array.Exists(_held, static held => held))
        {
            _ = ui.MouseLeave();
            return;
        }

        _ = ui.MouseMove((int)at.X, (int)at.Y);
        for (int button = 0; button < s_buttons.Length; button++)
        {
            // By what is held now, not by the event: it can have been let go while the game was stopped in the debugger.
            if (_held[button] && !Gui.MouseDown(s_buttons[button]))
            {
                _held[button] = false;
                _ = ui.MouseButton(button, false);
            }

            if (hovered && Gui.MouseClicked(s_buttons[button]))
            {
                _held[button] = true;
                _ = ui.MouseButton(button, true);
            }
        }

        if (hovered && wheel != 0)
        {
            _ = ui.MouseWheel(0, -wheel);
        }
    }
}
