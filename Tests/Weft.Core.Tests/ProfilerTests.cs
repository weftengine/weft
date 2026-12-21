using System;
using System.Threading;
using System.Threading.Tasks;
using Weft.Core.Diagnostics;
using Weft.Interop;
using Xunit;

namespace Weft.Core.Tests;

/// <summary>
/// The profiler wrapper over Tracy. No test needs a viewer or a GPU or depends on the time: they check that the library's presence and the build mode decide <see cref="Profiler.Enabled"/>, that a
/// missing library is "off" and never an exception, and that every call is safe to make with nobody connected (the normal case: Tracy runs on demand).
/// </summary>
public class ProfilerTests
{
    private static bool LibraryLoads() => NativeLibraries.TryLoad(typeof(Weft.Native.Tracy.Tracy).Assembly, "weft_tracy", out _);

    [Fact]
    public void EnabledAgreesWithTheLibraryAndItsBuildMode()
    {
        if (!LibraryLoads())
        {
            Assert.False(Profiler.Enabled);
            Assert.Equal(0, Profiler.ClientVersion);
            return;
        }

        bool builtWithProfiling = Weft.Native.Tracy.Tracy.Enabled() != 0;
        Assert.Equal(builtWithProfiling, Profiler.Enabled);
        if (builtWithProfiling)
        {
            Assert.True(Profiler.ClientVersion > 0);
        }
    }

    [Fact]
    public void ProbeAMissingLibraryIsOffAndNeverThrows()
    {
        Assert.False(Profiler.Probe(static () => throw new DllNotFoundException("weft_tracy")));
        Assert.False(Profiler.Probe(static () => throw new EntryPointNotFoundException("tr_enabled")));
        Assert.False(Profiler.Probe(static () => throw new BadImageFormatException("wrong architecture")));
        Assert.False(Profiler.Probe(static () => 0));
        Assert.True(Profiler.Probe(static () => 1));
    }

    [Fact]
    public void ProbeOtherErrorsAreNotHidden()
    {
        Assert.Throws<InvalidOperationException>(() => Profiler.Probe(static () => throw new InvalidOperationException("a bug")));
    }

    [Fact]
    public void ZonesAreSafeWithNoViewer()
    {
        for (int i = 0; i < 3; i++)
        {
            using ProfilerZone outer = Profiler.Zone("outer");
            using (ProfilerZone inner = Profiler.Zone("inner"))
            {
                inner.Text("what it did");
                inner.Value(42);
            }

            outer.Value(1);
        }

        ProfilerZone none = default;
        none.Text("nothing");
        none.Value(1);
        none.Dispose();
        none.Dispose();
        Assert.False(none.IsActive);
    }

    [Fact]
    public void SitesAreValidOnlyWhenProfilingIsOn()
    {
        ProfilerSite site = Profiler.Site("a site");
        Assert.Equal(Profiler.Enabled, site.IsValid);
        using (Profiler.Zone(site))
        {
        }

        using (Profiler.Zone(default(ProfilerSite)))
        {
        }

        ProfilerPlot plot = Profiler.PlotName("a plot");
        Assert.Equal(Profiler.Enabled, plot.IsValid);
        Profiler.Plot(plot, 1.5);
        Profiler.Plot(default(ProfilerPlot), 1.5);
    }

    [Fact]
    public void EveryCallIsSafeWithNoViewer()
    {
        Profiler.FrameMark();
        Profiler.FrameMark(Profiler.PlotName("a frame set"));
        Profiler.Plot("a plot by name", 3);
        Profiler.PlotConfig("a plot by name", ProfilerPlotFormat.Memory);
        Profiler.Message("a message with a \u00e9 and a \u4e2d");
        Profiler.Message(new string('x', 70_000));
        Profiler.Message("");
        Profiler.AppInfo("Weft test");
        Profiler.ThreadName("Test thread");
        // The client starts on a thread of its own after the first call, and a context is refused until it is ready: wait for it (a bound, not a measurement).
        ProfilerGpuContext gpu = Profiler.GpuContext("Test GPU", 1000, 1.0f);
        for (int i = 0; Profiler.Enabled && !gpu.IsValid && i < 5000; i++)
        {
            Thread.Sleep(2);
            gpu = Profiler.GpuContext("Test GPU", 1000, 1.0f);
        }

        Assert.Equal(Profiler.Enabled, gpu.IsValid);
        gpu.Begin(Profiler.Site("a gpu zone"), 1000);
        gpu.End(2000);
        Assert.False(Profiler.Connected && !Profiler.Enabled);
    }

    [Fact]
    public async Task ZonesFromManyThreadsAreSafe()
    {
        ProfilerSite shared = Profiler.Site("shared");
        Task[] tasks = new Task[4];
        for (int t = 0; t < tasks.Length; t++)
        {
            int index = t;
            tasks[t] = Task.Run(() =>
            {
                Profiler.ThreadName("Test " + index);
                for (int i = 0; i < 200; i++)
                {
                    using (Profiler.Zone(shared))
                    {
                    }

                    using ProfilerZone byName = Profiler.Zone("by name");
                    Profiler.Plot("plot " + (i % 3), i);
                }
            }, TestContext.Current.CancellationToken);
        }

        await Task.WhenAll(tasks);
    }
}
