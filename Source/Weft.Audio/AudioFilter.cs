using System;
using System.Globalization;
using Weft.Reflection;

namespace Weft.Audio;

/// <summary>The kinds of filter a bus can have on its dry path (OpenAL's direct filters).</summary>
public enum AudioFilterType
{
    /// <summary>Takes the high frequencies down: muffled, behind a wall.</summary>
    Lowpass,

    /// <summary>Takes the low frequencies down: thin, tinny.</summary>
    Highpass,

    /// <summary>Takes both ends down: a radio, a telephone.</summary>
    Bandpass,
}

/// <summary>A filter: an overall gain and a gain for the low and the high frequencies, each from 0 to 1.</summary>
public readonly record struct AudioFilter
{
    /// <summary>Makes a filter. A lowpass has no <paramref name="gainLf"/> and a highpass no <paramref name="gainHf"/> (they stay 1).</summary>
    public AudioFilter(AudioFilterType type, float gain = 1, float gainLf = 1, float gainHf = 1)
    {
        Type = type;
        Gain = Check(gain, "gain");
        GainLf = Check(gainLf, "gain_lf");
        GainHf = Check(gainHf, "gain_hf");
        if ((type == AudioFilterType.Lowpass && GainLf != 1) || (type == AudioFilterType.Highpass && GainHf != 1))
        {
            throw new ValueException(type == AudioFilterType.Lowpass ? "a lowpass filter has no 'gain_lf'" : "a highpass filter has no 'gain_hf'");
        }
    }

    /// <summary>The kind of filter.</summary>
    public AudioFilterType Type { get; }

    /// <summary>The overall gain.</summary>
    public float Gain { get; }

    /// <summary>The gain of the low frequencies.</summary>
    public float GainLf { get; }

    /// <summary>The gain of the high frequencies.</summary>
    public float GainHf { get; }

    internal FilterGains Gains => new(Gain, GainLf, GainHf);

    private static float Check(float value, string name) =>
        value is >= 0 and <= 1 ? value : throw new ValueException(string.Create(CultureInfo.InvariantCulture, $"a filter's '{name}' must be between 0 and 1, got {value}"));
}

/// <summary>What a path of a voice is filtered by: filters that stack multiply their gains.</summary>
internal readonly record struct FilterGains(float Gain, float Lf, float Hf)
{
    /// <summary>The quietest a fade in decibels goes to before it reaches nothing (-60 dB).</summary>
    private const float Floor = 0.001f;

    public static readonly FilterGains One = new(1, 1, 1);

    public static FilterGains operator *(FilterGains a, FilterGains b) => new(a.Gain * b.Gain, a.Lf * b.Lf, a.Hf * b.Hf);

    /// <summary>A gain that has faded <paramref name="weight"/> (0 to 1) of the way from 1 to <paramref name="value"/>, evenly in decibels.</summary>
    public static float Faded(float value, float weight) =>
        weight >= 1 ? value : weight <= 0 ? 1 : MathF.Pow(MathF.Max(value, Floor), weight);

    public FilterGains Faded(float weight) => new(Faded(Gain, weight), Faded(Lf, weight), Faded(Hf, weight));
}
