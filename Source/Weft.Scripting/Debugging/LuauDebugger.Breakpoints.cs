using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Weft.Native.Luau;
using LuaType = Weft.Native.Luau.Type;

namespace Weft.Scripting.Debugging;

public sealed unsafe partial class LuauDebugger
{
    private sealed class Breakpoint(int id, string key, SourceBreakpoint request)
    {
        public int Id { get; } = id;

        public string Key { get; } = key;

        public SourceBreakpoint Request { get; } = request;

        public bool Verified { get; set; }

        /// <summary>Where it is: the line asked for until the script is loaded, then the line that has code.</summary>
        public int Line { get; set; } = request.Line;

        public int Hits { get; set; }
    }

    private int _nextBreakpoint = 1;
    private readonly Dictionary<string, List<Breakpoint>> _breakpoints = new(PathComparer);

    // For the break callback: by source key, then by line.
    private readonly Dictionary<string, Dictionary<int, List<Breakpoint>>> _byLine = new(PathComparer);
    private ExceptionStops _exceptions;

    /// <summary>
    /// Replaces the breakpoints of one script (<paramref name="key"/>: the file's path as the client names it, or the script path of one that has no file). A breakpoint is verified when the
    /// script is loaded; until then it waits and <see cref="BreakpointChanged"/> says when it is. A line without code moves to the next one that has some. On the VM's thread.
    /// </summary>
    public IReadOnlyList<BreakpointInfo> SetBreakpoints(string key, IReadOnlyList<SourceBreakpoint> requested)
    {
        key = KeyOf(key);
        if (_breakpoints.Remove(key, out List<Breakpoint>? old))
        {
            foreach (Breakpoint breakpoint in old)
            {
                if (breakpoint.Verified)
                {
                    ForEachLoad(key, reference => BreakpointAt(reference, breakpoint.Line, enable: false));
                }
            }
        }

        var created = new List<Breakpoint>(requested.Count);
        foreach (SourceBreakpoint request in requested)
        {
            created.Add(new Breakpoint(_nextBreakpoint++, key, request));
        }

        if (created.Count > 0)
        {
            _breakpoints[key] = created;
        }

        foreach (Breakpoint breakpoint in created)
        {
            Apply(breakpoint);
        }

        RebuildLineIndex();
        if (_patched)
        {
            SetAllChunks(true); // the patches of a step in progress share the instructions: the ones the removed breakpoints cleared are patched again
        }

        var infos = new List<BreakpointInfo>(created.Count);
        foreach (Breakpoint breakpoint in created)
        {
            infos.Add(InfoOf(breakpoint));
        }

        return infos;
    }

    /// <summary>The breakpoints of every script, as they stand.</summary>
    public IReadOnlyList<BreakpointInfo> Breakpoints
    {
        get
        {
            var list = new List<BreakpointInfo>();
            foreach (List<Breakpoint> breakpoints in _breakpoints.Values)
            {
                foreach (Breakpoint breakpoint in breakpoints)
                {
                    list.Add(InfoOf(breakpoint));
                }
            }

            return list;
        }
    }

    private static BreakpointInfo InfoOf(Breakpoint breakpoint) =>
        new(breakpoint.Id, breakpoint.Verified, breakpoint.Line, breakpoint.Verified ? null : "The script is not loaded yet, or has no code at or after this line.");

    /// <summary>Which script errors stop the game. On the VM's thread (post it).</summary>
    public void SetExceptionBreakpoints(ExceptionStops stops) => _exceptions = stops;

    /// <summary>Takes every breakpoint away.</summary>
    public void ClearBreakpoints()
    {
        foreach ((string key, List<Breakpoint> list) in new List<KeyValuePair<string, List<Breakpoint>>>(_breakpoints))
        {
            foreach (Breakpoint breakpoint in list)
            {
                if (breakpoint.Verified)
                {
                    ForEachLoad(key, reference => BreakpointAt(reference, breakpoint.Line, enable: false));
                }
            }
        }

        _breakpoints.Clear();
        _byLine.Clear();
        if (_patched)
        {
            SetAllChunks(true);
        }
    }

    // Sets the breakpoint in every loaded copy of its script; the first that has code decides the line.
    private void Apply(Breakpoint breakpoint)
    {
        int line = -1;
        ForEachLoad(breakpoint.Key, reference =>
        {
            int target = BreakpointAt(reference, breakpoint.Request.Line, enable: true);
            if (target > 0 && line < 0)
            {
                line = target;
            }
        });

        if (line > 0)
        {
            breakpoint.Verified = true;
            breakpoint.Line = line;
        }
        else
        {
            breakpoint.Verified = false;
            breakpoint.Line = breakpoint.Request.Line;
        }
    }

    // A script was loaded: the breakpoints of its key are set in its new function.
    private void ApplyBreakpoints(SourceInfo info, int reference)
    {
        if (!_breakpoints.TryGetValue(info.Key, out List<Breakpoint>? breakpoints))
        {
            return;
        }

        bool changed = false;
        foreach (Breakpoint breakpoint in breakpoints)
        {
            int target = BreakpointAt(reference, breakpoint.Request.Line, enable: true);
            if (target > 0 && (!breakpoint.Verified || breakpoint.Line != target))
            {
                breakpoint.Verified = true;
                breakpoint.Line = target;
                changed = true;
                BreakpointChanged?.Invoke(InfoOf(breakpoint), SourceOf(info));
            }
        }

        if (changed)
        {
            RebuildLineIndex();
        }
    }

    private void RebuildLineIndex()
    {
        _byLine.Clear();
        foreach ((string key, List<Breakpoint> list) in _breakpoints)
        {
            var lines = new Dictionary<int, List<Breakpoint>>();
            foreach (Breakpoint breakpoint in list)
            {
                if (!lines.TryGetValue(breakpoint.Line, out List<Breakpoint>? atLine))
                {
                    lines[breakpoint.Line] = atLine = [];
                }

                atLine.Add(breakpoint);
            }

            _byLine[key] = lines;
        }
    }

    private void ForEachLoad(string key, Action<int> action)
    {
        if (!_sourcesByKey.TryGetValue(key, out List<SourceInfo>? sources))
        {
            return;
        }

        foreach (SourceInfo info in sources)
        {
            foreach (int reference in info.Loads)
            {
                action(reference);
            }
        }
    }

    /// <summary>Sets or clears a breakpoint in the function held by a registry reference. Returns the line it is at (the next one with code), or -1.</summary>
    private int BreakpointAt(int reference, int line, bool enable)
    {
        if (!Stack.Reserve(_main, 2))
        {
            return -1;
        }

        if (Lua.Rawgeti(_main, Lua.Registryindex, reference) != (int)LuaType.Tfunction)
        {
            Lua.Settop(_main, -2);
            return -1;
        }

        int target = Lua.Breakpoint(_main, -1, line, enable ? 1 : 0);
        Lua.Settop(_main, -2);
        return target;
    }

    // ---- What a stop at a breakpoint decides --------------------------------------------------------------------------------------------------

    /// <summary>Whether the breakpoint stops the game now (condition, hit count), or prints its message and does not.</summary>
    private bool BreakpointStops(State* thread, Breakpoint breakpoint)
    {
        SourceBreakpoint request = breakpoint.Request;
        if (!string.IsNullOrWhiteSpace(request.Condition))
        {
            DebugEvaluation condition = EvaluateAt(thread, 0, request.Condition, allowStatements: false, keepValue: false, out bool truthy);
            if (!condition.Success)
            {
                Output?.Invoke("stderr", $"Breakpoint condition '{request.Condition}' failed: {condition.Result}\n");
            }
            else if (!truthy)
            {
                return false;
            }
        }

        breakpoint.Hits++;
        if (!string.IsNullOrWhiteSpace(request.HitCondition) && !HitConditionHolds(request.HitCondition, breakpoint.Hits))
        {
            return false;
        }

        if (request.LogMessage is { } message)
        {
            Output?.Invoke("console", FormatLogMessage(thread, message) + "\n");
            return false;
        }

        return true;
    }

    /// <summary><c>N</c> and <c>&gt;=N</c>: from the Nth hit on; <c>==N</c>; <c>&gt;N</c>, <c>&lt;N</c>, <c>&lt;=N</c>; <c>%N</c>: every Nth hit. Anything else always holds.</summary>
    internal static bool HitConditionHolds(string condition, int hits)
    {
        string text = condition.Trim();
        string op = ">=";
        foreach (string candidate in new[] { "==", ">=", "<=", ">", "<", "%", "=" })
        {
            if (text.StartsWith(candidate, StringComparison.Ordinal))
            {
                op = candidate == "=" ? "==" : candidate;
                text = text[candidate.Length..].Trim();
                break;
            }
        }

        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int number))
        {
            return true;
        }

        return op switch
        {
            "==" => hits == number,
            ">" => hits > number,
            "<" => hits < number,
            "<=" => hits <= number,
            "%" => number > 0 && hits % number == 0,
            _ => hits >= number,
        };
    }

    /// <summary><c>{expression}</c> parts of a log message are replaced by the value of the expression at the breakpoint; <c>\{</c> is a brace.</summary>
    private string FormatLogMessage(State* thread, string message)
    {
        var text = new StringBuilder();
        for (int i = 0; i < message.Length; i++)
        {
            char c = message[i];
            if (c == '\\' && i + 1 < message.Length && message[i + 1] is '{' or '}')
            {
                text.Append(message[++i]);
            }
            else if (c == '{')
            {
                int end = message.IndexOf('}', i + 1);
                if (end < 0)
                {
                    text.Append(message, i, message.Length - i);
                    break;
                }

                DebugEvaluation value = EvaluateAt(thread, 0, message.Substring(i + 1, end - i - 1), allowStatements: false, keepValue: false, out _);
                text.Append(value.Success ? value.Result : $"<{value.Result}>");
                i = end;
            }
            else
            {
                text.Append(c);
            }
        }

        return text.ToString();
    }
}
