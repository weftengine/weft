using System;
using System.IO;
using System.Numerics;
using System.Text;

namespace Weft.Content.Tests;

/// <summary>Radiance pictures made by the tests: flat or run-length encoded by row.</summary>
internal static class HdrBytes
{
    public static byte[] Header(int width, int height, string sizeLine = "") =>
        Encoding.ASCII.GetBytes("#?RADIANCE\n# made by a test\nFORMAT=32-bit_rle_rgbe\n\n" + (sizeLine.Length > 0 ? sizeLine : $"-Y {height} +X {width}") + "\n");

    public static byte[] Picture(int width, int height, Func<int, int, Vector3> colour, bool runLength = true)
    {
        using var stream = new MemoryStream();
        stream.Write(Header(width, height));
        var row = new byte[width * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                Encode(colour(x, y), row.AsSpan(x * 4, 4));
            }

            if (!runLength || width < 8)
            {
                stream.Write(row);
                continue;
            }

            stream.Write([2, 2, (byte)(width >> 8), (byte)width]);
            for (int channel = 0; channel < 4; channel++)
            {
                for (int x = 0; x < width;)
                {
                    int run = 1;
                    while (x + run < width && run < 127 && row[(x + run) * 4 + channel] == row[x * 4 + channel])
                    {
                        run++;
                    }

                    if (run > 2)
                    {
                        stream.WriteByte((byte)(128 + run));
                        stream.WriteByte(row[x * 4 + channel]);
                        x += run;
                        continue;
                    }

                    int count = Math.Min(width - x, 3);
                    stream.WriteByte((byte)count);
                    for (int i = 0; i < count; i++)
                    {
                        stream.WriteByte(row[(x + i) * 4 + channel]);
                    }

                    x += count;
                }
            }
        }

        return stream.ToArray();
    }

    // The shared exponent is the one of the brightest channel.
    private static void Encode(Vector3 colour, Span<byte> into)
    {
        float brightest = Math.Max(colour.X, Math.Max(colour.Y, colour.Z));
        if (brightest < 1e-32f)
        {
            into.Clear();
            return;
        }

        int exponent = MathF.ILogB(brightest) + 1;
        float scale = MathF.ScaleB(1f, 8 - exponent);
        into[0] = (byte)(colour.X * scale);
        into[1] = (byte)(colour.Y * scale);
        into[2] = (byte)(colour.Z * scale);
        into[3] = (byte)(exponent + 128);
    }
}
