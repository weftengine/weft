using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Weft.Content.Graphs;

namespace Weft.Editor.Graphs;

/// <summary>A rectangle of the canvas.</summary>
/// <param name="Min">The upper left corner.</param>
/// <param name="Max">The lower right corner.</param>
public readonly record struct CanvasRect(Vector2 Min, Vector2 Max)
{
    /// <summary>The middle.</summary>
    public Vector2 Center => (Min + Max) * 0.5f;

    /// <summary>Whether <paramref name="point"/> is in it.</summary>
    public bool Contains(Vector2 point) => point.X >= Min.X && point.Y >= Min.Y && point.X <= Max.X && point.Y <= Max.Y;
}

/// <summary>
/// Where the arrows of the transitions of a state machine go: from the edge of one state to the edge of the other, side by side when there are several between two states, and around the corner for one from a state to itself. Pure: no
/// ImGui, no files.
/// </summary>
public static class TransitionLayout
{
    /// <summary>How far apart the arrows between two states are.</summary>
    public const float LaneSpacing = 16f;

    private const int LoopPoints = 14;

    /// <summary>
    /// The lines of <paramref name="transitions"/>, each from its start to the point of its arrow; empty for one whose states are not in <paramref name="places"/> or lie over each other.
    /// </summary>
    public static IReadOnlyList<Vector2[]> Paths(IReadOnlyList<GraphTransition> transitions, IReadOnlyDictionary<string, CanvasRect> places)
    {
        ArgumentNullException.ThrowIfNull(transitions);
        ArgumentNullException.ThrowIfNull(places);
        Dictionary<(string, string), int> counts = transitions.CountBy(static t => (t.From, t.To)).ToDictionary();
        var lanes = new Dictionary<(string, string), int>();
        var paths = new Vector2[transitions.Count][];
        for (int i = 0; i < paths.Length; i++)
        {
            GraphTransition transition = transitions[i];
            (string, string) way = (transition.From, transition.To);
            int lane = lanes[way] = lanes.GetValueOrDefault(way, -1) + 1;
            if (!places.TryGetValue(transition.From, out CanvasRect from) || !places.TryGetValue(transition.To, out CanvasRect to))
            {
                paths[i] = [];
                continue;
            }

            // Those there and those back keep to their right, so that neither covers the other.
            bool isTwoWay = transition.From != transition.To && counts.ContainsKey((transition.To, transition.From));
            float side = isTwoWay ? lane + 0.5f : lane - ((counts[way] - 1) * 0.5f);
            paths[i] = transition.From == transition.To ? Loop(from, lane) : Line(from, to, side * LaneSpacing);
        }

        return paths;
    }

    private static Vector2[] Line(CanvasRect from, CanvasRect to, float side)
    {
        Vector2 way = to.Center - from.Center;
        if (way.LengthSquared() < 1f)
        {
            return [];
        }

        way = Vector2.Normalize(way);
        Vector2 aside = new Vector2(-way.Y, way.X) * side;
        Vector2 start = Inside(from, from.Center + aside);
        Vector2 end = Inside(to, to.Center + aside);
        way = end - start;
        float length = way.Length();
        if (length < 1f)
        {
            return [];
        }

        way /= length;
        float begins = ToEdge(from, start, way);
        float ends = length - ToEdge(to, end, -way);
        return ends - begins < 4f ? [] : [start + (way * begins), start + (way * ends)];
    }

    // Out of the top of the state and back into it, at its right corner.
    private static Vector2[] Loop(CanvasRect state, int lane)
    {
        float width = 28f;
        float height = 34f + (lane * LaneSpacing);
        Vector2 end = new(state.Max.X - 14f, state.Min.Y);
        Vector2 start = end - new Vector2(width + (lane * 8f), 0f);
        var points = new Vector2[LoopPoints];
        for (int i = 0; i < points.Length; i++)
        {
            float t = i / (float)(points.Length - 1);
            float u = 1f - t;
            points[i] = (u * u * u * start) + (3f * u * u * t * (start - new Vector2(0f, height))) + (3f * u * t * t * (end - new Vector2(0f, height))) + (t * t * t * end);
        }

        return points;
    }

    private static Vector2 Inside(CanvasRect rect, Vector2 point)
    {
        Vector2 margin = Vector2.Min(new Vector2(6f), (rect.Max - rect.Min) * 0.5f);
        return Vector2.Clamp(point, rect.Min + margin, rect.Max - margin);
    }

    // How far it is from a point of the rectangle to its edge.
    private static float ToEdge(CanvasRect rect, Vector2 from, Vector2 way)
    {
        float x = way.X > 0f ? (rect.Max.X - from.X) / way.X : way.X < 0f ? (rect.Min.X - from.X) / way.X : float.MaxValue;
        float y = way.Y > 0f ? (rect.Max.Y - from.Y) / way.Y : way.Y < 0f ? (rect.Min.Y - from.Y) / way.Y : float.MaxValue;
        return MathF.Min(x, y);
    }

    /// <summary>The place in <paramref name="paths"/> of the line nearest to <paramref name="point"/>, or -1 when none is within <paramref name="reach"/>.</summary>
    public static int Nearest(IReadOnlyList<Vector2[]> paths, Vector2 point, float reach)
    {
        ArgumentNullException.ThrowIfNull(paths);
        int nearest = -1;
        for (int i = 0; i < paths.Count; i++)
        {
            for (int k = 1; k < paths[i].Length; k++)
            {
                Vector2 a = paths[i][k - 1];
                Vector2 way = paths[i][k] - a;
                float t = Math.Clamp(Vector2.Dot(point - a, way) / MathF.Max(way.LengthSquared(), 1e-6f), 0f, 1f);
                float distance = Vector2.Distance(point, a + (way * t));
                if (distance <= reach)
                {
                    reach = distance;
                    nearest = i;
                }
            }
        }

        return nearest;
    }
}
