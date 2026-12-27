using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Weft.Core.Logging;
using Weft.Native.Luau;
using LuaDebug = Weft.Native.Luau.Debug;

namespace Weft.Scripting.Debugging;

public sealed unsafe partial class LuauDebugger
{
    private enum ResumeKind
    {
        None,
        Continue,
        StepIn,
        StepOver,
        StepOut,
    }

    private sealed class StepState(ResumeKind kind, State* thread, int depth, int pin)
    {
        public ResumeKind Kind { get; } = kind;

        /// <summary>The thread the step began in, and how deep its stack was.</summary>
        public State* Thread { get; } = thread;

        public int Depth { get; } = depth;

        /// <summary>A registry reference that keeps the thread alive while the step lasts.</summary>
        public int Pin { get; } = pin;
    }

    /// <summary>The game stopped: where, and what has been handed out about it (until it goes on).</summary>
    private sealed class PauseState(State* thread, int firstLevel, StopReason reason, string? text)
    {
        public State* Thread { get; } = thread;

        public int FirstLevel { get; } = firstLevel;

        public StopReason Reason { get; } = reason;

        public string? Text { get; } = text;

        public List<FrameData>? Frames { get; set; }

        public Dictionary<int, Container> Containers { get; } = [];

        public int NextContainer { get; set; } = 1;
    }

    private PauseState? _pause;
    private ResumeKind _resume;
    private StepState? _step;
    private bool _patched;
    private string? _lastExceptionText;
    private long _lastExceptionEnd;

    // ---- The stop ---------------------------------------------------------------------------------------------------------------------------

    /// <summary>The game goes on until the next breakpoint. For the VM's thread, while it is stopped (post it).</summary>
    public void Continue() => _resume = ResumeKind.Continue;

    /// <summary>Goes on until a line of script runs: the first line of what the line being run calls, or the next one.</summary>
    public void StepIn() => _resume = ResumeKind.StepIn;

    /// <summary>Goes on until the next line of the function that is stopped, or of the one it returns to.</summary>
    public void StepOver() => _resume = ResumeKind.StepOver;

    /// <summary>Goes on until the function that is stopped has returned, to the next line of the one that called it.</summary>
    public void StepOut() => _resume = ResumeKind.StepOut;

    /// <summary>True once a way of going on was chosen for the stop that is open (<see cref="Continue"/>, a step).</summary>
    public bool HasResumeChoice => _resume != ResumeKind.None;

    private void Pause(State* thread, int firstLevel, StopReason reason, string? text, IReadOnlyList<int>? breakpoints)
    {
        if (_pause is not null || _disposed)
        {
            return;
        }

        _pause = new PauseState(thread, firstLevel, reason, text);
        _resume = ResumeKind.None;
        int depth = Lua.Stackdepth(thread);
        try
        {
            try
            {
                Stopped?.Invoke(new StopInfo(reason, text, breakpoints ?? []));
            }
#pragma warning disable CA1031 // A handler that fails must not leave the game stopped for ever.
            catch (Exception e)
#pragma warning restore CA1031
            {
                Log.Error("Debugger", $"A handler of the stop failed: {e}");
                _resume = ResumeKind.Continue;
            }

            RunStopped();
        }
        finally
        {
            ReleaseContainers(_pause);
            _pause = null;
        }

        ResumeKind action = _resume;
        _resume = ResumeKind.None;
        if (reason == StopReason.Exception)
        {
            _lastExceptionEnd = Stopwatch.GetTimestamp();
        }

        if (action is ResumeKind.StepIn or ResumeKind.StepOver or ResumeKind.StepOut && reason != StopReason.Exception && !_disposed)
        {
            BeginStep(thread, action, depth);
        }
        else
        {
            EndStep();
        }

        try
        {
            Resumed?.Invoke();
        }
#pragma warning disable CA1031 // See above.
        catch (Exception e)
#pragma warning restore CA1031
        {
            Log.Error("Debugger", $"A handler of the resume failed: {e}");
        }
    }

    // The loop of the stopped game: the requests that were posted, the host's pump, and a wait for more.
    private void RunStopped()
    {
        var clock = Stopwatch.StartNew();
        long lastPump = 0;
        while (_resume == ResumeKind.None && !_disposed)
        {
            Drain();
            if (_resume != ResumeKind.None)
            {
                break;
            }

            if (_host is not null && clock.ElapsedMilliseconds - lastPump >= PumpIntervalMilliseconds)
            {
                lastPump = clock.ElapsedMilliseconds;
                if (!_host.Pump())
                {
                    _resume = ResumeKind.Continue;
                    break;
                }
            }

            _ = _wake.Wait(PumpIntervalMilliseconds);
        }
    }

    // ---- Stepping -----------------------------------------------------------------------------------------------------------------------------

    private void BeginStep(State* thread, ResumeKind kind, int depth)
    {
        ReleaseStep();
        if (!Stack.Reserve(thread, 2) || !Stack.Reserve(_main, 2))
        {
            return;
        }

        _ = Lua.Pushthread(thread);
        Lua.Xmove(thread, _main, 1);
        int pin = Lua.Ref(_main, -1);
        Lua.Settop(_main, -2);
        _step = new StepState(kind, thread, depth, pin);
        Lua.WatchReturn(thread);
        if (!_patched)
        {
            _patched = true;
            SetAllChunks(true);
        }
    }

    private void ReleaseStep()
    {
        if (_step is { } step)
        {
            _ = Lua.Unref(_main, step.Pin);
            _step = null;
        }
    }

    /// <summary>A step ends, or the game goes on: the patches that stepping made are taken away (the breakpoints stay).</summary>
    private void EndStep()
    {
        ReleaseStep();
        if (_patched)
        {
            _patched = false;
            SetAllChunks(false);
        }
    }

    private void RemoveAllPatches()
    {
        ReleaseStep();
        ClearBreakpoints();
        if (_patched)
        {
            _patched = false;
            SetAllChunks(false);
        }
    }

    /// <summary>Sets (or clears, then sets the breakpoints again) a breakpoint on every line of every script that is not the engine's own.</summary>
    private void SetAllChunks(bool on)
    {
        foreach (SourceInfo info in _sourceList)
        {
            if (info.Internal)
            {
                continue;
            }

            foreach (int reference in info.Loads)
            {
                SetAllLines(reference, on);
            }
        }

        if (!on)
        {
            foreach ((string key, List<Breakpoint> list) in _breakpoints)
            {
                foreach (Breakpoint breakpoint in list)
                {
                    if (breakpoint.Verified)
                    {
                        ForEachLoad(key, reference => BreakpointAt(reference, breakpoint.Line, enable: true));
                    }
                }
            }
        }
    }

    private void SetAllLines(int reference, bool on)
    {
        if (!Stack.Reserve(_main, 2) || Lua.Rawgeti(_main, Lua.Registryindex, reference) != (int)Native.Luau.Type.Tfunction)
        {
            Lua.Settop(_main, -2);
            return;
        }

        int line = 0;
        for (int guard = 0; guard < 200_000; guard++)
        {
            int target = Lua.Breakpoint(_main, -1, line, on ? 1 : 0);
            if (target < 0)
            {
                break;
            }

            line = target + 1;
        }

        Lua.Settop(_main, -2);
    }

    // Whether the line that is about to run ends the step in progress.
    private bool StepEnds(State* thread)
    {
        if (_step is not { } step)
        {
            return false;
        }

        switch (step.Kind)
        {
            case ResumeKind.StepIn:
                return true;
            default:
                if (Lua.HasReturned(thread) != 0)
                {
                    return true; // the engine's call that was stepped in is over: this is another one, whatever its stack looks like
                }

                int depth = Lua.Stackdepth(thread);
                bool over = step.Kind == ResumeKind.StepOver;
                if (thread == step.Thread)
                {
                    return over ? depth <= step.Depth : depth < step.Depth;
                }

                // Another thread: a coroutine the stepped code resumed runs inside the step and does not end it. Once the stepped function has returned (its thread's stack is shallower than where
                // the step began), the next line that runs anywhere does: the game went on to its next callback.
                return Lua.Stackdepth(step.Thread) < step.Depth;
        }
    }

    // ---- The callbacks ---------------------------------------------------------------------------------------------------------------------

    private bool TryEnter(State* thread, out Native.Luau.Suspension suspension)
    {
        suspension = default;
        if (_inHook || _disposed || _pause is not null)
        {
            return false;
        }

        _inHook = true;
        Native.Luau.Suspension state;
        Lua.Suspend(thread, &state);
        suspension = state;
        return true;
    }

    private void Leave(State* thread, ref Native.Luau.Suspension suspension)
    {
        fixed (Native.Luau.Suspension* state = &suspension)
        {
            Lua.Restore(thread, state);
        }

        _inHook = false;
    }

    /// <summary>A breakpoint instruction ran (a breakpoint's line, or a line of a step).</summary>
    internal void OnBreak(State* thread)
    {
        if (!TryEnter(thread, out Native.Luau.Suspension suspension))
        {
            return;
        }

        try
        {
            LuaDebug info = default;
            fixed (byte* what = "sl\0"u8)
            {
                if (Lua.Getinfo(thread, 0, what, &info) == 0)
                {
                    return;
                }
            }

            if (Text(info.Source) is not { } chunk || !_sourcesByChunk.TryGetValue(chunk, out SourceInfo? source))
            {
                return;
            }

            int line = info.Currentline;
            List<int>? hit = null;
            if (_byLine.TryGetValue(source.Key, out Dictionary<int, List<Breakpoint>>? lines) && lines.TryGetValue(line, out List<Breakpoint>? here))
            {
                foreach (Breakpoint breakpoint in here)
                {
                    if (BreakpointStops(thread, breakpoint))
                    {
                        (hit ??= []).Add(breakpoint.Id);
                    }
                }
            }

            if (hit is not null)
            {
                Pause(thread, 0, StopReason.Breakpoint, null, hit);
            }
            else if (!source.Internal && StepEnds(thread))
            {
                Pause(thread, 0, StopReason.Step, null, null);
            }
        }
#pragma warning disable CA1031 // Called by Luau: nothing may unwind through it.
        catch (Exception e)
#pragma warning restore CA1031
        {
            Log.Error("Debugger", $"The debugger failed at a breakpoint: {e}");
        }
        finally
        {
            Leave(thread, ref suspension);
        }
    }

    /// <summary>Luau reached a safepoint after <see cref="Post"/> or <see cref="RequestPause"/>.</summary>
    internal void OnSafepoint(State* thread)
    {
        if (!TryEnter(thread, out Native.Luau.Suspension suspension))
        {
            return;
        }

        try
        {
            Drain();
            if (_pauseWanted && _pause is null)
            {
                _pauseWanted = false;
                Pause(thread, 0, StopReason.Pause, null, null);
            }
        }
#pragma warning disable CA1031 // Called by Luau: nothing may unwind through it.
        catch (Exception e)
#pragma warning restore CA1031
        {
            Log.Error("Debugger", $"The debugger failed at a safepoint: {e}");
        }
        finally
        {
            Leave(thread, ref suspension);
        }
    }

    /// <summary>An error that nothing in the script catches (<paramref name="all"/> false), or one a <c>pcall</c> of the script catches (true).</summary>
    internal void OnError(State* thread, int firstLevel, bool all)
    {
        if ((all ? (_exceptions & ExceptionStops.All) : (_exceptions & (ExceptionStops.Uncaught | ExceptionStops.All))) == 0)
        {
            return;
        }

        if (!TryEnter(thread, out Native.Luau.Suspension suspension))
        {
            return;
        }

        try
        {
            string message = Stack.Is(thread, -1, Native.Luau.Type.Tstring) ? Stack.ReadString(thread, -1) : Stack.Describe(thread, -1);

            // The same error is seen again as it leaves a module, a task, a behaviour call...: one stop for it.
            if (_lastExceptionText is { } last && message.Contains(last, StringComparison.Ordinal)
                && Stopwatch.GetElapsedTime(_lastExceptionEnd).TotalMilliseconds < 250)
            {
                return;
            }

            _lastExceptionText = message;
            Pause(thread, firstLevel, StopReason.Exception, message, null);
        }
#pragma warning disable CA1031 // Called by Luau: nothing may unwind through it.
        catch (Exception e)
#pragma warning restore CA1031
        {
            Log.Error("Debugger", $"The debugger failed at an error: {e}");
        }
        finally
        {
            Leave(thread, ref suspension);
        }
    }

    private static LuauDebugger? Of(State* thread) => LuauVm.TryVmOf(thread)?.Debugger;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void DebugBreak(State* thread, LuaDebug* info) => Of(thread)?.OnBreak(thread);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void PauseHook(State* thread) => Of(thread)?.OnSafepoint(thread);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void ErrorHook(State* thread, int firstLevel) => Of(thread)?.OnError(thread, firstLevel, all: false);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void ProtectedError(State* thread) => Of(thread)?.OnError(thread, 0, all: true);
}
