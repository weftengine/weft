using System;
using System.Linq;
using Xunit;

namespace Weft.Rendering.Tests;

/// <summary>The numbers of texture streaming, with no GPU: the tail, the level a camera can use, the target that does not flip, and what the budget keeps.</summary>
public class TextureStreamPolicyTests
{
    private static readonly float s_fov = 60f * MathF.PI / 180f;

    [Theory]
    [InlineData(4096, 4096, 13, 0, 5)]  // 128 px is level 5
    [InlineData(512, 512, 10, 0, 2)]    // 128 px is level 2
    [InlineData(256, 128, 9, 0, 1)]     // level 1 is 128x64
    [InlineData(128, 128, 8, 0, 0)]     // everything is at most 128 px: nothing above the tail
    [InlineData(64, 64, 7, 0, 0)]
    [InlineData(2048, 2048, 3, 0, 0)]   // a texture with fewer than four levels is all tail
    public void TheTailIsTheLevelsUpTo128TexelsAndNeverFewerThanTheLastFour(int width, int height, int levels, int cap, int expected)
    {
        int tail = TextureStreamPolicy.TailTop(width, height, levels, cap);

        Assert.Equal(expected, tail);

        // Whatever the size: the first level whose larger side is at most 128 texels, unless that leaves fewer than four levels.
        int first = Enumerable.Range(0, levels).FirstOrDefault(l => Math.Max(Math.Max(1, width >> l), Math.Max(1, height >> l)) <= 128, levels);
        Assert.Equal(Math.Min(first, Math.Max(0, levels - 4)), tail);
    }

    [Fact]
    public void ATailThatStartsBelowTheQualityCapLeavesNothingToStream()
    {
        // 512 px with the top two levels skipped (low quality) starts at 128 px: the tail is the whole texture.
        Assert.Equal(2, TextureStreamPolicy.TailTop(512, 512, 10, cap: 2));
        Assert.Equal(3, TextureStreamPolicy.TailTop(512, 512, 10, cap: 3));
    }

    [Fact]
    public void ASurfaceThatShowsOneTexelPerPixelWantsTheLevelAFinerThanTheEstimate()
    {
        // 1000 px high view, 60 degrees: a unit at distance d covers 1000 / (2 d tan 30) pixels. At d = 1.732 that is 500 px.
        float distance = 1f / MathF.Tan(s_fov * 0.5f);

        Assert.Equal(0, TextureStreamPolicy.WantedTop(500f, distance, 1000f, s_fov, cap: 0, tail: 6));   // exactly one texel per pixel: level 0
        Assert.Equal(0, TextureStreamPolicy.WantedTop(1000f, distance, 1000f, s_fov, cap: 0, tail: 6));  // 2 texels per pixel: level 1, a bias of one finer: 0
        Assert.Equal(1, TextureStreamPolicy.WantedTop(2200f, distance, 1000f, s_fov, cap: 0, tail: 6));  // 4.4 per pixel: level 2, bias: 1
        Assert.Equal(3, TextureStreamPolicy.WantedTop(9000f, distance, 1000f, s_fov, cap: 0, tail: 6));
        Assert.Equal(2, TextureStreamPolicy.WantedTop(9000f, distance, 1000f, s_fov, cap: 0, tail: 6, detailBias: 2f));
    }

    [Fact]
    public void FartherSurfacesWantCoarserLevelsAndTheAnswerStaysBetweenTheCapAndTheTail()
    {
        int previous = -1;
        foreach (float distance in new[] { 1f, 2f, 4f, 8f, 16f, 32f, 64f })
        {
            int top = TextureStreamPolicy.WantedTop(4096f, distance, 1080f, s_fov, cap: 0, tail: 5);
            Assert.InRange(top, 0, 5);
            Assert.True(top >= previous);
            previous = top;
        }

        Assert.Equal(5, previous);
        Assert.Equal(2, TextureStreamPolicy.WantedTop(1f, 0.1f, 1080f, s_fov, cap: 2, tail: 5));      // never finer than the cap
        Assert.Equal(4, TextureStreamPolicy.WantedTop(0f, 1f, 1080f, s_fov, cap: 0, tail: 4));      // a surface that shows no more than a point: the tail
        Assert.Equal(0, TextureStreamPolicy.WantedTop(100f, 0f, 1080f, s_fov, cap: 0, tail: 5));    // at the camera: no division by zero
    }

    [Fact]
    public void AFinerLevelIsTakenAtOnceAndACoarserOneOnlyAfterTheDelayAndTwoLevelsOff()
    {
        int target = 4;
        long needed = 0;

        TextureStreamPolicy.Settle(ref target, ref needed, requested: 1, tick: 10, dropDelayFrames: 30);
        Assert.Equal((1, 10L), (target, needed));

        // One level coarser is the margin: it never drops the target.
        TextureStreamPolicy.Settle(ref target, ref needed, requested: 2, tick: 100, dropDelayFrames: 30);
        Assert.Equal(1, target);

        // Two coarser, but not for long enough.
        TextureStreamPolicy.Settle(ref target, ref needed, requested: 3, tick: 20, dropDelayFrames: 30);
        Assert.Equal(1, target);

        // Long enough: the target lands one level finer than what is asked.
        TextureStreamPolicy.Settle(ref target, ref needed, requested: 3, tick: 40, dropDelayFrames: 30);
        Assert.Equal(2, target);

        // A request that is wanted again restarts the delay.
        TextureStreamPolicy.Settle(ref target, ref needed, requested: 2, tick: 41, dropDelayFrames: 30);
        Assert.Equal((2, 41L), (target, needed));
        TextureStreamPolicy.Settle(ref target, ref needed, requested: 5, tick: 60, dropDelayFrames: 30);
        Assert.Equal(2, target);
        TextureStreamPolicy.Settle(ref target, ref needed, requested: 5, tick: 71, dropDelayFrames: 30);
        Assert.Equal(4, target);
    }

    // A texture with `levels` levels whose level l takes 4^(levels - 1 - l) bytes per unit: its top level is the biggest.
    private static TextureStreamPolicy.BudgetEntry Texture(int levels, int resident, int target, int tail, long lastNeeded = 0, int cap = 0, ulong unit = 1)
    {
        ulong[] sizes = [.. Enumerable.Range(0, levels).Select(l => unit << (2 * (levels - 1 - l)))];
        return new TextureStreamPolicy.BudgetEntry { SuffixBytes = TextureStreamPolicy.SuffixSums(sizes), Resident = resident, Target = target, Tail = tail, Cap = cap, LastNeeded = lastNeeded };
    }

    [Fact]
    public void WhenEverythingFitsATextureKeepsTheFinerOfWhatItHasAndWhatIsWanted()
    {
        TextureStreamPolicy.BudgetEntry[] entries =
        [
            Texture(6, resident: 4, target: 1, tail: 4),   // wants more than it has
            Texture(6, resident: 0, target: 3, tail: 4),   // has more than it wants
        ];

        TextureStreamPolicy.BudgetResult result = TextureStreamPolicy.Plan(entries, ulong.MaxValue);

        Assert.Equal(1, entries[0].Planned);
        Assert.Equal(0, entries[1].Planned);
        Assert.False(result.OverBudget);
        Assert.Equal(entries[0].SuffixBytes[1] + entries[1].SuffixBytes[0], result.Bytes);
    }

    [Fact]
    public void DetailBeyondWhatIsWantedGoesFirstTheTextureWithTheMostOfItAndThenTheOneNeededLongerAgo()
    {
        // Three textures that have their top level; they want levels 2, 4 and 4. Fitting means dropping detail beyond the wish before anything else.
        TextureStreamPolicy.BudgetEntry[] entries =
        [
            Texture(6, resident: 0, target: 2, tail: 5, lastNeeded: 50),
            Texture(6, resident: 0, target: 4, tail: 5, lastNeeded: 40),
            Texture(6, resident: 0, target: 4, tail: 5, lastNeeded: 10),
        ];
        ulong full = entries[0].SuffixBytes[0] * 3;

        // One byte less than everything resident: one level has to go, from the texture with the most excess, of those the one needed longest ago.
        TextureStreamPolicy.BudgetResult result = TextureStreamPolicy.Plan(entries, full - 1);

        Assert.False(result.OverBudget);
        Assert.Equal([0, 0, 1], entries.Select(e => e.Planned).ToArray());
        Assert.True(result.Bytes <= full - 1);
    }

    [Fact]
    public void ADetailThatIsWantedIsKeptWhileAnythingBeyondTheWishCanGo()
    {
        TextureStreamPolicy.BudgetEntry[] entries =
        [
            Texture(6, resident: 0, target: 0, tail: 5),    // wants all it has
            Texture(6, resident: 0, target: 5, tail: 5),    // wants only its tail
        ];
        ulong wanted = entries[0].SuffixBytes[0] + entries[1].SuffixBytes[5];

        TextureStreamPolicy.BudgetResult result = TextureStreamPolicy.Plan(entries, wanted);

        Assert.Equal([0, 5], entries.Select(e => e.Planned).ToArray());
        Assert.Equal(wanted, result.Bytes);
        Assert.False(result.OverBudget);
    }

    [Fact]
    public void WhenWhatIsWantedDoesNotFitEitherTheBiggestTopLevelGoesFirstAndNoTextureGoesBelowItsTail()
    {
        TextureStreamPolicy.BudgetEntry[] entries =
        [
            Texture(6, resident: 0, target: 0, tail: 4, unit: 4),   // the big one
            Texture(6, resident: 0, target: 0, tail: 4, unit: 1),
        ];
        ulong tails = entries[0].SuffixBytes[4] + entries[1].SuffixBytes[4];

        // Room for the small one in full and the big one with its top level gone.
        ulong budget = entries[1].SuffixBytes[0] + entries[0].SuffixBytes[1];
        TextureStreamPolicy.BudgetResult fits = TextureStreamPolicy.Plan(entries, budget);
        Assert.Equal([1, 0], entries.Select(e => e.Planned).ToArray());
        Assert.False(fits.OverBudget);

        // Only the tails fit.
        TextureStreamPolicy.BudgetResult tailsOnly = TextureStreamPolicy.Plan(entries, tails);
        Assert.Equal([4, 4], entries.Select(e => e.Planned).ToArray());
        Assert.False(tailsOnly.OverBudget);

        // Not even the tails: they stay, and the plan says it is over.
        TextureStreamPolicy.BudgetResult over = TextureStreamPolicy.Plan(entries, 1);
        Assert.Equal([4, 4], entries.Select(e => e.Planned).ToArray());
        Assert.True(over.OverBudget);
        Assert.Equal(tails, over.Bytes);
    }

    [Fact]
    public void ATextureThatIsNotWantedAtAllLosesItsDetailBeforeOneThatIs()
    {
        // Two equal textures with all their levels; one is wanted in full, the other asked for nothing but its tail (a model that was not placed lately).
        TextureStreamPolicy.BudgetEntry[] entries =
        [
            Texture(6, resident: 0, target: 0, tail: 4, lastNeeded: 100),
            Texture(6, resident: 0, target: 4, tail: 4, lastNeeded: 1),
        ];

        TextureStreamPolicy.Plan(entries, entries[0].SuffixBytes[0] + entries[1].SuffixBytes[4]);

        Assert.Equal([0, 4], entries.Select(e => e.Planned).ToArray());
    }

    [Fact]
    public void TheQualityCapIsTheFinestLevelThePlanGives()
    {
        TextureStreamPolicy.BudgetEntry[] entries = [Texture(6, resident: 2, target: 0, tail: 4, cap: 2)];

        TextureStreamPolicy.Plan(entries, ulong.MaxValue);

        Assert.Equal(2, entries[0].Planned);
    }
}
