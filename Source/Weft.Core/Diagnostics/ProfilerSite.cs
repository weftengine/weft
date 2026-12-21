namespace Weft.Core.Diagnostics;

/// <summary>
/// A place a profiler zone is made at, registered once by <see cref="Profiler.Site"/> (keep it in a <c>static readonly</c> field). Beginning a zone at a site costs one native call while a viewer is
/// connected and a branch when profiling is off; the zone made from a name each time (<see cref="Profiler.Zone(string, string, int, string)"/>) looks the site up first.
/// </summary>
public readonly struct ProfilerSite
{
    internal ProfilerSite(ulong handle) => Handle = handle;

    internal ulong Handle { get; }

    /// <summary>Whether this is a registered site (false for the default value and for any site made while profiling is off).</summary>
    public bool IsValid => Handle != 0;
}
