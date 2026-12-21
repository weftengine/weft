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
}
