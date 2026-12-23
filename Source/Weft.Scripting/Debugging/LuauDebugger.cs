using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Weft.Core.Logging;
using Weft.Interop;
using Weft.Native.Luau;
using LuaDebug = Weft.Native.Luau.Debug;

namespace Weft.Scripting.Debugging;

/// <summary>
/// The debugger of one <see cref="LuauVm"/>: breakpoints (with conditions, hit counts and log messages), stepping, pausing, stopping on errors, and looking at the stopped game (stack, variables,
/// expressions). It stops the game by blocking the VM's thread inside Luau's break callback, serving what other threads <see cref="Post"/> to it meanwhile, so everything it does with Luau happens on
/// the VM's thread: the methods below that look at Luau are for that thread only (the DAP server posts its requests there). <see cref="Post"/>, <see cref="RequestPause"/> and the
/// events' subscription are the ones another thread may use.
/// </summary>
/// <remarks>
/// How it works: a breakpoint is Luau's <c>BREAK</c> instruction patched into the function's code (<c>lua_breakpoint</c>) at the first instruction of the line. Stepping patches every line of
/// every script the debugger knows, and ignores the stops that are not the step's (a line of a called function, for stepping over): Luau's single stepping cannot be turned on in code that
/// is already running, which is all the code a breakpoint stops in. The patches are taken away when the game continues. A stop on an error is made in the error handler of the call that is
/// failing, before the stack unwinds (<c>weft_luau_set_error_hook</c>), or in Luau's callback for errors that a <c>pcall</c> catches.
/// </remarks>
public sealed unsafe partial class LuauDebugger : IDisposable
{
    private readonly LuauVm _vm;
    private readonly State* _main;
    private readonly IDebugPauseHost? _host;
    private readonly IDebugSourceMap _map;
    private readonly ConcurrentQueue<Action> _queue = new();
    private readonly SemaphoreSlim _wake = new(0);
    private readonly int _vmThread = Environment.CurrentManagedThreadId;
    private bool _disposed;

    // True while the debugger runs inside a callback of Luau (including the whole time the game is stopped): what it runs there that reaches a breakpoint or an error must not stop again.
    private bool _inHook;
    private volatile bool _pauseWanted;
    private bool _configured;

    internal LuauDebugger(LuauVm vm, IDebugPauseHost? host, IDebugSourceMap map)
    {
        _vm = vm;
        _main = vm.Main;
        _host = host;
        _map = map;
        Lua.SetPauseHook(_main, &PauseHook);
        Lua.SetErrorHook(_main, &ErrorHook);
        Callbacks* callbacks = Lua.Callbacks(_main);
        callbacks->Debugbreak = &DebugBreak;
        callbacks->Debugprotectederror = &ProtectedError;
    }

    /// <summary>Raised on the VM's thread when the game stops, before it waits for what to do next. Look at the stopped game from the handler, or leave that to a thread that <see cref="Post"/>s; end the stop with <see cref="Continue"/> or a step.</summary>
    public event Action<StopInfo>? Stopped;

    /// <summary>Raised on the VM's thread when the game goes on after a stop.</summary>
    public event Action? Resumed;

    /// <summary>Raised on the VM's thread when a breakpoint that was not verified is (its script loaded) or moved.</summary>
    public event Action<BreakpointInfo, DebugSource>? BreakpointChanged;

    /// <summary>Raised on the VM's thread for text the debugger itself writes to the debug console (a breakpoint's log message, a failing condition). Category: <c>console</c> or <c>stderr</c>.</summary>
    public event Action<string, string>? Output;

    /// <summary>True while the game is stopped.</summary>
    public bool IsPaused => _pause is not null;

    /// <summary>The scripts the debugger has seen load (not the engine's own modules).</summary>
    public IReadOnlyList<DebugSource> Sources
    {
        get
        {
            var list = new List<DebugSource>();
            foreach (SourceInfo info in _sourceList)
            {
                if (!info.Internal)
                {
                    list.Add(SourceOf(info));
                }
            }

            return list;
        }
    }

    // ---- Work for the VM's thread ---------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Runs <paramref name="work"/> on the VM's thread: when the game is stopped, at once; while it runs, at the next safepoint of the Luau code that runs or when the host calls <see cref="Poll"/>.
    /// This is how another thread (the DAP server's) asks the debugger for anything. Safe to call from any thread.
    /// </summary>
    public void Post(Action work)
    {
        if (_disposed)
        {
            return;
        }

        _queue.Enqueue(work);
        _ = _wake.Release();
        Lua.RequestPause(_main);
    }

    /// <summary>Runs what other threads posted. The host calls this once a frame, on the VM's thread, so that requests are served when no script is running.</summary>
    public void Poll()
    {
        if (_disposed || _inHook)
        {
            return;
        }

        Drain();
        if (_pauseWanted)
        {
            Lua.RequestPause(_main); // there is no Luau code running to stop now: the next safepoint does
        }
    }

    private void Drain()
    {
        while (_queue.TryDequeue(out Action? work))
        {
            try
            {
                work();
            }
#pragma warning disable CA1031 // A request that fails must not take the game down with it: it is logged and the next one is served.
            catch (Exception e)
#pragma warning restore CA1031
            {
                Log.Error("Debugger", $"A debugger request failed: {e}");
            }
        }
    }

    /// <summary>Asks for the game to stop at the next line of script that runs. Safe to call from any thread.</summary>
    public void RequestPause()
    {
        _pauseWanted = true;
        Lua.RequestPause(_main);
    }

    /// <summary>
    /// The client says it is ready (its breakpoints are set): <see cref="WaitForConfiguration"/> returns. Call it on the VM's thread (post it).
    /// </summary>
    public void ConfigurationDone() => _configured = true;

    /// <summary>True once <see cref="ConfigurationDone"/> was called.</summary>
    public bool IsConfigured => _configured;

    /// <summary>
    /// Waits, serving requests, until the client calls <see cref="ConfigurationDone"/>: the first script then runs with its breakpoints in place. On the VM's thread.
    /// </summary>
    /// <param name="timeout">How long to wait at most; <see cref="Timeout.InfiniteTimeSpan"/> for ever.</param>
    /// <returns>False when the time ran out first (or the host wants to go on).</returns>
    public bool WaitForConfiguration(TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
        long lastPump = 0;
        while (!_configured && !_disposed)
        {
            if (timeout != Timeout.InfiniteTimeSpan && clock.Elapsed >= timeout)
            {
                return false;
            }

            _inHook = true;
            try
            {
                Drain();
            }
            finally
            {
                _inHook = false;
            }

            if (_configured)
            {
                break;
            }

            if (_host is not null && clock.ElapsedMilliseconds - lastPump >= PumpIntervalMilliseconds)
            {
                lastPump = clock.ElapsedMilliseconds;
                if (!_host.Pump())
                {
                    return false;
                }
            }

            _ = _wake.Wait(PumpIntervalMilliseconds);
        }

        return _configured;
    }

    private const int PumpIntervalMilliseconds = 16;

    /// <summary>Takes the debugger off the VM: breakpoints and step patches go, the game continues if it was stopped.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _resume = ResumeKind.Continue;
        _ = _wake.Release();

        // The VM's thread is the one that is here (the VM is closing) or it is stopped in the loop, which now ends: patches are taken off by whoever is on the VM's thread; when the VM is closed it does not matter.
        if (Environment.CurrentManagedThreadId == _vmThread && _pause is null)
        {
            RemoveAllPatches();
        }

        foreach (SourceInfo info in _sourceList)
        {
            foreach (int reference in info.Loads)
            {
                _ = Lua.Unref(_main, reference);
            }

            info.Loads.Clear();
        }

        _vm.DetachDebugger(this);
        Lua.SetPauseHook(_main, null);
        Lua.SetErrorHook(_main, null);
        Callbacks* callbacks = Lua.Callbacks(_main);
        callbacks->Debugbreak = null;
        callbacks->Debugprotectederror = null;
    }

    /// <summary>Forgets everything the client asked for: breakpoints, error stops, a step in progress. A game that is stopped continues. Post it from another thread.</summary>
    public void Detach()
    {
        ClearBreakpoints();
        _exceptions = ExceptionStops.None;
        _pauseWanted = false;
        if (_pause is not null)
        {
            _resume = ResumeKind.Continue;
        }
        else
        {
            EndStep();
        }
    }

    // ---- The scripts ------------------------------------------------------------------------------------------------------------------------

    /// <summary>A script the VM loaded: its names, and the functions of every time it was loaded (breakpoints are set in them).</summary>
    private sealed class SourceInfo
    {
        public SourceInfo(string chunkName)
        {
            ChunkName = chunkName;
        }

        public string ChunkName { get; }

        /// <summary>The path the VM knows the script by (<c>mod://core/main.luau</c>); the chunk name for one that is not a file.</summary>
        public string ScriptPath { get; set; } = "";

        public string Key { get; set; } = "";

        public string? FilePath { get; set; }

        /// <summary>The engine's own modules, and code that is not in a file: not stepped into.</summary>
        public bool Internal { get; set; }

        public int Reference { get; set; }

        /// <summary>Registry references to the main function of each time it was loaded (the latest last).</summary>
        public List<int> Loads { get; } = [];
    }

    private const int MaximumLoads = 8;

    private readonly Dictionary<string, SourceInfo> _sourcesByChunk = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<SourceInfo>> _sourcesByKey = new(PathComparer);
    private readonly List<SourceInfo> _sourceList = [];
    private readonly Dictionary<int, SourceInfo> _sourcesByReference = [];
    private int _nextSourceReference = 1;

    private static StringComparer PathComparer => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>The key a path of a client is known by here: forward slashes.</summary>
    public static string KeyOf(string path) => path.Replace('\\', '/');

    private SourceInfo SourceFor(string chunkName)
    {
        if (_sourcesByChunk.TryGetValue(chunkName, out SourceInfo? known))
        {
            return known;
        }

        var info = new SourceInfo(chunkName);
        if (chunkName.StartsWith('@'))
        {
            info.ScriptPath = chunkName[1..];
            info.FilePath = _map.ToFilePath(info.ScriptPath);
            info.Key = KeyOf(info.FilePath ?? info.ScriptPath);
        }
        else
        {
            info.ScriptPath = chunkName;
            info.Key = chunkName;
            info.Internal = true;
        }

        _sourcesByChunk[chunkName] = info;
        if (!_sourcesByKey.TryGetValue(info.Key, out List<SourceInfo>? sameKey))
        {
            _sourcesByKey[info.Key] = sameKey = [];
        }

        sameKey.Add(info);
        _sourceList.Add(info);
        return info;
    }

    private DebugSource SourceOf(SourceInfo info)
    {
        string name = info.ScriptPath;
        int slash = name.LastIndexOf('/');
        if (slash >= 0)
        {
            name = name[(slash + 1)..];
        }

        int reference = 0;
        if (info.FilePath is null)
        {
            if (info.Reference == 0)
            {
                info.Reference = _nextSourceReference++;
                _sourcesByReference[info.Reference] = info;
            }

            reference = info.Reference;
        }

        return new DebugSource(info.Key, name, info.FilePath ?? info.ScriptPath, reference);
    }

    /// <summary>The text of a script that has no file on disk (<see cref="DebugSource.Reference"/>), or null.</summary>
    public string? GetSourceText(int reference) => _sourcesByReference.TryGetValue(reference, out SourceInfo? info) ? _map.ReadText(info.ScriptPath) : null;

    /// <summary>Called by the VM for every chunk it loads, with the chunk's function on top of the stack of <paramref name="thread"/>.</summary>
    internal void ChunkLoaded(State* thread, string chunkName)
    {
        if (_disposed || chunkName.Length == 0 || (chunkName[0] != '@' && chunkName[0] != '='))
        {
            return;
        }

        SourceInfo info = SourceFor(chunkName);
        int reference = Lua.Ref(thread, -1); // does not pop: the caller goes on with the function
        info.Loads.Add(reference);
        if (info.Loads.Count > MaximumLoads)
        {
            _ = Lua.Unref(_main, info.Loads[0]);
            info.Loads.RemoveAt(0);
        }

        ApplyBreakpoints(info, reference);
        if (_patched && !info.Internal)
        {
            SetAllLines(reference, true);
        }
    }

    private static string? Text(byte* pointer) => Utf8.FromPointer(pointer);
}
