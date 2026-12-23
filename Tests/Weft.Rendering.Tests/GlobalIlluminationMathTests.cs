using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.RegularExpressions;
using Weft.Core.Numerics;
using Xunit;

namespace Weft.Rendering.Tests;

/// <summary>The arithmetic of the light probe volumes that needs no GPU (Docs/engine/graphics/gi.md): the defaults, the probe counts and their limits, which volumes are active, how the budget is shared, the atlases' sizes.</summary>
public class GlobalIlluminationMathTests
{
    [Fact]
    public void ALargeChangeIsRelativeToTheStoredValueAboveOne()
    {
        static Vector3 Stored(float radiance) => new(MathF.Pow(radiance, 1f / GiMath.IrradianceGamma));

        // Dim light (stored values under 1): a step of the threshold, as before.
        Assert.False(GiMath.IsLargeChange(new Vector3(0.5f), new Vector3(0.7f)));
        Assert.True(GiMath.IsLargeChange(new Vector3(0.5f), new Vector3(0.8f)));

        // Daylight: a third more or less light is noise, three times as much (or a quarter) is a light switched on, at any brightness.
        foreach (float radiance in new[] { 10f, 1_000f, 100_000f })
        {
            Assert.False(GiMath.IsLargeChange(Stored(radiance), Stored(radiance * 1.33f)), $"{radiance} -> a third more");
            Assert.False(GiMath.IsLargeChange(Stored(radiance), Stored(radiance * 0.75f)), $"{radiance} -> a quarter less");
            Assert.True(GiMath.IsLargeChange(Stored(radiance), Stored(radiance * 3.2f)), $"{radiance} -> three times");
            Assert.True(GiMath.IsLargeChange(Stored(radiance), Stored(radiance * 0.2f)), $"{radiance} -> a fifth");
        }

        // From darkness any real light is large.
        Assert.True(GiMath.IsLargeChange(Vector3.Zero, Stored(1f)));
    }

    [Fact]
    public void TheOldValueIsDroppedOnlyAfterLargeChangesTheSameWayFrameAfterFrame()
    {
        Vector3 dim = new(2f), bright = new(4f), slightly = new(2.1f);

        // A light switched on: large and brighter three frames in a row (the blend keeps most of the old value, so the stored value is still dim).
        int streak = GiMath.Streak(0, dim, bright, out bool drop);
        Assert.Equal((1, false), (streak, drop));
        streak = GiMath.Streak(streak, dim, bright, out drop);
        Assert.Equal((2, false), (streak, drop));
        streak = GiMath.Streak(streak, dim, bright, out drop);
        Assert.Equal((0, true), (streak, drop));

        // Switched off: the same, counted the other way.
        streak = GiMath.Streak(0, bright, dim * 0.5f, out drop);
        streak = GiMath.Streak(streak, bright, dim * 0.5f, out drop);
        Assert.Equal((-2, false), (streak, drop));
        Assert.Equal((0, true), (GiMath.Streak(streak, bright, dim * 0.5f, out drop), drop));

        // Noise: large changes that go one way and then the other never drop the old value, however long it lasts; a small change starts the count again.
        streak = 0;
        for (int frame = 0; frame < 100; frame++)
        {
            streak = GiMath.Streak(streak, bright, frame % 3 == 2 ? new Vector3(1f) : new Vector3(8f), out drop);
            Assert.False(drop, $"frame {frame}");
        }

        streak = GiMath.Streak(GiMath.Streak(0, dim, bright, out _), dim, bright, out _);
        Assert.Equal((0, false), (GiMath.Streak(streak, dim, slightly, out drop), drop));
        Assert.Equal(3, GiMath.ChangeFrames);
    }

    [Fact]
    public void AVolumeThatLeavesEverythingAtZeroGetsTheDefaults()
    {
        GiGrid grid = GiMath.Resolve(default(GiVolume));
        Assert.Equal(new Vector3(10f, 5f, 10f), grid.Size);
        Assert.Equal(1.5f, grid.Spacing);
        Assert.False(grid.Grown);
        // ceil(10 / 1.5) + 1 = 8, ceil(5 / 1.5) + 1 = 5
        Assert.Equal((8, 5, 8), (grid.CountX, grid.CountY, grid.CountZ));
        Assert.Equal(128, GiMath.Rays(default));
        Assert.Equal(0.97f, GiMath.Hysteresis(default));
        Assert.Equal(0.25f, GiMath.Bias(0f));

        GiVolume asked = new() { Size = new Vector3(4f, 0f, 6f), ProbeSpacing = 2f, RaysPerProbe = 1000, Hysteresis = 5f, NormalBias = float.NaN };
        Assert.Equal(new Vector3(4f, 5f, 6f), GiMath.Size(asked));   // a side of 0 is that axis's default
        Assert.Equal(256, GiMath.Rays(asked));
        Assert.Equal(0.999f, GiMath.Hysteresis(asked));
        Assert.Equal(0.25f, GiMath.Bias(asked.NormalBias));
        Assert.Equal(32, GiMath.Rays(new GiVolume { RaysPerProbe = 1 }));
    }

    [Theory]
    [InlineData(10f, 1f, 11)]
    [InlineData(10f, 3f, 5)]       // ceil(3.33) + 1
    [InlineData(0.1f, 1f, 2)]      // at least two, so that every cell has probes around it
    [InlineData(6f, 1.5f, 5)]      // an exact fit does not get a probe more than its edges
    public void AnAxisHasOneProbeMoreThanItHasSpacings(float size, float spacing, int expected)
    {
        GiGrid grid = GiMath.Resolve(new Vector3(size, 1f, 1f), spacing);
        Assert.Equal(expected, grid.CountX);
        Assert.Equal(grid.CountX == expected ? spacing : -1f, grid.Spacing);
    }

    [Fact]
    public void AVolumeOverTheLimitsGetsALargerSpacingAndSaysSo()
    {
        // 200 m at 1 m would be 201 probes along an axis.
        GiGrid wide = GiMath.Resolve(new Vector3(200f, 4f, 10f), 1f);
        Assert.True(wide.Grown);
        Assert.True(wide.Spacing > 1f);
        Assert.True(wide.CountX <= GiMath.MaxProbesPerAxis);
        Assert.True(wide.Spacing < 3.3f, $"only as much as it takes: {wide.Spacing}");

        // 60 by 60 by 60 probes are inside the per-axis limit and over the total.
        GiGrid dense = GiMath.Resolve(new Vector3(59f, 59f, 59f), 1f);
        Assert.True(dense.Grown);
        Assert.True(dense.Probes <= GiMath.MaxProbes);
        Assert.True(dense.Probes > GiMath.MaxProbes / 2, $"and not much more: {dense.Probes}");

        // A volume inside the limits keeps what was asked.
        GiGrid fine = GiMath.Resolve(new Vector3(30f, 14f, 14f), 1.5f);
        Assert.False(fine.Grown);
        Assert.Equal(1.5f, fine.Spacing);
        Assert.Equal(21 * 11 * 11, fine.Probes);
    }

    [Fact]
    public void TheAtlasIsNearlySquareSoNoSideIsLongerThanADeviceAllows()
    {
        (uint across, uint width, uint height) = GiMath.Atlas(GiMath.MaxProbes, GiMath.IrradianceInterior);
        Assert.Equal(182u, across);
        Assert.Equal(1820u, width);
        Assert.True(height <= 1830u);
        Assert.True(across * (height / GiMath.IrradianceTile) >= GiMath.MaxProbes);

        (uint a1, uint w1, uint h1) = GiMath.Atlas(1, GiMath.DistanceInterior);
        Assert.Equal((1u, 18u, 18u), (a1, w1, h1));

        // 2541 probes: an RGBA16F irradiance atlas of 8 + 2 texels a side and an RG16F distance one of 16 + 2.
        Assert.Equal((51L * 10 * 50 * 10 * 8) + (51L * 18 * 50 * 18 * 4), GiMath.AtlasBytes(2541));
    }

    private static GiVolumeSource Source(ulong key, double x, int priority = 0, bool disabled = false, Vector3? size = null) =>
        new(key, new Double3(x, 0, 0), new GiVolume { Size = size ?? new Vector3(2f, 2f, 2f), Priority = priority, Disabled = disabled });

    [Fact]
    public void AtMostFourVolumesAreActiveTheNearestOnesAndTheDisabledAreNever()
    {
        // Six volumes along x, a box of 2 m each, the camera at the origin: the nearest are 0, 1, 2, 3; the one at 4 is disabled.
        GiVolumeSource[] sources = [Source(1, 40), Source(2, 10), Source(3, 0), Source(4, 20, disabled: true), Source(5, 5), Source(6, 30), Source(7, 15)];
        var result = new List<int>();
        GiMath.SelectActive(sources, Double3.Zero, result);
        Assert.Equal(4, result.Count);
        Assert.Equal([1, 2, 4, 6], result.OrderBy(i => i));   // the ones at x = 10, 0, 5 and 15

        GiMath.SelectActive(sources[..3], Double3.Zero, result);
        Assert.Equal([0, 1, 2], result.OrderBy(i => i));

        // The distance is to the box, not to its center: a big volume the camera is inside is as near as it gets.
        GiVolumeSource[] boxes = [Source(1, 30), Source(2, 31), Source(3, 32), Source(4, 33), Source(5, 100, size: new Vector3(500f, 2f, 2f))];
        GiMath.SelectActive(boxes, Double3.Zero, result);
        Assert.Contains(4, result);
        Assert.DoesNotContain(3, result);
    }

    [Fact]
    public void TheVolumesAreLayeredLowestPriorityFirstAndATieGoesToTheOneFoundFirst()
    {
        GiVolumeSource[] sources = [Source(1, 0, priority: 5), Source(2, 1, priority: -1), Source(3, 2, priority: 5), Source(4, 3, priority: 0)];
        var result = new List<int>();
        GiMath.SelectActive(sources, Double3.Zero, result);
        Assert.Equal([1, 3, 0, 2], result);

        // With more than four of one distance the higher priority stays and the one found last goes.
        GiVolumeSource[] tied = [Source(1, 0), Source(2, 0), Source(3, 0, priority: 2), Source(4, 0), Source(5, 0), Source(6, 0, priority: 1)];
        GiMath.SelectActive(tied, Double3.Zero, result);
        Assert.Equal([0, 1, 5, 2], result);
    }

    [Theory]
    [InlineData(75, 20, 4)]
    [InlineData(75, 75, 1)]
    [InlineData(75, 1000, 1)]
    [InlineData(2541, 4096, 1)]
    [InlineData(2541, 256, 10)]
    [InlineData(32768, 4096, 8)]
    [InlineData(7, 3, 3)]
    public void EveryProbeIsUpdatedOnceInTheNumberOfFramesTheBudgetNeedsAndNeverMoreThanTheBudgetAFrame(int probes, int budget, int frames)
    {
        int[] cursors = [0];
        int[] first = [0];
        int[] count = [0];
        bool[] swept = [false];
        var updated = new int[probes];
        for (int frame = 0; frame < frames; frame++)
        {
            GiMath.PlanUpdates([probes], budget, cursors, first, count, swept);
            Assert.True(count[0] <= Math.Min(budget, GiMath.MaxProbesPerFrame), $"frame {frame} updates {count[0]}");
            for (int p = first[0]; p < first[0] + count[0]; p++)
            {
                updated[p]++;
            }

            Assert.Equal(frame == frames - 1, swept[0]);
        }

        Assert.All(updated, n => Assert.Equal(1, n));
        Assert.Equal(0, cursors[0]);   // the next sweep starts again
    }

    [Fact]
    public void SeveralVolumesShareTheBudgetByTheSameNumberOfFrames()
    {
        // 60 + 30 probes, a budget of 40: three frames, each volume in thirds.
        int[] cursors = [0, 0];
        int[] first = [0, 0];
        int[] count = [0, 0];
        bool[] swept = [false, false];
        var seen = new[] { new int[60], new int[30] };
        for (int frame = 0; frame < 3; frame++)
        {
            GiMath.PlanUpdates([60, 30], 40, cursors, first, count, swept);
            Assert.True(count[0] + count[1] <= 40);
            for (int v = 0; v < 2; v++)
            {
                for (int p = first[v]; p < first[v] + count[v]; p++)
                {
                    seen[v][p]++;
                }
            }
        }

        Assert.All(seen[0], n => Assert.Equal(1, n));
        Assert.All(seen[1], n => Assert.Equal(1, n));
        Assert.All(swept, Assert.True);
    }

    [Fact]
    public void ADistanceToABoxIsZeroInsideItAndTheDistanceToItsNearestPointOutside()
    {
        var center = new Double3(10, 0, 0);
        var half = new Vector3(2f, 2f, 2f);
        Assert.Equal(0.0, GiMath.DistanceToBox(new Double3(11, 1, -1), center, half));
        Assert.Equal(3.0, GiMath.DistanceToBox(new Double3(15, 0, 0), center, half), 6);
        Assert.Equal(Math.Sqrt(13.0), GiMath.DistanceToBox(new Double3(15, 4, 0), center, half), 6);   // 3 along x, 2 along y: to the edge, not the face
    }

    [Fact]
    public void TheRelocationConstantsInTheShaderAreTheTwinsValues()
    {
        string source = File.ReadAllText(Path.Combine(ShaderFiles.Directory(), "gi.slang"));
        float Literal(string name) => float.Parse(Regex.Match(source, @"static const (?:float|uint) " + name + @" = (-?[0-9.]+);").Groups[1].Value, CultureInfo.InvariantCulture);

        Assert.Equal(GiMath.MaxOffsetSpacings, Literal("GI_MAX_OFFSET"));
        Assert.Equal(GiMath.MinFrontSpacings, Literal("GI_MIN_FRONT"));
        Assert.Equal(GiMath.BackfaceFraction, Literal("GI_BACKFACE_FRACTION"));
        Assert.Equal(GiMath.FarSpacings, Literal("GI_FAR"));
        Assert.Equal(GiMath.RecheckUpdates, Literal("GI_RECHECK_UPDATES"));
        Assert.Equal(GiMath.RecheckRays, Literal("GI_RECHECK_RAYS"));
    }
}
