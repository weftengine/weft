namespace Weft.Core.Diagnostics;

/// <summary>A named plot of the profiler, registered once by <see cref="Profiler.PlotName"/> (keep it in a <c>static readonly</c> field) and fed with <see cref="Profiler.Plot(ProfilerPlot, double)"/>.</summary>
public readonly struct ProfilerPlot
{
    internal ProfilerPlot(ulong handle) => Handle = handle;

    internal ulong Handle { get; }

    /// <summary>Whether this is a registered plot (false for the default value and for any plot made while profiling is off).</summary>
    public bool IsValid => Handle != 0;
}
