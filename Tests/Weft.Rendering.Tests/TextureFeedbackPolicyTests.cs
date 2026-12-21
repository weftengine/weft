using System;
using System.Numerics;
using Xunit;

namespace Weft.Rendering.Tests;

/// <summary>
/// What the GPU's texture feedback and the CPU's estimate come to, with no GPU: the level a footprint is sampled at (the shader's formula), what a feedback value asks for, and the four properties of the demand policy:
/// an occluded or off-screen texture gives its detail up within the grace period, a visible one gets the detail it shows, a camera turn is prefetched, and the demand does not flip.
/// </summary>
public class TextureFeedbackPolicyTests
{
    private const int Cap = 0;
    private const int Tail = 6;
    private const int Grace = 30;
    private const int Prefetch = 60;
    private const int None = TextureStreamPolicy.None;

    private static int Demand(ref TextureStreamPolicy.FeedbackState state, long tick, int feedback = None, int estimate = None) =>
        TextureStreamPolicy.Demand(ref state, tick, feedback, estimate, Cap, Tail, Grace, Prefetch);

    // ---- The level a footprint is sampled at ---------------------------------------------------------------------------------

    [Theory]
    [InlineData(1f, 0f)]      // a texel a pixel: level 0
    [InlineData(2f, 1f)]
    [InlineData(8f, 3f)]
    [InlineData(0.5f, -1f)]   // magnified: below 0 (the shader writes level 0)
    public void AnIsotropicFootprintIsSampledAtTheLogOfItsWidthInTexels(float texelsPerPixel, float expected)
    {
        float size = 1024f;
        var dx = new Vector2(texelsPerPixel / size, 0f);
        var dy = new Vector2(0f, texelsPerPixel / size);

        Assert.Equal(expected, TextureStreamPolicy.FootprintLevel(dx, dy, 1024, 1024), 1e-4f);
    }

    [Fact]
    public void TheFootprintIsInTexelsOfTheFullSizeOfANonSquareTexture()
    {
        // The same step in u and v is four times as many texels along the wide side (2048 across, 512 down).
        Assert.Equal(0f, TextureStreamPolicy.FootprintLevel(new Vector2(1f / 2048f, 0f), new Vector2(0f, 1f / 512f), 2048, 512), 1e-4f);
        Assert.Equal(2f, TextureStreamPolicy.FootprintLevel(new Vector2(4f / 2048f, 0f), new Vector2(0f, 4f / 512f), 2048, 512), 1e-4f);
    }

    [Theory]
    [InlineData(1f, 1f, 0f)]       // square: no anisotropy
    [InlineData(2f, 1f, 0f)]       // 2:1 taken as two samples of a footprint one texel wide: level 0 instead of 1
    [InlineData(4f, 1f, 0f)]       // 4:1: four samples, a texel wide
    [InlineData(8f, 1f, 0f)]       // 8:1: the most the sampler does
    [InlineData(16f, 1f, 1f)]      // 16:1 is capped at 8 samples: each sees two texels, level 1
    [InlineData(64f, 1f, 3f)]      // the minor axis no longer matters: major 64 / 8 = 8 texels: level 3
    public void ASlantedSurfaceIsSampledAtTheLevelOfTheMinorAxisWithinTheAnisotropyLimit(float major, float minor, float expected)
    {
        float size = 1024f;
        var dx = new Vector2(major / size, 0f);
        var dy = new Vector2(0f, minor / size);

        Assert.Equal(expected, TextureStreamPolicy.FootprintLevel(dx, dy, 1024, 1024), 1e-4f);
        Assert.Equal(expected, TextureStreamPolicy.FootprintLevel(dy, dx, 1024, 1024), 1e-4f); // whichever of x and y is longer
    }

    [Fact]
    public void TheLevelDoesNotJumpWhenTheTwoAxesAreAlmostEqual()
    {
        // The two axes are the same to the last bit of a float or not: the level is that of the shorter axis either way (a rule that rounded the number of samples up would differ by a level).
        float size = 1024f;
        float equal = TextureStreamPolicy.FootprintLevel(new Vector2(4f / size, 0f), new Vector2(0f, 4f / size), 1024, 1024);
        float almost = TextureStreamPolicy.FootprintLevel(new Vector2(4.0001f / size, 0f), new Vector2(0f, 4f / size), 1024, 1024);

        Assert.Equal(2f, equal, 1e-4f);
        Assert.Equal(equal, almost, 1e-3f);
        Assert.Equal(MathF.Log2(2.5f), TextureStreamPolicy.FootprintLevel(new Vector2(5f / size, 0f), new Vector2(0f, 2.5f / size), 1024, 1024), 1e-4f);   // 2:1: the shorter axis
    }

    [Fact]
    public void AFootprintWithoutWidthAsksForNothingAndTheValueIsTheLevelRoundedDown()
    {
        float none = TextureStreamPolicy.FootprintLevel(Vector2.Zero, Vector2.Zero, 1024, 1024);

        Assert.True(float.IsNaN(none));
        Assert.Equal(TextureStreamPolicy.NoFeedback, TextureStreamPolicy.FeedbackValue(none));
        Assert.Equal(0u, TextureStreamPolicy.FeedbackValue(-3.2f));
        Assert.Equal(0u, TextureStreamPolicy.FeedbackValue(0.99f));
        Assert.Equal(3u, TextureStreamPolicy.FeedbackValue(3.99f));
        Assert.Equal(30u, TextureStreamPolicy.FeedbackValue(400f));
    }

    [Fact]
    public void AValueAsksForTheLevelOneFinerBetweenTheCapAndTheTail()
    {
        Assert.Equal(2, TextureStreamPolicy.WantedFromFeedback(3, cap: 0, tail: 6));
        Assert.Equal(0, TextureStreamPolicy.WantedFromFeedback(1, cap: 0, tail: 6));
        Assert.Equal(0, TextureStreamPolicy.WantedFromFeedback(0, cap: 0, tail: 6));        // there is no level finer than 0
        Assert.Equal(1, TextureStreamPolicy.WantedFromFeedback(0, cap: 1, tail: 6));        // nor than the cap
        Assert.Equal(6, TextureStreamPolicy.WantedFromFeedback(12, cap: 0, tail: 6));       // nor coarser than the tail
        Assert.Equal(None, TextureStreamPolicy.WantedFromFeedback(TextureStreamPolicy.NoFeedback, cap: 0, tail: 6));
    }

    // ---- The demand ----------------------------------------------------------------------------------------------------------

    // (a) A texture that is occluded or off screen gives its detail up within the grace period.
    [Fact]
    public void ATextureNothingSamplesAnyMoreAsksForNothingOnceTheGracePeriodIsOver()
    {
        var state = TextureStreamPolicy.FeedbackState.New;

        // Seen at level 2 for a long time (it asks for the level 1) (and in view of the estimate all the while: it has been a candidate since the first tick).
        for (long tick = 1; tick <= 100; tick++)
        {
            Assert.Equal(1, Demand(ref state, tick, feedback: 1, estimate: 0));
        }

        // Something moves in front of it: still in view of the estimate, never seen by the feedback again. Its word stands for the grace period...
        for (long tick = 101; tick <= 100 + Grace; tick++)
        {
            Assert.Equal(1, Demand(ref state, tick, estimate: 0));
        }

        // ...then nothing, although the estimate still has it in view: it came into view long ago, so no prefetch.
        Assert.Equal(None, Demand(ref state, 100 + Grace + 1, estimate: 0));
        Assert.Equal(None, Demand(ref state, 100 + Grace + 2, estimate: 0));

        // And one that is off screen altogether (not in view of the estimate either) asks for nothing as well.
        var offscreen = TextureStreamPolicy.FeedbackState.New;
        Assert.Equal(1, Demand(ref offscreen, 1, feedback: 1));
        Assert.Equal(1, Demand(ref offscreen, 1 + Grace));
        Assert.Equal(None, Demand(ref offscreen, 1 + Grace + 1));
    }

    [Fact]
    public void ATextureThatIsOnlyInViewByTheEstimateIsPrefetchedForAWhileAndThenAsksForNothing()
    {
        var state = TextureStreamPolicy.FeedbackState.New;

        // Never seen by the GPU, in view of the estimate from tick 10: two levels coarser than the estimate, for the prefetch period.
        for (long tick = 10; tick < 10 + Prefetch; tick++)
        {
            Assert.Equal(2, Demand(ref state, tick, estimate: 0));
        }

        for (long tick = 10 + Prefetch; tick < 10 + Prefetch + 300; tick++)
        {
            Assert.Equal(None, Demand(ref state, tick, estimate: 0));   // still in view of the estimate all the while, and never seen: a wall behind a wall
        }

        // Out of view: nothing either.
        Assert.Equal(None, Demand(ref state, 500));
    }

    [Fact]
    public void ThePrefetchIsCoarserThanTheEstimateByTheSlackAndStaysBetweenTheCapAndTheTail()
    {
        var state = TextureStreamPolicy.FeedbackState.New;
        Assert.Equal(3, TextureStreamPolicy.Demand(ref state, 1, None, estimateTop: 1, Cap, Tail, Grace, Prefetch, prefetchSlack: 2));
        Assert.Equal(Tail, TextureStreamPolicy.Demand(ref state, 2, None, estimateTop: 5, Cap, Tail, Grace, Prefetch, prefetchSlack: 2));
        Assert.Equal(1, TextureStreamPolicy.Demand(ref state, 3, None, estimateTop: 0, Cap, Tail, Grace, Prefetch, prefetchSlack: 1));
    }

    // (b) A visible texture gets the detail it shows.
    [Fact]
    public void ATextureTheGpuSeesGetsTheLevelItWasSeenAtWhateverTheEstimateThinks()
    {
        var state = TextureStreamPolicy.FeedbackState.New;
        int wanted = TextureStreamPolicy.WantedFromFeedback(4, Cap, Tail);   // seen at level 4

        Assert.Equal(3, Demand(ref state, 1, feedback: wanted, estimate: 0));  // not the estimate's 0 or its prefetch, and not the finest
        Assert.Equal(3, Demand(ref state, 2, estimate: 0));
        Assert.Equal(3, Demand(ref state, 3));
    }

    // (c) Turning the camera does not show a blurry flash for longer than the load takes.
    [Fact]
    public void ATextureThatComesIntoViewIsAskedForBeforeTheGpuHasSeenItAndEachRunInViewStartsThePrefetchAgain()
    {
        var state = TextureStreamPolicy.FeedbackState.New;

        // The first tick it is in the frustum's margin it is prefetched: no waiting for the feedback to see it.
        Assert.Equal(2, Demand(ref state, 100, estimate: 0));

        // Out of view for a while (a run of ticks without the estimate), and in again later: a new run, a new prefetch period, long after the first ran out.
        for (long tick = 101; tick < 400; tick++)
        {
            Assert.Equal(None, Demand(ref state, tick));
        }

        Assert.Equal(2, Demand(ref state, 400, estimate: 1 - 1));
        Assert.Equal(2, Demand(ref state, 401, estimate: 0));

        // Seen by the GPU in the meantime: the feedback takes over from the prefetch.
        Assert.Equal(0, Demand(ref state, 402, feedback: 0, estimate: 0));
        Assert.Equal(0, Demand(ref state, 403, estimate: 0));
    }

    // (d) The demand does not oscillate.
    [Fact]
    public void ASparseAndNoisyFeedbackDoesNotMakeTheTargetFlip()
    {
        var state = TextureStreamPolicy.FeedbackState.New;
        int target = Tail;
        long lastNeeded = 0;
        var targets = new System.Collections.Generic.List<int>();
        for (long tick = 1; tick <= 300; tick++)
        {
            // The pixels sampled change every frame: the level seen is 3 or 4, and some frames see nothing of the texture.
            int feedback = (tick % 5) == 0 ? None : (tick % 2) == 0 ? 2 : 3;
            int request = Demand(ref state, tick, feedback);
            Assert.NotEqual(None, request);
            TextureStreamPolicy.Settle(ref target, ref lastNeeded, request, tick, dropDelayFrames: 30);
            targets.Add(target);
        }

        Assert.Equal(2, targets[^1]);
        Assert.Equal(2, targets[10]);              // it reaches the finest level seen and stays
        Assert.All(targets.GetRange(10, targets.Count - 10), t => Assert.Equal(2, t));
    }

    [Fact]
    public void TwoRenderersThatSeeATextureAtDifferentLevelsOnAlternateTicksGiveTheFinerOne()
    {
        var state = TextureStreamPolicy.FeedbackState.New;
        for (long tick = 1; tick <= 200; tick++)
        {
            // One viewport sees it at level 5, the other at 2, a tick apart: never the coarser one alone.
            int request = Demand(ref state, tick, feedback: (tick % 2) == 0 ? 4 : 1);
            if (tick > 2)
            {
                Assert.Equal(1, request);
            }
        }

        // Both look away from it and one sees it coarsely later: the finer level was held for the grace period, then the coarse one replaces it.
        int coarse = Demand(ref state, 200 + Grace, feedback: 4);
        Assert.Equal(4, coarse);
    }
}
