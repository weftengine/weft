using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Weft.Editor.Windows;
using Weft.Native.CImGui;

namespace Weft.Editor;

// Dragging from one window of the editor to another: assets and entities, and the panels themselves.
//
// While the mouse button is held the system sends every movement to the window where it went down, on every platform, and Wayland tells no program where on the desktop that is. So nothing is known about what is under the pointer until
// the button is let go. Then the window under the pointer hears of it at once: that one gets what was dragged. When it is none of the editor's, a panel gets a window of its own there.
public static unsafe partial class EditorApp
{
    private sealed partial class Frames
    {
        // How long the window under the pointer has to hear of the pointer after the button was let go.
        private const double HandOverSeconds = 0.2;

        /// <summary>What is dragged from a window: panels, or a payload of ImGui.</summary>
        private sealed record Drag(EditorWindow From, string[] Panels, string Type, byte[] Payload, Vector2 At);

        private readonly List<string> _draggedPanels = [];   // in the window that is drawn now, by their tab or title bar
        private Drag? _drag;       // while the button is down
        private Drag? _letGo;      // outside of the window it came from, and not in another one yet
        private double _letGoAt;

        /// <summary>At the end of a window's frame: notes what is dragged in it, and when that is let go outside of it.</summary>
        private void FollowDrag(EditorWindow window)
        {
            string[] panels = [.. _draggedPanels];
            _draggedPanels.Clear();
            bool payload = Gui.DraggedPayload(out string type, out byte[] data);
            Vector2 at = Gui.Mouse;
            Vector2 size = Gui.N(ImGui.GetMainViewport()->Size);
            bool outside = Gui.IsMouseKnown && (at.X < 0f || at.Y < 0f || at.X >= size.X || at.Y >= size.Y);
            if (Gui.MouseDown(ImGuiMouseButton.Left))
            {
                if (payload || panels.Length > 0)
                {
                    _drag = outside ? new Drag(window, panels, type, data, at) : null;
                    if (outside)
                    {
                        ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
                    }
                }
            }
            else if (_drag?.From == window)
            {
                (_letGo, _letGoAt, _drag) = (_drag, Gui.Now, null);
            }
        }

        /// <summary>Between frames: gives what was let go outside of its window to the one that has the pointer now.</summary>
        private void HandOver()
        {
            if (_letGo is not { } drag)
            {
                return;
            }

            EditorWindow? to = _windows.Prepend(_main).FirstOrDefault(w => w.Window.HasPointer);
            bool late = Gui.Now - _letGoAt > HandOverSeconds;
            if (!_windows.Contains(drag.From) && drag.From != _main)
            {
                _letGo = null;
            }
            else if (to is not null && to != drag.From)
            {
                _letGo = null;
                if (to.HasDialog)
                {
                    return;
                }

                if (drag.Panels.Length == 0)
                {
                    to.Drop(drag.Type, drag.Payload);
                    to.Window.Raise();
                    return;
                }

                drag.From.RestoreArrangement();
                foreach (string panel in drag.Panels)
                {
                    PutInWindow(panel, to.Number);
                }
            }
            else if (late)
            {
                _letGo = null;
                if (drag.Panels.Length > 0)
                {
                    drag.From.RestoreArrangement();
                    TearOff(drag);
                }
            }
        }

        // Panels that were let go outside of every window of the editor get one of their own, where they were let go when the system says where that is.
        private void TearOff(Drag drag)
        {
            if (drag.From != _main && _places.PanelsIn(drag.From.Number).Where(IsShown).All(drag.Panels.Contains))
            {
                return; // they have one already
            }

            string first = drag.Panels[0];
            WindowPlace place = NewPlace(first);
            if (drag.From.Window.Position is { } origin)
            {
                place = place with { At = (origin.X + (int)drag.At.X - 40, origin.Y + (int)drag.At.Y - 10) };
            }

            int number = PutInNewWindow(first, place);
            foreach (string panel in drag.Panels.Skip(1))
            {
                _ = _places.Move(panel, number);
            }
        }
    }
}
