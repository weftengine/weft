using System;
using Xunit;

namespace Weft.Rendering.Tests;

/// <summary>The photographic maths of the exposure on the CPU (no GPU): EV100, the exposure factor, the luminance histogram's bins and average, and the adaptation.</summary>
public class ExposureMathTests
{
    [Fact]
    public void Ev100FollowsTheCameraEquationAndTheSunny16Rule()
    {
        // f/16 at 1/100 s and ISO 100 is the "sunny 16" day: EV100 = log2(256 * 100) = 14.64. Each stop of aperture, shutter or sensitivity is one EV.
        Assert.Equal(14.64f, ExposureMath.Ev100(16f, 0.01f, 100f), 0.01f);
        Assert.Equal(ExposureMath.Ev100(16f, 0.01f, 100f) - 1f, ExposureMath.Ev100(11.3137f, 0.01f, 100f), 0.001f);   // one stop wider
        Assert.Equal(ExposureMath.Ev100(16f, 0.01f, 100f) - 1f, ExposureMath.Ev100(16f, 0.02f, 100f), 1e-4f);        // twice as long
        Assert.Equal(ExposureMath.Ev100(16f, 0.01f, 100f) - 1f, ExposureMath.Ev100(16f, 0.01f, 200f), 1e-4f);        // twice as sensitive
        Assert.Equal(0f, ExposureMath.Ev100(1f, 1f, 100f), 1e-6f);                                                  // f/1 for a second is EV 0
    }

    [Fact]
    public void TheScaleIsOneOverTheSaturationLuminanceAndHalvesPerStop()
    {
        // At EV100 0 a luminance of 1.2 cd/m2 saturates the sensor, so it scales to exactly 1.
        Assert.Equal(1f / 1.2f, ExposureMath.Scale(0f), 1e-6f);
        Assert.Equal(1f, ExposureMath.Scale(0f) * 1.2f, 1e-6f);
        Assert.Equal(ExposureMath.Scale(10f) / 2f, ExposureMath.Scale(11f), 1e-9f);

        // A sunlit white surface: 100 000 lux * 0.8 / pi = 25 000 cd/m2, exposed at the sunny 16 EV100 of 14.64 (saturation at 1.2 * 2^14.64 = 30 000), is just under 1.
        float exposed = 100_000f * 0.8f / MathF.PI * ExposureMath.Scale(ExposureMath.Ev100(16f, 0.01f, 100f));
        Assert.InRange(exposed, 0.8f, 1f);
    }

    [Fact]
    public void AMidGrayLuminanceAndItsEv100AreEachOthersInverse()
    {
        // The meter's calibration: EV100 = log2(L * 100 / 12.5), so 0.125 cd/m2 is EV 0 and each doubling of the luminance is one more stop.
        Assert.Equal(0f, ExposureMath.Ev100FromLuminance(0.125f), 1e-6f);
        Assert.Equal(3f, ExposureMath.Ev100FromLuminance(1f), 1e-6f);
        foreach (float ev in new[] { -4f, 0f, 7f, 15f })
        {
            Assert.Equal(ev, ExposureMath.Ev100FromLuminance(ExposureMath.LuminanceFromEv100(ev)), 1e-4f);
        }
    }

    [Fact]
    public void ALuminanceFallsInTheBinOfItsLog2AndABinsCenterFallsInTheBin()
    {
        const float min = ExposureMath.DefaultMinLog2Luminance, max = ExposureMath.DefaultMaxLog2Luminance;

        Assert.Equal(0, ExposureMath.HistogramBin(0f, min, max));
        Assert.Equal(0, ExposureMath.HistogramBin(float.NaN, min, max));
        Assert.Equal(0, ExposureMath.HistogramBin(-5f, min, max));
        Assert.Equal(0, ExposureMath.HistogramBin(MathF.Pow(2f, min - 1f), min, max));       // below the range
        Assert.Equal(255, ExposureMath.HistogramBin(MathF.Pow(2f, max + 3f), min, max));     // above it
        Assert.Equal(0, ExposureMath.HistogramBin(float.PositiveInfinity, min, max));      // an overflowed pixel is not measured
        Assert.Equal(255, ExposureMath.HistogramBin(MathF.Pow(2f, max), min, max));        // at the top of the range: the last bin
        Assert.Equal(254, ExposureMath.HistogramBin(MathF.Pow(2f, max - 0.01f), min, max));
        Assert.Equal(1, ExposureMath.HistogramBin(MathF.Pow(2f, min + 0.01f), min, max));

        for (int bin = 1; bin < ExposureMath.HistogramBins - 1; bin++)
        {
            float center = ExposureMath.BinLog2Luminance(bin, min, max);
            Assert.Equal(bin, ExposureMath.HistogramBin(MathF.Pow(2f, center), min, max));
        }

        // The bins are even along the log axis: 28 stops over 254 bins.
        Assert.Equal(28f / 254f, ExposureMath.BinLog2Luminance(101, min, max) - ExposureMath.BinLog2Luminance(100, min, max), 1e-5f);
    }

    [Fact]
    public void TheAverageIsTheCenterOfTheBinForOneBinAndIgnoresBlackPixels()
    {
        const float min = ExposureMath.DefaultMinLog2Luminance, max = ExposureMath.DefaultMaxLog2Luminance;
        uint[] bins = new uint[ExposureMath.HistogramBins];
        bins[0] = 5000;      // black: not measured
        bins[120] = 77;

        Assert.Equal(ExposureMath.BinLog2Luminance(120, min, max), ExposureMath.AverageLog2Luminance(bins, min, max), 1e-5f);

        // An empty histogram falls back to the bottom of the range.
        Assert.Equal(min, ExposureMath.AverageLog2Luminance(new uint[ExposureMath.HistogramBins], min, max));
    }

    [Fact]
    public void ThePercentilesLeaveOutTheDarkestAndBrightestPixels()
    {
        const float min = ExposureMath.DefaultMinLog2Luminance, max = ExposureMath.DefaultMaxLog2Luminance;
        uint[] bins = new uint[ExposureMath.HistogramBins];
        bins[50] = 10;       // a dark corner: 10 percent
        bins[130] = 80;      // the scene
        bins[240] = 10;      // a lamp: 10 percent

        // All of it: the average is dragged to the middle of the range by the two ends (10 * 50 + 80 * 130 + 10 * 240 over 100, in bins).
        float all = ExposureMath.AverageLog2Luminance(bins, min, max, 0f, 1f);
        float expectedAll = ((10 * ExposureMath.BinLog2Luminance(50, min, max)) + (80 * ExposureMath.BinLog2Luminance(130, min, max)) + (10 * ExposureMath.BinLog2Luminance(240, min, max))) / 100f;
        Assert.Equal(expectedAll, all, 1e-4f);

        // Without the ends it is the scene's bin.
        Assert.Equal(ExposureMath.BinLog2Luminance(130, min, max), ExposureMath.AverageLog2Luminance(bins, min, max, 0.1f, 0.9f), 1e-4f);

        // A window that cuts into a bin takes only its part: 15 percent to 95 percent keeps 5 of the dark bin's 10, all 80 of the scene's and 5 of the lamp's 10.
        float partial = ExposureMath.AverageLog2Luminance(bins, min, max, 0.05f, 0.95f);
        float expectedPartial = ((5 * ExposureMath.BinLog2Luminance(50, min, max)) + (80 * ExposureMath.BinLog2Luminance(130, min, max)) + (5 * ExposureMath.BinLog2Luminance(240, min, max))) / 90f;
        Assert.Equal(expectedPartial, partial, 1e-4f);
    }

    [Fact]
    public void TheTargetIsClampedToTheAllowedRange()
    {
        Assert.Equal(ExposureMath.Ev100FromLuminance(100f), ExposureMath.TargetEv100(MathF.Log2(100f), -6f, 20f, 0.5f), 1e-4f);
        Assert.Equal(-6f, ExposureMath.TargetEv100(-10f, -6f, 20f, 0f));
        Assert.Equal(20f, ExposureMath.TargetEv100(18f, -6f, 20f, 0.5f));
        Assert.Equal(12f, ExposureMath.TargetEv100(18f, -6f, 12f, 0.5f));
    }

    [Fact]
    public void AdaptationIsExponentialIndependentOfTheFrameRateAndFasterToLightThanToDark()
    {
        // One second at a speed of 3 closes 1 - e^-3 = 95 percent of the gap upwards (a brighter scene), 63 percent downwards at a speed of 1.
        Assert.Equal(10f * (1f - MathF.Exp(-3f)), ExposureMath.Adapt(0f, 10f, 1f, 3f, 1f), 1e-4f);
        Assert.Equal(10f - (10f * (1f - MathF.Exp(-1f))), ExposureMath.Adapt(10f, 0f, 1f, 3f, 1f), 1e-4f);

        // Sixty steps of a sixtieth of a second reach what one second does.
        float stepped = 0f;
        for (int i = 0; i < 60; i++)
        {
            stepped = ExposureMath.Adapt(stepped, 10f, 1f / 60f, 3f, 1f);
        }

        Assert.Equal(ExposureMath.Adapt(0f, 10f, 1f, 3f, 1f), stepped, 1e-3f);
        Assert.Equal(7f, ExposureMath.Adapt(7f, 7f, 0.5f, 3f, 1f));
    }

    // ---- A dim scene should look dim ---------------------------------------------------------------------------------------------

    /// <summary>
    /// The histogram of a night seen from a street: 88 percent of the pixels are moonlit ground (0.3 lux on an albedo of 0.5 is 0.048 cd/m2), 8 percent the lit ground and walls around
    /// the lamps (2 cd/m2) and 4 percent the bulbs and their glare (500 cd/m2).
    /// </summary>
    private static uint[] NightWithLamps()
    {
        const float min = ExposureMath.DefaultMinLog2Luminance, max = ExposureMath.DefaultMaxLog2Luminance;
        uint[] bins = new uint[ExposureMath.HistogramBins];
        bins[ExposureMath.HistogramBin(0.048f, min, max)] += 8800;
        bins[ExposureMath.HistogramBin(2f, min, max)] += 800;
        bins[ExposureMath.HistogramBin(500f, min, max)] += 400;
        return bins;
    }

    /// <summary>The value the average of the scene is exposed as at the auto-exposure's target (what a gray of the scene's average luminance looks like to the tone mapper: 1 is the sensor's saturation).</summary>
    private static float ExposedAverage(float averageLog2, float darkSceneBias) =>
        MathF.Pow(2f, averageLog2) * ExposureMath.Scale(ExposureMath.TargetEv100(averageLog2, -6f, 20f, darkSceneBias));

    [Fact]
    public void AMeterExposesAnyAverageAsTheSameMidGrayWhichTurnsANightIntoADay()
    {
        // The reproduction: the meter alone (no bias, what the auto-exposure did) picks the EV100 that exposes the moonlit ground, the bulk of the pixels, as the mid-gray it exposes a lit street or noon with:
        // the exposed value is the same 0.104 (12.5 / 120) for 0.05 cd/m2 as for 5 000 cd/m2.
        const float min = ExposureMath.DefaultMinLog2Luminance, max = ExposureMath.DefaultMaxLog2Luminance;
        float night = ExposureMath.AverageLog2Luminance(NightWithLamps(), min, max);
        Assert.Equal(0.048f, MathF.Pow(2f, night), 0.048f * 0.1f);           // the lamps (12 percent) fall outside the window, the ground sets the exposure
        Assert.Equal(-1.3f, ExposureMath.TargetEv100(night, -6f, 20f, 0f), 0.15f);
        Assert.Equal(12.5f / 120f, ExposedAverage(night, 0f), 0.005f);
        Assert.Equal(ExposedAverage(night, 0f), ExposedAverage(MathF.Log2(5000f), 0f), 0.001f);
    }

    [Fact]
    public void ADarkSceneIsLeftDarkerThanAMidGrayAndALitSceneIsNot()
    {
        const float min = ExposureMath.DefaultMinLog2Luminance, max = ExposureMath.DefaultMaxLog2Luminance;
        float night = ExposureMath.AverageLog2Luminance(NightWithLamps(), min, max);
        float bias = ExposureMath.DefaultDarkSceneBias;
        float knee = MathF.Log2(ExposureMath.DarkSceneKnee);
        Assert.Equal(3.321928f, knee, 1e-5f);                                  // the literal of exposure.slang

        // The moonlit ground, 7.7 stops under the knee at 10 cd/m2, is darkened by half of that: 3.9 stops, so it is exposed as about 0.007 and not as a mid-gray of 0.104 (a very dark gray, not a gray).
        Assert.Equal(0.5f * MathF.Log2(10f / 0.048f), ExposureMath.DarkSceneStops(night, bias), 0.1f);
        Assert.InRange(ExposedAverage(night, bias), 0.005f, 0.01f);
        Assert.True(ExposedAverage(night, bias) < ExposedAverage(night, 0f) / 8f);

        // The lamps, now at 500 cd/m2 over the exposure of the ground, are far over the sensor's saturation: they glare, as lamps do.
        Assert.True(500f * ExposureMath.Scale(ExposureMath.TargetEv100(night, -6f, 20f, bias)) > 5f);

        // A hall lit by lamps (2.5 cd/m2 on average: the demo's night) is a stop under a mid-gray and a stop and a half under at 1 cd/m2.
        Assert.Equal(1f, ExposureMath.DarkSceneStops(MathF.Log2(2.5f), bias), 0.02f);
        Assert.Equal(1.66f, ExposureMath.DarkSceneStops(MathF.Log2(1f), bias), 0.01f);

        // From the knee up nothing changes: a lit room, an overcast day, daylight.
        foreach (float luminance in new[] { 10f, 40f, 400f, 25_000f })
        {
            Assert.Equal(0f, ExposureMath.DarkSceneStops(MathF.Log2(luminance), bias));
            Assert.Equal(ExposureMath.Ev100FromLuminance(luminance), ExposureMath.TargetEv100(MathF.Log2(luminance), -6f, 20f, bias), 1e-4f);
        }

        // It is continuous at the knee and grows with the darkness, and a bias of 0 (or less) is the plain meter.
        Assert.Equal(0.25f, ExposureMath.DarkSceneStops(knee - 0.5f, 0.5f), 1e-5f);
        Assert.Equal(1.5f, ExposureMath.DarkSceneStops(knee - 3f, 0.5f), 1e-5f);
        Assert.Equal(0f, ExposureMath.DarkSceneStops(-5f, 0f));
        Assert.Equal(0f, ExposureMath.DarkSceneStops(-5f, -1f));
    }
}
