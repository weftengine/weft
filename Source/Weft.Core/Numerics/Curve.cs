using System;
using System.Collections.Generic;
using System.Globalization;

namespace Weft.Core.Numerics;

/// <summary>How a curve goes from a key to the next one.</summary>
public enum CurveInterpolation
{
    /// <summary>The value stays that of the key until the next key, where it jumps (a step).</summary>
    Constant,

    /// <summary>A straight line from the key's value to the next key's value.</summary>
    Linear,

    /// <summary>A cubic Hermite spline: it leaves the key with the key's out tangent and arrives at the next key with that key's in tangent.</summary>
    Cubic,
}

/// <summary>What a curve does outside the times of its first and last key.</summary>
public enum CurveWrap
{
    /// <summary>The value of the nearest end key, for ever.</summary>
    Clamp,

    /// <summary>The curve repeats: after the last key it starts again from the first.</summary>
    Loop,

    /// <summary>The curve repeats, every other time backwards, so it goes there and back without a jump.</summary>
    PingPong,
}

/// <summary>One key of a <see cref="Curve"/>: a point (<see cref="Time"/>, <see cref="Value"/>), the slopes the curve has coming into and going out of it, and how the segment that starts here is interpolated.</summary>
/// <param name="Time">Where the key is on the time axis.</param>
/// <param name="Value">The value of the curve at <paramref name="Time"/>.</param>
/// <param name="InTangent">The slope (value per unit of time) the curve arrives with, used by the <see cref="CurveInterpolation.Cubic"/> segment that ends at this key.</param>
/// <param name="OutTangent">The slope the curve leaves with, used by the <see cref="CurveInterpolation.Cubic"/> segment that starts at this key.</param>
/// <param name="Interpolation">How the segment from this key to the next is interpolated; the last key's is not used.</param>
public readonly record struct CurveKey(float Time, float Value, float InTangent = 0, float OutTangent = 0, CurveInterpolation Interpolation = CurveInterpolation.Linear);

/// <summary>
/// A curve of one number over time: keys with a value, tangents and an interpolation each, and what the curve does before the first key and after the last. It is immutable, so it can be shared by a
/// <c>.wcur</c> asset, a tween and a script at once. It is what <c>tween</c> takes as an easing curve and what a game uses for a falloff, a damage curve or a spawn rate.
/// <para>
/// <b>The maths.</b> Times are strictly increasing, so there is exactly one segment around any time between two keys. Everything is computed in <c>double</c> with additions, subtractions, multiplications,
/// one division and <see cref="Math.Floor(double)"/>, which the IEEE standard defines exactly, and no library function: the same inputs give the same bits on every machine.
/// </para>
/// <list type="bullet">
/// <item>At a key's time the value is the key's value exactly. At the time of the last key it is the last key's.</item>
/// <item>Between key <c>a</c> and the next key <c>b</c>, with <c>dt = b.Time - a.Time</c> and <c>s = (t - a.Time) / dt</c> (0 to 1): <see cref="CurveInterpolation.Constant"/> gives <c>a.Value</c>;
/// <see cref="CurveInterpolation.Linear"/> gives <c>a.Value + (b.Value - a.Value) * s</c>; <see cref="CurveInterpolation.Cubic"/> gives the Hermite form
/// <c>h00(s) a.Value + h10(s) dt a.OutTangent + h01(s) b.Value + h11(s) dt b.InTangent</c> with <c>h00 = 2s³ - 3s² + 1</c>, <c>h10 = s³ - 2s² + s</c>, <c>h01 = -2s³ + 3s²</c> and <c>h11 = s³ - s²</c>.
/// A curve whose cubic segments have the slope of their neighbours as tangents is therefore continuous and has a continuous slope; with both tangents 0 a segment eases in and out.</item>
/// <item>Before the first key and after the last, <see cref="PreWrap"/> and <see cref="PostWrap"/> say what happens. <see cref="CurveWrap.Clamp"/> holds the end value. The loop modes work on the span from the first to the
/// last key: <see cref="CurveWrap.Loop"/> maps the time to <c>first + mod(t - first, span)</c>, and <see cref="CurveWrap.PingPong"/> to the time of a triangle wave of period <c>2 span</c> that starts at <c>first</c> and
/// turns at <c>last</c>. The curve does not make the ends meet: a loop whose last value is not its first jumps at the seam, which the author avoids by giving both keys the same value (a ping-pong never jumps).
/// A curve of one key, or whose keys all sit at one time, has a span of 0 and is that value everywhere.</item>
/// <item>A time so large that a float cannot tell a cycle from the next is wrapped as well as the arithmetic allows: the result is always inside the curve's span, and never NaN.</item>
/// </list>
/// The result is always a finite number, inside the range of a <c>float</c>. A NaN time is taken as the time of the first key; an infinite time is the end it is infinite towards, with its end's value (it never wraps).
/// </para>
/// </summary>
public sealed class Curve
{
    /// <summary>The most keys a curve has: what a hand-made curve never needs, and what a hostile file cannot make larger.</summary>
    public const int MaxKeys = 4096;

    private readonly CurveKey[] _keys;

    /// <summary>Makes a curve.</summary>
    /// <param name="keys">At least one key, no more than <see cref="MaxKeys"/>; the times strictly increase, and every time, value and tangent is a finite number.</param>
    /// <param name="preWrap">What the curve does before its first key.</param>
    /// <param name="postWrap">What the curve does after its last key.</param>
    /// <exception cref="ArgumentException">The keys break a rule above (the message says which key).</exception>
    public Curve(IReadOnlyList<CurveKey> keys, CurveWrap preWrap = CurveWrap.Clamp, CurveWrap postWrap = CurveWrap.Clamp)
    {
        ArgumentNullException.ThrowIfNull(keys);
        if (Check(keys) is { } problem)
        {
            throw new ArgumentException(problem, nameof(keys));
        }

        if (!Enum.IsDefined(preWrap))
        {
            throw new ArgumentException($"{preWrap} is not a wrap mode.", nameof(preWrap));
        }

        if (!Enum.IsDefined(postWrap))
        {
            throw new ArgumentException($"{postWrap} is not a wrap mode.", nameof(postWrap));
        }

        _keys = [.. keys];
        foreach (CurveKey key in _keys)
        {
            if (!Enum.IsDefined(key.Interpolation))
            {
                throw new ArgumentException($"{key.Interpolation} is not an interpolation.", nameof(keys));
            }
        }

        PreWrap = preWrap;
        PostWrap = postWrap;
    }

    /// <summary>What the curve does before its first key.</summary>
    public CurveWrap PreWrap { get; }

    /// <summary>What the curve does after its last key.</summary>
    public CurveWrap PostWrap { get; }

    /// <summary>The keys, by time.</summary>
    public IReadOnlyList<CurveKey> Keys => _keys;

    /// <summary>The time of the first key.</summary>
    public float StartTime => _keys[0].Time;

    /// <summary>The time of the last key.</summary>
    public float EndTime => _keys[^1].Time;

    /// <summary>A curve that is <paramref name="value"/> at every time.</summary>
    public static Curve Constant(float value) => new([new CurveKey(0, value)]);

    /// <summary>
    /// A straight line from <paramref name="from"/> at time 0 to <paramref name="to"/> at time 1, clamped outside: with 0 and 1 it is the easing curve <c>linear</c>.
    /// </summary>
    public static Curve Line(float from, float to) => new([new CurveKey(0, from), new CurveKey(1, to)]);

    /// <summary>The first problem the keys have against the rules of <see cref="Curve(IReadOnlyList{CurveKey}, CurveWrap, CurveWrap)"/> (key numbers count from 1, as a person counts them), or null when there is none.</summary>
    /// <param name="keys">The keys to check.</param>
    public static string? Check(IReadOnlyList<CurveKey> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        if (keys.Count == 0)
        {
            return "a curve has at least one key";
        }

        if (keys.Count > MaxKeys)
        {
            return $"{keys.Count.ToString(CultureInfo.InvariantCulture)} keys, more than the {MaxKeys.ToString(CultureInfo.InvariantCulture)} allowed";
        }

        for (int i = 0; i < keys.Count; i++)
        {
            CurveKey key = keys[i];
            string number = (i + 1).ToString(CultureInfo.InvariantCulture);
            if (!float.IsFinite(key.Time) || !float.IsFinite(key.Value) || !float.IsFinite(key.InTangent) || !float.IsFinite(key.OutTangent))
            {
                return $"key {number} has a time, value or tangent that is not a finite number";
            }

            if (i > 0 && !(key.Time > keys[i - 1].Time))
            {
                return $"key {number} is at time {key.Time.ToString("R", CultureInfo.InvariantCulture)}, which is not after the time of the key before it ({keys[i - 1].Time.ToString("R", CultureInfo.InvariantCulture)}): times strictly increase";
            }
        }

        return null;
    }

    /// <summary>The value of the curve at <paramref name="t"/>, as a float: see <see cref="Evaluate(double)"/>.</summary>
    public float Evaluate(float t) => (float)Evaluate((double)t);

    /// <summary>The value of the curve at time <paramref name="t"/>, by the rules in the description of <see cref="Curve"/>. Always a finite number: a NaN time is the first key's time, an infinite one the end it goes towards.</summary>
    public double Evaluate(double t)
    {
        CurveKey[] keys = _keys;
        double first = keys[0].Time;
        double last = keys[^1].Time;
        if (double.IsNaN(t))
        {
            t = first;
        }

        if (keys.Length == 1)
        {
            return keys[0].Value;
        }

        if (t < first)
        {
            if (PreWrap == CurveWrap.Clamp || double.IsInfinity(t))
            {
                return keys[0].Value;
            }

            t = Wrap(t, first, last, PreWrap);
        }
        else if (t > last)
        {
            if (PostWrap == CurveWrap.Clamp || double.IsInfinity(t))
            {
                return keys[^1].Value;
            }

            t = Wrap(t, first, last, PostWrap);
        }

        // The last key whose time is not after t: a binary search, as the keys are sorted.
        int low = 0;
        int high = keys.Length - 1;
        while (low < high)
        {
            int mid = (low + high + 1) >> 1;
            if (keys[mid].Time <= t)
            {
                low = mid;
            }
            else
            {
                high = mid - 1;
            }
        }

        if (low == keys.Length - 1)
        {
            return keys[low].Value;
        }

        CurveKey a = keys[low];
        CurveKey b = keys[low + 1];
        switch (a.Interpolation)
        {
            case CurveInterpolation.Constant:
                return a.Value;
            case CurveInterpolation.Linear:
            {
                double s = Math.Clamp((t - a.Time) / ((double)b.Time - a.Time), 0, 1);
                double v = a.Value + (((double)b.Value - a.Value) * s);
                return Math.Clamp(v, Math.Min(a.Value, b.Value), Math.Max(a.Value, b.Value));
            }

            default:
            {
                double dt = (double)b.Time - a.Time;
                double s = Math.Clamp((t - a.Time) / dt, 0, 1);
                double s2 = s * s;
                double s3 = s2 * s;
                double h00 = (2 * s3) - (3 * s2) + 1;
                double h10 = s3 - (2 * s2) + s;
                double h01 = (-2 * s3) + (3 * s2);
                double h11 = s3 - s2;
                double v = (h00 * a.Value) + (h10 * dt * a.OutTangent) + (h01 * b.Value) + (h11 * dt * b.InTangent);
                return Math.Clamp(v, -(double)float.MaxValue, float.MaxValue);
            }
        }
    }

    /// <summary>The time inside [<paramref name="first"/>, <paramref name="last"/>] that a time outside it maps to under a loop mode. The span is positive.</summary>
    private static double Wrap(double t, double first, double last, CurveWrap mode)
    {
        double span = last - first;
        double period = mode == CurveWrap.PingPong ? 2 * span : span;
        double x = t - first;
        x -= Math.Floor(x / period) * period;
        x = Math.Clamp(x, 0, period); // rounding can leave a hair outside when a cycle is much shorter than the time's precision
        if (mode == CurveWrap.PingPong && x > span)
        {
            x = period - x;
        }

        return first + x;
    }
}
