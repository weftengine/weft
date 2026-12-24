using Weft.Rendering;
using Xunit;

namespace Weft.DevTools.Tests;

public class DevOverlayLineTests
{
    [Fact]
    public void TheTextureLineSaysWhatTheStreamerHoldsAndWhenItIsOverBudget()
    {
        var stats = new TextureStreamStats(ResidentBytes: 432013312, BudgetBytes: 8589934592, Textures: 91, BelowTarget: 3, UploadedLastFrame: 2097152, QueuedLevels: 4, OverBudget: false);

        Assert.Equal("textures: 412 / 8192 MB, 3 of 91 below target, +2048 KB, 4 queued", DevOverlay.TextureLine(stats));
        Assert.Equal("textures: 412 / 1 MB (over), 3 of 91 below target, +2048 KB, 4 queued", DevOverlay.TextureLine(stats with { BudgetBytes = 1048576, OverBudget = true }));
    }

    [Fact]
    public void TheModelLineSaysWhatTheLibraryHoldsAndWhenItIsOverBudget()
    {
        var stats = new ModelLibraryStats(Unloaded: 1, Loading: 1, Decoded: 1, Ready: 12, Failed: 1, Evicted: 2, GpuBytes: 39845888, BudgetBytes: 2147483648, LoadsInFlight: 2, Evictions: 5, OverBudget: false);

        Assert.Equal("models: 12 ready (38 / 2048 MB), 2 loading, 2 evicted, 1 failed", DevOverlay.ModelLine(stats));
        Assert.Equal("models: 12 ready (38 / 1 MB, over), 2 loading, 2 evicted, 1 failed", DevOverlay.ModelLine(stats with { BudgetBytes = 1048576, OverBudget = true }));
    }

    [Fact]
    public void TheLinesOfTheCameraSayWhatItDrewAndWhenALimitWasReached()
    {
        var stats = new RenderStats(Draws: 2400, Lights: 0, ClustersBuilt: 0, PassesRun: 20, LodClusters: 1200, LodTriangles: 141312, TerrainPatches: 91, Particles: 12345, ParticleInstances: 7);

        Assert.Equal("levels of detail: 1200 clusters, 141.3k triangles", DevOverlay.LodLine(stats));
        Assert.Equal("terrain: 91 patches", DevOverlay.TerrainLine(stats));
        Assert.Equal("terrain: 2048 patches (capped: the levels' ranges are smaller)", DevOverlay.TerrainLine(stats with { TerrainPatches = 2048, TerrainCapped = true }));
        Assert.Equal("particles: 12345 alive, 7 effects", DevOverlay.ParticleLine(stats));
        Assert.Equal("particles: 12345 alive, 7 effects, 2 dropped (pool full)", DevOverlay.ParticleLine(stats with { ParticlesDropped = 2 }));
    }

    [Fact]
    public void TheGiLineAndThePathTracerLineShowTheirCounts()
    {
        Assert.Equal("GI: 2 volume(s), 2541 probes (1024 traced, 131072 rays), 2.5 MB", DevOverlay.GiLine(new GiStats(2, 2541, 1024, 131072, 2_621_440)));
        Assert.Equal("samples 128 / 4096", DevOverlay.PathTracerLine(128, 4096));
        Assert.Equal("samples 0 / 1", DevOverlay.PathTracerLine(0, 0));
    }

    private static readonly OverlayNetworkPeer s_peer = new(2, 45, 0.987f, 2048, 10_240, 612, 30, 3, 0.066f);

    [Fact]
    public void TheLinesOfAServerNameItsClientsTheirTrafficAndWhatWaits()
    {
        var network = new OverlayNetwork(true, 900, 30, 0.1f, [s_peer]);

        Assert.Equal("server, 1 connection(s), tick 900 at 30 Hz", DevOverlay.NetworkLine(network));
        Assert.Equal("client 2: ping 45 ms, quality 99%", DevOverlay.NetworkPeerLine(true, s_peer));
        Assert.Equal("  in 2.0 KB/s, out 10.0 KB/s", DevOverlay.NetworkTrafficLine(s_peer));
        Assert.Equal("  snapshot 612 B, 30 entities, 3 waiting", DevOverlay.NetworkSnapshotLine(network, s_peer));
    }

    [Fact]
    public void TheLinesOfAClientNameTheServerAndTheInterpolationBuffer()
    {
        var network = new OverlayNetwork(false, 12, 20, 0.1f, [s_peer]);

        Assert.Equal("client, 1 connection(s), tick 12 at 20 Hz", DevOverlay.NetworkLine(network));
        Assert.Equal("server: ping ? ms, quality ?%", DevOverlay.NetworkPeerLine(false, s_peer with { PingMilliseconds = -1, Quality = -1 }));
        Assert.Equal("  snapshot 612 B, 30 entities, buffer 66 of 100 ms", DevOverlay.NetworkSnapshotLine(network, s_peer));
    }
}
