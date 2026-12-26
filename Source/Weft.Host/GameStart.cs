using Weft.Content.Packages;
using Weft.Content.Packs;

namespace Weft.Host;

/// <summary>What <see cref="ScriptSession.StartGame(GameStart)"/> starts: a game folder and how to run it.</summary>
public sealed record GameStart
{
    /// <summary>The game's folder: <c>res://</c>, and where its <c>game.wgam</c> and <c>data/*.wpak</c> are.</summary>
    public required string Folder { get; init; }

    /// <summary>The folder of the player's files (<c>user://</c>). Null: the one <c>game.wgam</c> names, or one named after the game folder when there is no <c>game.wgam</c>.</summary>
    public string? UserFolder { get; init; }

    /// <summary>Import changed assets into <c>res://imported</c> and reload what changes.</summary>
    public bool Watch { get; init; }

    /// <summary>Open the audio device (false: a silent audio system).</summary>
    public bool RealAudio { get; init; }

    /// <summary>Start Steam (false: Steam is off).</summary>
    public bool RealSteam { get; init; }

    /// <summary>False makes everything a game has without running the packages' scripts (or loading the entry scene): what an editor edits before Play.</summary>
    public bool RunScripts { get; init; } = true;

    /// <summary>
    /// The session follows one of the same game that ended, and what is wrong on disk now must not keep it from starting: a <c>game.wgam</c> that cannot be read is replaced by <see cref="LastManifest"/>, a pack that does
    /// not open is left out, and both are logged as errors. For an editor, which holds work that is not saved.
    /// </summary>
    public bool Resume { get; init; }

    /// <summary>The manifest of the session before (<see cref="ScriptSession.Manifest"/>), for <see cref="Resume"/>.</summary>
    public GameManifest? LastManifest { get; init; }

    /// <summary>Scene text loaded into the world before the scripts run (what Play starts from). Null: the entry scene of <c>game.wgam</c>, if it has one.</summary>
    public string? Scene { get; init; }

    /// <summary>The key of the game's packs. Null: the one in the environment (<c>WEFT_PACK_KEY</c>).</summary>
    public PackKey? Key { get; init; }

    /// <summary>This run is a dedicated server (<c>--server</c>): no window, no GPU, no sound; <c>game.is_dedicated_server()</c> says so to the scripts, which decide to host.</summary>
    public bool DedicatedServer { get; init; }

    /// <summary>The session is to host replication on this port (0: any free one): <c>game.host_port()</c>. Null: not asked to.</summary>
    public int? HostPort { get; init; }

    /// <summary>The session is to join the replication server at this <c>host:port</c>: <c>game.join_address()</c>. Null: not asked to.</summary>
    public string? JoinAddress { get; init; }

    /// <summary>The game is its packs: the folder's loose files are not mounted as <c>res://</c>, only <c>data/*.wpak</c> are. Not together with <see cref="Watch"/>.</summary>
    public bool PacksOnly { get; init; }

    /// <summary>Starts the Luau debugger's server (a Debug Adapter Protocol client such as an editor attaches to it); null: no debugger.</summary>
    public DebugStart? Debug { get; init; }
}

/// <summary>The debugger of a game that is started with one.</summary>
public sealed record DebugStart
{
    /// <summary>The TCP port on 127.0.0.1 the server listens on (0: any free one, see <see cref="ScriptSession.DebugServer"/>).</summary>
    public int Port { get; init; } = 4711;

    /// <summary>The game waits, before its first script runs, for a client that has set its breakpoints (it sends <c>configurationDone</c>).</summary>
    public bool WaitForClient { get; init; }

    /// <summary>What keeps the program alive while the game is stopped (the runtime pumps its window's events); null: nothing.</summary>
    public Weft.Scripting.Debugging.IDebugPauseHost? PauseHost { get; init; }

    /// <summary>What a client's request to end the game does (a DAP <c>disconnect</c> that asks to terminate it, or <c>terminate</c>); null: <see cref="GameLibrary.Quit"/>. It may run on the server's own thread.</summary>
    public System.Action? Terminate { get; init; }

    /// <summary>Called once the debugger and its server exist, before the game waits for a client: a host that draws while the game is stopped keeps them to talk to the debugger.</summary>
    public System.Action<Weft.Scripting.Debugging.LuauDebugger, Weft.Scripting.Debugging.Dap.DapServer>? Started { get; init; }
}
