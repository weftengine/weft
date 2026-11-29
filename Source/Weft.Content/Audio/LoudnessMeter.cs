using System;
using System.Collections.Generic;

namespace Weft.Content.Audio;

/// <summary>
/// Measures the integrated loudness of a sound in LUFS as ITU-R BS.1770-4 does, which is what EBU R128 and the streaming services go by (not true peak, not loudness range): the samples are weighted by two
/// filters (a high shelf that models the head and a 38 Hz high pass, the filters' corner frequencies as the standard gives them at 48 kHz and the same corners at any rate), the mean square of every 400 ms
/// block (a block starts every 100 ms) is taken, and the blocks that are quieter than -70 LUFS, or than 10 LU under the loudness of the blocks that passed that gate, are left out. Every channel has the weight 1
/// (the engine plays one or two channels). Feed it the samples in pieces with <see cref="Add"/>, then ask for <see cref="Loudness"/>: it holds the energy of every 100 ms, so its memory is a few numbers a second.
/// </summary>
/// <remarks>
/// A sound that is shorter than four hops (400 ms) has no complete block: it is measured as one block, over all of it. The hop is <c>rate / 10</c> frames (whole at 44.1 and 48 kHz and the rates that
/// divide by ten), a block four hops; an incomplete hop at the end is not measured. The result does not depend on the machine: it is computed in double precision in a fixed order.
/// </remarks>
internal sealed class LoudnessMeter
{
    private const double OffsetDb = -0.691;

    private readonly int _channels;
    private readonly int _hop;
    private readonly Biquad[] _shelf;
    private readonly Biquad[] _highPass;
    private readonly List<double> _hops = []; // the energy of each complete hop, per channel: hop * channels values
    private readonly double[] _partial;
    private int _partialFrames;
    private long _frames;
    private float _peak;

    /// <summary>Starts a measurement of a sound of <paramref name="channels"/> channels (1 or 2) at <paramref name="rate"/> Hz.</summary>
    public LoudnessMeter(int channels, int rate)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(channels, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(rate, 1);
        _channels = channels;
        _hop = Math.Max(1, rate / 10);
        _partial = new double[channels];
        _shelf = new Biquad[channels];
        _highPass = new Biquad[channels];
        for (int c = 0; c < channels; c++)
        {
            _shelf[c] = Biquad.HighShelf(rate);
            _highPass[c] = Biquad.HighPass(rate);
        }
    }

    /// <summary>The highest absolute sample added so far (at most what <see cref="WsndInfo"/> allows: a float WAV file can hold infinity).</summary>
    public float Peak => float.IsFinite(_peak) ? Math.Min(_peak, WsndInfo.MaxPeak) : WsndInfo.MaxPeak;

    /// <summary>How many frames were added.</summary>
    public long Frames => _frames;

    /// <summary>Adds <paramref name="frames"/> frames of interleaved samples.</summary>
    public void Add(ReadOnlySpan<float> samples, int frames)
    {
        for (int f = 0; f < frames; f++)
        {
            for (int c = 0; c < _channels; c++)
            {
                float sample = samples[(f * _channels) + c];
                float magnitude = MathF.Abs(sample);
                if (magnitude > _peak)
                {
                    _peak = magnitude;
                }

                double weighted = _highPass[c].Process(_shelf[c].Process(sample));
                _partial[c] += weighted * weighted;
            }

            _frames++;
            if (++_partialFrames == _hop)
            {
                for (int c = 0; c < _channels; c++)
                {
                    _hops.Add(_partial[c]);
                    _partial[c] = 0;
                }

                _partialFrames = 0;
            }
        }
    }

    /// <summary>The integrated loudness in LUFS, never below <see cref="WsndInfo.MinLoudness"/> (silence, or nothing added) and never above <see cref="WsndInfo.MaxLoudness"/>.</summary>
    public float Loudness
    {
        get
        {
            int hopCount = _hops.Count / _channels;
            var energies = new List<double>(); // the mean square of each block, summed over the channels
            if (hopCount >= 4)
            {
                for (int start = 0; start + 4 <= hopCount; start++)
                {
                    double sum = 0;
                    for (int h = start; h < start + 4; h++)
                    {
                        for (int c = 0; c < _channels; c++)
                        {
                            sum += _hops[(h * _channels) + c];
                        }
                    }

                    energies.Add(sum / (4.0 * _hop));
                }
            }
            else if (_frames > 0)
            {
                double sum = 0;
                foreach (double energy in _hops)
                {
                    sum += energy;
                }

                foreach (double energy in _partial)
                {
                    sum += energy;
                }

                energies.Add(sum / _frames);
            }

            double absolute = Math.Pow(10, (-70 - OffsetDb) / 10);
            double total = 0;
            int count = 0;
            foreach (double energy in energies)
            {
                if (energy > absolute)
                {
                    total += energy;
                    count++;
                }
            }

            if (count == 0)
            {
                return WsndInfo.MinLoudness;
            }

            double relative = (total / count) * 0.1; // 10 LU under
            total = 0;
            int kept = 0;
            foreach (double energy in energies)
            {
                if (energy > absolute && energy > relative)
                {
                    total += energy;
                    kept++;
                }
            }

            double lufs = kept == 0 ? WsndInfo.MinLoudness : OffsetDb + (10 * Math.Log10(total / kept));
            return double.IsNaN(lufs) ? WsndInfo.MinLoudness : (float)Math.Clamp(lufs, WsndInfo.MinLoudness, WsndInfo.MaxLoudness);
        }
    }

    /// <summary>One second-order filter section (direct form 1, double precision).</summary>
    private struct Biquad
    {
        private double _b0, _b1, _b2, _a1, _a2;
        private double _x1, _x2, _y1, _y2;

        /// <summary>The corners of the filters of the standard are moved below the Nyquist frequency at rates under 8 kHz, where they would be above it.</summary>
        private static double Corner(double hertz, int rate) => Math.Min(hertz, 0.45 * rate);

        /// <summary>Stage 1: the high shelf that stands for the head (+4 dB above about 1.7 kHz).</summary>
        public static Biquad HighShelf(int rate)
        {
            const double gainDb = 3.999843853973347;
            const double q = 0.7071752369554196;
            double k = Math.Tan(Math.PI * Corner(1681.974450955533, rate) / rate);
            double vh = Math.Pow(10, gainDb / 20);
            double vb = Math.Pow(vh, 0.4996667741545416);
            double a0 = 1 + (k / q) + (k * k);
            return new Biquad
            {
                _b0 = (vh + (vb * k / q) + (k * k)) / a0,
                _b1 = 2 * ((k * k) - vh) / a0,
                _b2 = (vh - (vb * k / q) + (k * k)) / a0,
                _a1 = 2 * ((k * k) - 1) / a0,
                _a2 = (1 - (k / q) + (k * k)) / a0,
            };
        }

        /// <summary>Stage 2: the high pass at 38 Hz that leaves out what the ear does not hear.</summary>
        public static Biquad HighPass(int rate)
        {
            const double q = 0.5003270373238773;
            double k = Math.Tan(Math.PI * Corner(38.13547087602444, rate) / rate);
            double a0 = 1 + (k / q) + (k * k);
            return new Biquad
            {
                _b0 = 1,
                _b1 = -2,
                _b2 = 1,
                _a1 = 2 * ((k * k) - 1) / a0,
                _a2 = (1 - (k / q) + (k * k)) / a0,
            };
        }

        public double Process(double x)
        {
            double y = (_b0 * x) + (_b1 * _x1) + (_b2 * _x2) - (_a1 * _y1) - (_a2 * _y2);
            _x2 = _x1;
            _x1 = x;
            _y2 = _y1;
            _y1 = y;
            return y;
        }
    }
}
