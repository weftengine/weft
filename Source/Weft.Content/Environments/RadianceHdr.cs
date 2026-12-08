using System;
using System.Globalization;
using System.Numerics;
using System.Text;

namespace Weft.Content.Environments;

/// <summary>A high dynamic range image as its file holds it: four bytes a pixel (three mantissas and a shared exponent), the top row first.</summary>
public sealed class HdrImage
{
    private readonly byte[] _rgbe;

    internal HdrImage(int width, int height, byte[] rgbe)
    {
        Width = width;
        Height = height;
        _rgbe = rgbe;
    }

    /// <summary>The width in pixels.</summary>
    public int Width { get; }

    /// <summary>The height in pixels.</summary>
    public int Height { get; }

    /// <summary>The linear colour of a pixel.</summary>
    public Vector3 Pixel(int x, int y)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)x, (uint)Width, nameof(x));
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)y, (uint)Height, nameof(y));
        ReadOnlySpan<byte> p = _rgbe.AsSpan((y * Width + x) * 4, 4);
        if (p[3] == 0)
        {
            return Vector3.Zero;
        }

        float scale = MathF.ScaleB(1f, p[3] - (128 + 8));
        return new Vector3(p[0] * scale, p[1] * scale, p[2] * scale);
    }
}

/// <summary>
/// Reads Radiance pictures (<c>.hdr</c>): the header, then the pixels as <c>32-bit_rle_rgbe</c>, run-length encoded by row (the form every tool writes) or flat. Not read: the XYZE colour space, the old run-length
/// form, and images whose rows are not from left to right. <c>EXPOSURE</c> and <c>COLORCORR</c> lines are ignored: the values are the file's own, and what they are in cd/m2 is said where the image is used.
/// </summary>
/// <remarks>The file is untrusted: its size is checked against the limits and its pixels are walked to the end before anything is allocated for them.</remarks>
public static class RadianceHdr
{
    /// <summary>The widest a picture may be.</summary>
    public const int MaxWidth = 16384;

    /// <summary>The tallest a picture may be.</summary>
    public const int MaxHeight = 8192;

    /// <summary>The most pixels a picture may have: an 8192x4096 panorama.</summary>
    public const long MaxPixels = 8192L * 4096;

    /// <summary>The longest header, up to and including the line that says the size.</summary>
    public const int MaxHeaderBytes = 64 * 1024;

    /// <summary>The picture in <paramref name="bytes"/>.</summary>
    /// <exception cref="ContentException">It is not a Radiance picture this reads, is over a limit, or is cut short.</exception>
    public static HdrImage Read(string name, ReadOnlySpan<byte> bytes)
    {
        (int width, int height, bool bottomUp, int start) = ReadHeader(name, bytes);
        ReadOnlySpan<byte> data = bytes[start..];

        // A first walk over the pixels with nowhere to put them: a file that is cut short or whose runs do not add up is refused before the picture is allocated.
        ReadPixels(name, data, width, height, default);
        var rgbe = new byte[width * height * 4];
        ReadPixels(name, data, width, height, rgbe);
        if (bottomUp)
        {
            var row = new byte[width * 4];
            for (int y = 0; y < height / 2; y++)
            {
                Span<byte> top = rgbe.AsSpan(y * width * 4, width * 4);
                Span<byte> bottom = rgbe.AsSpan((height - 1 - y) * width * 4, width * 4);
                top.CopyTo(row);
                bottom.CopyTo(top);
                row.CopyTo(bottom);
            }
        }

        return new HdrImage(width, height, rgbe);
    }

    private static (int Width, int Height, bool BottomUp, int Start) ReadHeader(string name, ReadOnlySpan<byte> bytes)
    {
        ReadOnlySpan<byte> head = bytes[..Math.Min(bytes.Length, MaxHeaderBytes)];
        int at = 0;
        string first = Line(name, head, ref at);
        if (first is not ("#?RADIANCE" or "#?RGBE"))
        {
            throw Wrong(name, "is not a Radiance picture (it does not start with #?RADIANCE)");
        }

        bool format = false;
        while (true)
        {
            string line = Line(name, head, ref at);
            if (line.Length == 0)
            {
                break;
            }

            if (line.StartsWith("FORMAT=", StringComparison.Ordinal))
            {
                if (line["FORMAT=".Length..].Trim() != "32-bit_rle_rgbe")
                {
                    throw Wrong(name, "is not in the 32-bit_rle_rgbe format (XYZE pictures are not read)");
                }

                format = true;
            }
        }

        if (!format)
        {
            throw Wrong(name, "does not say its FORMAT");
        }

        string[] size = Line(name, head, ref at).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (size.Length != 4 || size[0] is not ("-Y" or "+Y") || size[2] != "+X"
            || !int.TryParse(size[1], NumberStyles.None, CultureInfo.InvariantCulture, out int height)
            || !int.TryParse(size[3], NumberStyles.None, CultureInfo.InvariantCulture, out int width))
        {
            throw Wrong(name, "has no size line this reads (-Y height +X width)");
        }

        if (width < 1 || width > MaxWidth || height < 1 || height > MaxHeight || (long)width * height > MaxPixels)
        {
            throw Wrong(name, $"is {width}x{height} pixels; a picture is at most {MaxWidth} wide, {MaxHeight} tall and {MaxPixels} pixels");
        }

        return (width, height, size[0] == "+Y", at);
    }

    private static string Line(string name, ReadOnlySpan<byte> head, ref int at)
    {
        int length = head[at..].IndexOf((byte)'\n');
        if (length < 0)
        {
            throw Wrong(name, head.Length >= MaxHeaderBytes ? $"has a header of more than {MaxHeaderBytes} bytes" : "is cut short in its header");
        }

        ReadOnlySpan<byte> line = head.Slice(at, length);
        at += length + 1;
        return Encoding.Latin1.GetString(line).TrimEnd('\r');
    }

    // Walks the rows; writes them when there is somewhere to (an empty destination only checks).
    private static void ReadPixels(string name, ReadOnlySpan<byte> data, int width, int height, Span<byte> destination)
    {
        int at = 0;
        bool encoded = width is >= 8 and <= 0x7fff && StartsRow(data, width);
        if (!encoded)
        {
            long needed = (long)width * height * 4;
            if (data.Length < needed)
            {
                throw Cut(name);
            }

            for (int i = 0; i < needed; i += 4)
            {
                // A pixel of mantissas 1, 1, 1 is the old run marker and cannot be a colour: an encoded colour's largest mantissa is at least 128 (or the pixel is all zero).
                if (data[i] == 1 && data[i + 1] == 1 && data[i + 2] == 1)
                {
                    throw Wrong(name, "uses the old run-length encoding, which is not read; save it again with a newer tool");
                }
            }

            if (!destination.IsEmpty)
            {
                data[..(int)needed].CopyTo(destination);
            }

            return;
        }

        for (int y = 0; y < height; y++)
        {
            if (data.Length - at < 4)
            {
                throw Cut(name);
            }

            if (!StartsRow(data[at..], width))
            {
                throw Wrong(name, $"has a row ({y}) that is not run-length encoded like the others");
            }

            at += 4;
            for (int channel = 0; channel < 4; channel++)
            {
                for (int x = 0; x < width;)
                {
                    if (at >= data.Length)
                    {
                        throw Cut(name);
                    }

                    int count = data[at++];
                    bool run = count > 128;
                    count = run ? count - 128 : count;
                    if (count == 0 || count > width - x)
                    {
                        throw Wrong(name, $"has a run in row {y} that does not fit the row");
                    }

                    int bytesNeeded = run ? 1 : count;
                    if (data.Length - at < bytesNeeded)
                    {
                        throw Cut(name);
                    }

                    if (!destination.IsEmpty)
                    {
                        for (int i = 0; i < count; i++)
                        {
                            destination[(y * width + x + i) * 4 + channel] = data[run ? at : at + i];
                        }
                    }

                    at += bytesNeeded;
                    x += count;
                }
            }
        }
    }

    private static bool StartsRow(ReadOnlySpan<byte> data, int width) => data.Length >= 4 && data[0] == 2 && data[1] == 2 && ((data[2] << 8) | data[3]) == width;

    private static ContentException Cut(string name) => Wrong(name, "is cut short: it has fewer pixels than its size line says");

    private static ContentException Wrong(string name, string what) => new($"'{name}' {what}.");
}
