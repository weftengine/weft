using Weft.Core.Graphics;
using System;
using System.Collections.Generic;
using Weft.Interop;
using Weft.Native.Stb;

namespace Weft.Content;

/// <summary>Decodes PNG, JPEG, BMP, TGA and the other formats stb_image reads into RGBA8 textures with a full mip chain.</summary>
public static unsafe class ImageDecoder
{
    private static readonly float[] s_srgbToLinear = BuildSrgbToLinear();

    /// <summary>The largest <c>maxSize</c> an import setting takes.</summary>
    public const int LargestMaxSize = 16384;

    /// <summary>The most pixels an image that is decoded while the game runs may have: those of a texture of the largest size, 16384 x 16384.</summary>
    public const long MaxPixels = 16384L * 16384L;

    /// <summary>
    /// The size an image of <paramref name="width"/> x <paramref name="height"/> has once its longest side is at most <paramref name="maxSize"/>: the same when it already is (or <paramref name="maxSize"/> is 0 or less, which
    /// means no limit), else the longest side is <paramref name="maxSize"/> and the other keeps the aspect ratio (rounded, and at least 1).
    /// </summary>
    public static (int Width, int Height) FitSize(int width, int height, int maxSize)
    {
        int longest = Math.Max(width, height);
        if (maxSize <= 0 || longest <= maxSize)
        {
            return (width, height);
        }

        static int Scaled(int side, int longest, int maxSize) => Math.Max(1, (int)Math.Round((double)side * maxSize / longest, MidpointRounding.AwayFromZero));
        return width >= height ? (maxSize, Scaled(height, width, maxSize)) : (Scaled(width, height, maxSize), maxSize);
    }

    /// <summary>
    /// Decodes an image file to RGBA8. <paramref name="srgb"/> says what the colors mean: sRGB for base color and emissive textures, linear for the rest.
    /// An image whose longest side is over <paramref name="maxSize"/> (0: no limit) is made smaller before its mips are built (<see cref="Downscale"/>), so a big image is never kept at full size with a chain on top of it.
    /// One of more than <paramref name="maxPixels"/> pixels is refused from its header, before a pixel is allocated: a small file can claim a picture that no memory holds.
    /// </summary>
    /// <exception cref="ContentException">The file is not an image that can be decoded, or is too big.</exception>
    public static TextureData Decode(string name, ReadOnlySpan<byte> file, bool srgb, SamplerData sampler, bool generateMips = true, int maxSize = 0, long maxPixels = MaxPixels)
    {
        if (TryReadSize(file, out int width, out int height) && (long)width * height > maxPixels)
        {
            throw new ContentException($"Texture '{name}' is {width}x{height} pixels, more than is read here ({maxPixels}).");
        }

        using PixelPyramid pyramid = DecodePyramid(name, file, srgb, generateMips, maxSize);
        return new TextureData(name, srgb ? PixelFormat.R8G8B8A8Srgb : PixelFormat.R8G8B8A8Unorm, pyramid.Width, pyramid.Height, pyramid.ToArrays(), srgb, sampler);
    }

    /// <summary>
    /// <see cref="Decode"/> with the levels in one block of native memory (<see cref="PixelPyramid"/>), the form the importer encodes from: what is decoded is made smaller and its mips are built straight into the block, and
    /// the decoder's own copy of the image is freed before this returns, so a 4K picture is in memory only for as long as it takes to make the size it is kept at.
    /// With <paramref name="alphaCutoff"/> the mips keep the image's alpha coverage (<see cref="KeepAlphaCoverage"/>).
    /// </summary>
    internal static PixelPyramid DecodePyramid(string name, ReadOnlySpan<byte> file, bool srgb, bool generateMips, int maxSize, float? alphaCutoff = null)
    {
        int width;
        int height;
        int channels;
        byte* pixels;
        fixed (byte* data = file)
        {
            pixels = Stbi.LoadFromMemory(data, file.Length, &width, &height, &channels, Stbi.RgbAlpha);
        }

        if (pixels is null)
        {
            throw new ContentException($"Texture '{name}' could not be decoded: {Utf8.FromPointer(Stbi.FailureReason())}");
        }

        PixelPyramid pyramid;
        try
        {
            var source = new ReadOnlySpan<byte>(pixels, checked(width * height * 4));
            (int fitWidth, int fitHeight) = FitSize(width, height, maxSize);
            pyramid = new PixelPyramid(fitWidth, fitHeight, generateMips ? PixelPyramid.FullChain(fitWidth, fitHeight) : 1);
            try
            {
                if (fitWidth != width || fitHeight != height)
                {
                    Downscale(source, width, height, pyramid.Level(0), fitWidth, fitHeight, srgb);
                }
                else
                {
                    source.CopyTo(pyramid.Level(0));
                }
            }
            catch
            {
                pyramid.Dispose();
                throw;
            }
        }
        finally
        {
            Stbi.ImageFree(pixels);
        }

        BuildMipChain(pyramid, srgb);
        if (alphaCutoff is { } cutoff)
        {
            KeepAlphaCoverage(pyramid, cutoff);
        }

        return pyramid;
    }

    /// <summary>
    /// Decodes an image file to RGBA8 pixels, top row first, with no mips and no colour conversion: what a map of data (a terrain's splat weights, its holes) is read from. A grey image has its grey in red, green and blue
    /// (and 255 alpha); an image with 16 bits a channel is brought to 8.
    /// </summary>
    /// <param name="name">What errors call the image (its path).</param>
    /// <param name="file">The bytes of a PNG, JPEG, BMP, TGA or other file stb_image reads.</param>
    /// <param name="width">The width in pixels.</param>
    /// <param name="height">The height in pixels.</param>
    /// <exception cref="ContentException">The file is not an image that can be decoded.</exception>
    public static byte[] DecodeRgba8(string name, ReadOnlySpan<byte> file, out int width, out int height)
    {
        int w;
        int h;
        int channels;
        byte* pixels;
        fixed (byte* data = file)
        {
            pixels = Stbi.LoadFromMemory(data, file.Length, &w, &h, &channels, Stbi.RgbAlpha);
        }

        if (pixels is null)
        {
            throw new ContentException($"Image '{name}' could not be decoded: {Utf8.FromPointer(Stbi.FailureReason())}");
        }

        try
        {
            width = w;
            height = h;
            return new ReadOnlySpan<byte>(pixels, checked(w * h * 4)).ToArray();
        }
        finally
        {
            Stbi.ImageFree(pixels);
        }
    }

    /// <summary>The size of the image in <paramref name="file"/> from its header alone: nothing is decoded and no pixel is allocated, so that a file that claims a huge picture can be refused first.</summary>
    /// <returns>False when stb_image does not recognize the file or cannot read its header (decoding it fails with the reason).</returns>
    public static bool TryReadSize(ReadOnlySpan<byte> file, out int width, out int height)
    {
        int w = 0;
        int h = 0;
        int channels = 0;
        int ok;
        fixed (byte* data = file)
        {
            ok = Stbi.InfoFromMemory(data, file.Length, &w, &h, &channels);
        }

        width = ok != 0 ? w : 0;
        height = ok != 0 ? h : 0;
        return ok != 0 && w > 0 && h > 0;
    }

    /// <summary>
    /// Makes an RGBA8 image smaller with an area (box) filter: each new pixel is the average of the part of the old image it covers, the pixels at its edges counted by how much of them it covers, so the size need not be a power
    /// of two or a whole fraction of the old one. sRGB colors are averaged in linear light (alpha and linear data as they are), the same as the mip chain. One row of floats is all that is held besides the two images.
    /// </summary>
    /// <param name="rgba">The pixels, <paramref name="width"/> x <paramref name="height"/>, 4 bytes each.</param>
    /// <param name="width">The width of <paramref name="rgba"/>.</param>
    /// <param name="height">The height of <paramref name="rgba"/>.</param>
    /// <param name="newWidth">The new width, 1 to <paramref name="width"/>.</param>
    /// <param name="newHeight">The new height, 1 to <paramref name="height"/>.</param>
    /// <param name="srgb">Whether the colors (not the alpha) are sRGB encoded.</param>
    public static byte[] Downscale(byte[] rgba, int width, int height, int newWidth, int newHeight, bool srgb)
    {
        ArgumentNullException.ThrowIfNull(rgba);
        if (newWidth < 1 || newHeight < 1 || newWidth > width || newHeight > height || rgba.Length != checked(width * height * 4))
        {
            throw new ArgumentException($"A {width}x{height} image cannot be made {newWidth}x{newHeight} (smaller, and 1 pixel or more, are the limits).");
        }

        byte[] result = new byte[checked(newWidth * newHeight * 4)];
        Downscale(rgba, width, height, result, newWidth, newHeight, srgb);
        return result;
    }

    /// <summary><see cref="Downscale(byte[], int, int, int, int, bool)"/> into <paramref name="result"/>, which holds <paramref name="newWidth"/> x <paramref name="newHeight"/> pixels. The sizes are the caller's to have checked.</summary>
    internal static void Downscale(ReadOnlySpan<byte> rgba, int width, int height, Span<byte> result, int newWidth, int newHeight, bool srgb)
    {
        double stepX = (double)width / newWidth;
        double stepY = (double)height / newHeight;
        float[] row = new float[newWidth * 4];
        float[] accumulated = new float[newWidth * 4];
        int outputRow = 0;
        double outputEnd = stepY;      // where the new row ends, in rows of the old image
        double outputWeight = 0;       // how much of the old image's rows went into it so far
        for (int y = 0; y < height; y++)
        {
            // The old row y, reduced along x to the width of the new image (the colors in linear light).
            for (int x = 0; x < newWidth; x++)
            {
                double from = x * stepX;
                double to = Math.Min(from + stepX, width);
                float r = 0;
                float g = 0;
                float b = 0;
                float a = 0;
                for (int i = (int)from; i < to && i < width; i++)
                {
                    float weight = (float)(Math.Min(i + 1, to) - Math.Max(i, from));
                    int at = (y * width + i) * 4;
                    r += Sample(rgba[at], srgb) * weight;
                    g += Sample(rgba[at + 1], srgb) * weight;
                    b += Sample(rgba[at + 2], srgb) * weight;
                    a += rgba[at + 3] / 255f * weight;
                }

                float scale = (float)(1.0 / (to - from));
                row[x * 4] = r * scale;
                row[x * 4 + 1] = g * scale;
                row[x * 4 + 2] = b * scale;
                row[x * 4 + 3] = a * scale;
            }

            // The old row goes into the new row or rows it overlaps, by how much of it each one covers.
            double top = y;
            double bottom = y + 1;
            while (top < bottom && outputRow < newHeight)
            {
                double cut = Math.Min(bottom, outputEnd);
                float weight = (float)(cut - top);
                for (int i = 0; i < accumulated.Length; i++)
                {
                    accumulated[i] += row[i] * weight;
                }

                outputWeight += weight;
                top = cut;
                if (cut >= outputEnd - 1e-9 || y == height - 1)
                {
                    float scale = (float)(1.0 / outputWeight);
                    for (int x = 0; x < newWidth; x++)
                    {
                        int at = (outputRow * newWidth + x) * 4;
                        result[at] = Store(accumulated[x * 4] * scale, srgb);
                        result[at + 1] = Store(accumulated[x * 4 + 1] * scale, srgb);
                        result[at + 2] = Store(accumulated[x * 4 + 2] * scale, srgb);
                        result[at + 3] = Store(accumulated[x * 4 + 3] * scale, false);
                    }

                    Array.Clear(accumulated);
                    outputWeight = 0;
                    outputRow++;
                    outputEnd = Math.Min((outputRow + 1) * stepY, height);
                }
            }
        }

    }

    private static float Sample(byte value, bool encoded) => encoded ? s_srgbToLinear[value] : value / 255f;

    /// <summary>Halves the image down to 1x1 with a box filter. sRGB images are averaged in linear light, which is what the sampler does when it filters.</summary>
    public static IReadOnlyList<byte[]> BuildMipChain(byte[] level0, int width, int height, bool srgb)
    {
        var mips = new List<byte[]> { level0 };
        byte[] source = level0;
        int sourceWidth = width;
        int sourceHeight = height;
        while (sourceWidth > 1 || sourceHeight > 1)
        {
            int destinationWidth = Math.Max(1, sourceWidth / 2);
            int destinationHeight = Math.Max(1, sourceHeight / 2);
            byte[] destination = new byte[destinationWidth * destinationHeight * 4];
            Halve(source, sourceWidth, sourceHeight, destination, destinationWidth, destinationHeight, srgb);
            mips.Add(destination);
            source = destination;
            sourceWidth = destinationWidth;
            sourceHeight = destinationHeight;
        }

        return mips;
    }

    /// <summary>Fills the levels after the first of <paramref name="pyramid"/> from level 0, the same as <see cref="BuildMipChain(byte[], int, int, bool)"/> does.</summary>
    internal static void BuildMipChain(PixelPyramid pyramid, bool srgb)
    {
        int sourceWidth = pyramid.Width;
        int sourceHeight = pyramid.Height;
        for (int level = 1; level < pyramid.LevelCount; level++)
        {
            int destinationWidth = Math.Max(1, sourceWidth / 2);
            int destinationHeight = Math.Max(1, sourceHeight / 2);
            Halve(pyramid.Level(level - 1), sourceWidth, sourceHeight, pyramid.Level(level), destinationWidth, destinationHeight, srgb);
            sourceWidth = destinationWidth;
            sourceHeight = destinationHeight;
        }
    }

    /// <summary>
    /// Scales the alpha of each level after the first so that the share of its pixels an alpha test with <paramref name="cutoff"/> keeps is that of level 0, or the nearest its pixels allow. Averaging alone brings the alpha of
    /// leaves or wires under the cutoff, and they thin out with the distance.
    /// </summary>
    internal static void KeepAlphaCoverage(PixelPyramid pyramid, float cutoff)
    {
        int passes = (int)MathF.Ceiling(cutoff * 255f); // the smallest alpha that the test keeps
        Span<int> counts = stackalloc int[256];
        double kept = Count(pyramid.Level(0), counts, passes) / (double)(pyramid.Level(0).Length / 4);
        if (passes == 0 || kept is 0 or 1)
        {
            return;
        }

        for (int level = 1; level < pyramid.LevelCount; level++)
        {
            Span<byte> pixels = pyramid.Level(level);
            Count(pixels, counts, passes);

            // The alpha from which on the pixels are to be kept: from none of them (256) down, until the share is as near as it gets. Any alpha between the last pixel kept and the first left out would do:
            // the one that changes them least.
            double wanted = kept * (pixels.Length / 4);
            int least = 256;
            int from = 256;
            long above = 0;
            while (from > 1 && Math.Abs(above + counts[from - 1] - wanted) <= Math.Abs(above - wanted))
            {
                int count = counts[--from];
                above += count;
                least = count > 0 ? from : least;
            }

            from = Math.Clamp(passes, from, least);

            for (int i = 3; i < pixels.Length; i += 4)
            {
                pixels[i] = (byte)Math.Min(pixels[i] * passes / from, 255); // rounded down: what is under that alpha stays under the cutoff
            }
        }

        // How many pixels have each alpha, and how many the test keeps.
        static long Count(ReadOnlySpan<byte> pixels, Span<int> counts, int passes)
        {
            counts.Clear();
            for (int i = 3; i < pixels.Length; i += 4)
            {
                counts[pixels[i]]++;
            }

            long kept = 0;
            foreach (int count in counts[passes..])
            {
                kept += count;
            }

            return kept;
        }
    }

    private static void Halve(ReadOnlySpan<byte> source, int sourceWidth, int sourceHeight, Span<byte> destination, int destinationWidth, int destinationHeight, bool srgb)
    {
        for (int y = 0; y < destinationHeight; y++)
        {
            for (int x = 0; x < destinationWidth; x++)
            {
                int x0 = Math.Min(x * 2, sourceWidth - 1);
                int x1 = Math.Min(x * 2 + 1, sourceWidth - 1);
                int y0 = Math.Min(y * 2, sourceHeight - 1);
                int y1 = Math.Min(y * 2 + 1, sourceHeight - 1);
                for (int c = 0; c < 4; c++)
                {
                    // Alpha is never gamma encoded.
                    bool encoded = srgb && c < 3;
                    float sum = Sample(source, sourceWidth, x0, y0, c, encoded) + Sample(source, sourceWidth, x1, y0, c, encoded)
                        + Sample(source, sourceWidth, x0, y1, c, encoded) + Sample(source, sourceWidth, x1, y1, c, encoded);
                    destination[(y * destinationWidth + x) * 4 + c] = Store(sum * 0.25f, encoded);
                }
            }
        }
    }

    private static float Sample(ReadOnlySpan<byte> pixels, int width, int x, int y, int channel, bool encoded)
    {
        byte value = pixels[(y * width + x) * 4 + channel];
        return encoded ? s_srgbToLinear[value] : value / 255f;
    }

    private static byte Store(float value, bool encoded)
    {
        if (encoded)
        {
            value = value <= 0.0031308f ? value * 12.92f : 1.055f * MathF.Pow(value, 1f / 2.4f) - 0.055f;
        }

        return (byte)Math.Clamp((int)MathF.Round(value * 255f), 0, 255);
    }

    private static float[] BuildSrgbToLinear()
    {
        var table = new float[256];
        for (int i = 0; i < 256; i++)
        {
            float c = i / 255f;
            table[i] = c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
        }

        return table;
    }
}
