using System;
using System.Collections.Generic;
using System.Linq;
using Weft.Content.Assets;
using Weft.Editor.Thumbnails;

namespace Weft.Editor.Preview;

/// <summary>What the preview area shows of an asset.</summary>
public enum PreviewKind
{
    /// <summary>Nothing of its own: the icon of its kind.</summary>
    None,

    /// <summary>An image: the texture, with a channel toggle and a mip level.</summary>
    Image,

    /// <summary>A model: drawn by the thumbnail renderer at a larger size.</summary>
    Model,

    /// <summary>A sound: its length, loop, loudness and (for samples the file holds) its waveform, from the imported file.</summary>
    Sound,

    /// <summary>A material (<c>.wmat</c>): drawn by the thumbnail renderer as a preview sphere.</summary>
    Material,
}

/// <summary>Which channels of an image the preview shows.</summary>
public enum PreviewChannels
{
    /// <summary>Colour and alpha, as the image is: transparent parts show what is behind them.</summary>
    Rgba,

    /// <summary>Colour only: alpha is ignored (every pixel opaque).</summary>
    Rgb,

    /// <summary>The red channel as grey.</summary>
    Red,

    /// <summary>The green channel as grey.</summary>
    Green,

    /// <summary>The blue channel as grey.</summary>
    Blue,

    /// <summary>The alpha channel as grey (white is opaque).</summary>
    Alpha,
}

/// <summary>Which kind of preview an asset gets, and what its pixels become for a channel: both pure, so tests need no GPU.</summary>
public static class PreviewKinds
{
    /// <summary>The preview of the file at <paramref name="path"/>, from the table of formats (<see cref="AssetFormats"/>): an image, a model, a sound, or none.</summary>
    public static PreviewKind Of(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        AssetFormat? format = AssetFormats.Find(path);
        if (format is null)
        {
            return PreviewKind.None;
        }

        if (format.AssetType == "sound")
        {
            return PreviewKind.Sound;
        }

        return AssetThumbnails.KindOf(format) switch
        {
            ThumbnailKind.Image => PreviewKind.Image,
            ThumbnailKind.Model => PreviewKind.Model,
            ThumbnailKind.Material => PreviewKind.Material,
            _ => PreviewKind.None,
        };
    }

    /// <summary>
    /// The pixels of <paramref name="source"/> as <paramref name="channels"/> shows them: the same picture for <see cref="PreviewChannels.Rgba"/>, every pixel made opaque for <see cref="PreviewChannels.Rgb"/>, and one
    /// channel as grey (opaque) for the others. The source is not changed.
    /// </summary>
    public static ThumbnailBitmap Apply(ThumbnailBitmap source, PreviewChannels channels)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (channels == PreviewChannels.Rgba)
        {
            return source;
        }

        byte[] from = source.Rgba;
        byte[] to = new byte[from.Length];
        int channel = channels switch
        {
            PreviewChannels.Red => 0,
            PreviewChannels.Green => 1,
            PreviewChannels.Blue => 2,
            PreviewChannels.Alpha => 3,
            _ => -1,
        };
        for (int i = 0; i < from.Length; i += 4)
        {
            if (channel < 0)
            {
                to[i] = from[i];
                to[i + 1] = from[i + 1];
                to[i + 2] = from[i + 2];
            }
            else
            {
                to[i] = to[i + 1] = to[i + 2] = from[i + channel];
            }

            to[i + 3] = 255;
        }

        return new ThumbnailBitmap(source.Width, source.Height, to);
    }

    /// <summary>
    /// The highest and lowest sample of each of <paramref name="columns"/> equal parts of 16-bit samples (little-endian, <paramref name="channels"/> interleaved, channels averaged), as pairs <c>min, max</c> from -1 to 1:
    /// what a waveform is drawn from. A sound that is shorter than the columns has fewer pairs filled; the rest are 0.
    /// </summary>
    public static float[] Waveform(ReadOnlySpan<byte> pcm16, int channels, int columns)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(channels, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(columns, 1);
        long frames = pcm16.Length / (2L * channels);
        float[] peaks = new float[columns * 2];
        if (frames == 0)
        {
            return peaks;
        }

        for (int c = 0; c < columns; c++)
        {
            long from = frames * c / columns;
            long to = Math.Max(from + 1, frames * (c + 1) / columns);
            float low = 1f, high = -1f;
            for (long f = from; f < to && f < frames; f++)
            {
                float sum = 0;
                for (int ch = 0; ch < channels; ch++)
                {
                    int at = (int)(((f * channels) + ch) * 2);
                    sum += (short)(pcm16[at] | (pcm16[at + 1] << 8)) / 32768f;
                }

                float sample = sum / channels;
                low = Math.Min(low, sample);
                high = Math.Max(high, sample);
            }

            peaks[c * 2] = low > high ? 0 : low;
            peaks[(c * 2) + 1] = low > high ? 0 : high;
        }

        return peaks;
    }

    /// <summary>The seconds as a person reads them: <c>0.42 s</c>, <c>3.5 s</c>, <c>2:05</c>.</summary>
    public static string Duration(double seconds) => seconds switch
    {
        < 10 => $"{seconds:0.00} s",
        < 60 => $"{seconds:0.0} s",
        _ => $"{(int)(seconds / 60)}:{(int)(seconds % 60):00}",
    };
}

