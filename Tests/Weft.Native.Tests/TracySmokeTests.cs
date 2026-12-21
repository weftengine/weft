using System.Text;
using System.Threading;
using Weft.Native.Tracy;
using Xunit;
using TracyApi = Weft.Native.Tracy.Tracy;

namespace Weft.Native.Tests;

/// <summary>
/// Our C API over the Tracy client. A test run has no viewer, which is the normal state of the library (Tracy is on demand): every call must succeed and record nothing. The build mode
/// (profiling on or off) is read from the library itself, so the same tests pass with either build.
/// </summary>
public unsafe class TracySmokeTests
{
    private static void Require() => NativeRequirements.Require(typeof(TracyApi).Assembly, "weft_tracy");

    private static byte[] Text(string text) => Encoding.UTF8.GetBytes(text + "\0");

    private static bool On => TracyApi.Enabled() != 0;

    [Fact]
    public void TheBuildModeAndTheVersionAgree()
    {
        Require();
        int enabled = TracyApi.Enabled();
        Assert.True(enabled is 0 or 1);
        if (enabled == 1)
        {
            Assert.Equal(1501, TracyApi.ClientVersion()); // the vendored release: 0.15.1 (ThirdParty/README.md)
        }
        else
        {
            Assert.Equal(0, TracyApi.ClientVersion());
        }
    }

    [Fact]
    public void NobodyIsConnectedAtStart()
    {
        Require();
        Assert.True(TracyApi.Connected() is 0 or 1); // a developer may have a viewer open: only the call is checked
    }

    [Fact]
    public void SitesAndNamesAreHandlesOnlyWhenProfilingIsOn()
    {
        Require();
        byte[] name = Text("a zone");
        byte[] file = Text("File.cs");
        byte[] function = Text("Member");
        byte[] plot = Text("a plot");
        fixed (byte* n = name)
        fixed (byte* f = file)
        fixed (byte* m = function)
        fixed (byte* p = plot)
        {
            ulong site = TracyApi.Site(n, (uint)name.Length - 1, f, 12, m, 0);
            ulong handle = TracyApi.Name(p, (uint)plot.Length - 1);
            ulong again = TracyApi.Name(p, (uint)plot.Length - 1);
            Assert.Equal(On, site != 0);
            Assert.Equal(On, handle != 0);
            Assert.Equal(handle, again); // the same text, the same handle: Tracy tells plots apart by it
        }
    }

    [Fact]
    public void ZonesPlotsAndMessagesAreSafeWithNoViewer()
    {
        Require();
        byte[] name = Text("zone");
        byte[] file = Text("File.cs");
        byte[] text = Text("some text");
        byte[] plot = Text("plot");
        byte[] thread = Text("Tracy smoke test");
        fixed (byte* n = name)
        fixed (byte* f = file)
        fixed (byte* t = text)
        fixed (byte* p = plot)
        fixed (byte* th = thread)
        {
            ulong site = TracyApi.Site(n, 4, f, 1, f, 0);
            ulong handle = TracyApi.Name(p, 4);
            TracyApi.ThreadName(th);
            for (int i = 0; i < 2000; i++) // many calls with nobody connected: they return at once and the process goes on
            {
                TrZone zone = TracyApi.ZoneBegin(site);
                TracyApi.ZoneText(zone, t, 9);
                TracyApi.ZoneValue(zone, 7);
                TracyApi.ZoneEnd(zone);
                TracyApi.Plot(handle, i);
            }

            TracyApi.PlotConfig(handle, 1, 0, 1, 0);
            TracyApi.Message(t, 9, 0);
            TracyApi.AppInfo(t, 9);
            TracyApi.FrameMark();
            TracyApi.FrameMarkNamed(handle);
            TracyApi.ZoneEnd(default); // an empty zone: nothing
            TracyApi.ZoneBegin(0);     // no site: nothing
        }
    }

    [Fact]
    public void GpuContextsHaveNumbersWhenProfilingIsOn()
    {
        Require();
        byte[] name = Text("test GPU");
        byte[] zone = Text("gpu zone");
        byte[] file = Text("File.cs");
        fixed (byte* n = name)
        fixed (byte* z = zone)
        fixed (byte* f = file)
        {
            // The client starts on a thread of its own after the first call, and a context is refused until it is ready: wait for it (a bound, not a measurement).
            int first = TracyApi.GpuContext(1000, 1.0f, n);
            for (int i = 0; On && first < 0 && i < 5000; i++)
            {
                Thread.Sleep(2);
                first = TracyApi.GpuContext(1000, 1.0f, n);
            }

            int second = TracyApi.GpuContext(2000, 1.0f, n);
            if (On)
            {
                Assert.InRange(first, 0, 254);
                Assert.Equal(first + 1, second);
                ulong site = TracyApi.Site(z, 8, f, 1, f, 0);
                TracyApi.GpuZoneBegin(first, site, 0, 1100);
                TracyApi.GpuZoneEnd(first, 1, 1200);
            }
            else
            {
                Assert.Equal(-1, first);
                Assert.Equal(-1, second);
            }

            TracyApi.GpuZoneBegin(-1, 0, 0, 0); // no context: nothing
            TracyApi.GpuZoneEnd(-1, 0, 0);
        }
    }
}
