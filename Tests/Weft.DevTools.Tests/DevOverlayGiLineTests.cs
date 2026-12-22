using Weft.Rendering;
using Xunit;

namespace Weft.DevTools.Tests;

public class DevOverlayGiLineTests
{
    [Fact]
    public void TheLineShowsTheVolumesTheProbesTheRaysAndTheMemoryOfTheAtlases()
    {
        Assert.Equal("GI: 2 volume(s), 2541 probes (1024 traced, 131072 rays), 2.5 MB", DevOverlay.GiLine(new GiStats(2, 2541, 1024, 131072, 2_621_440)));
        Assert.Equal("GI: 0 volume(s), 0 probes (0 traced, 0 rays), 0.0 MB", DevOverlay.GiLine(default));
    }
}
