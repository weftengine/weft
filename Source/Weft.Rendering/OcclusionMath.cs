using System;
using System.Numerics;

namespace Weft.Rendering;

/// <summary>
/// The arithmetic of the occlusion culling (<c>cull.slang</c> tests, <c>hiz.slang</c> builds), on the CPU: the size of the depth pyramid, its levels, and whether a box is hidden by it. The renderer does not use it; the tests
/// check the shaders against it and it against a brute-force depth buffer. Depth is reverse-Z: larger is nearer, so the pyramid keeps the smallest depth of the pixels a texel covers (the farthest surface there).
/// </summary>
internal static class OcclusionMath
{
    /// <summary>
    /// A box is hidden when its nearest depth, made larger by this share, is still farther than the pyramid's farthest depth over the box's footprint. The margin (0.2% of the distance) is for the rounding of the
    /// two projections; the footprint is widened by a pixel for the sub-pixel jitter of the depth the pyramid was made from.
    /// </summary>
    public const float Epsilon = 2e-3f;

    /// <summary>The size of the pyramid's first level for a depth image of this size: each side is the largest power of two that is not more than the image's, so that every level is exactly half the one before.</summary>
    public static (uint Width, uint Height) FirstLevelSize(uint depthWidth, uint depthHeight) =>
        (BitOperations.RoundUpToPowerOf2(Math.Max(depthWidth, 1u) + 1) >> 1, BitOperations.RoundUpToPowerOf2(Math.Max(depthHeight, 1u) + 1) >> 1);

    /// <summary>The levels of the pyramid, down to one texel.</summary>
    public static uint LevelCount(uint width, uint height) => (uint)BitOperations.Log2(Math.Max(width, height)) + 1;

    /// <summary>The first level: for each texel, the smallest depth of the pixels that intersect it (it covers 1/<paramref name="width"/> of the image, and a pixel that is partly in it counts).</summary>
    public static float[] FirstLevel(ReadOnlySpan<float> depth, uint depthWidth, uint depthHeight, uint width, uint height)
    {
        var level = new float[width * height];
        for (uint y = 0; y < height; y++)
        {
            for (uint x = 0; x < width; x++)
            {
                uint x0 = x * depthWidth / width;
                uint x1 = Math.Min((((x + 1) * depthWidth) + width - 1) / width, depthWidth);
                uint y0 = y * depthHeight / height;
                uint y1 = Math.Min((((y + 1) * depthHeight) + height - 1) / height, depthHeight);
                float farthest = float.MaxValue;
                for (uint py = y0; py < y1; py++)
                {
                    for (uint px = x0; px < x1; px++)
                    {
                        farthest = MathF.Min(farthest, depth[(int)((py * depthWidth) + px)]);
                    }
                }

                level[(y * width) + x] = farthest;
            }
        }

        return level;
    }

    /// <summary>The level below <paramref name="source"/>: the smallest depth of each texel's 2 x 2 (a side of one texel has no neighbour: the texel itself).</summary>
    public static float[] Reduce(float[] source, uint width, uint height, out uint reducedWidth, out uint reducedHeight)
    {
        reducedWidth = Math.Max(1u, width >> 1);
        reducedHeight = Math.Max(1u, height >> 1);
        var level = new float[reducedWidth * reducedHeight];
        for (uint y = 0; y < reducedHeight; y++)
        {
            for (uint x = 0; x < reducedWidth; x++)
            {
                float farthest = float.MaxValue;
                for (uint dy = 0; dy < 2; dy++)
                {
                    for (uint dx = 0; dx < 2; dx++)
                    {
                        uint sx = Math.Min((x * 2) + dx, width - 1);
                        uint sy = Math.Min((y * 2) + dy, height - 1);
                        farthest = MathF.Min(farthest, source[(int)((sy * width) + sx)]);
                    }
                }

                level[(y * reducedWidth) + x] = farthest;
            }
        }

        return level;
    }

    /// <summary>The whole pyramid of a depth image: level 0 (<see cref="FirstLevelSize"/>), then each next one.</summary>
    public static float[][] Build(ReadOnlySpan<float> depth, uint depthWidth, uint depthHeight)
    {
        (uint width, uint height) = FirstLevelSize(depthWidth, depthHeight);
        var levels = new float[LevelCount(width, height)][];
        levels[0] = FirstLevel(depth, depthWidth, depthHeight, width, height);
        for (int i = 1; i < levels.Length; i++)
        {
            levels[i] = Reduce(levels[i - 1], Math.Max(1u, width >> (i - 1)), Math.Max(1u, height >> (i - 1)), out _, out _);
        }

        return levels;
    }

    /// <summary>
    /// Whether the box (the camera-relative <paramref name="center"/> and <paramref name="extents"/>, shifted by <paramref name="cameraDelta"/> into the space <paramref name="viewProj"/> expects) is hidden by the
    /// <paramref name="pyramid"/> of a depth image of <paramref name="depthWidth"/> x <paramref name="depthHeight"/>. False when in doubt: a corner nearer than <paramref name="near"/>, or a box off the image.
    /// </summary>
    public static bool IsOccluded(Vector3 center, Vector3 extents, Vector3 cameraDelta, in Matrix4x4 viewProj, float near, float[][] pyramid, uint depthWidth, uint depthHeight)
    {
        var uvMin = new Vector2(float.MaxValue);
        var uvMax = new Vector2(float.MinValue);
        float nearest = 0f;
        for (int corner = 0; corner < 8; corner++)
        {
            var sign = new Vector3((corner & 1) != 0 ? 1f : -1f, (corner & 2) != 0 ? 1f : -1f, (corner & 4) != 0 ? 1f : -1f);
            Vector4 clip = Vector4.Transform(new Vector4(center + (sign * extents) + cameraDelta, 1f), viewProj);
            if (clip.W < near)
            {
                return false;
            }

            var uv = new Vector2((clip.X / clip.W * 0.5f) + 0.5f, (clip.Y / clip.W * 0.5f) + 0.5f);
            uvMin = Vector2.Min(uvMin, uv);
            uvMax = Vector2.Max(uvMax, uv);
            nearest = MathF.Max(nearest, clip.Z / clip.W);
        }

        var pad = new Vector2(1f / depthWidth, 1f / depthHeight);
        uvMin -= pad;
        uvMax += pad;
        if (uvMax.X < 0f || uvMax.Y < 0f || uvMin.X > 1f || uvMin.Y > 1f)
        {
            return false;
        }

        uvMin = Vector2.Max(uvMin, Vector2.Zero);
        uvMax = Vector2.Min(uvMax, Vector2.One);
        (uint width, uint height) = FirstLevelSize(depthWidth, depthHeight);
        Vector2 size = (uvMax - uvMin) * new Vector2(width, height);
        int level = (int)MathF.Ceiling(MathF.Log2(MathF.Max(MathF.Max(size.X, size.Y), 1f)));
        level = Math.Min(level, pyramid.Length - 1);
        uint levelWidth = Math.Max(width >> level, 1u);
        uint levelHeight = Math.Max(height >> level, 1u);
        int x0 = Math.Min((int)MathF.Floor(uvMin.X * levelWidth), (int)levelWidth - 1);
        int x1 = Math.Min((int)MathF.Floor(uvMax.X * levelWidth), (int)levelWidth - 1);
        int y0 = Math.Min((int)MathF.Floor(uvMin.Y * levelHeight), (int)levelHeight - 1);
        int y1 = Math.Min((int)MathF.Floor(uvMax.Y * levelHeight), (int)levelHeight - 1);
        float farthest = float.MaxValue;
        for (int y = y0; y <= y1; y++)
        {
            for (int x = x0; x <= x1; x++)
            {
                farthest = MathF.Min(farthest, pyramid[level][(y * (int)levelWidth) + x]);
            }
        }

        return nearest * (1f + Epsilon) < farthest;
    }
}
