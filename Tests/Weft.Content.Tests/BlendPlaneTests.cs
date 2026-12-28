using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Weft.Content.Animation;
using Xunit;

namespace Weft.Content.Tests;

/// <summary>The triangles between the points of a blend over two parameters, and what is mixed at a place.</summary>
public class BlendPlaneTests
{
    private static float[] Shares(BlendPlane plane, Vector2 at)
    {
        BlendPlace place = plane.Place(at);
        var shares = new float[plane.Points.Count];
        void Add(int point, float share)
        {
            if (share > 0f)
            {
                shares[point] += share;
            }
        }

        Assert.InRange(place.MixB, 0f, 1f);
        Assert.InRange(place.MixC, 0f, 1f);
        Add(place.A, (1f - place.MixB) * (1f - place.MixC));
        Add(place.B, place.MixB * (1f - place.MixC));
        Add(place.C, place.MixC);
        Assert.Equal(1f, shares.Sum(), 4);
        return shares;
    }

    private static Vector2 Mixed(BlendPlane plane, float[] shares) => shares.Select((share, i) => plane.Points[i] * share).Aggregate(Vector2.Zero, static (a, b) => a + b);

    private static double Area(Vector2 a, Vector2 b, Vector2 c) => ((((double)b.X - a.X) * ((double)c.Y - a.Y)) - (((double)c.X - a.X) * ((double)b.Y - a.Y))) / 2;

    // Sets of every kind: scattered, on a grid (squares have no best diagonal), around a circle, with many in one line; and one parameter in degrees beside one in metres.
    public static IEnumerable<object[]> Sets() => Enumerable.Range(0, 60).Select(static seed => new object[] { seed });

    private static List<Vector2> Set(int seed)
    {
        var random = new Random(seed);
        int count = 3 + random.Next(28);
        Vector2 scale = (seed / 4 % 3) switch { 0 => Vector2.One, 1 => new Vector2(180f, 6f), _ => new Vector2(0.001f, 5000f) };
        var points = new HashSet<Vector2> { Vector2.Zero, scale, new(0f, scale.Y) };
        while (points.Count < count)
        {
            float angle = random.Next(16) * MathF.PI / 8f;
            points.Add(scale * ((seed % 4) switch
            {
                0 => new Vector2(random.NextSingle(), random.NextSingle()),
                1 => new Vector2(random.Next(6) / 5f, random.Next(6) / 5f),
                2 => new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * random.Next(1, 4),
                _ => new Vector2(random.NextSingle(), random.Next(2)),
            }));
        }

        return [.. points.OrderBy(_ => random.Next())];
    }

    [Theory]
    [MemberData(nameof(Sets))]
    public void TheTrianglesCoverThePointsOnceAndAreTheLeastThin(int seed)
    {
        List<Vector2> points = Set(seed);
        var plane = new BlendPlane(points);
        Assert.Null(plane.Twins);
        Assert.All(plane.Triangles, t => Assert.True(Area(points[t.A], points[t.B], points[t.C]) > 0));
        Assert.Equal(Enumerable.Range(0, points.Count), plane.Triangles.SelectMany(static t => new[] { t.A, t.B, t.C }).Distinct().Order());

        // As much as is inside the edges: nothing twice, no hole. And the edges turn to the left all the way: what they go around is the hull.
        double inside = plane.Edges.Sum(edge => Area(Vector2.Zero, points[edge.A], points[edge.B]));
        Assert.Equal(1, plane.Triangles.Sum(t => Area(points[t.A], points[t.B], points[t.C])) / inside, 5);
        Assert.All(plane.Edges, edge => Assert.All(points, p => Assert.True(Area(points[edge.A], points[edge.B], p) >= -1e-5 * inside)));
        Assert.Equal((2 * points.Count) - 2 - plane.Edges.Count, plane.Triangles.Count);

        // No point is in the circle around a triangle, with both parameters as wide.
        Vector2 size = new(points.Max(static p => p.X) - points.Min(static p => p.X), points.Max(static p => p.Y) - points.Min(static p => p.Y));
        Vector2[] even = [.. points.Select(p => p / size)];
        foreach ((int a, int b, int c) in plane.Triangles)
        {
            double area = Area(even[a], even[b], even[c]);
            if (area < 1e-4)
            {
                continue; // the circle of a needle is too large to tell in this arithmetic
            }

            double ax = (double)even[b].X - even[a].X, ay = (double)even[b].Y - even[a].Y, bx = (double)even[c].X - even[a].X, by = (double)even[c].Y - even[a].Y;
            double x = ((by * ((ax * ax) + (ay * ay))) - (ay * ((bx * bx) + (by * by)))) / (4 * area);
            double y = ((ax * ((bx * bx) + (by * by))) - (bx * ((ax * ax) + (ay * ay)))) / (4 * area);
            double radius = Math.Sqrt((x * x) + (y * y));
            Assert.All(even, p => Assert.True(Math.Sqrt(Math.Pow(p.X - even[a].X - x, 2) + Math.Pow(p.Y - even[a].Y - y, 2)) > radius - 1e-3));
        }
    }

    [Theory]
    [MemberData(nameof(Sets))]
    public void WhatIsMixedIsAtThePlaceAndMovesWithoutJumps(int seed)
    {
        List<Vector2> points = Set(seed);
        var plane = new BlendPlane(points);
        Vector2 low = new(points.Min(static p => p.X), points.Min(static p => p.Y));
        Vector2 size = new Vector2(points.Max(static p => p.X), points.Max(static p => p.Y)) - low;
        for (int i = 0; i < points.Count; i++)
        {
            Assert.Equal(1f, Shares(plane, points[i])[i], 3); // at its point a pose is alone
        }

        var random = new Random(seed);
        for (int line = 0; line < 12; line++)
        {
            Vector2 from = low + (size * new Vector2((random.NextSingle() * 2f) - 0.5f, (random.NextSingle() * 2f) - 0.5f));
            Vector2 to = low + (size * new Vector2((random.NextSingle() * 2f) - 0.5f, (random.NextSingle() * 2f) - 0.5f));
            Vector2? before = null;
            for (int step = 0; step <= 400; step++)
            {
                Vector2 at = Vector2.Lerp(from, to, step / 400f);
                Vector2 mixed = (Mixed(plane, Shares(plane, at)) - low) / size;
                bool inside = plane.Edges.All(edge => Area(points[edge.A], points[edge.B], at) >= 0);
                if (inside)
                {
                    Assert.True(Vector2.Distance(mixed, (at - low) / size) < 2e-3f);
                }

                Assert.True(before is null || Vector2.Distance(mixed, before.Value) < 0.01f + (2f * Vector2.Distance(from, to) / size.Length() / 400f) + 0.01f);
                before = mixed;
            }
        }
    }

    [Fact]
    public void OutsideOfTheTrianglesTheNearestEdgeIsMixed()
    {
        var plane = new BlendPlane([new(-1f, 0f), new(1f, 0f), new(0f, 1f), new(0f, 0f)]);

        Assert.Equal([0f, 0f, 0f, 1f], Shares(plane, new Vector2(0f, -5f)));
        Assert.Equal([0f, 1f, 0f, 0f], Shares(plane, new Vector2(9f, 0f)));
        Assert.Equal([0f, 0f, 1f, 0f], Shares(plane, new Vector2(0f, 9f)));
        float[] half = Shares(plane, new Vector2(0.5f, -3f));
        Assert.Equal(0.5f, half[1], 4);
        Assert.Equal(0.5f, half[3], 4);
    }

    [Theory]
    [InlineData(0f, 1f)]
    [InlineData(1f, 0f)]
    [InlineData(1f, -2f)]
    public void PointsInOneLineAreMixedAlongIt(float x, float y)
    {
        var way = new Vector2(x, y);
        var plane = new BlendPlane([way * 2f, way * 0f, way * 3f, way * 1f]);

        Assert.Empty(plane.Triangles);
        Assert.Equal(3, plane.Edges.Count);
        Assert.Equal([1f, 0f, 0f, 0f], Shares(plane, way * 2f));
        Assert.Equal([0f, 1f, 0f, 0f], Shares(plane, way * -4f));
        Assert.Equal([0f, 0f, 1f, 0f], Shares(plane, way * 7f));
        float[] between = Shares(plane, way * 1.25f);
        Assert.Equal(0.25f, between[0], 4);
        Assert.Equal(0.75f, between[3], 4);
    }

    [Fact]
    public void FewPointsAndTwoAtOnePlaceAreNoTrouble()
    {
        Assert.Equal(new BlendPlace(-1, -1, -1, 0f, 0f), new BlendPlane([]).Place(Vector2.One));
        Assert.Equal(new BlendPlace(0, -1, -1, 0f, 0f), new BlendPlane([new(3f, 3f)]).Place(Vector2.One));

        var plane = new BlendPlane([new(1f, 0f), new(0f, 0f), new(1f, 0f), new(0f, 1f)]);
        Assert.Equal((0, 2), plane.Twins);
        Assert.Single(plane.Triangles);
        Assert.Equal([1f, 0f, 0f, 0f], Shares(plane, new Vector2(1f, 0f)));
        Assert.Equal((0, 1), new BlendPlane([Vector2.One, Vector2.One]).Twins);
    }

    [Fact]
    public void NoNumbersAreTooLargeOrTooNear()
    {
        var random = new Random(3);
        float Any() => random.Next(4) switch
        {
            0 => (random.NextSingle() - 0.5f) * float.MaxValue,
            1 => float.Epsilon * random.Next(4),
            2 => 1f + (random.Next(4) * 1.2e-7f),
            _ => random.Next(-2, 3),
        };
        for (int i = 0; i < 2000; i++)
        {
            Vector2[] points = [.. Enumerable.Range(0, 1 + random.Next(20)).Select(_ => new Vector2(Any(), Any()))];
            BlendPlace place = new BlendPlane(points).Place(new Vector2(Any(), Any()));
            Assert.InRange(place.A, 0, points.Length - 1);
            Assert.InRange(place.MixB, 0f, 1f);
            Assert.InRange(place.MixC, 0f, 1f);
        }
    }

    [Fact]
    public void AsManyPointsAsANodeCanHaveAreConnectedAndLookedUpWithoutGarbage()
    {
        var plane = new BlendPlane([.. Enumerable.Range(0, 63).Select(static i => new Vector2(i % 9, i / 9))]);
        Assert.Equal(96, plane.Triangles.Count);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
        {
            _ = plane.Place(new Vector2(i * 0.13f, i * 0.07f));
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }
}
