using Weft.Rendering;
using Xunit;

namespace Weft.DevTools.Tests;

public class DevOverlayTextureLineTests
{
    [Fact]
    public void TheOverlaySaysWhatTheTextureStreamerHoldsOnOneLine()
    {
        var stats = new TextureStreamStats(ResidentBytes: 432013312, BudgetBytes: 8589934592, Textures: 91, BelowTarget: 3, UploadedLastFrame: 2097152, QueuedLevels: 4, OverBudget: false);

        Assert.Equal("textures: 412 / 8192 MB, 3 of 91 below target, +2048 KB, 4 queued", DevOverlay.TextureLine(stats));
    }

    [Fact]
    public void AnOverBudgetStreamerSaysSo()
    {
        var stats = new TextureStreamStats(ResidentBytes: 10485760, BudgetBytes: 1048576, Textures: 2, BelowTarget: 2, UploadedLastFrame: 0, QueuedLevels: 0, OverBudget: true);

        Assert.Equal("textures: 10 / 1 MB (over), 2 of 2 below target, +0 KB, 0 queued", DevOverlay.TextureLine(stats));
    }

    [Fact]
    public void TheOverlaySaysWhatTheModelLibraryHoldsOnOneLine()
    {
        var stats = new ModelLibraryStats(Unloaded: 1, Loading: 1, Decoded: 1, Ready: 12, Failed: 1, Evicted: 2, GpuBytes: 39845888, BudgetBytes: 2147483648, LoadsInFlight: 2, Evictions: 5, OverBudget: false);

        Assert.Equal("models: 12 ready (38 / 2048 MB), 2 loading, 2 evicted, 1 failed", DevOverlay.ModelLine(stats));
    }

    [Fact]
    public void TheOverlaySaysWhatTheCameraDrewByClusters()
    {
        var stats = new RenderStats(Draws: 2400, Lights: 0, ClustersBuilt: 0, PassesRun: 20, LodClusters: 1200, LodTriangles: 141312);

        Assert.Equal("levels of detail: 1200 clusters, 141.3k triangles", DevOverlay.LodLine(stats));
    }

    [Fact]
    public void TheOverlaySaysHowManyPatchesOfTerrainTheCameraDrewAndWhenItHadToMakeTheRangesSmaller()
    {
        var stats = new RenderStats(Draws: 1, Lights: 0, ClustersBuilt: 0, PassesRun: 20, TerrainPatches: 91);
        Assert.Equal("terrain: 91 patches", DevOverlay.TerrainLine(stats));
        Assert.Equal("terrain: 2048 patches (capped: the levels' ranges are smaller)", DevOverlay.TerrainLine(stats with { TerrainPatches = 2048, TerrainCapped = true }));
    }

    [Fact]
    public void TheOverlaySaysWhatTheParticlesDoAndWhenThePoolIsFull()
    {
        var stats = new RenderStats(Draws: 1, Lights: 0, ClustersBuilt: 0, PassesRun: 20, Particles: 12345, ParticleInstances: 7);
        Assert.Equal("particles: 12345 alive, 7 effects", DevOverlay.ParticleLine(stats));
        Assert.Equal("particles: 12345 alive, 7 effects, 2 dropped (pool full)", DevOverlay.ParticleLine(stats with { ParticlesDropped = 2 }));
    }

    [Fact]
    public void AnOverBudgetModelLibrarySaysSo()
    {
        var stats = new ModelLibraryStats(0, 0, 0, 3, 0, 0, GpuBytes: 10485760, BudgetBytes: 1048576, LoadsInFlight: 0, Evictions: 0, OverBudget: true);

        Assert.Equal("models: 3 ready (10 / 1 MB, over), 0 loading, 0 evicted, 0 failed", DevOverlay.ModelLine(stats));
    }
}
