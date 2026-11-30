using System;
using System.Collections.Generic;
using System.Linq;
using Weft.Core.Numerics;
using Xunit;

namespace Weft.Core.Tests;

/// <summary>The curve evaluator: every interpolation and wrap mode against values worked out by hand, the rules of the keys, and properties that hold for any curve.</summary>
public class CurveTests
{
    private static Curve Of(CurveWrap pre, CurveWrap post, params CurveKey[] keys) => new(keys, pre, post);

    private static Curve Of(params CurveKey[] keys) => new(keys);

    // ---- Interpolation ------------------------------------------------------------------------------------------------------------

    [Fact]
    public void LinearGoesInAStraightLineBetweenKeys()
    {
        Curve curve = Of(new CurveKey(0, 0), new CurveKey(2, 10));

        Assert.Equal(0, curve.Evaluate(0.0));
        Assert.Equal(2.5, curve.Evaluate(0.5));
        Assert.Equal(5, curve.Evaluate(1.0));
        Assert.Equal(7.5, curve.Evaluate(1.5));
        Assert.Equal(10, curve.Evaluate(2.0));
        Assert.Equal(5f, curve.Evaluate(1f));
    }

    [Fact]
    public void LinearFollowsEachSegmentOfAPolyline()
    {
        Curve curve = Of(new CurveKey(0, 0), new CurveKey(1, 4), new CurveKey(3, -4), new CurveKey(4, -4));

        Assert.Equal(2, curve.Evaluate(0.5));
        Assert.Equal(4, curve.Evaluate(1.0));
        Assert.Equal(0, curve.Evaluate(2.0)); // halfway down the 4 to -4 segment
        Assert.Equal(-2, curve.Evaluate(2.5));
        Assert.Equal(-4, curve.Evaluate(3.5));
    }

    [Fact]
    public void ConstantHoldsAKeysValueUntilTheNextKeyWhereItJumps()
    {
        Curve curve = Of(new CurveKey(0, 1, Interpolation: CurveInterpolation.Constant), new CurveKey(1, 5, Interpolation: CurveInterpolation.Constant), new CurveKey(2, 9));

        Assert.Equal(1, curve.Evaluate(0.0));
        Assert.Equal(1, curve.Evaluate(0.999));
        Assert.Equal(5, curve.Evaluate(1.0)); // right-continuous: at a key it is the key's own value
        Assert.Equal(5, curve.Evaluate(1.5));
        Assert.Equal(5, curve.Evaluate(1.9999));
        Assert.Equal(9, curve.Evaluate(2.0));
    }

    [Fact]
    public void TheModeOfASegmentIsTheModeOfItsFirstKey()
    {
        Curve curve = Of(new CurveKey(0, 0, Interpolation: CurveInterpolation.Constant), new CurveKey(1, 2), new CurveKey(2, 4, Interpolation: CurveInterpolation.Constant), new CurveKey(3, 8));

        Assert.Equal(0, curve.Evaluate(0.5)); // step
        Assert.Equal(3, curve.Evaluate(1.5)); // linear from 2 to 4
        Assert.Equal(4, curve.Evaluate(2.5)); // step again
    }

    [Fact]
    public void CubicWithFlatTangentsIsASmoothstep()
    {
        Curve curve = Of(new CurveKey(0, 0, Interpolation: CurveInterpolation.Cubic), new CurveKey(1, 1));

        Assert.Equal(0, curve.Evaluate(0.0));
        Assert.Equal(0.15625, curve.Evaluate(0.25)); // 3 s^2 - 2 s^3 at 1/4
        Assert.Equal(0.5, curve.Evaluate(0.5));
        Assert.Equal(0.84375, curve.Evaluate(0.75));
        Assert.Equal(1, curve.Evaluate(1.0));
    }

    [Fact]
    public void CubicTangentsAreSlopesPerUnitOfTime()
    {
        // From 0 at time 0 to 0 at time 1, leaving at slope 2 and arriving at slope -2: the parabola 2 s (1 - s).
        Curve curve = Of(new CurveKey(0, 0, OutTangent: 2, Interpolation: CurveInterpolation.Cubic), new CurveKey(1, 0, InTangent: -2));

        Assert.Equal(0.375, curve.Evaluate(0.25));
        Assert.Equal(0.5, curve.Evaluate(0.5));
        Assert.Equal(0.375, curve.Evaluate(0.75));
    }

    [Fact]
    public void CubicScalesTheTangentsByTheLengthOfTheSegment()
    {
        // The same parabola stretched over two units of time: the slopes are per unit of time, so the shape is the same and the peak is 1 (half of s=0.5 gives 2 * 2 * 0.25).
        Curve stretched = Of(new CurveKey(0, 0, OutTangent: 2, Interpolation: CurveInterpolation.Cubic), new CurveKey(2, 0, InTangent: -2));
        Assert.Equal(1, stretched.Evaluate(1.0));

        // A straight line has the line's slope as both tangents, whatever the length: value = time.
        Curve line = Of(new CurveKey(0, 0, OutTangent: 1, Interpolation: CurveInterpolation.Cubic), new CurveKey(2, 2, InTangent: 1));
        foreach (double t in new[] { 0.0, 0.5, 1.0, 1.25, 2.0 })
        {
            Assert.Equal(t, line.Evaluate(t), 12);
        }
    }

    [Fact]
    public void CubicCanOvershootTheKeys()
    {
        Curve curve = Of(new CurveKey(0, 0, OutTangent: 10, Interpolation: CurveInterpolation.Cubic), new CurveKey(1, 1));

        Assert.True(curve.Evaluate(0.2) > 1);
    }

    [Fact]
    public void ASingleKeyIsItsValueEverywhere()
    {
        Curve curve = Of(CurveWrap.Loop, CurveWrap.PingPong, new CurveKey(3, 7));

        foreach (double t in new[] { -1e30, -3.0, 0, 3, 100, 1e30, double.NaN, double.PositiveInfinity, double.NegativeInfinity })
        {
            Assert.Equal(7, curve.Evaluate(t));
        }

        Assert.Equal(2f, Curve.Constant(2).Evaluate(123f));
    }

    [Fact]
    public void LineIsTheLinearEasing()
    {
        Curve line = Curve.Line(0, 1);

        Assert.Equal(0.3, line.Evaluate(0.3), 12);
        Assert.Equal(0, line.Evaluate(-5.0));
        Assert.Equal(1, line.Evaluate(7.0));
    }

    // ---- Wrap modes ---------------------------------------------------------------------------------------------------------------

    private static Curve Ramp(CurveWrap pre, CurveWrap post) => Of(pre, post, new CurveKey(1, 0), new CurveKey(3, 4)); // slope 2 over [1, 3]

    [Fact]
    public void ClampHoldsTheEndValues()
    {
        Curve curve = Ramp(CurveWrap.Clamp, CurveWrap.Clamp);

        Assert.Equal(0, curve.Evaluate(-100.0));
        Assert.Equal(0, curve.Evaluate(0.999));
        Assert.Equal(4, curve.Evaluate(3.001));
        Assert.Equal(4, curve.Evaluate(1e9));
    }

    [Fact]
    public void LoopRepeatsTheSpan()
    {
        Curve curve = Ramp(CurveWrap.Loop, CurveWrap.Loop);

        Assert.Equal(1, curve.Evaluate(3.5)); // one cycle later is the same as 1.5
        Assert.Equal(0, curve.Evaluate(5.0)); // the start of the next cycle
        Assert.Equal(2.5, curve.Evaluate(6.25)); // two cycles later is 2.25, which is 2.5 on the ramp
        Assert.Equal(3.5, curve.Evaluate(6.75)); // 2.75 -> 3.5
        Assert.Equal(1, curve.Evaluate(-0.5)); // before the start the cycles run back: -0.5 + 2 = 1.5 -> 1
    }

    [Fact]
    public void LoopHasASeamWhereTheEndsDiffer()
    {
        Curve curve = Ramp(CurveWrap.Loop, CurveWrap.Loop);

        Assert.Equal(4, curve.Evaluate(3.0)); // the last key is itself
        Assert.Equal(0, curve.Evaluate(3.0 + 1e-12), 6); // and right after it the curve starts again
    }

    [Fact]
    public void PingPongGoesThereAndBackWithoutAJump()
    {
        Curve curve = Ramp(CurveWrap.PingPong, CurveWrap.PingPong);

        Assert.Equal(3, curve.Evaluate(3.5)); // 3.5 is 0.5 back from the end: 2.5 on the ramp
        Assert.Equal(1, curve.Evaluate(5.5)); // 5.5 -> 4.5 into the 4-long triangle -> forward 0.5 -> time 1.5
        Assert.Equal(0, curve.Evaluate(5.0)); // back at the start
        Assert.Equal(4, curve.Evaluate(7.0)); // and at the end again
        Assert.Equal(1, curve.Evaluate(0.5)); // before the start it mirrors: 1.5
        Assert.Equal(4, curve.Evaluate(-1.0)); // mirrored the other way round: 3
    }

    [Fact]
    public void ThePreAndPostWrapAreIndependent()
    {
        Curve curve = Ramp(CurveWrap.Clamp, CurveWrap.Loop);

        Assert.Equal(0, curve.Evaluate(-50.0));
        Assert.Equal(1, curve.Evaluate(3.5));
        Curve other = Ramp(CurveWrap.PingPong, CurveWrap.Clamp);
        Assert.Equal(1, other.Evaluate(0.5));
        Assert.Equal(4, other.Evaluate(50.0));
    }

    [Fact]
    public void TheWrapKeepsItsTimeInsideTheSpanForHugeAndNegativeTimes()
    {
        Curve loop = Ramp(CurveWrap.Loop, CurveWrap.Loop);
        Curve pingPong = Ramp(CurveWrap.PingPong, CurveWrap.PingPong);

        foreach (double t in new[] { 1e6, -1e6, 1e15, -1e15, 1e300, -1e300, double.MaxValue, double.MinValue, 1e38, -1e38 })
        {
            foreach (Curve curve in new[] { loop, pingPong })
            {
                double value = curve.Evaluate(t);
                Assert.True(value is >= 0 and <= 4, $"{t}: {value}");
            }
        }

        // A large time that is a whole number of cycles in exact arithmetic.
        Assert.Equal(0, loop.Evaluate(1_000_001.0));
        Assert.Equal(4, pingPong.Evaluate(1_000_003.0)); // 1 000 002 into a period of 4 is 2: the turn
    }

    [Fact]
    public void NaNIsTheStartAndInfinityIsTheEndItGoesTowards()
    {
        Curve curve = Ramp(CurveWrap.Loop, CurveWrap.Loop);

        Assert.Equal(0, curve.Evaluate(double.NaN));
        Assert.Equal(0, curve.Evaluate(float.NaN));
        Assert.Equal(4, curve.Evaluate(double.PositiveInfinity));
        Assert.Equal(0, curve.Evaluate(double.NegativeInfinity));
        Assert.Equal(4f, curve.Evaluate(float.PositiveInfinity));
    }

    // ---- The keys -----------------------------------------------------------------------------------------------------------------

    [Fact]
    public void TheKeysAreCheckedWhenTheCurveIsMade()
    {
        Assert.Throws<ArgumentException>(() => new Curve([]));
        Assert.Throws<ArgumentException>(() => Of(new CurveKey(1, 0), new CurveKey(1, 1))); // not strictly increasing
        Assert.Throws<ArgumentException>(() => Of(new CurveKey(2, 0), new CurveKey(1, 1)));
        Assert.Throws<ArgumentException>(() => Of(new CurveKey(float.NaN, 0)));
        Assert.Throws<ArgumentException>(() => Of(new CurveKey(0, float.PositiveInfinity)));
        Assert.Throws<ArgumentException>(() => Of(new CurveKey(0, 0, InTangent: float.NaN)));
        Assert.Throws<ArgumentException>(() => Of(new CurveKey(0, 0, OutTangent: float.NegativeInfinity)));
        Assert.Throws<ArgumentException>(() => new Curve([new CurveKey(0, 0)], (CurveWrap)9));
        Assert.Throws<ArgumentException>(() => Of(new CurveKey(0, 0, Interpolation: (CurveInterpolation)9), new CurveKey(1, 0)));
        Assert.Throws<ArgumentException>(() => new Curve(Enumerable.Range(0, Curve.MaxKeys + 1).Select(i => new CurveKey(i, 0)).ToList()));
        Assert.Equal(Curve.MaxKeys, new Curve(Enumerable.Range(0, Curve.MaxKeys).Select(i => new CurveKey(i, 0)).ToList()).Keys.Count);
        Assert.Contains("key 2", Curve.Check([new CurveKey(1, 0), new CurveKey(1, 1)]), StringComparison.Ordinal);
        Assert.Null(Curve.Check([new CurveKey(0, 0)]));
    }

    [Fact]
    public void ACurveDoesNotChangeWhenTheListItWasMadeFromDoes()
    {
        var keys = new List<CurveKey> { new(0, 0), new(1, 1) };
        var curve = new Curve(keys);

        keys[1] = new CurveKey(1, 100);

        Assert.Equal(0.5, curve.Evaluate(0.5));
        Assert.Equal(0f, curve.StartTime);
        Assert.Equal(1f, curve.EndTime);
    }

    // ---- Properties ---------------------------------------------------------------------------------------------------------------

    private static Curve Random(Random random, CurveInterpolation? only = null, bool monotone = false)
    {
        int count = random.Next(1, 12);
        var keys = new List<CurveKey>();
        float time = (float)((random.NextDouble() * 20) - 10);
        float value = (float)((random.NextDouble() * 20) - 10);
        for (int i = 0; i < count; i++)
        {
            keys.Add(new CurveKey(
                time,
                value,
                (float)((random.NextDouble() * 10) - 5),
                (float)((random.NextDouble() * 10) - 5),
                only ?? (CurveInterpolation)random.Next(0, 3)));
            time += (float)(0.01 + (random.NextDouble() * 3));
            value += monotone ? (float)(random.NextDouble() * 4) : (float)((random.NextDouble() * 10) - 5);
        }

        return new Curve(keys, (CurveWrap)random.Next(0, 3), (CurveWrap)random.Next(0, 3));
    }

    [Fact]
    public void ACubicCurveIsContinuousAtItsKeys()
    {
        var random = new Random(1234);
        for (int round = 0; round < 200; round++)
        {
            Curve curve = Random(random, CurveInterpolation.Cubic);
            foreach (CurveKey key in curve.Keys)
            {
                double at = curve.Evaluate((double)key.Time);
                Assert.Equal(key.Value, at); // a key's own value, exactly
                double before = curve.Evaluate((double)key.Time - 1e-9);
                double after = curve.Evaluate((double)key.Time + 1e-9);
                // Both sides are within a slope's worth of a nanosecond of the value (the wrap modes only change what is outside the first and last key, where the end value is the limit as well).
                double slope = 6 * (Math.Abs(key.InTangent) + Math.Abs(key.OutTangent) + 20);
                if (key.Time > curve.StartTime)
                {
                    Assert.True(Math.Abs(before - key.Value) <= (slope * 1e-9) + 1e-5, $"round {round}: {before} vs {key.Value}");
                }

                if (key.Time < curve.EndTime)
                {
                    Assert.True(Math.Abs(after - key.Value) <= (slope * 1e-9) + 1e-5, $"round {round}: {after} vs {key.Value}");
                }
            }
        }
    }

    [Fact]
    public void ALinearCurveWithRisingKeysNeverGoesDown()
    {
        var random = new Random(99);
        for (int round = 0; round < 200; round++)
        {
            Curve curve = Of(CurveWrap.Clamp, CurveWrap.Clamp, [.. Random(random, CurveInterpolation.Linear, monotone: true).Keys]);
            double previous = curve.Evaluate((double)curve.StartTime - 1);
            double from = curve.StartTime - 1;
            double to = curve.EndTime + 1;
            for (int i = 1; i <= 400; i++)
            {
                double value = curve.Evaluate(from + ((to - from) * i / 400));
                Assert.True(value >= previous, $"round {round}: {value} < {previous}");
                previous = value;
            }
        }
    }

    [Fact]
    public void ALinearCurveStaysBetweenItsKeyValues()
    {
        var random = new Random(5);
        for (int round = 0; round < 200; round++)
        {
            Curve curve = Random(random, CurveInterpolation.Linear);
            float low = curve.Keys.Min(k => k.Value);
            float high = curve.Keys.Max(k => k.Value);
            for (int i = 0; i < 100; i++)
            {
                double value = curve.Evaluate(curve.StartTime + (((random.NextDouble() * 3) - 1) * (curve.EndTime - curve.StartTime + 1)));
                Assert.InRange(value, low, high);
            }
        }
    }

    [Fact]
    public void TheValueIsAlwaysFiniteWhateverTheTime()
    {
        var random = new Random(7);
        float[] times = [0, 1, -1, 0.5f, 1e-30f, -1e-30f, 1e6f, -1e6f, 1e30f, -1e30f, float.MaxValue, float.MinValue, float.Epsilon, float.NaN, float.PositiveInfinity, float.NegativeInfinity];
        for (int round = 0; round < 300; round++)
        {
            Curve curve = Random(random);
            foreach (float t in times)
            {
                Assert.True(float.IsFinite(curve.Evaluate(t)), $"round {round}, t = {t}");
                Assert.True(double.IsFinite(curve.Evaluate((double)t)));
            }

            for (int i = 0; i < 50; i++)
            {
                double t = (random.NextDouble() - 0.5) * Math.Pow(10, random.Next(-5, 300));
                Assert.True(double.IsFinite(curve.Evaluate(t)), $"round {round}, t = {t}");
            }
        }
    }

    [Fact]
    public void HugeValuesAndTangentsStayInsideTheRangeOfAFloat()
    {
        float max = float.MaxValue;
        Curve curve = Of(new CurveKey(0, max, OutTangent: max, Interpolation: CurveInterpolation.Cubic), new CurveKey(1e-3f, -max, InTangent: max));

        for (int i = 0; i <= 100; i++)
        {
            Assert.True(float.IsFinite(curve.Evaluate(i * 1e-5f)));
        }
    }

    [Fact]
    public void TheSameInputsGiveTheSameBitsEveryTime()
    {
        var random = new Random(31);
        Curve a = Random(random);
        var b = new Curve([.. a.Keys], a.PreWrap, a.PostWrap);

        for (int i = 0; i < 500; i++)
        {
            float t = (float)((random.NextDouble() - 0.5) * 60);
            Assert.Equal(BitConverter.SingleToInt32Bits(a.Evaluate(t)), BitConverter.SingleToInt32Bits(b.Evaluate(t)));
            Assert.Equal(BitConverter.DoubleToInt64Bits(a.Evaluate((double)t)), BitConverter.DoubleToInt64Bits(a.Evaluate((double)t)));
        }
    }

    [Fact]
    public void TheFloatOverloadIsTheDoubleOneRounded()
    {
        Curve curve = Of(new CurveKey(0, 0, OutTangent: 3, Interpolation: CurveInterpolation.Cubic), new CurveKey(1, 1, InTangent: -2));

        for (float t = -0.5f; t < 1.5f; t += 0.0625f)
        {
            Assert.Equal((float)curve.Evaluate((double)t), curve.Evaluate(t));
        }
    }
}
