using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using Weft.Content.Animation;
using Weft.Rendering.Animation;

namespace Weft.Editor.Preview;

/// <summary>The way that a clip takes a character with root motion, from its start to its end: what its import settings keep in the pose is not in it.</summary>
/// <param name="Places">Where the character is, evenly over the time of the clip; it starts at the origin.</param>
/// <param name="Length">How long the way over the ground is, in metres.</param>
/// <param name="Turn">How far the character has turned to the left at the end, in degrees.</param>
/// <param name="Duration">How long the clip is, in seconds.</param>
public sealed record ClipWay(IReadOnlyList<Vector3> Places, float Length, float Turn, float Duration)
{
    private const int Parts = 32;
    private const float Straight = 15f; // degrees: the sway of the hips makes such a way longer than it is
    private const float Still = 0.05f; // metres
    private const float StillTurn = 3f;

    /// <summary>The way of <paramref name="clip"/>, bound to <paramref name="skin"/>, with the joint that carries the body.</summary>
    public static ClipWay Of(AnimationClipData clip, SkinData skin, int joint)
    {
        ArgumentNullException.ThrowIfNull(clip);
        var places = new Vector3[Parts + 1];
        float length = 0f, turned = 0f, before = 0f;
        for (int i = 1; i <= Parts; i++)
        {
            (places[i], float turn) = AnimationSampler.SampleRootMotion(clip, skin, joint, clip.Duration * i / Parts);
            length += OnGround(places[i] - places[i - 1]);
            turned += MathF.IEEERemainder(turn - before, MathF.Tau);
            before = turn;
        }

        float degrees = turned * 180f / MathF.PI;
        return new ClipWay(places, MathF.Abs(degrees) < Straight && OnGround(places[^1]) is var straight && straight > length * 0.5f ? straight : length, degrees, clip.Duration);
    }

    /// <summary>Whether the clip leaves the character where it is.</summary>
    public bool IsStill => OnGround(Places[^1]) < Still && MathF.Abs(Places[^1].Y) < Still && MathF.Abs(Turn) < StillTurn && Length < 10 * Still;

    /// <summary>Where the character is at a second of the clip.</summary>
    public Vector3 At(float time)
    {
        float at = Duration > 0f ? Math.Clamp(time / Duration, 0f, 1f) * (Places.Count - 1) : 0f;
        int i = Math.Min((int)at, Places.Count - 2);
        return Vector3.Lerp(Places[i], Places[i + 1], at - i);
    }

    /// <summary>The way in words, with the speed that a game has to move the character at for its feet not to slide.</summary>
    public string Text
    {
        get
        {
            if (IsStill)
            {
                return "The clip stays in place.";
            }

            var parts = new List<string>();
            if (Length >= Still)
            {
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"moves {Length:0.00} m, at {(Duration > 0f ? Length / Duration : 0f):0.00} m/s"));
            }

            if (MathF.Abs(Places[^1].Y) >= Still)
            {
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"goes {(Places[^1].Y > 0f ? "up" : "down")} {MathF.Abs(Places[^1].Y):0.00} m"));
            }

            if (MathF.Abs(Turn) >= StillTurn)
            {
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"turns {MathF.Abs(Turn):0}° to the {(Turn > 0f ? "left" : "right")}"));
            }

            return "The clip " + (parts.Count > 1 ? string.Join(", ", parts.GetRange(0, parts.Count - 1)) + " and " + parts[^1] : parts[0]) + ".";
        }
    }

    private static float OnGround(Vector3 way) => MathF.Sqrt((way.X * way.X) + (way.Z * way.Z));
}
