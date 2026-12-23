using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;

namespace Weft.Content.Terrain;

/// <summary>
/// A 16-bit grey PNG (colour type 0, bit depth 16), the file a terrain's heights are kept in and the one other tools export a heightmap as. The writer picks the filter of each row (none, sub, up, average or Paeth)
/// by the usual heuristic, the one whose filtered bytes, taken as signed numbers, add up to the least; the reader undoes all five. Interlaced files are not read. Eight-bit and colour PNGs are not this format:
/// <see cref="IsSixteenBitGrey"/> tells them apart and <see cref="ImageDecoder.DecodeRgba8"/> reads them.
/// </summary>
public static class Png16
{
    /// <summary>The largest width or height read. The most a terrain has is 8193 samples a side; a file that claims more is refused before anything is allocated.</summary>
    public const int MaxSide = 16384;

    private static ReadOnlySpan<byte> Signature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>Encodes <paramref name="samples"/> (<paramref name="width"/> x <paramref name="height"/>, row 0 first, left to right) as a 16-bit grey PNG.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A side is not between 1 and <see cref="MaxSide"/>.</exception>
    /// <exception cref="ArgumentException">The number of samples is not <c>width * height</c>.</exception>
    public static byte[] Encode(int width, int height, ReadOnlySpan<ushort> samples)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(width, MaxSide);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(height, MaxSide);
        if (samples.Length != width * height)
        {
            throw new ArgumentException($"{width}x{height} samples need {width * height} values, got {samples.Length}.", nameof(samples));
        }

        using var output = new MemoryStream();
        output.Write(Signature);
        Span<byte> header = stackalloc byte[13];
        Png.WriteBigEndian(header[..4], (uint)width);
        Png.WriteBigEndian(header[4..8], (uint)height);
        header[8] = 16; // bit depth
        header[9] = 0;  // colour type: grey
        Png.WriteChunk(output, "IHDR"u8, header);

        int stride = width * 2;
        using var raw = new MemoryStream();
        using (var zlib = new ZLibStream(raw, samples.Length > 2049 * 2049 ? CompressionLevel.Fastest : CompressionLevel.Optimal, leaveOpen: true))
        {
            byte[] current = new byte[stride];
            byte[] previous = new byte[stride];
            byte[][] filtered = [new byte[stride], new byte[stride], new byte[stride], new byte[stride], new byte[stride]];
            for (int y = 0; y < height; y++)
            {
                ReadOnlySpan<ushort> row = samples.Slice(y * width, width);
                for (int x = 0; x < width; x++)
                {
                    BinaryPrimitives.WriteUInt16BigEndian(current.AsSpan(x * 2), row[x]);
                }

                int best = 0;
                long bestSum = long.MaxValue;
                for (int filter = 0; filter < 5; filter++)
                {
                    Filter(filter, current, previous, filtered[filter]);
                    long sum = 0;
                    foreach (byte b in filtered[filter])
                    {
                        sum += Math.Abs((int)(sbyte)b);
                    }

                    if (sum < bestSum)
                    {
                        bestSum = sum;
                        best = filter;
                    }
                }

                zlib.WriteByte((byte)best);
                zlib.Write(filtered[best]);
                (current, previous) = (previous, current);
            }
        }

        Png.WriteChunk(output, "IDAT"u8, raw.GetBuffer().AsSpan(0, (int)raw.Length));
        Png.WriteChunk(output, "IEND"u8, []);
        return output.ToArray();
    }

    // The filtered bytes of one row for a filter type; the bytes per pixel are 2.
    private static void Filter(int filter, byte[] row, byte[] above, byte[] result)
    {
        for (int i = 0; i < row.Length; i++)
        {
            int left = i >= 2 ? row[i - 2] : 0;
            int up = above[i];
            int upLeft = i >= 2 ? above[i - 2] : 0;
            int predicted = filter switch
            {
                1 => left,
                2 => up,
                3 => (left + up) / 2,
                4 => Paeth(left, up, upLeft),
                _ => 0,
            };
            result[i] = (byte)(row[i] - predicted);
        }
    }

    private static int Paeth(int left, int up, int upLeft)
    {
        int estimate = left + up - upLeft;
        int distanceLeft = Math.Abs(estimate - left);
        int distanceUp = Math.Abs(estimate - up);
        int distanceUpLeft = Math.Abs(estimate - upLeft);
        return distanceLeft <= distanceUp && distanceLeft <= distanceUpLeft ? left : distanceUp <= distanceUpLeft ? up : upLeft;
    }

    /// <summary>Whether <paramref name="file"/> is a PNG of 16-bit grey samples (and its size), from its header alone.</summary>
    /// <param name="file">The bytes of a file.</param>
    /// <param name="width">The width, or 0 when the file is not a PNG.</param>
    /// <param name="height">The height, or 0 when the file is not a PNG.</param>
    public static bool IsSixteenBitGrey(ReadOnlySpan<byte> file, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (file.Length < 33 || !file[..8].SequenceEqual(Signature) || !file[12..16].SequenceEqual("IHDR"u8))
        {
            return false;
        }

        width = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(file[16..]), int.MaxValue);
        height = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(file[20..]), int.MaxValue);
        return file[24] == 16 && file[25] == 0;
    }

    /// <summary>Decodes a 16-bit grey PNG: the samples row by row, row 0 first.</summary>
    /// <param name="name">What errors call the file (its path).</param>
    /// <param name="file">The bytes of the file.</param>
    /// <param name="width">The width in samples.</param>
    /// <param name="height">The height in samples.</param>
    /// <exception cref="ContentException">The file is not a PNG, is not 16-bit grey, is interlaced, is damaged (a chunk whose CRC is wrong, a stream that is cut short or has more data than the image), or is larger than <see cref="MaxSide"/> a side.</exception>
    public static ushort[] Decode(string name, ReadOnlySpan<byte> file, out int width, out int height)
    {
        if (file.Length < 8 || !file[..8].SequenceEqual(Signature))
        {
            throw new ContentException($"'{name}' is not a PNG file.");
        }

        width = 0;
        height = 0;
        bool header = false;
        bool ended = false;
        using var compressed = new MemoryStream();
        int position = 8;
        while (position + 12 <= file.Length && !ended)
        {
            long length = BinaryPrimitives.ReadUInt32BigEndian(file[position..]);
            if (length > file.Length - position - 12)
            {
                throw new ContentException($"'{name}' is damaged: a PNG chunk is longer than the file.");
            }

            ReadOnlySpan<byte> type = file.Slice(position + 4, 4);
            ReadOnlySpan<byte> data = file.Slice(position + 8, (int)length);
            uint crc = Png.Update(Png.Update(0xFFFFFFFF, type), data) ^ 0xFFFFFFFF;
            if (crc != BinaryPrimitives.ReadUInt32BigEndian(file[(position + 8 + (int)length)..]))
            {
                throw new ContentException($"'{name}' is damaged: the CRC of a PNG chunk ({System.Text.Encoding.ASCII.GetString(type)}) is wrong.");
            }

            if (type.SequenceEqual("IHDR"u8))
            {
                if (data.Length != 13)
                {
                    throw new ContentException($"'{name}' is damaged: its PNG header is {data.Length} bytes, not 13.");
                }

                long w = BinaryPrimitives.ReadUInt32BigEndian(data);
                long h = BinaryPrimitives.ReadUInt32BigEndian(data[4..]);
                if (w is < 1 or > MaxSide || h is < 1 or > MaxSide)
                {
                    throw new ContentException($"'{name}' is {w}x{h}; a 16-bit grey PNG is read up to {MaxSide}x{MaxSide}.");
                }

                if (data[8] != 16 || data[9] != 0)
                {
                    throw new ContentException($"'{name}' is not a 16-bit grey PNG (it has {data[8]} bits and colour type {data[9]}): export the heightmap as 16-bit greyscale.");
                }

                if (data[12] != 0)
                {
                    throw new ContentException($"'{name}' is an interlaced PNG, which is not read: save it without interlacing.");
                }

                width = (int)w;
                height = (int)h;
                header = true;
            }
            else if (!header)
            {
                throw new ContentException($"'{name}' is damaged: its first chunk is not the PNG header.");
            }
            else if (type.SequenceEqual("IDAT"u8))
            {
                compressed.Write(data);
            }
            else if (type.SequenceEqual("IEND"u8))
            {
                ended = true;
            }

            position += 12 + (int)length;
        }

        if (!header || compressed.Length == 0)
        {
            throw new ContentException($"'{name}' is damaged: it has no image data.");
        }

        if (!ended)
        {
            throw new ContentException($"'{name}' is damaged: the file is cut short (it has no end chunk).");
        }

        int stride = width * 2;
        byte[] raw = new byte[checked((stride + 1) * height)];
        try
        {
            using var inflate = new ZLibStream(new MemoryStream(compressed.GetBuffer(), 0, (int)compressed.Length), CompressionMode.Decompress);
            inflate.ReadExactly(raw);
            if (inflate.ReadByte() >= 0)
            {
                throw new ContentException($"'{name}' is damaged: its image data is longer than {width}x{height} samples.");
            }
        }
        catch (EndOfStreamException)
        {
            throw new ContentException($"'{name}' is damaged: its image data is shorter than {width}x{height} samples.");
        }
        catch (InvalidDataException e)
        {
            throw new ContentException($"'{name}' is damaged: its image data does not inflate ({e.Message}).", e);
        }

        var samples = new ushort[width * height];
        for (int y = 0; y < height; y++)
        {
            int rowStart = y * (stride + 1);
            int filter = raw[rowStart];
            Span<byte> row = raw.AsSpan(rowStart + 1, stride);
            ReadOnlySpan<byte> above = y > 0 ? raw.AsSpan(rowStart - stride, stride) : new byte[stride];
            if (filter > 4)
            {
                throw new ContentException($"'{name}' is damaged: row {y} has the filter {filter}, which PNG does not have.");
            }

            for (int i = 0; i < stride; i++)
            {
                int left = i >= 2 ? row[i - 2] : 0;
                int up = above[i];
                int upLeft = i >= 2 ? above[i - 2] : 0;
                int predicted = filter switch
                {
                    1 => left,
                    2 => up,
                    3 => (left + up) / 2,
                    4 => Paeth(left, up, upLeft),
                    _ => 0,
                };
                row[i] = (byte)(row[i] + predicted);
            }

            for (int x = 0; x < width; x++)
            {
                samples[(y * width) + x] = BinaryPrimitives.ReadUInt16BigEndian(row[(x * 2)..]);
            }
        }

        return samples;
    }
}
