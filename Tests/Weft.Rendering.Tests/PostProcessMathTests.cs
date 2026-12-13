using System;
using System.Numerics;
using Xunit;

namespace Weft.Rendering.Tests;

/// <summary>Pure CPU tests for post-processing math (<see cref="PostProcessMath"/>).</summary>
public class PostProcessMathTests
{
    [Fact]
    public void HaltonSequenceMatchesExpectedBase2AndBase3Values()
    {
        Assert.Equal(0.5f, PostProcessMath.Halton(1, 2), 1e-6f);
        Assert.Equal(0.25f, PostProcessMath.Halton(2, 2), 1e-6f);
        Assert.Equal(0.75f, PostProcessMath.Halton(3, 2), 1e-6f);
        Assert.Equal(0.125f, PostProcessMath.Halton(4, 2), 1e-6f);

        Assert.Equal(1f / 3f, PostProcessMath.Halton(1, 3), 1e-6f);
        Assert.Equal(2f / 3f, PostProcessMath.Halton(2, 3), 1e-6f);
        Assert.Equal(1f / 9f, PostProcessMath.Halton(3, 3), 1e-6f);
    }

    [Fact]
    public void TaaJitterPixelsStayCenteredWithinHalfPixel()
    {
        var sum = Vector2.Zero;
        for (int i = 0; i < PostProcessMath.TaaSampleCount; i++)
        {
            Vector2 jitter = PostProcessMath.TaaJitterPixels(i);
            Assert.InRange(jitter.X, -0.5f, 0.5f);
            Assert.InRange(jitter.Y, -0.5f, 0.5f);
            sum += jitter;
        }

        // Wrapped sequence repeats identically after TaaSampleCount frames.
        Assert.Equal(PostProcessMath.TaaJitterPixels(0), PostProcessMath.TaaJitterPixels(PostProcessMath.TaaSampleCount));
        Assert.True(MathF.Abs(sum.X) < 1.5f && MathF.Abs(sum.Y) < 1.5f);
    }

    [Fact]
    public void ApplyJitterShiftsProjectedCenterByExactNdcOffset()
    {
        Matrix4x4 proj = Camera.ReverseZ(MathF.PI / 3f, 16f / 9f, 0.1f);
        Vector2 jitter = PostProcessMath.TaaJitterNdc(5, 1920, 1080);
        Matrix4x4 jittered = PostProcessMath.ApplyJitter(proj, jitter);

        Assert.Equal(proj.M11, jittered.M11);
        Assert.Equal(proj.M22, jittered.M22);

        Vector4 clip = Vector4.Transform(new Vector4(0f, 0f, -10f, 1f), jittered);
        Assert.Equal(jitter.X, clip.X / clip.W, 1e-6f);
        Assert.Equal(jitter.Y, clip.Y / clip.W, 1e-6f);
    }

    [Fact]
    public void BloomMipCountScalesWithResolutionAndHandlesSmallTargets()
    {
        Assert.Equal(0, PostProcessMath.BloomMipCount(1, 1));
        Assert.Equal(1, PostProcessMath.BloomMipCount(2, 2));
        Assert.Equal(6, PostProcessMath.BloomMipCount(1920, 1080));
        Assert.Equal(6, PostProcessMath.BloomMipCount(192, 108));
        Assert.Equal(3, PostProcessMath.BloomMipCount(1920, 1080, maxMips: 3));
    }

    [Fact]
    public void RgbYCoCgRoundTripsLinearColors()
    {
        Vector3[] samples =
        [
            new(0f, 0f, 0f),
            new(1f, 0.5f, 0.25f),
            new(4.5f, 1.2f, 8.8f),
            new(0.12f, 0.94f, 0.31f),
        ];

        foreach (Vector3 rgb in samples)
        {
            Vector3 roundTrip = PostProcessMath.YCoCgToRgb(PostProcessMath.RgbToYCoCg(rgb));
            Assert.Equal(rgb.X, roundTrip.X, 1e-5f);
            Assert.Equal(rgb.Y, roundTrip.Y, 1e-5f);
            Assert.Equal(rgb.Z, roundTrip.Z, 1e-5f);
        }
    }

    [Fact]
    public void SoftKneePrefilterRespectsThresholdAndKnee()
    {
        var dim = new Vector3(0.2f, 0.2f, 0.2f);
        var bright = new Vector3(4f, 2f, 1f);

        Assert.Equal(Vector3.Zero, PostProcessMath.SoftKneePrefilter(dim, threshold: 1f, softKnee: 0.5f));
        Assert.Equal(bright, PostProcessMath.SoftKneePrefilter(bright, threshold: 0f, softKnee: 0.5f));

        Vector3 clipped = PostProcessMath.SoftKneePrefilter(bright, threshold: 1f, softKnee: 0.5f);
        Assert.True(clipped.X > 2.9f && clipped.X < 3.1f);
        Assert.Equal(clipped.Y * 2f, clipped.X, 1e-4f);
    }
}
