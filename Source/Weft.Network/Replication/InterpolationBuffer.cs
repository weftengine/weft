using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Core.Numerics;
using Weft.Ecs;

namespace Weft.Network.Replication;

/// <summary>
/// The placements of one entity that the server sent, each with the server time of the snapshot it came in. <see cref="Sample"/> gives the placement at a time: between the two around it (positions and scales
/// linearly, rotations by slerp); after the last one, the last one carried on at the speed it had for at most <see cref="MaxExtrapolation"/> seconds, then held. A client shows the entity at the server's time minus the
/// interpolation delay, so there are normally samples on both sides.
/// </summary>
internal sealed class InterpolationBuffer
{
    /// <summary>How long a placement is carried on after the last sample, in seconds.</summary>
    public const double MaxExtrapolation = 0.25;

    private const int Capacity = 32;

    private readonly List<Entry> _samples = new(8);

    private readonly record struct Entry(double Time, Transform Value);

    public int Count => _samples.Count;

    /// <summary>The server time of the newest sample, or negative infinity when there is none.</summary>
    public double LastTime => _samples.Count == 0 ? double.NegativeInfinity : _samples[^1].Time;

    /// <summary>Forgets every sample.</summary>
    public void Clear() => _samples.Clear();

    /// <summary>Adds a sample. One at or before the newest time is put in its place (a snapshot that came late) or dropped when that time is there already.</summary>
    public void Add(double time, in Transform value)
    {
        int index = _samples.Count;
        while (index > 0 && _samples[index - 1].Time > time)
        {
            index--;
        }

        if (index > 0 && _samples[index - 1].Time == time)
        {
            return;
        }

        _samples.Insert(index, new Entry(time, value));
        if (_samples.Count > Capacity)
        {
            _samples.RemoveAt(0);
        }
    }

    /// <summary>Forgets what is older than the sample before <paramref name="time"/>: it can never be needed again.</summary>
    public void Trim(double time)
    {
        int keep = 0;
        for (int i = 0; i < _samples.Count; i++)
        {
            if (_samples[i].Time <= time)
            {
                keep = i;
            }
        }

        if (keep > 0)
        {
            _samples.RemoveRange(0, keep);
        }
    }

    /// <summary>
    /// The placement at <paramref name="time"/>. <paramref name="serverNow"/> is the newest server time the client knows of: after the last sample, a time that is not past it means the server has sent nothing newer
    /// (the entity is at rest, or its update is waiting its turn), so the sample is held; a later time means the snapshots stopped coming, and the movement is carried on for a quarter of a second.
    /// </summary>
    public bool Sample(double time, double serverNow, out Transform result)
    {
        result = default;
        if (_samples.Count == 0)
        {
            return false;
        }

        Entry first = _samples[0];
        if (time <= first.Time)
        {
            result = first.Value;
            return true;
        }

        for (int i = 1; i < _samples.Count; i++)
        {
            Entry next = _samples[i];
            if (time <= next.Time)
            {
                Entry previous = _samples[i - 1];
                double span = next.Time - previous.Time;
                float t = span <= 0 ? 1f : (float)((time - previous.Time) / span);
                result = Blend(previous.Value, next.Value, t);
                return true;
            }
        }

        Entry last = _samples[^1];
        if (time <= serverNow || _samples.Count < 2)
        {
            result = last.Value;
            return true;
        }

        Entry before = _samples[^2];
        double step = last.Time - before.Time;
        double ahead = Math.Min(time - last.Time, MaxExtrapolation);
        result = step <= 0 ? last.Value : Blend(before.Value, last.Value, (float)(1 + (ahead / step)));
        return true;
    }

    private static bool IsUnit(Quaternion q) => MathF.Abs(q.LengthSquared() - 1f) < 0.01f;

    private static Transform Blend(in Transform a, in Transform b, float t)
    {
        Double3 position = Double3.Lerp(a.Position, b.Position, t);
        Vector3 scale = Vector3.Lerp(a.Scale, b.Scale, t);
        Quaternion rotation;
        if (IsUnit(a.Rotation) && IsUnit(b.Rotation))
        {
            rotation = Quaternion.Slerp(a.Rotation, b.Rotation, t); // beyond 1 it turns on past b
            if (t > 1f)
            {
                rotation = Quaternion.Normalize(rotation);
            }
        }
        else
        {
            rotation = b.Rotation; // a zeroed rotation (a transform nobody set) has nothing to blend
        }

        return new Transform(position, rotation, scale);
    }
}
