using System;
using System.Collections.Generic;
using Weft.Core.Diagnostics;
using Weft.Core.Logging;
using Weft.Reflection;

namespace Weft.DevTools;

/// <summary>
/// The <c>profiler</c> table of scripts: zones, plots and messages for the Tracy profiler (<see cref="Profiler"/>), so a script's own phases show next to the engine's. A development tool like the engine's zones: in an
/// exported game, or with no viewer connected, every function returns at once. A zone is balanced: <c>begin</c> and <c>end</c> pair up within a frame, and the host ends what a script left open (and says so once).
/// </summary>
[ScriptLibrary("profiler")]
public static partial class ProfilerLibrary
{
    // The zones that scripts began and did not end yet. A thread of its own: scripts run on the thread that owns their VM, and a zone must end where it began.
    [ThreadStatic]
    private static Stack<(string Name, ProfilerZone Zone)>? t_open;

    private static bool s_warned;

    /// <summary>Whether the profiler is built into this program (a development build with the Tracy library next to it). False in an exported game.</summary>
    [Method]
    public static bool Enabled() => Profiler.Enabled;

    /// <summary>Runs <c>f</c> inside a zone named <c>name</c>. An error in <c>f</c> ends the zone and goes on.</summary>
    [Method]
    public static void Zone(string name, ScriptFunction f)
    {
        ArgumentNullException.ThrowIfNull(f);
        using ProfilerZone zone = Profiler.Zone(name);
        _ = f.Call([], []);
    }

    /// <summary>Begins a zone named <c>name</c>, which <c>profiler.end</c> ends. Zones nest; each <c>begin</c> needs its <c>end</c> in the same frame.</summary>
    [Method]
    public static void Begin(string name)
    {
        (t_open ??= []).Push((name, Profiler.Zone(name)));
    }

    /// <summary>
    /// Ends the zone that <c>profiler.begin</c> began last. An error when there is none. <c>end</c> is a keyword of Luau, so a script calls it as <c>profiler["end"]()</c>; <c>profiler.finish()</c> is the same
    /// call under a name that reads as a field.
    /// </summary>
    [Method]
    public static void End()
    {
        if (t_open is not { Count: > 0 })
        {
            throw new ValueException("profiler.end has no profiler.begin to end");
        }

        t_open.Pop().Zone.Dispose();
    }

    /// <summary>The same as <c>profiler["end"]()</c>: ends the zone that <c>profiler.begin</c> began last.</summary>
    [Method]
    public static void Finish() => End();

    /// <summary>Plots <c>value</c> over time on the plot <c>name</c>; the viewer draws a line for each name. Call it once a frame at most.</summary>
    [Method]
    public static void Plot(string name, double value) => Profiler.Plot(name, value);

    /// <summary>Puts <c>text</c> on the viewer's timeline, as an event.</summary>
    [Method]
    public static void Message(string text) => Profiler.Message(text);

    /// <summary>Called by the host at the end of every frame: ends the zones a script left open, so that the next frame does not nest inside them, and logs a warning (once) naming the first.</summary>
    public static void EndFrame()
    {
        if (t_open is not { Count: > 0 })
        {
            return;
        }

        string first = "";
        while (t_open.Count > 0)
        {
            (string name, ProfilerZone zone) = t_open.Pop();
            zone.Dispose();
            first = name;
        }

        if (!s_warned)
        {
            s_warned = true;
            Log.Warn("Script", $"profiler.begin(\"{first}\") was not ended by profiler.end before the end of the frame; it was ended for you (this is said once).");
        }
    }
}
