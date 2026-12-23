using System;
using System.Globalization;
using Weft.Host;
using Weft.Platform;
using Weft.Scripting.Debugging;
using Weft.Scripting.Debugging.Dap;

namespace Weft.Editor;

/// <summary>
/// The Luau debugger of the editor's play session: whether the game's debugger listens for a client (a Debug Adapter Protocol client such as VS Code attaches to its port), the port, whether Play waits for a
/// client, and what the editor does while a script is stopped at a breakpoint. It belongs to an <see cref="EditorProject"/>; its choices are made when Play starts a session (a session that is running keeps the
/// debugger it started with, and only closing its port can change).
/// <para>
/// While the game is stopped in the debugger, its thread is the editor's own, inside the call that ran the scripts. The debugger calls <see cref="Pump"/> about every 16 milliseconds, and the editor draws one frame
/// of its interface there (<see cref="HeldFrame"/>) with the game neither ticked nor touched: the interface is read only, the game's view shows its last frame, and Continue and Stop work. A stop that happens
/// in the middle of a frame of the interface (a script that ran from a click in the viewport) cannot draw another: the editor only handles the window's events until the game goes on.
/// </para>
/// </summary>
public sealed class LuauDebugging : IDebugPauseHost
{
    /// <summary>The port debuggers use unless told otherwise.</summary>
    public const int DefaultPort = 4711;

    private readonly EditorProject _project;
    private volatile LuauDebugger? _debugger;
    private volatile DapServer? _server;
    private volatile bool _paused;
    private volatile bool _waiting;
    private bool _skipWait;
    private string _reason = "";

    internal LuauDebugging(EditorProject project)
    {
        _project = project;
    }

    /// <summary>Whether Play starts the game with a debugger that listens on <see cref="Port"/> (on 127.0.0.1 only). Off when the editor starts.</summary>
    public bool Listen { get; private set; }

    /// <summary>The TCP port of the debugger, 0 to 65535 (0 lets the system choose: <see cref="ListeningPort"/> says which). It applies to the next Play.</summary>
    public int Port { get; set; } = DefaultPort;

    /// <summary>The scripts of the game do not start until a client has attached and set its breakpoints (the <c>--debug-wait</c> of the runtime), so that code that runs at startup can stop at a breakpoint.</summary>
    public bool WaitOnPlay { get; set; }

    /// <summary>
    /// What draws one frame of the editor while the game is held, set by the program that runs the editor's window: it returns false when the window is being closed. With none (the tests), the window's
    /// events are handled and nothing is drawn.
    /// </summary>
    public Func<bool>? HeldFrame { get; set; }

    /// <summary>True while a script of the game is stopped in the debugger.</summary>
    public bool IsPaused => _paused;

    /// <summary>True while Play waits for a client to attach (<see cref="WaitOnPlay"/>): the game has not started.</summary>
    public bool IsWaiting => _waiting && !(_debugger?.IsConfigured ?? false);

    /// <summary>The game is held (stopped in the debugger, or waiting for a client at startup): nothing may run a script, change the game's world or end its session until it goes on.</summary>
    public bool Holding => _paused || IsWaiting;

    /// <summary>Why the game is stopped: <c>breakpoint</c>, <c>step</c>, <c>pause</c> or the message of an error. Empty when it is not.</summary>
    public string PauseReason => _reason;

    /// <summary>The port the debugger of the playing game listens on, or null when it does not.</summary>
    public int? ListeningPort => _server?.Port;

    /// <summary>True while a client is attached to the playing game's debugger.</summary>
    public bool HasClient => _server?.HasClient ?? false;

    /// <summary>One line for the menu: what the debugger is doing.</summary>
    public string Status
    {
        get
        {
            if (_paused)
            {
                return "Paused in the debugger (" + _reason + ")";
            }

            if (IsWaiting)
            {
                return $"Waiting for a debugger on port {ListeningPort?.ToString(CultureInfo.InvariantCulture)}";
            }

            if (_server is { } server)
            {
                return (server.HasClient ? "A debugger is attached on port " : "Listening on port ") + server.Port.ToString(CultureInfo.InvariantCulture);
            }

            return Listen
                ? $"Will listen on port {Port.ToString(CultureInfo.InvariantCulture)} when the game plays"
                : "Off";
        }
    }

    /// <summary>
    /// Turns the listening on or off. Off while a game plays closes its port at once (a client is told the game ended); on takes effect when the game next plays, because the scripts that already
    /// ran could not have told a debugger that attached later about themselves.
    /// </summary>
    public void SetListening(bool listen)
    {
        if (Listen == listen)
        {
            return;
        }

        Listen = listen;
        if (!listen && _server is not null)
        {
            if (_project.IsPlaying)
            {
                _project.Session.StopDebugServer();
            }

            Forget();
        }
    }

    /// <summary>Makes the debugger's choices for a game that is about to start (null when it does not listen). Called by Play.</summary>
    internal DebugStart? BeginStart()
    {
        Forget();
        _skipWait = false;
        if (!Listen)
        {
            return null;
        }

        _waiting = WaitOnPlay;
        return new DebugStart
        {
            Port = Port,
            WaitForClient = WaitOnPlay,
            PauseHost = this,
            Terminate = _project.RequestStop,
            Started = OnStarted,
        };
    }

    /// <summary>The game has started (or failed to): it no longer waits for a client.</summary>
    internal void EndStart() => _waiting = false;

    /// <summary>The playing game ended: what was kept of its debugger is dropped.</summary>
    internal void Forget()
    {
        if (_debugger is { } debugger)
        {
            debugger.Stopped -= OnStopped;
            debugger.Resumed -= OnResumed;
        }

        _debugger = null;
        _server = null;
        _paused = false;
        _waiting = false;
        _reason = "";
    }

    private void OnStarted(LuauDebugger debugger, DapServer server)
    {
        _debugger = debugger;
        _server = server;
        debugger.Stopped += OnStopped;
        debugger.Resumed += OnResumed;
    }

    private void OnStopped(StopInfo info)
    {
        _paused = true;
        _reason = info.Reason switch
        {
            StopReason.Breakpoint => "breakpoint",
            StopReason.Step => "step",
            StopReason.Pause => "pause",
            _ => string.IsNullOrEmpty(info.Text) ? "error" : "error: " + info.Text,
        };
    }

    private void OnResumed()
    {
        _paused = false;
        _reason = "";
    }

    /// <summary>The game goes on from the stop (what a client's continue does). For the editor's own thread, which is the one the game is stopped in.</summary>
    public void Continue()
    {
        if (_paused)
        {
            _debugger?.Continue();
        }
    }

    /// <summary>While Play waits for a client: starts the game without one (the port stays open, so a client can still attach and stop it later).</summary>
    public void StopWaiting() => _skipWait = true;

    /// <summary>
    /// Forgets what the client asked for (breakpoints, stops on errors) and lets the game go on, so that it does not stop again before it can end. Called when the game is going to be stopped, from any thread.
    /// </summary>
    internal void Release()
    {
        _skipWait = true;
        if (_debugger is { } debugger)
        {
            debugger.Post(debugger.Detach);
        }
    }

    /// <summary>What the debugger calls while the game is held (about every 16 milliseconds): one frame of the editor, and false when the game should go on (the window is closing, the game is being stopped).</summary>
    public bool Pump()
    {
        if (_project.StopPending || (IsWaiting && _skipWait))
        {
            return false;
        }

        if (HeldFrame is { } frame)
        {
            return frame() && !_project.StopPending && !(IsWaiting && _skipWait);
        }

        if (PlatformHost.IsInitialized)
        {
            PlatformHost.PumpEvents();
            return !PlatformHost.QuitRequested;
        }

        return true;
    }
}
