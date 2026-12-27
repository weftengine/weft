using System;

namespace Weft.Content.Terrain;

/// <summary>
/// Heightmaps that come from, and go to, other tools: a grey PNG of 16 bits (what terrain tools export) or of 8 bits, in any size up to <see cref="Png16.MaxSide"/> pixels a side, resampled to the samples of a terrain; and a terrain's heights as a 16-bit grey PNG.
/// </summary>
public static class TerrainHeightmaps
{
    /// <summary>
    /// Reads a grey PNG and resamples it, bilinearly, to <paramref name="samples"/> x <paramref name="samples"/> heights: a 16-bit grey image is used as it is, an 8-bit one (or one with colour: its red channel) is spread over the
    /// 16-bit range (255 becomes 65535). Row 0 of the image is the terrain's -z edge. An image of exactly the terrain's size is returned as it is.
    /// </summary>
    /// <param name="name">What to call the file in errors.</param>
    /// <param name="file">The bytes of the PNG.</param>
    /// <param name="samples">The heights along a side of the terrain, see <see cref="TerrainAsset.IsValidSamples"/>.</param>
    /// <exception cref="ContentException">The file is not an image the engine reads, or it is too large.</exception>
    public static ushort[] Import(string name, ReadOnlySpan<byte> file, int samples)
    {
        ArgumentNullException.ThrowIfNull(name);
        ushort[] source;
        int width;
        int height;
        if (Png16.IsSixteenBitGrey(file, out _, out _))
        {
            source = Png16.Decode(name, file, out width, out height);
        }
        else
        {
            if (ImageDecoder.TryReadSize(file, out int w, out int h) && (w > Png16.MaxSide || h > Png16.MaxSide))
            {
                throw new ContentException($"'{name}' is {w}x{h} pixels; a heightmap is read up to {Png16.MaxSide}x{Png16.MaxSide}.");
            }

            byte[] rgba = ImageDecoder.DecodeRgba8(name, file, out width, out height);
            source = new ushort[width * height];
            for (int i = 0; i < source.Length; i++)
            {
                source[i] = (ushort)(rgba[i * 4] * 257);
            }
        }

        return Resample(source, width, height, samples);
    }

    /// <summary>
    /// Resamples a heightmap of <paramref name="width"/> x <paramref name="height"/> values to <paramref name="samples"/> x <paramref name="samples"/> with bilinear filtering, the corners of the two grids on each other
    /// (the first and last sample of a row are the first and last value of the source's row).
    /// </summary>
    /// <param name="source">The values, row by row.</param>
    /// <param name="width">The width of the source.</param>
    /// <param name="height">The height of the source.</param>
    /// <param name="samples">The size of the result, along a side.</param>
    public static ushort[] Resample(ReadOnlySpan<ushort> source, int width, int height, int samples)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(samples, 2);
        if (source.Length != width * height)
        {
            throw new ArgumentException($"{width}x{height} values need {width * height} numbers, got {source.Length}.", nameof(source));
        }

        if (width == samples && height == samples)
        {
            return source.ToArray();
        }

        var result = new ushort[samples * samples];
        for (int z = 0; z < samples; z++)
        {
            float v = height == 1 ? 0f : z * (height - 1) / (float)(samples - 1);
            int z0 = Math.Min((int)v, height - 1);
            int z1 = Math.Min(z0 + 1, height - 1);
            float fz = v - z0;
            for (int x = 0; x < samples; x++)
            {
                float u = width == 1 ? 0f : x * (width - 1) / (float)(samples - 1);
                int x0 = Math.Min((int)u, width - 1);
                int x1 = Math.Min(x0 + 1, width - 1);
                float fx = u - x0;
                float top = source[(z0 * width) + x0] + ((source[(z0 * width) + x1] - source[(z0 * width) + x0]) * fx);
                float bottom = source[(z1 * width) + x0] + ((source[(z1 * width) + x1] - source[(z1 * width) + x0]) * fx);
                result[(z * samples) + x] = (ushort)Math.Clamp((int)MathF.Round(top + ((bottom - top) * fz)), 0, ushort.MaxValue);
            }
        }

        return result;
    }

    /// <summary>The heights of <paramref name="data"/> as the bytes of a 16-bit grey PNG (the file the terrain keeps its heights in, which other tools read).</summary>
    /// <param name="data">The ground.</param>
    public static byte[] Export(TerrainData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        return Png16.Encode(data.Samples, data.Samples, data.Heights);
    }
}
