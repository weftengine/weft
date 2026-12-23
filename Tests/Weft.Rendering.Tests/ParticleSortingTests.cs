using System.Linq;
using System.Numerics;
using Weft.Core.Numerics;
using Xunit;

namespace Weft.Rendering.Tests;

/// <summary>The arithmetic the sort and the noise leave to the CPU (no GPU): the size a range is sorted at, the dispatches that sort it, and where the noise's cells start.</summary>
public class ParticleSortingTests
{
    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 2)]
    [InlineData(3, 4)]
    [InlineData(1024, 1024)]
    [InlineData(1025, 2048)]
    [InlineData(65536, 65536)]
    public void ARangeIsSortedAtItsCapacityMadeAPowerOfTwo(int capacity, int expected)
    {
        Assert.Equal(expected, ParticleSorting.PaddedSize(capacity));
    }

    [Theory]
    [InlineData(2, 1)]
    [InlineData(1024, 1)]
    [InlineData(2048, 2)]
    [InlineData(65536, 64)]
    public void ARangeHasABlockForEveryThousandAndTwentyFourEntries(int padded, int blocks)
    {
        Assert.Equal(blocks, ParticleSorting.Blocks(padded));
    }

    [Fact]
    public void ARangeThatFitsABlockIsSortedByOneDispatch()
    {
        var dispatches = ParticleSorting.Dispatches(1024).ToList();
        Assert.Equal([(ParticleSorting.Kind.Local, 0, 0)], dispatches);
    }

    [Fact]
    public void TheStagesAfterTheBlockAreSteppedThroughTheGlobalBufferThenMergedInTheBlocks()
    {
        var dispatches = ParticleSorting.Dispatches(4096).ToList();
        (ParticleSorting.Kind, int, int)[] expected =
        [
            (ParticleSorting.Kind.Local, 0, 0),
            (ParticleSorting.Kind.Step, 2048, 1024), (ParticleSorting.Kind.Merge, 2048, 0),
            (ParticleSorting.Kind.Step, 4096, 2048), (ParticleSorting.Kind.Step, 4096, 1024), (ParticleSorting.Kind.Merge, 4096, 0),
        ];
        Assert.Equal(expected, dispatches);

        // The largest range, 65536: the blocks, then stages 2048 to 65536 with one more step each.
        var largest = ParticleSorting.Dispatches(65536).ToList();
        Assert.Equal(1 + (1 + 2 + 3 + 4 + 5 + 6) + 6, largest.Count);
        Assert.Equal(ParticleSorting.Kind.Merge, largest[^1].Kind);
        Assert.Equal(65536, largest[^1].K);
    }

    [Fact]
    public void TheNoiseCellsOfAnAnchorRepeatEveryPeriodAndStayInIt()
    {
        // At a frequency of half a cell a metre, 512 metres are a period of 256 cells.
        Vector3 home = ParticleRenderer.NoiseCells(new Double3(3.0, -1.0, 100.0), 0.5f);
        Vector3 period = ParticleRenderer.NoiseCells(new Double3(3.0 + 512.0, -1.0 - 1024.0, 100.0 + 5120.0), 0.5f);
        Assert.Equal(home.X, period.X, 1e-3f);
        Assert.Equal(home.Y, period.Y, 1e-3f);
        Assert.Equal(home.Z, period.Z, 1e-3f);
        Assert.InRange(home.Y, 0f, 256f);
        Assert.Equal(255.5f, home.Y, 1e-4f);   // -0.5 cells wrapped into [0, 256)

        // Far from the origin the cell is still found exactly (a float could not hold a million metres to a millimetre).
        Vector3 far = ParticleRenderer.NoiseCells(new Double3(1_000_000.001, 0, 0), 1f);
        Assert.Equal(64f + 0.001f, far.X, 1e-3f);   // 1 000 000 = 3906 periods of 256 and 64 over
    }
}
