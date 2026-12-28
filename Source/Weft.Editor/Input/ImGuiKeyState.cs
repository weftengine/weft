using Weft.Native.CImGui;

namespace Weft.Editor.Input;

/// <summary>The keyboard as ImGui sees it this frame, in the window of the editor that is being drawn: the system gives the keys to one window at a time. On macOS ImGui reports the Cmd key as Ctrl, which is why <see cref="KeyMods.Primary"/> is read from the Ctrl keys everywhere.</summary>
public sealed class ImGuiKeyState : IKeyState
{
    /// <inheritdoc />
    public bool IsPressed(ImGuiKey key) => Gui.KeyPressed(key);

    /// <inheritdoc />
    public bool IsDown(ImGuiKey key) => Gui.KeyDown(key);

    /// <inheritdoc />
    public bool KeyboardCaptured => Gui.WantsTextInput || Gui.AnyPopupOpen() || Gui.PopupJustClosed;
}
