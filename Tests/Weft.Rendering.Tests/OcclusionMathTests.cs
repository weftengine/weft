using System;
using System.Linq;
using System.Numerics;
using Xunit;

namespace Weft.Rendering.Tests;

/// <summary>The CPU twin of the occlusion culling's arithmetic (<see cref="OcclusionMath"/>): the pyramid, and the test that never hides a box that something can see.</summary>
public class OcclusionMathTests
{
    [Theory]
    [InlineData(192u, 108u, 128u, 64u)]
    [InlineData(1920u, 1080u, 1024u, 1024u)]
    [InlineData(1280u, 720u, 1024u, 512u)]
    [InlineData(64u, 64u, 64u, 64u)]
    [InlineData(65u, 127u, 64u, 64u)]
    [InlineData(1u, 1u, 1u, 1u)]
    [InlineData(100u, 3000u, 64u, 2048u)]
    public void ThePyramidsFirstLevelIsTheLargestPowerOfTwoNotAboveTheImage(uint width, uint height, uint expectedWidth, uint expectedHeight)
    {
        (uint w, uint h) = OcclusionMath.FirstLevelSize(width, height);
        Assert.Equal((expectedWidth, expectedHeight), (w, h));
        Assert.Equal((uint)Math.Log2(Math.Max(w, h)) + 1, OcclusionMath.LevelCount(w, h));
    }

    /// <summary>Rectangles of random depth over the sky (0), the nearer one in front: what a depth prepass leaves.</summary>
    private static float[] RandomDepth(Random random, uint width, uint height, int rectangles)
    {
        var depth = new float[width * height];
        for (int i = 0; i < rectangles; i++)
        {
            uint x0 = (uint)random.Next((int)width);
            uint y0 = (uint)random.Next((int)height);
            uint x1 = Math.Min(width, x0 + (uint)random.Next(1, (int)width / 2));
            uint y1 = Math.Min(height, y0 + (uint)random.Next(1, (int)height / 2));
            float d = 0.005f + ((float)random.NextDouble() * 0.5f);
            for (uint y = y0; y < y1; y++)
            {
                for (uint x = x0; x < x1; x++)
                {
                    depth[(y * width) + x] = MathF.Max(depth[(y * width) + x], d);
                }
            }
        }

        return depth;
    }

    [Fact]
    public void EveryTexelHoldsTheFarthestDepthOfThePixelsItCovers()
    {
        var random = new Random(3);
        foreach ((uint width, uint height) in new[] { (96u, 54u), (100u, 37u), (65u, 130u) })
        {
            float[] depth = RandomDepth(random, width, height, 20);
            float[][] levels = OcclusionMath.Build(depth, width, height);
            (uint w0, uint h0) = OcclusionMath.FirstLevelSize(width, height);
            Assert.Equal(OcclusionMath.LevelCount(w0, h0), (uint)levels.Length);

            // Level 0: the smallest depth of every pixel that touches the texel's part of the image, found by looking at the whole image.
            for (uint y = 0; y < h0; y++)
            {
                for (uint x = 0; x < w0; x++)
                {
                    float expected = float.MaxValue;
                    for (uint py = 0; py < height; py++)
                    {
                        for (uint px = 0; px < width; px++)
                        {
                            // The pixel [px, px + 1) intersects the texel [x * width / w0, (x + 1) * width / w0) (and the same in y).
                            bool inX = ((px + 1) * w0 > x * width) && (px * w0 < (x + 1) * width);
                            bool inY = ((py + 1) * h0 > y * height) && (py * h0 < (y + 1) * height);
                            if (inX && inY)
                            {
                                expected = MathF.Min(expected, depth[(py * width) + px]);
                            }
                        }
                    }

                    Assert.Equal(expected, levels[0][(y * w0) + x]);
                }
            }

            // Every next level is the smallest of 2 x 2 of the one above, so the last texel is the smallest depth of the image.
            Assert.Equal(depth.Min(), levels[^1][0]);
            for (int level = 1; level < levels.Length; level++)
            {
                uint lw = Math.Max(w0 >> level, 1u);
                uint lh = Math.Max(h0 >> level, 1u);
                uint pw = Math.Max(w0 >> (level - 1), 1u);
                uint ph = Math.Max(h0 >> (level - 1), 1u);
                for (uint y = 0; y < lh; y++)
                {
                    for (uint x = 0; x < lw; x++)
                    {
                        float expected = float.MaxValue;
                        for (uint dy = 0; dy < 2; dy++)
                        {
                            for (uint dx = 0; dx < 2; dx++)
                            {
                                expected = MathF.Min(expected, levels[level - 1][(Math.Min((y * 2) + dy, ph - 1) * pw) + Math.Min((x * 2) + dx, pw - 1)]);
                            }
                        }

                        Assert.Equal(expected, levels[level][(y * lw) + x]);
                    }
                }
            }
        }
    }

    [Fact]
    public void ABoxTheTestHidesIsBehindEveryPixelOfItsFootprint()
    {
        const uint Width = 160;
        const uint Height = 90;
        var random = new Random(11);
        var camera = new Camera();
        Matrix4x4 viewProj = camera.View * camera.Projection(Width / (float)Height);
        int hidden = 0;
        int shown = 0;
        for (int scene = 0; scene < 6; scene++)
        {
            float[] depth = RandomDepth(random, Width, Height, 25);
            float[][] pyramid = OcclusionMath.Build(depth, Width, Height);
            for (int i = 0; i < 1500; i++)
            {
                // A box somewhere in front of the camera (-z), from close to far; some cross the near plane, some are off to the side.
                var center = new Vector3(((float)random.NextDouble() - 0.5f) * 30f, ((float)random.NextDouble() - 0.5f) * 20f, -0.05f - ((float)random.NextDouble() * 60f));
                var extents = new Vector3(0.05f + ((float)random.NextDouble() * 3f), 0.05f + ((float)random.NextDouble() * 3f), 0.05f + ((float)random.NextDouble() * 3f));
                if (!OcclusionMath.IsOccluded(center, extents, Vector3.Zero, viewProj, camera.Near, pyramid, Width, Height))
                {
                    shown++;
                    continue;
                }

                hidden++;

                // The box's nearest depth, and the part of the image its corners span: no pixel there may be farther than the box (the box's own pixels are a part of it).
                float nearest = 0f;
                Vector2 min = new(float.MaxValue);
                Vector2 max = new(float.MinValue);
                for (int corner = 0; corner < 8; corner++)
                {
                    var sign = new Vector3((corner & 1) != 0 ? 1f : -1f, (corner & 2) != 0 ? 1f : -1f, (corner & 4) != 0 ? 1f : -1f);
                    Vector4 clip = Vector4.Transform(new Vector4(center + (sign * extents), 1f), viewProj);
                    Assert.True(clip.W >= camera.Near, "a box with a corner in front of the near plane is never hidden");
                    nearest = MathF.Max(nearest, clip.Z / clip.W);
                    var uv = new Vector2((clip.X / clip.W * 0.5f) + 0.5f, (clip.Y / clip.W * 0.5f) + 0.5f);
                    min = Vector2.Min(min, uv);
                    max = Vector2.Max(max, uv);
                }

                for (uint y = 0; y < Height; y++)
                {
                    for (uint x = 0; x < Width; x++)
                    {
                        var centerOfPixel = new Vector2((x + 0.5f) / Width, (y + 0.5f) / Height);
                        if (centerOfPixel.X >= min.X && centerOfPixel.X <= max.X && centerOfPixel.Y >= min.Y && centerOfPixel.Y <= max.Y)
                        {
                            Assert.True(nearest < depth[(y * Width) + x], $"pixel ({x},{y}) holds depth {depth[(y * Width) + x]}, not nearer than the hidden box's {nearest}");
                        }
                    }
                }
            }
        }

        Assert.True(hidden > 100 && shown > 100, $"{hidden} hidden and {shown} shown: the scenes should have both");
    }

    [Fact]
    public void AnythingCloseToTheCameraOrOffTheImageIsNeverHidden()
    {
        var camera = new Camera();
        Matrix4x4 viewProj = camera.View * camera.Projection(16f / 9f);
        float[] depth = new float[64 * 36];
        Array.Fill(depth, 0.9f);       // a wall right in front of the camera
        float[][] pyramid = OcclusionMath.Build(depth, 64, 36);

        // Far behind the wall: hidden. With a corner in front of the near plane, or off to the side, or behind the camera: not.
        Assert.True(OcclusionMath.IsOccluded(new Vector3(0, 0, -50), new Vector3(1), Vector3.Zero, viewProj, camera.Near, pyramid, 64, 36));
        Assert.False(OcclusionMath.IsOccluded(new Vector3(0, 0, -1), new Vector3(2), Vector3.Zero, viewProj, camera.Near, pyramid, 64, 36));
        Assert.False(OcclusionMath.IsOccluded(new Vector3(500, 0, -50), new Vector3(1), Vector3.Zero, viewProj, camera.Near, pyramid, 64, 36));
        Assert.False(OcclusionMath.IsOccluded(new Vector3(0, 0, 50), new Vector3(1), Vector3.Zero, viewProj, camera.Near, pyramid, 64, 36));

        // A box that is hardly behind what is in front of it is not hidden (the margin for rounding), a clearly farther one is.
        float wallDistance = camera.Near / 0.9f;
        Assert.False(OcclusionMath.IsOccluded(new Vector3(0, 0, -wallDistance - 1f), new Vector3(0.0005f, 0.0005f, 1f - 0.0001f), Vector3.Zero, viewProj, camera.Near, pyramid, 64, 36));
    }
}
