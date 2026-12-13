using System;
using System.Numerics;

namespace Weft.Rendering;

/// <summary>CPU math shared with the post-processing shaders (GTAO, TAA jitter/color space, and bloom mip chains).</summary>
public static class PostProcessMath
{
    /// <summary>Number of Halton samples in the TAA sub-pixel jitter sequence.</summary>
    public const int TaaSampleCount = 16;

    /// <summary>Radical-inverse Halton sequence value in <c>[0, 1)</c> for a 1-based <paramref name="index"/> and prime <paramref name="radix"/>.</summary>
    public static float Halton(int index, int radix)
    {
        if (index < 1 || radix < 2)
        {
            throw new ArgumentOutOfRangeException(index < 1 ? nameof(index) : nameof(radix));
        }

        float result = 0f;
        float fraction = 1f / radix;
        int i = index;
        while (i > 0)
        {
            result += (i % radix) * fraction;
            i /= radix;
            fraction /= radix;
        }

        return result;
    }

    /// <summary>Sub-pixel jitter offset in <c>[-0.5, 0.5)</c> pixels for TAA frame <paramref name="frameIndex"/>.</summary>
    public static Vector2 TaaJitterPixels(int frameIndex)
    {
        int sample = ((frameIndex % TaaSampleCount) + TaaSampleCount) % TaaSampleCount + 1;
        return new Vector2(Halton(sample, 2) - 0.5f, Halton(sample, 3) - 0.5f);
    }

    /// <summary>Sub-pixel jitter offset converted to normalized device coordinates for a target of <paramref name="width"/> by <paramref name="height"/>.</summary>
    public static Vector2 TaaJitterNdc(int frameIndex, uint width, uint height)
    {
        if (width == 0 || height == 0)
        {
            return Vector2.Zero;
        }

        Vector2 pixels = TaaJitterPixels(frameIndex);
        return new Vector2(pixels.X * 2f / width, pixels.Y * 2f / height);
    }

    /// <summary>Applies an NDC sub-pixel jitter offset to a row-major reverse-Z perspective projection matrix.</summary>
    public static Matrix4x4 ApplyJitter(Matrix4x4 projection, Vector2 jitterNdc)
    {
        projection.M31 -= jitterNdc.X;
        projection.M32 -= jitterNdc.Y;
        return projection;
    }

    /// <summary>Number of half-resolution mip levels used by the bloom downsample/upsample chain for a target size.</summary>
    public static int BloomMipCount(uint width, uint height, int maxMips = 6)
    {
        if (width < 2 || height < 2 || maxMips <= 0)
        {
            return 0;
        }

        uint w = width / 2;
        uint h = height / 2;
        int mips = 1;
        while (mips < maxMips && Math.Max(w, h) >= 4 && Math.Min(w, h) >= 2)
        {
            w = Math.Max(1u, w >> 1);
            h = Math.Max(1u, h >> 1);
            mips++;
        }

        return mips;
    }

    /// <summary>Converts linear RGB to reversible linear YCoCg for neighborhood variance clipping in TAA.</summary>
    public static Vector3 RgbToYCoCg(Vector3 rgb)
    {
        float y = (0.25f * rgb.X) + (0.5f * rgb.Y) + (0.25f * rgb.Z);
        float co = (0.5f * rgb.X) - (0.5f * rgb.Z);
        float cg = (-0.25f * rgb.X) + (0.5f * rgb.Y) - (0.25f * rgb.Z);
        return new Vector3(y, co, cg);
    }

    /// <summary>Converts linear YCoCg back to linear RGB.</summary>
    public static Vector3 YCoCgToRgb(Vector3 ycocg)
    {
        float tmp = ycocg.X - ycocg.Z;
        return new Vector3(tmp + ycocg.Y, ycocg.X + ycocg.Z, tmp - ycocg.Y);
    }

    /// <summary>Soft-knee brightness prefilter matching the first bloom downsample pass.</summary>
    public static Vector3 SoftKneePrefilter(Vector3 color, float threshold, float softKnee)
    {
        Vector3 clamped = Vector3.Max(color, Vector3.Zero);
        if (threshold <= 0f)
        {
            return clamped;
        }

        float brightness = MathF.Max(clamped.X, MathF.Max(clamped.Y, clamped.Z));
        if (brightness <= 0f)
        {
            return Vector3.Zero;
        }

        float knee = MathF.Max(threshold * Math.Clamp(softKnee, 0f, 1f), 1e-5f);
        float soft = Math.Clamp(brightness - threshold + knee, 0f, 2f * knee);
        soft = (soft * soft) / (4f * knee);
        float contribution = MathF.Max(soft, brightness - threshold);
        return clamped * (contribution / MathF.Max(brightness, 1e-5f));
    }
}
