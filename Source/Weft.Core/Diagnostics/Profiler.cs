using System;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using Weft.Interop;
using Weft.Native.Tracy;

namespace Weft.Core.Diagnostics;

/// <summary>
/// The engine's frame profiler: CPU zones, frame marks, plots and GPU zones that the Tracy viewer shows (<c>Docs/engine/core/tracy.md</c>). It is a development tool: the native library
/// <c>weft_tracy</c> is next to the editor and the development runtime, and an exported game does not carry it, so <see cref="Enabled"/> is false there and every call below is a branch that does
/// nothing. With the library present and no viewer connected nothing is collected either (Tracy's on-demand mode): a zone costs one native call that returns at once.
/// A missing or unloadable library is never an error.
/// </summary>
/// <remarks>
/// Zones are made with <c>using var zone = Profiler.Zone("Culling");</c> in code that runs once or a few times a frame, never per entity. A place that runs more often keeps its
/// <see cref="ProfilerSite"/> in a static field (<see cref="Site"/>) and begins zones with <see cref="Zone(ProfilerSite)"/>, which skips the lookup by name.
/// </remarks>
public static class Profiler
{
    private const int MaxMessageCharacters = 20000; // 3 bytes at most each in UTF-8: under the 65535 bytes of a message

    private static readonly ConcurrentDictionary<SiteKey, ulong> s_sites = new();
    private static readonly ConcurrentDictionary<string, ulong> s_names = new(StringComparer.Ordinal);

    /// <summary>Whether the profiler is built into the library that was loaded. False when the library is missing, does not load, or was built without profiling (every call then does nothing).</summary>
    public static readonly bool Enabled = Probe(static () =>
    {
        // The library registers itself with the loader when its binding assembly loads; a missing one is the normal case of a shipped game.
        return NativeLibraries.TryLoad(typeof(Tracy).Assembly, "weft_tracy", out _) ? Tracy.Enabled() : 0;
    });

    /// <summary>Whether a viewer is connected right now (only then is anything recorded).</summary>
    public static bool Connected => Enabled && Tracy.Connected() != 0;

    /// <summary>The version of the Tracy client in the library (major * 10000 + minor * 100 + patch), or 0 when <see cref="Enabled"/> is false. The viewer has to be of the same major and minor version.</summary>
    public static int ClientVersion { get; } = Enabled ? Tracy.ClientVersion() : 0;

    /// <summary>Runs <paramref name="enabled"/> (the native library's answer) and says whether profiling is on: a library that is missing or does not load gives false, never an exception.</summary>
    internal static bool Probe(Func<int> enabled)
    {
        try
        {
            return enabled() != 0;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or TypeInitializationException)
        {
            return false;
        }
    }

    /// <summary>
    /// Registers a place for zones: <paramref name="name"/> is what the viewer shows, the caller's file, line and member are filled in by the compiler. Do it once and keep the result in a
    /// <c>static readonly</c> field. An invalid site (profiling off) is accepted everywhere a site is.
    /// </summary>
    public static ProfilerSite Site(string name, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0, [CallerMemberName] string member = "")
        => Enabled ? new ProfilerSite(RegisterSite(name, file, line, member)) : default;

    /// <summary>Begins a zone at a registered site.</summary>
    public static ProfilerZone Zone(ProfilerSite site)
    {
        if (!Enabled)
        {
            return default;
        }

        return new ProfilerZone(Tracy.ZoneBegin(site.Handle));
    }

    /// <summary>
    /// Begins a zone named <paramref name="name"/>: <c>using var zone = Profiler.Zone("Culling");</c>. The place is told by the name, file and line (filled in by the compiler); it is looked up
    /// each time a viewer is connected. Use a literal or another text that lives for the process, and a <see cref="Site"/> where the zone is made often.
    /// </summary>
    public static ProfilerZone Zone(string name, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0, [CallerMemberName] string member = "")
    {
        if (!Enabled || Tracy.Connected() == 0)
        {
            return default;
        }

        var key = new SiteKey(name, file, line);
        if (!s_sites.TryGetValue(key, out ulong site))
        {
            site = RegisterSite(name, file, line, member);
            s_sites[key] = site;
        }

        return new ProfilerZone(Tracy.ZoneBegin(site));
    }

    /// <summary>Marks the end of a frame: call it once for each frame that is shown (the viewer's frame times and its frame graph come from it).</summary>
    public static void FrameMark()
    {
        if (Enabled)
        {
            Tracy.FrameMark();
        }
    }

    /// <summary>Marks the end of a frame of another set (a fixed physics step, say) that the viewer shows next to the main one.</summary>
    public static void FrameMark(ProfilerPlot set)
    {
        if (Enabled && set.IsValid)
        {
            Tracy.FrameMarkNamed(set.Handle);
        }
    }

    /// <summary>Registers a plot (or a named frame set) once; keep the result in a <c>static readonly</c> field.</summary>
    public static ProfilerPlot PlotName(string name) => Enabled ? new ProfilerPlot(RegisterName(name)) : default;

    /// <summary>Plots a value over time on <paramref name="name"/>; the viewer draws one line for each name. Call it at most once a frame for each plot.</summary>
    public static void Plot(string name, double value)
    {
        if (Enabled && Tracy.Connected() != 0)
        {
            Tracy.Plot(NameHandle(name), value);
        }
    }

    /// <summary>Plots a value on a registered plot (<see cref="PlotName"/>).</summary>
    public static void Plot(ProfilerPlot plot, double value)
    {
        if (Enabled && plot.IsValid)
        {
            Tracy.Plot(plot.Handle, value);
        }
    }

    /// <summary>How the viewer draws the plot <paramref name="name"/>: a number, a size in bytes or a percentage, as a line or as steps, filled or not. Call it once, when the plot is made.</summary>
    public static void PlotConfig(string name, ProfilerPlotFormat format, bool step = false, bool fill = true)
    {
        if (Enabled)
        {
            Tracy.PlotConfig(NameHandle(name), (int)format, step ? 1 : 0, fill ? 1 : 0, 0);
        }
    }

    /// <summary>Puts a text on the viewer's timeline (an event: a level loaded, a mod reloaded).</summary>
    public static unsafe void Message(string text)
    {
        if (!Enabled || string.IsNullOrEmpty(text) || Tracy.Connected() == 0)
        {
            return;
        }

        Span<byte> bytes = Utf8Text(text, stackalloc byte[512], out int length);
        fixed (byte* p = bytes)
        {
            Tracy.Message(p, (uint)length, 0);
        }
    }

    /// <summary>Sets the text of the viewer's program information (the game's name, its version): it is sent to each viewer that connects.</summary>
    public static unsafe void AppInfo(string text)
    {
        if (!Enabled || string.IsNullOrEmpty(text))
        {
            return;
        }

        Span<byte> bytes = Utf8Text(text, stackalloc byte[512], out int length);
        fixed (byte* p = bytes)
        {
            Tracy.AppInfo(p, (uint)length);
        }
    }

    /// <summary>What a program does once it starts: names the calling thread "Main" and tells the viewer which program this is and the engine's version (<c>Weft.Runtime</c>, <c>Weft.Editor</c>).</summary>
    public static void Announce(string program)
    {
        if (Enabled)
        {
            ThreadName("Main");
            AppInfo($"{program}, {EngineVersion.Describe()}");
        }
    }

    /// <summary>Names the calling thread in the viewer (and for the system's own tools): "Job 3", "Render".</summary>
    public static unsafe void ThreadName(string name)
    {
        if (!Enabled || string.IsNullOrEmpty(name))
        {
            return;
        }

        byte[] bytes = Utf8.ToZeroTerminated(name);
        fixed (byte* p = bytes)
        {
            Tracy.ThreadName(p);
        }
    }

    /// <summary>
    /// Opens a GPU timeline named <paramref name="name"/> whose clock reads <paramref name="gpuTicks"/> now, one tick being <paramref name="nanosecondsPerTick"/>. The context is invalid (and does
    /// nothing) when profiling is off.
    /// </summary>
    public static unsafe ProfilerGpuContext GpuContext(string name, long gpuTicks, float nanosecondsPerTick)
    {
        if (!Enabled)
        {
            return new ProfilerGpuContext(-1);
        }

        byte[] bytes = Utf8.ToZeroTerminated(name);
        fixed (byte* p = bytes)
        {
            return new ProfilerGpuContext(Tracy.GpuContext(gpuTicks, nanosecondsPerTick, p));
        }
    }

    private static ulong NameHandle(string name)
    {
        if (!s_names.TryGetValue(name, out ulong handle))
        {
            handle = RegisterName(name);
            s_names[name] = handle;
        }

        return handle;
    }

    private static unsafe ulong RegisterName(string name)
    {
        int length = Encoding.UTF8.GetByteCount(name);
        Span<byte> bytes = length <= 256 ? stackalloc byte[256] : new byte[length];
        Encoding.UTF8.GetBytes(name, bytes);
        fixed (byte* p = bytes)
        {
            return Tracy.Name(p, (uint)length);
        }
    }

    private static unsafe ulong RegisterSite(string name, string file, int line, string member)
    {
        int nameLength = Encoding.UTF8.GetByteCount(name);
        Span<byte> nameBytes = nameLength <= 256 ? stackalloc byte[256] : new byte[nameLength];
        Encoding.UTF8.GetBytes(name, nameBytes);
        byte[] fileBytes = Utf8.ToZeroTerminated(file);
        byte[] memberBytes = Utf8.ToZeroTerminated(member);
        fixed (byte* n = nameBytes)
        fixed (byte* f = fileBytes)
        fixed (byte* m = memberBytes)
        {
            return Tracy.Site(n, (uint)nameLength, f, (uint)line, m, 0);
        }
    }

    /// <summary>The UTF-8 bytes of <paramref name="text"/>, cut to what one message of the profiler holds, in <paramref name="small"/> when they fit and in an array when not.</summary>
    private static Span<byte> Utf8Text(string text, Span<byte> small, out int length)
    {
        if (text.Length > MaxMessageCharacters)
        {
            text = text[..MaxMessageCharacters];
        }

        length = Encoding.UTF8.GetByteCount(text);
        Span<byte> bytes = length <= small.Length ? small : new byte[length];
        Encoding.UTF8.GetBytes(text, bytes);
        return bytes;
    }

    private readonly record struct SiteKey(string Name, string File, int Line);
}

/// <summary>How the profiler's viewer draws a plot.</summary>
public enum ProfilerPlotFormat
{
    /// <summary>A plain number.</summary>
    Number = 0,

    /// <summary>A size in bytes (the viewer writes KB, MB).</summary>
    Memory = 1,

    /// <summary>A percentage.</summary>
    Percentage = 2,
}
