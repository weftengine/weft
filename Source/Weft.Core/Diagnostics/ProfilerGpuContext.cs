using Weft.Native.Tracy;

namespace Weft.Core.Diagnostics;

/// <summary>
/// A GPU timeline of the profiler, opened by <see cref="Profiler.GpuContext"/>. The renderer reads the GPU's timestamps a few frames after it recorded them and replays them here in the order they
/// were written: <see cref="Begin"/> and <see cref="End"/> nest like the sections they come from. Use it from one thread.
/// </summary>
public sealed class ProfilerGpuContext
{
    private readonly int _context;
    private ushort _query;

    internal ProfilerGpuContext(int context) => _context = context;

    /// <summary>Whether the context exists (false when profiling is off).</summary>
    public bool IsValid => _context >= 0;

    /// <summary>Begins a GPU zone named by <paramref name="site"/> at <paramref name="ticks"/> (a reading of the GPU clock, as given to <see cref="Profiler.GpuContext"/>).</summary>
    public void Begin(ProfilerSite site, long ticks)
    {
        if (_context >= 0 && site.IsValid)
        {
            Tracy.GpuZoneBegin(_context, site.Handle, unchecked(_query++), ticks);
        }
    }

    /// <summary>Ends the innermost GPU zone that has begun, at <paramref name="ticks"/>.</summary>
    public void End(long ticks)
    {
        if (_context >= 0)
        {
            Tracy.GpuZoneEnd(_context, unchecked(_query++), ticks);
        }
    }
}
