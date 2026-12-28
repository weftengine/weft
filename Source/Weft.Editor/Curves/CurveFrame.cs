using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Weft.Core.Numerics;

namespace Weft.Editor.Curves;

/// <summary>The part of the plane of times and values that a picture of a curve shows, and where on the screen that is: values grow upwards. No ImGui.</summary>
/// <param name="At">The top left corner of the picture.</param>
/// <param name="Size">The size of the picture.</param>
/// <param name="Time">The time at its left edge.</param>
/// <param name="Value">The value at its lower edge.</param>
/// <param name="TimeSpan">How much time it shows.</param>
/// <param name="ValueSpan">How much of the values it shows.</param>
public readonly record struct CurveFrame(Vector2 At, Vector2 Size, double Time, double Value, double TimeSpan, double ValueSpan)
{
    private const double Least = 1e-6;
    private const double Most = 1e30;

    /// <summary>Where a time and a value are on the screen.</summary>
    public Vector2 ToScreen(double time, double value) => new(
        At.X + (float)Math.Clamp((time - Time) / TimeSpan * Size.X, -1e6, 1e6),
        At.Y + Size.Y - (float)Math.Clamp((value - Value) / ValueSpan * Size.Y, -1e6, 1e6));

    /// <summary>The time and the value at a place on the screen.</summary>
    public (double Time, double Value) ToCurve(Vector2 place) => (Time + ((place.X - At.X) / Size.X * TimeSpan), Value + ((At.Y + Size.Y - place.Y) / Size.Y * ValueSpan));

    /// <summary>The frame moved by so many points on the screen: what is under the pointer goes along.</summary>
    public CurveFrame Pan(Vector2 points) => this with { Time = Time - (points.X / Size.X * TimeSpan), Value = Value + (points.Y / Size.Y * ValueSpan) };

    /// <summary>The frame with so many times less in it, along each axis; what is at <paramref name="place"/> stays there.</summary>
    public CurveFrame Zoom(Vector2 place, double time, double value)
    {
        (double t, double v) = ToCurve(place);
        double timeSpan = Math.Clamp(TimeSpan / time, Least, Most);
        double valueSpan = Math.Clamp(ValueSpan / value, Least, Most);
        return this with { TimeSpan = timeSpan, ValueSpan = valueSpan, Time = t - ((t - Time) / TimeSpan * timeSpan), Value = v - ((v - Value) / ValueSpan * valueSpan) };
    }

    /// <summary>The frame that holds <paramref name="curve"/> between the first and the last of <paramref name="keys"/> (all of it when there are none), with <paramref name="margin"/> of the picture free around it.</summary>
    public static CurveFrame Of(Curve curve, Vector2 at, Vector2 size, float margin, IReadOnlyCollection<int>? keys = null)
    {
        ArgumentNullException.ThrowIfNull(curve);
        double from = keys is { Count: > 0 } ? curve.Keys[keys.Min()].Time : curve.StartTime;
        double to = keys is { Count: > 0 } ? curve.Keys[keys.Max()].Time : curve.EndTime;
        double low = double.MaxValue;
        double high = double.MinValue;
        void Take(double value) => (low, high) = (Math.Min(low, value), Math.Max(high, value));
        foreach (CurveKey key in curve.Keys.Where(key => key.Time >= from && key.Time <= to))
        {
            Take(key.Value);
        }

        for (int i = 0; i <= 200; i++) // a smooth curve passes its keys between them
        {
            Take(curve.Evaluate(from + ((to - from) * i / 200)));
        }

        Widen(ref from, ref to);
        Widen(ref low, ref high);
        double part = 1 - (2 * margin);
        double timeSpan = Math.Clamp((to - from) / part, Least, Most);
        double valueSpan = Math.Clamp((high - low) / part, Least, Most);
        return new CurveFrame(at, size, from - (timeSpan * margin), low - (valueSpan * margin), timeSpan, valueSpan);
    }

    private static void Widen(ref double from, ref double to)
    {
        if (to - from < Math.Max(Least * 10, Math.Abs(from) * 1e-5))
        {
            double around = Math.Max(0.5, Math.Abs(from) * 0.5);
            (from, to) = (from - around, to + around);
        }
    }

    /// <summary>The distance between two lines of a grid that are <paramref name="points"/> apart at least: 1, 2 or 5 with a power of ten.</summary>
    public static double Step(double span, float size, float points)
    {
        double least = Math.Max(span, Least) / Math.Max(size, 1f) * points;
        double power = Math.Pow(10, Math.Floor(Math.Log10(least)));
        return least <= power ? power : least <= power * 2 ? power * 2 : least <= power * 5 ? power * 5 : power * 10;
    }

    /// <summary>The numbers of the lines of a grid with <paramref name="step"/> between them that are seen from <paramref name="start"/> on: a line is at its number times the step.</summary>
    public static (long First, int Count) Lines(double start, double span, double step)
    {
        double first = Math.Ceiling(start / step);
        double last = Math.Floor((start + span) / step);
        return Math.Abs(first) > 1e15 ? (0, 0) : ((long)first, (int)Math.Clamp(last - first + 1, 0, 1000));
    }

    /// <summary>What is written at a line of a grid: as many decimals as tell it from the ones beside it.</summary>
    public static string Label(double value, double step)
    {
        if (Math.Abs(value) >= 1e7 || step >= 1e7)
        {
            return value.ToString("0.###e0", System.Globalization.CultureInfo.InvariantCulture);
        }

        int decimals = Math.Clamp((int)-Math.Floor(Math.Log10(step) + 1e-9), 0, 8);
        double rounded = Math.Round(value, decimals);
        return (rounded == 0 ? 0 : rounded).ToString("F" + decimals.ToString(System.Globalization.CultureInfo.InvariantCulture), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>A number that is as exact as the picture is: with one decimal less than a tenth of a point is, so that a drag does not leave 0.4999871.</summary>
    public static float Round(double number, double span, float size)
    {
        double step = Math.Pow(10, Math.Floor(Math.Log10(Math.Max(span, Least) / Math.Max(size, 1f))));
        double rounded = Math.Round(number / step) * step;
        return (float)Math.Round(rounded, Math.Clamp((int)-Math.Floor(Math.Log10(step) + 1e-9), 0, 15));
    }
}
