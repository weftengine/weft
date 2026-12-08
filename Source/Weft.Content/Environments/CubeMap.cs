using System;
using System.Numerics;

namespace Weft.Content.Environments;

/// <summary>
/// Where a direction is on a cube map and on an equirectangular (latitude and longitude) image, as the engine's importer and shaders have it. The faces are in the order the GPU has them
/// (+X, -X, +Y, -Y, +Z, -Z); a face's coordinates <c>s</c> (to the right) and <c>t</c> (downwards) run from -1 to 1. The world is right handed with +Y up and -Z ahead.
/// </summary>
public static class CubeMap
{
    /// <summary>The number of faces of a cube map.</summary>
    public const int Faces = 6;

    /// <summary>The direction (not normalized) through the point (<paramref name="s"/>, <paramref name="t"/>) of a face.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The face is not 0 to 5.</exception>
    public static Vector3 Direction(int face, float s, float t) => face switch
    {
        0 => new Vector3(1f, -t, -s),
        1 => new Vector3(-1f, -t, s),
        2 => new Vector3(s, 1f, t),
        3 => new Vector3(s, -1f, -t),
        4 => new Vector3(s, -t, 1f),
        5 => new Vector3(-s, -t, -1f),
        _ => throw new ArgumentOutOfRangeException(nameof(face), "A cube has the faces 0 to 5."),
    };

    /// <summary>The normalized direction through the centre of texel (<paramref name="x"/>, <paramref name="y"/>) of a face of <paramref name="size"/> texels a side.</summary>
    public static Vector3 TexelDirection(int face, int x, int y, int size) =>
        Vector3.Normalize(Direction(face, 2f * (x + 0.5f) / size - 1f, 2f * (y + 0.5f) / size - 1f));

    /// <summary>The solid angle, in steradians, of texel (<paramref name="x"/>, <paramref name="y"/>) of a face of <paramref name="size"/> texels a side (the six faces add up to 4 pi).</summary>
    public static float TexelSolidAngle(int x, int y, int size)
    {
        // The solid angle of the rectangle from the face's centre to a corner is atan(s t / sqrt(s^2 + t^2 + 1)); a texel is the sum and difference of four of them.
        static double Corner(double s, double t) => Math.Atan2(s * t, Math.Sqrt(s * s + t * t + 1.0));
        double s0 = 2.0 * x / size - 1.0, s1 = 2.0 * (x + 1) / size - 1.0;
        double t0 = 2.0 * y / size - 1.0, t1 = 2.0 * (y + 1) / size - 1.0;
        return (float)(Corner(s0, t0) - Corner(s0, t1) - Corner(s1, t0) + Corner(s1, t1));
    }

    /// <summary>
    /// Where a direction is on an equirectangular image, both from 0 to 1: the middle of the image is ahead (-Z), +X is to the right of it, and the top row is straight up (+Y).
    /// </summary>
    public static Vector2 EquirectangularUv(Vector3 direction)
    {
        Vector3 d = Vector3.Normalize(direction);
        float u = 0.5f + MathF.Atan2(d.X, -d.Z) / (2f * MathF.PI);
        float v = MathF.Acos(Math.Clamp(d.Y, -1f, 1f)) / MathF.PI;
        return new Vector2(u, v);
    }

    /// <summary>The direction at a point of an equirectangular image (the inverse of <see cref="EquirectangularUv"/>).</summary>
    public static Vector3 EquirectangularDirection(float u, float v)
    {
        float azimuth = (u - 0.5f) * 2f * MathF.PI;
        float polar = v * MathF.PI;
        float sin = MathF.Sin(polar);
        return new Vector3(sin * MathF.Sin(azimuth), MathF.Cos(polar), -sin * MathF.Cos(azimuth));
    }
}
