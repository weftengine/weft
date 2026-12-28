using System;
using System.Collections.Generic;
using System.Linq;
using Weft.Core.Numerics;

namespace Weft.Editor.Curves;

/// <summary>A shape that a curve is begun from: keys from 0 to 1 in time and in value.</summary>
/// <param name="Name">What the list says.</param>
/// <param name="Curve">The shape.</param>
public sealed record CurveShape(string Name, Curve Curve)
{
    private const CurveInterpolation Cubic = CurveInterpolation.Cubic;

    /// <summary>The shapes, in the order of the list.</summary>
    public static IReadOnlyList<CurveShape> All { get; } =
    [
        new("Level", new Curve([new CurveKey(0f, 1f), new CurveKey(1f, 1f)])),
        new("Straight up", Curve.Line(0f, 1f)),
        new("Straight down", Curve.Line(1f, 0f)),
        new("Slow at the start", new Curve([new CurveKey(0f, 0f, 0f, 0f, Cubic), new CurveKey(1f, 1f, 2f, 2f, Cubic)])),
        new("Slow at the end", new Curve([new CurveKey(0f, 0f, 2f, 2f, Cubic), new CurveKey(1f, 1f, 0f, 0f, Cubic)])),
        new("Slow at both ends", new Curve([new CurveKey(0f, 0f, 0f, 0f, Cubic), new CurveKey(1f, 1f, 0f, 0f, Cubic)])),
        new("Up and down", new Curve([new CurveKey(0f, 0f, 0f, 0f, Cubic), new CurveKey(0.5f, 1f, 0f, 0f, Cubic), new CurveKey(1f, 0f, 0f, 0f, Cubic)])),
        new("Past the end and back", new Curve([new CurveKey(0f, 0f, 2.5f, 2.5f, Cubic), new CurveKey(0.65f, 1.15f, 0f, 0f, Cubic), new CurveKey(1f, 1f, 0f, 0f, Cubic)])),
        new("Steps", new Curve([.. Enumerable.Range(0, 5).Select(i => new CurveKey(i / 4f, i / 4f, 0f, 0f, CurveInterpolation.Constant))])),
    ];

    /// <summary>The keys of the shape between the first and the last time of <paramref name="curve"/>, and its lowest and highest key. A curve that has no length, or is level, is taken to have 1.</summary>
    public IReadOnlyList<CurveKey> Within(Curve curve)
    {
        ArgumentNullException.ThrowIfNull(curve);
        float start = curve.StartTime;
        float length = curve.EndTime > start ? curve.EndTime - start : 1f;
        float low = curve.Keys.Min(key => key.Value);
        float high = curve.Keys.Max(key => key.Value);
        if (high <= low)
        {
            (low, high) = low == 1f ? (0f, 1f) : (low, low + 1f);
        }

        float height = high - low;
        return [.. Curve.Keys.Select(key => new CurveKey(start + (key.Time * length), low + (key.Value * height), key.InTangent * height / length, key.OutTangent * height / length, key.Interpolation))];
    }
}
