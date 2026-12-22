using Xunit;

namespace Weft.DevTools.Tests;

public class DevOverlayPathTracerLineTests
{
    [Fact]
    public void TheLineShowsTheSamplesOfTheSumAndTheTarget()
    {
        Assert.Equal("samples 128 / 4096", DevOverlay.PathTracerLine(128, 4096));
        Assert.Equal("samples 0 / 1", DevOverlay.PathTracerLine(0, 0));
    }
}
