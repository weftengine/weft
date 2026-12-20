using System;
using System.Collections.Generic;
using System.Numerics;

namespace Weft.Editor.Editing;

/// <summary>
/// The edges of the convex hull of a set of points, for drawing a hull as a wireframe. A model's baked hulls (<c>ModelCollision.Hulls</c>) only keep their points, and Jolt gives no way to read a shape's faces back,
/// so the editor makes the faces again: an incremental hull (each point that lies outside the hull so far replaces the faces it sees with a cone to the horizon), then the edges between two faces that are not in one
/// plane (the diagonal of a quad that was split into two triangles is not drawn). At most a few hundred points, so the cost does not matter; the result is cached by the caller.
/// </summary>
public static class ConvexHullEdges
{
    /// <summary>How flat two faces are before their shared edge is left out: the cosine of the angle between their normals.</summary>
    private const float CoplanarCosine = 0.9998f;

    /// <summary>
    /// The edges of the hull of <paramref name="points"/>, as pairs of points. A set that has no volume (fewer than four points, or all in one plane or line) has no hull to draw: the edges of its bounding box are
    /// returned instead, so that something still shows.
    /// </summary>
    public static IReadOnlyList<(Vector3 A, Vector3 B)> Of(IReadOnlyList<Vector3> points)
    {
        ArgumentNullException.ThrowIfNull(points);
        if (points.Count == 0)
        {
            return [];
        }

        Vector3 min = points[0];
        Vector3 max = points[0];
        foreach (Vector3 p in points)
        {
            min = Vector3.Min(min, p);
            max = Vector3.Max(max, p);
        }

        float epsilon = Math.Max((max - min).Length(), 1e-6f) * 1e-5f;
        if (!TryStart(points, epsilon, out int[]? seed))
        {
            return BoxEdges(min, max);
        }

        // Faces are triples of point indices, counter-clockwise seen from outside.
        var faces = new List<int[]>();
        void Add(int a, int b, int c) => faces.Add([a, b, c]);
        Vector3 inside = (points[seed[0]] + points[seed[1]] + points[seed[2]] + points[seed[3]]) / 4;
        void AddOutward(int a, int b, int c)
        {
            Vector3 normal = Vector3.Cross(points[b] - points[a], points[c] - points[a]);
            if (Vector3.Dot(normal, inside - points[a]) > 0)
            {
                Add(a, c, b);
            }
            else
            {
                Add(a, b, c);
            }
        }

        AddOutward(seed[0], seed[1], seed[2]);
        AddOutward(seed[0], seed[1], seed[3]);
        AddOutward(seed[0], seed[2], seed[3]);
        AddOutward(seed[1], seed[2], seed[3]);

        for (int i = 0; i < points.Count; i++)
        {
            if (Array.IndexOf(seed, i) >= 0)
            {
                continue;
            }

            Vector3 p = points[i];
            var visible = new List<int[]>();
            foreach (int[] face in faces)
            {
                if (Distance(points, face, p) > epsilon)
                {
                    visible.Add(face);
                }
            }

            if (visible.Count == 0)
            {
                continue;
            }

            // The horizon: the edges of the visible faces whose other face is not visible.
            var directed = new HashSet<(int, int)>();
            foreach (int[] face in visible)
            {
                directed.Add((face[0], face[1]));
                directed.Add((face[1], face[2]));
                directed.Add((face[2], face[0]));
            }

            faces.RemoveAll(face => visible.Contains(face));
            foreach ((int a, int b) in directed)
            {
                if (!directed.Contains((b, a)))
                {
                    Add(a, b, i);
                }
            }
        }

        // An edge is drawn unless the two faces it joins are in one plane.
        var normals = new Dictionary<(int, int), List<Vector3>>();
        foreach (int[] face in faces)
        {
            Vector3 normal = Vector3.Normalize(Vector3.Cross(points[face[1]] - points[face[0]], points[face[2]] - points[face[0]]));
            for (int e = 0; e < 3; e++)
            {
                int a = face[e];
                int b = face[(e + 1) % 3];
                (int, int) key = a < b ? (a, b) : (b, a);
                if (!normals.TryGetValue(key, out List<Vector3>? list))
                {
                    normals[key] = list = [];
                }

                list.Add(normal);
            }
        }

        var edges = new List<(Vector3, Vector3)>();
        foreach (((int a, int b), List<Vector3> list) in normals)
        {
            if (list.Count < 2 || Vector3.Dot(list[0], list[1]) < CoplanarCosine)
            {
                edges.Add((points[a], points[b]));
            }
        }

        return edges;
    }

    // The signed distance of p from the face's plane, positive on the outer side.
    private static float Distance(IReadOnlyList<Vector3> points, int[] face, Vector3 p)
    {
        Vector3 a = points[face[0]];
        Vector3 normal = Vector3.Cross(points[face[1]] - a, points[face[2]] - a);
        float length = normal.Length();
        return length < 1e-20f ? 0 : Vector3.Dot(normal, p - a) / length;
    }

    // Four points that are not in one plane: the two farthest apart on the longest axis, the one farthest from their line, the one farthest from their plane.
    private static bool TryStart(IReadOnlyList<Vector3> points, float epsilon, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out int[]? seed)
    {
        seed = null;
        if (points.Count < 4)
        {
            return false;
        }

        int lowest = 0;
        int highest = 0;
        for (int axis = 0; axis < 3; axis++)
        {
            int lo = 0;
            int hi = 0;
            for (int i = 1; i < points.Count; i++)
            {
                if (Component(points[i], axis) < Component(points[lo], axis))
                {
                    lo = i;
                }

                if (Component(points[i], axis) > Component(points[hi], axis))
                {
                    hi = i;
                }
            }

            if ((points[hi] - points[lo]).LengthSquared() > (points[highest] - points[lowest]).LengthSquared())
            {
                (lowest, highest) = (lo, hi);
            }
        }

        if ((points[highest] - points[lowest]).Length() <= epsilon)
        {
            return false;
        }

        Vector3 line = Vector3.Normalize(points[highest] - points[lowest]);
        int third = -1;
        float best = epsilon;
        for (int i = 0; i < points.Count; i++)
        {
            float distance = Vector3.Cross(points[i] - points[lowest], line).Length();
            if (distance > best)
            {
                best = distance;
                third = i;
            }
        }

        if (third < 0)
        {
            return false;
        }

        Vector3 normal = Vector3.Normalize(Vector3.Cross(points[highest] - points[lowest], points[third] - points[lowest]));
        int fourth = -1;
        best = epsilon;
        for (int i = 0; i < points.Count; i++)
        {
            float distance = Math.Abs(Vector3.Dot(normal, points[i] - points[lowest]));
            if (distance > best)
            {
                best = distance;
                fourth = i;
            }
        }

        if (fourth < 0)
        {
            return false;
        }

        seed = [lowest, highest, third, fourth];
        return true;
    }

    private static float Component(Vector3 v, int axis) => axis == 0 ? v.X : axis == 1 ? v.Y : v.Z;

    private static List<(Vector3, Vector3)> BoxEdges(Vector3 min, Vector3 max)
    {
        var edges = new List<(Vector3, Vector3)>(12);
        Vector3 Corner(int i) => new((i & 1) == 0 ? min.X : max.X, (i & 2) == 0 ? min.Y : max.Y, (i & 4) == 0 ? min.Z : max.Z);
        for (int i = 0; i < 8; i++)
        {
            for (int bit = 1; bit < 8; bit <<= 1)
            {
                if ((i & bit) == 0)
                {
                    edges.Add((Corner(i), Corner(i | bit)));
                }
            }
        }

        return edges;
    }
}
