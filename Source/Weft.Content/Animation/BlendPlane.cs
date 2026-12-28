using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Weft.Content.Animation;

/// <summary>
/// What a blend over two parameters mixes at a place of its plane: <see cref="A"/> and <see cref="B"/> as much as <see cref="MixB"/> says, and then <see cref="C"/> over the two as much as <see cref="MixC"/> says.
/// </summary>
/// <param name="A">The first point, or -1 when there is none.</param>
/// <param name="B">The second point, or -1.</param>
/// <param name="C">The third point, or -1.</param>
/// <param name="MixB">How much of the second there is with the first, from 0 to 1.</param>
/// <param name="MixC">How much of the third there is with those two, from 0 to 1.</param>
public readonly record struct BlendPlace(int A, int B, int C, float MixB, float MixC);

/// <summary>
/// The plane of a blend that follows two parameters: a point for each pose, and the triangles between them, which are made once (Delaunay: the ones that are the least thin). Inside a triangle its three corners are
/// mixed, outside of all of them the two ends of the nearest edge. Points that are all in one line work too.
/// </summary>
public sealed class BlendPlane
{
    private const double Near = 1e-9;
    private const double Noise = 1e-13;

    private readonly Vector2[] _points;
    private readonly List<(int A, int B, int C)> _triangles = [];
    private readonly List<(int A, int B)> _edges = [];
    private readonly double _width; // the size of the points along each parameter: a turn in degrees and a speed in metres count the same
    private readonly double _height;

    /// <summary>Makes the triangles between <paramref name="points"/>. Of two at the same place the first counts (<see cref="Twins"/>).</summary>
    public BlendPlane(IReadOnlyList<Vector2> points)
    {
        ArgumentNullException.ThrowIfNull(points);
        _points = [.. points];
        if (_points.Length == 0)
        {
            return;
        }

        double width = (double)_points.Max(static p => p.X) - _points.Min(static p => p.X);
        double height = (double)_points.Max(static p => p.Y) - _points.Min(static p => p.Y);
        _width = width > 0 ? width : 1;
        _height = height > 0 ? height : 1;

        int[] sorted = [.. Enumerable.Range(0, _points.Length).OrderBy(i => _points[i].X).ThenBy(i => _points[i].Y)]; // stable: of two at one place the first stays first
        var places = new List<int>(sorted.Length) { sorted[0] };
        foreach (int point in sorted.Skip(1))
        {
            if (_points[point] == _points[places[^1]])
            {
                Twins ??= (places[^1], point);
            }
            else
            {
                places.Add(point);
            }
        }

        Connect(places);
        for (int left = _points.Length * _points.Length; left > 0 && Flip(); left--)
        {
        }
    }

    /// <summary>The points, as they were given.</summary>
    public IReadOnlyList<Vector2> Points => _points;

    /// <summary>The triangles, by the indices of their corners, which go round to the left. None when all points are in one line.</summary>
    public IReadOnlyList<(int A, int B, int C)> Triangles => _triangles;

    /// <summary>The edges around the triangles, or from each point to the next when all are in one line.</summary>
    public IReadOnlyList<(int A, int B)> Edges => _edges;

    /// <summary>Two points at the same place, of which the second never plays, or null.</summary>
    public (int First, int Second)? Twins { get; }

    /// <summary>What is mixed at <paramref name="at"/>. It allocates nothing.</summary>
    public BlendPlace Place(Vector2 at)
    {
        foreach ((int a, int b, int c) in _triangles)
        {
            double all = Turn(_points[a], _points[b], _points[c]);
            double ofA = Turn(at, _points[b], _points[c]) / all;
            double ofB = Turn(_points[a], at, _points[c]) / all;
            double ofC = Turn(_points[a], _points[b], at) / all;
            if (ofA >= -Near && ofB >= -Near && ofC >= -Near)
            {
                double two = Math.Max(ofA, 0) + Math.Max(ofB, 0);
                return new BlendPlace(a, b, c, two > 0 ? (float)Math.Clamp(ofB / two, 0, 1) : 0f, (float)Math.Clamp(ofC, 0, 1));
            }
        }

        var nearest = new BlendPlace(_points.Length == 0 ? -1 : 0, -1, -1, 0f, 0f);
        double least = double.PositiveInfinity;
        foreach ((int a, int b) in _edges)
        {
            (double x, double y) = Between(_points[a], _points[b]);
            (double toX, double toY) = Between(_points[a], at);
            double along = Math.Clamp(((x * toX) + (y * toY)) / ((x * x) + (y * y)), 0, 1);
            double far = Square(toX - (x * along)) + Square(toY - (y * along));
            if (far < least)
            {
                least = far;
                nearest = new BlendPlace(a, b, -1, (float)along, 0f);
            }
        }

        return nearest;
    }

    // Connects the points from left to right: each new one is outside of what there is, and makes a triangle with every edge that it sees.
    private void Connect(List<int> places)
    {
        int apart = 2;
        while (apart < places.Count && Turn(_points[places[0]], _points[places[1]], _points[places[apart]]) == 0)
        {
            apart++;
        }

        if (apart >= places.Count)
        {
            for (int i = 1; i < places.Count; i++)
            {
                _edges.Add((places[i - 1], places[i]));
            }

            return;
        }

        // The first points, in one line, with the first that is not in it. The outline goes round to the left.
        List<int> outline = [.. places.Take(apart)];
        if (Turn(_points[places[0]], _points[places[1]], _points[places[apart]]) < 0)
        {
            outline.Reverse();
        }

        for (int i = 1; i < apart; i++)
        {
            _triangles.Add((outline[i - 1], outline[i], places[apart]));
        }

        outline.Add(places[apart]);
        foreach (int point in places.Skip(apart + 1))
        {
            bool Sees(int edge) => Turn(_points[outline[edge]], _points[outline[(edge + 1) % outline.Count]], _points[point]) < 0;
            int first = Enumerable.Range(0, outline.Count).FirstOrDefault(edge => Sees(edge) && !Sees((edge + outline.Count - 1) % outline.Count), -1);
            if (first < 0)
            {
                continue; // too near the others for numbers this large to tell
            }

            List<int> around = [.. outline.Skip(first), .. outline.Take(first)]; // the edges it sees come first now
            outline = around;
            int seen = 0;
            for (; seen < outline.Count - 1 && Sees(seen); seen++)
            {
                _triangles.Add((outline[seen + 1], outline[seen], point));
            }

            outline = [outline[0], point, .. outline.Skip(seen)];
        }

        for (int i = 0; i < outline.Count; i++)
        {
            _edges.Add((outline[i], outline[(i + 1) % outline.Count]));
        }
    }

    // Of two triangles with an edge between them, that a corner of the one is in the circle around the other says that the other diagonal is better. Each turn makes the smallest angle bigger, so it ends.
    private bool Flip()
    {
        for (int i = 0; i < _triangles.Count; i++)
        {
            for (int j = i + 1; j < _triangles.Count; j++)
            {
                (int a, int b, int c) = _triangles[i];
                for (int side = 0; side < 3; side++, (a, b, c) = (b, c, a))
                {
                    int other = Across(_triangles[j], a, b);
                    if (other >= 0 && InCircle(a, b, c, other) && Turn(_points[a], _points[other], _points[c]) > 0 && Turn(_points[other], _points[b], _points[c]) > 0)
                    {
                        _triangles[i] = (a, other, c);
                        _triangles[j] = (other, b, c);
                        return true;
                    }
                }
            }
        }

        return false;
    }

    // The corner of a triangle that is across its edge from b to a (the neighbour goes along it the other way), or -1.
    private static int Across((int A, int B, int C) triangle, int a, int b) =>
        triangle.A == b && triangle.B == a ? triangle.C : triangle.B == b && triangle.C == a ? triangle.A : triangle.C == b && triangle.A == a ? triangle.B : -1;

    private bool InCircle(int a, int b, int c, int point)
    {
        (double ax, double ay) = Between(_points[point], _points[a]);
        (double bx, double by) = Between(_points[point], _points[b]);
        (double cx, double cy) = Between(_points[point], _points[c]);
        double inside = (((ax * ax) + (ay * ay)) * ((bx * cy) - (cx * by))) - (((bx * bx) + (by * by)) * ((ax * cy) - (cx * ay))) + (((cx * cx) + (cy * cy)) * ((ax * by) - (bx * ay)));
        return inside > Noise; // four on one circle (a square) stay as they are; it is as small as the triangle is thin, so what is more than rounding counts
    }

    // Twice the area of a triangle: above 0 when its corners go round to the left, 0 when they are in one line.
    private static double Turn(Vector2 a, Vector2 b, Vector2 c) => (((double)b.X - a.X) * ((double)c.Y - a.Y)) - (((double)c.X - a.X) * ((double)b.Y - a.Y));

    private (double X, double Y) Between(Vector2 from, Vector2 to) => (((double)to.X - from.X) / _width, ((double)to.Y - from.Y) / _height);

    private static double Square(double value) => value * value;
}
