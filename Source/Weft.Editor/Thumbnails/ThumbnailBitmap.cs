using System;
using Weft.Content;
using Weft.Core.Graphics;

namespace Weft.Editor.Thumbnails;

/// <summary>
/// A small picture on the CPU, four bytes a pixel (red, green, blue, alpha, not premultiplied), made from an image's pixels by <see cref="Fit"/> and <see cref="FromTexture"/>: what a thumbnail of an image is
/// before it is put on the GPU. Pure code, no GPU.
/// </summary>
public sealed class ThumbnailBitmap
{
    /// <summary>
    /// The most pixels of the source an image thumbnail reads: a bigger image is refused, from its header and before anything is decoded (<see cref="ProjectThumbnailContent"/>), rather than decoded (a picture of
    /// 16384 x 16384 pixels is a gigabyte, and the decoder holds it twice for a moment). 8192 x 8192 is 256 MB.
    /// </summary>
    public const long MaxSourcePixels = 8192L * 8192L;

    /// <summary>A bitmap of <paramref name="width"/> x <paramref name="height"/> pixels over <paramref name="rgba"/> (not copied).</summary>
    /// <exception cref="ArgumentException">The size is not at least 1 x 1, or the bytes are not four per pixel.</exception>
    public ThumbnailBitmap(int width, int height, byte[] rgba)
    {
        ArgumentNullException.ThrowIfNull(rgba);
        if (width < 1 || height < 1 || rgba.Length != checked(width * height * 4))
        {
            throw new ArgumentException($"A {width}x{height} bitmap has {(long)width * height * 4} bytes, not {rgba.Length}.", nameof(rgba));
        }

        Width = width;
        Height = height;
        Rgba = rgba;
    }

    /// <summary>The width in pixels.</summary>
    public int Width { get; }

    /// <summary>The height in pixels.</summary>
    public int Height { get; }

    /// <summary>The pixels, row by row from the top, four bytes each.</summary>
    public byte[] Rgba { get; }

    /// <summary>The bytes the bitmap takes (what a GPU copy of it costs too).</summary>
    public long Bytes => Rgba.Length;

    /// <summary>
    /// The size an image of <paramref name="width"/> x <paramref name="height"/> fits in a square of <paramref name="size"/> pixels at: the longer side is <paramref name="size"/> (or the image's own when it is smaller:
    /// a small icon is not blown up), the other follows the aspect, and neither is less than one.
    /// </summary>
    public static (int Width, int Height) FitSize(int width, int height, int size)
    {
        if (width <= 0 || height <= 0 || size <= 0)
        {
            return (1, 1);
        }

        if (width <= size && height <= size)
        {
            return (width, height);
        }

        double scale = (double)size / Math.Max(width, height);
        return (Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
    }

    /// <summary>
    /// The pixels <paramref name="rgba"/> of an image of <paramref name="width"/> x <paramref name="height"/> made to fit <paramref name="size"/> (<see cref="FitSize"/>) with a box filter: each pixel of the result
    /// is the mean of the pixels of the source it covers, weighted by their alpha so that a transparent pixel does not darken its neighbours. An image that already fits is copied as it is.
    /// </summary>
    /// <exception cref="ArgumentException">The bytes are not four per pixel.</exception>
    public static ThumbnailBitmap Fit(int width, int height, ReadOnlySpan<byte> rgba, int size)
    {
        if (width < 1 || height < 1 || rgba.Length != checked(width * height * 4))
        {
            throw new ArgumentException($"A {width}x{height} image has {(long)width * height * 4} bytes, not {rgba.Length}.", nameof(rgba));
        }

        (int targetWidth, int targetHeight) = FitSize(width, height, size);
        if (targetWidth == width && targetHeight == height)
        {
            return new ThumbnailBitmap(width, height, rgba.ToArray());
        }

        byte[] result = new byte[targetWidth * targetHeight * 4];
        for (int y = 0; y < targetHeight; y++)
        {
            int fromY = (int)((long)y * height / targetHeight);
            int toY = Math.Max(fromY + 1, (int)((long)(y + 1) * height / targetHeight));
            for (int x = 0; x < targetWidth; x++)
            {
                int fromX = (int)((long)x * width / targetWidth);
                int toX = Math.Max(fromX + 1, (int)((long)(x + 1) * width / targetWidth));
                double r = 0, g = 0, b = 0, a = 0;
                for (int sy = fromY; sy < toY; sy++)
                {
                    int row = sy * width * 4;
                    for (int sx = fromX; sx < toX; sx++)
                    {
                        int i = row + (sx * 4);
                        double alpha = rgba[i + 3];
                        r += rgba[i] * alpha;
                        g += rgba[i + 1] * alpha;
                        b += rgba[i + 2] * alpha;
                        a += alpha;
                    }
                }

                int count = (toX - fromX) * (toY - fromY);
                int o = ((y * targetWidth) + x) * 4;
                if (a > 0)
                {
                    result[o] = (byte)Math.Clamp((int)Math.Round(r / a), 0, 255);
                    result[o + 1] = (byte)Math.Clamp((int)Math.Round(g / a), 0, 255);
                    result[o + 2] = (byte)Math.Clamp((int)Math.Round(b / a), 0, 255);
                    result[o + 3] = (byte)Math.Clamp((int)Math.Round(a / count), 0, 255);
                }
            }
        }

        return new ThumbnailBitmap(targetWidth, targetHeight, result);
    }

    /// <summary>
    /// The thumbnail of a decoded texture: the smallest of its mip levels that is still at least <paramref name="size"/> on the long side (or the whole picture when none is), made to fit by <see cref="Fit"/>. The
    /// texture has to hold plain RGBA8 texels, which is what the loader gives for images and for a texture it transcoded with no GPU formats (<see cref="TextureCaps.None"/>).
    /// </summary>
    /// <exception cref="ContentException">The texture is block-compressed (the preview reads plain pixels), or too big to decode (<see cref="MaxSourcePixels"/>).</exception>
    public static ThumbnailBitmap FromTexture(TextureData texture, int size)
    {
        ArgumentNullException.ThrowIfNull(texture);
        if (texture.Format is not (PixelFormat.R8G8B8A8Unorm or PixelFormat.R8G8B8A8Srgb))
        {
            throw new ContentException($"The texture '{texture.Name}' is stored as {texture.Format}, which the preview does not read (it needs plain pixels).");
        }

        if ((long)texture.Width * texture.Height > MaxSourcePixels)
        {
            throw new ContentException($"The texture '{texture.Name}' is {texture.Width}x{texture.Height} pixels, more than a preview decodes.");
        }

        int level = 0;
        for (int i = 1; i < texture.LevelCount; i++)
        {
            if (Math.Max(texture.Width >> i, texture.Height >> i) >= size)
            {
                level = i;
            }
        }

        int width = Math.Max(1, texture.Width >> level);
        int height = Math.Max(1, texture.Height >> level);
        return Fit(width, height, texture.Mips[level], size);
    }
}
