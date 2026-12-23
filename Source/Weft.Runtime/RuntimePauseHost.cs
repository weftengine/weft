using Weft.Host;
using Weft.Platform;
using Weft.Scripting.Debugging;

namespace Weft.Runtime;

/// <summary>
/// What the runtime does while the Luau debugger holds the game at a breakpoint: it handles the window's events, so that the system does not take the window for hung and a click on its close button
/// still ends the game. It draws nothing: the window keeps the last frame the game presented (a window that is uncovered or resized meanwhile may show it stale until the game goes on). Before the
/// window exists (the game waits for a debugger at startup) there is nothing to do.
/// </summary>
internal sealed class RuntimePauseHost : IDebugPauseHost
{
    public bool Pump()
    {
        if (PlatformHost.IsInitialized)
        {
            PlatformHost.PumpEvents();
        }

        return !PlatformHost.QuitRequested && !GameLibrary.QuitRequested;
    }
}
