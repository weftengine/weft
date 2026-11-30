using System;
using Weft.Core.Numerics;
using Weft.Reflection;

namespace Weft.Scripting;

/// <summary>
/// A curve of one number over time, as scripts hold it: what <c>assets:load_curve</c> returns from a <c>.wcur</c> file. It is immutable and can be kept and shared. <c>curve:evaluate(t)</c> gives its value at time
/// <c>t</c>; <c>tween</c> takes one as its <c>ease</c> option, and <c>tween.ease(curve, t)</c> reads it on a time from 0 to 1.
/// </summary>
[WeftClass(Name = "Curve")]
public sealed partial class ScriptCurve : EngineObject
{
    /// <summary>Wraps <paramref name="curve"/> for scripts.</summary>
    /// <param name="curve">The curve.</param>
    public ScriptCurve(Curve curve)
    {
        ArgumentNullException.ThrowIfNull(curve);
        Value = curve;
    }

    /// <summary>The curve this object holds.</summary>
    public Curve Value { get; }

    /// <summary>The time of the curve's first key.</summary>
    [Property]
    public double StartTime => Value.StartTime;

    /// <summary>The time of the curve's last key.</summary>
    [Property]
    public double EndTime => Value.EndTime;

    /// <summary>The number of keys the curve has.</summary>
    [Property]
    public int KeyCount => Value.Keys.Count;

    /// <summary>
    /// The value of the curve at time <paramref name="t"/>: linear, constant or a cubic Hermite spline between the keys, and before the first key and after the last the curve's wrap mode (clamped, looped or ping-ponged).
    /// It is always a finite number: a NaN time is taken as the time of the first key, and an infinite one as the end it goes towards.
    /// </summary>
    /// <param name="t">The time.</param>
    [Method]
    public double Evaluate(double t) => Value.Evaluate(t);
}
