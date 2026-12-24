using System;
using System.Linq;
using Xunit;

namespace Weft.Ecs.Tests;

public sealed class FuzzSeedsTests
{
    [Fact]
    public void ANormalRunTakesItsShareTheNightlyOneTakesAllAndTheRegressionsAreInEveryRun()
    {
        int[] normal = [.. FuzzSeeds.Choose(null, null)];
        Assert.Equal(Enumerable.Range(0, FuzzSeeds.Default).Select(i => i * 5).Union(FuzzSeeds.Regressions).Order(), normal);
        Assert.Equal(Enumerable.Range(0, FuzzSeeds.All), FuzzSeeds.Choose("600", null));

        foreach (string? count in new[] { null, "1", "7", "600" })
        {
            Assert.Subset(FuzzSeeds.Choose(count, null).ToHashSet(), FuzzSeeds.Regressions.ToHashSet());
        }

        Assert.Equal([326], FuzzSeeds.Choose("600", "326"));
        Assert.Throws<InvalidOperationException>(() => FuzzSeeds.Choose("0", null));
    }
}
