using Weft.Content.Packages;

namespace Weft.Runtime;

/// <summary>Where a window's icon comes from.</summary>
internal enum WindowIconSource
{
    /// <summary>The operating system's default: nothing is set.</summary>
    None,

    /// <summary>The image file named by <c>game.wgam</c>'s <c>Icon</c>.</summary>
    GameFile,

    /// <summary>The Weft mark (<c>EngineIcon</c>).</summary>
    EngineMark,
}

/// <summary>Which icon the runtime's window has. A game's own icon always wins; the engine's mark is only for a development run, never for a shipped game.</summary>
internal static class WindowIconChoice
{
    /// <summary>The source of the window's icon.</summary>
    /// <param name="manifest">The game's manifest, if it has one.</param>
    /// <param name="shipped">True for a game that runs from its own executable, with its packs next to it (an exported game): it keeps the operating system's default when it has no <c>Icon</c>.</param>
    public static WindowIconSource Choose(GameManifest? manifest, bool shipped)
    {
        if (manifest?.Icon is not null)
        {
            return WindowIconSource.GameFile;
        }

        return shipped ? WindowIconSource.None : WindowIconSource.EngineMark;
    }
}
