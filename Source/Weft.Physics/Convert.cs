using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using Weft.Core.Numerics;
using Weft.Native.Jolt;
using Weft.Reflection;

namespace Weft.Physics;

/// <summary>
/// Between the engine's math types and the native layer's. Every number that goes to Jolt goes through here, and one that is NaN or infinite is refused with a <see cref="ValueException"/>: Jolt does not look (its hull
/// builder reads outside its arrays), and one such number in a body spreads to everything it touches. What runs in every step asks <see cref="IsFinite(Vector3)"/> first and leaves the thing where it is instead.
/// </summary>
internal static class Convert
{
    public static AjVec3 ToJolt(Vector3 v, [CallerArgumentExpression(nameof(v))] string what = "") =>
        IsFinite(v) ? new() { X = v.X, Y = v.Y, Z = v.Z } : throw NotFinite(what, $"({v.X}, {v.Y}, {v.Z})");

    public static AjQuat ToJolt(Quaternion q, [CallerArgumentExpression(nameof(q))] string what = "") =>
        IsFinite(q) ? new() { X = q.X, Y = q.Y, Z = q.Z, W = q.W } : throw NotFinite(what, $"({q.X}, {q.Y}, {q.Z}, {q.W})");

    public static AjRVec3 ToJolt(Double3 v, [CallerArgumentExpression(nameof(v))] string what = "") =>
        IsFinite(v) ? new() { X = v.X, Y = v.Y, Z = v.Z } : throw NotFinite(what, $"({v.X}, {v.Y}, {v.Z})");

    /// <summary>The number itself, when it is one.</summary>
    public static float Finite(float value, [CallerArgumentExpression(nameof(value))] string what = "") => float.IsFinite(value) ? value : throw NotFinite(what, $"{value}");

    /// <summary>A limit: infinite means none, which is a very large number to Jolt.</summary>
    public static float Limit(float value, [CallerArgumentExpression(nameof(value))] string what = "") => float.IsNaN(value) ? throw NotFinite(what, "NaN") : Math.Clamp(value, -1e30f, 1e30f);

    public static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    public static bool IsFinite(Quaternion q) => float.IsFinite(q.X) && float.IsFinite(q.Y) && float.IsFinite(q.Z) && float.IsFinite(q.W);

    public static bool IsFinite(Double3 v) => double.IsFinite(v.X) && double.IsFinite(v.Y) && double.IsFinite(v.Z);

    private static ValueException NotFinite(string what, string value) => new($"{what} must be finite numbers, got {value}");

    public static Vector3 FromJolt(AjVec3 v) => new(v.X, v.Y, v.Z);

    public static Quaternion FromJolt(AjQuat q) => new(q.X, q.Y, q.Z, q.W);

    public static Double3 FromJolt(AjRVec3 v) => new(v.X, v.Y, v.Z);
}
