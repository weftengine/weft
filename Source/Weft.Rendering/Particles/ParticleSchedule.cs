using System;
using Weft.Content.Effects;

namespace Weft.Rendering;

/// <summary>
/// When an emitter spawns and how many: the schedule of <see cref="EmitterDesc"/> as pure arithmetic on the age of an instance, which <see cref="ParticleSystem"/> asks each update. An emitter is in cycles of
/// <c>delay + duration</c> seconds (a non-looping one has the first and no other); in each it spawns during the last <c>duration</c> of them, at its rate, and its bursts go off at their times in that window.
/// Counts are made from the exact amounts of time and distance, so a step taken in pieces gives the same counts as one step.
/// </summary>
internal static class ParticleSchedule
{
    // What a count that should be a whole number but is a hair under (1.0000000000000002 steps of 0.1 summing to 0.9999999999999999) is made of.
    private const double Epsilon = 1e-9;

    /// <summary>The length of one cycle of the emitter: its delay and its duration.</summary>
    public static double Period(EmitterDesc emitter) => (double)emitter.Delay + emitter.Duration;

    /// <summary>Whether the emitter has spawned all it will by <paramref name="age"/>: it does not loop and its window is over.</summary>
    public static bool IsOver(EmitterDesc emitter, double age) => !emitter.Loop && age >= Period(emitter);

    /// <summary>
    /// The seconds of the age range [<paramref name="from"/>, <paramref name="to"/>) in which the emitter spawns (inside its emitting windows), and the number of its burst particles that go off in it before scaling by
    /// <paramref name="scale"/> (rounded to whole particles at each going off).
    /// </summary>
    public static (double EmitSeconds, long BurstParticles) Window(EmitterDesc emitter, double from, double to, double scale)
    {
        if (!(to > from))
        {
            return (0, 0);
        }

        double period = Period(emitter);
        if (!emitter.Loop)
        {
            return Cycle(emitter, from, Math.Min(to, period), scale);
        }

        // A loop is cycles k of [k * period, (k + 1) * period). The ones the range holds whole are alike, so one of them is made and counted for all; at most two cycles (the first and the last) are partial.
        long first = (long)Math.Floor(from / period);
        long last = (long)Math.Ceiling(to / period) - 1;
        long wholeFirst = from <= first * period ? first : first + 1;
        long wholeLast = to >= (last + 1) * period ? last : last - 1;
        double seconds = 0;
        long bursts = 0;
        for (int i = 0; i < 2; i++)
        {
            long k = i == 0 ? first : last;
            if ((i == 1 && last == first) || (k >= wholeFirst && k <= wholeLast))
            {
                continue;
            }

            double start = k * period;
            (double s, long b) = Cycle(emitter, Math.Max(from, start) - start, Math.Min(to, start + period) - start, scale);
            seconds += s;
            bursts += b;
        }

        long whole = wholeLast - wholeFirst + 1;
        if (whole > 0)
        {
            (double s, long b) = Cycle(emitter, 0, period, scale);
            seconds += s * whole;
            bursts += b * whole;
        }

        return (seconds, bursts);
    }

    /// <summary>The spawns of one cycle over its local time range [<paramref name="lo"/>, <paramref name="hi"/>): the seconds spent emitting and the burst particles.</summary>
    public static (double EmitSeconds, long BurstParticles) Cycle(EmitterDesc emitter, double lo, double hi, double scale)
    {
        double windowStart = emitter.Delay;
        double windowEnd = (double)emitter.Delay + emitter.Duration;
        double seconds = Math.Max(0, Math.Min(hi, windowEnd) - Math.Max(lo, windowStart));
        long particles = 0;
        for (int i = 0; i < emitter.Bursts.Count; i++)
        {
            BurstDesc burst = emitter.Bursts[i];
            if (burst.Time >= emitter.Duration || burst.Count <= 0)
            {
                continue; // it would go off after the emitter stopped
            }

            long goings = (long)Math.Ceiling((emitter.Duration - burst.Time) / burst.Interval - Epsilon);
            if (burst.Cycles > 0)
            {
                goings = Math.Min(goings, burst.Cycles);
            }

            if (goings <= 0)
            {
                continue;
            }

            double first = windowStart + burst.Time;
            long fromJ = Math.Max(0, (long)Math.Ceiling((lo - first) / burst.Interval - Epsilon));
            long toJ = Math.Min(goings - 1, (long)Math.Ceiling((hi - first) / burst.Interval - Epsilon) - 1);
            if (toJ >= fromJ)
            {
                particles += (toJ - fromJ + 1) * ScaledCount(burst.Count, scale);
            }
        }

        return (seconds, particles);
    }

    /// <summary>A burst's count times <paramref name="scale"/>, in whole particles.</summary>
    public static int ScaledCount(int count, double scale) => scale == 1 ? count : (int)Math.Min(int.MaxValue, Math.Round(count * scale, MidpointRounding.AwayFromZero));

    /// <summary>Takes the whole particles out of <paramref name="accumulator"/> (the sum of what was made and not yet a particle), keeping the rest.</summary>
    public static long Take(ref double accumulator)
    {
        long whole = (long)Math.Floor(accumulator + Epsilon);
        if (whole > 0)
        {
            accumulator -= whole;
        }
        else
        {
            whole = 0;
        }

        return whole;
    }
}
