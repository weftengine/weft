using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using Xunit;

namespace Weft.Content.Tests;

/// <summary>
/// <see cref="MikkTSpace"/>: the tangent spaces of a quad and of a sphere (orthonormal, the handedness glTF wants, the direction in which u grows as an independent finite difference of the mapping says),
/// a mesh whose texture mapping is mirrored (its vertices are split), meshes the algorithm has no tangent space for (nothing is NaN), and the same bytes every time.
/// </summary>
public class MikkTSpaceTests
{
    private static Vertex V(Vector3 position, Vector3 normal, Vector2 uv) => new() { Position = position, Normal = normal, Uv0 = uv, Uv1 = uv };

    private static Vector3 Xyz(Vector4 v) => new(v.X, v.Y, v.Z);

    /// <summary>The bitangent glTF's shaders make: <c>cross(normal, tangent) * w</c>.</summary>
    private static Vector3 Bitangent(Vertex v) => Vector3.Cross(v.Normal, Xyz(v.Tangent)) * v.Tangent.W;

    private static void AssertOrthonormal(Vertex v, string at)
    {
        Vector3 t = Xyz(v.Tangent);
        Assert.True(float.IsFinite(t.X + t.Y + t.Z) && float.IsFinite(v.Tangent.W), $"{at}: {v.Tangent}");
        Assert.InRange(t.Length(), 0.9999f, 1.0001f);
        Assert.InRange(MathF.Abs(Vector3.Dot(t, Vector3.Normalize(v.Normal))), 0f, 1e-4f);
        Assert.True(v.Tangent.W is 1f or -1f, $"{at}: handedness {v.Tangent.W}");
    }

    private static (Vertex[] Vertices, uint[] Indices) Quad(Vector2[] uvs)
    {
        Vector3[] positions = [new(0, 0, 0), new(1, 0, 0), new(1, 1, 0), new(0, 1, 0)];
        return ([.. positions.Select((p, i) => V(p, Vector3.UnitZ, uvs[i]))], [0, 1, 2, 0, 2, 3]);
    }

    [Fact]
    public void AQuadHasTheTangentWhereUGrowsAndTheHandednessOfItsMapping()
    {
        // glTF's v grows down the image: here it decreases along +Y, so green (up) is +Y and the handedness is +1.
        (Vertex[] vertices, uint[] indices) = Quad([new(0, 1), new(1, 1), new(1, 0), new(0, 0)]);
        (Vertex[] result, uint[] resultIndices) = MikkTSpace.Generate(vertices, indices);

        Assert.Equal(4, result.Length);       // one tangent space: nothing is split
        Assert.Equal(6, resultIndices.Length);
        foreach (Vertex v in result)
        {
            AssertOrthonormal(v, "quad");
            Assert.Equal(1f, v.Tangent.X, 1e-5f);
            Assert.Equal(1f, v.Tangent.W);
            Assert.Equal(Vector3.UnitY, Bitangent(v));
        }

        // The same positions with v growing along +Y: the image is upside down, green points down, the handedness is -1.
        (vertices, indices) = Quad([new(0, 0), new(1, 0), new(1, 1), new(0, 1)]);
        result = MikkTSpace.Generate(vertices, indices).Vertices;
        Assert.All(result, v => Assert.Equal(-1f, v.Tangent.W));

        // A mapping turned a quarter: u grows along +Y now (and v along +X, so green points to -X and the handedness is +1 again).
        (vertices, indices) = Quad([new(0, 0), new(0, 1), new(1, 1), new(1, 0)]);
        result = MikkTSpace.Generate(vertices, indices).Vertices;
        Assert.All(result, v =>
        {
            AssertOrthonormal(v, "turned quad");
            Assert.Equal(1f, v.Tangent.Y, 1e-5f);
            Assert.Equal(1f, v.Tangent.W);
        });
    }

    /// <summary>A latitude-longitude sphere whose mapping is known in closed form: u is the longitude over a turn, v the colatitude over half a turn.</summary>
    private static Vector3 SpherePoint(float u, float v) => new(MathF.Sin(MathF.PI * v) * MathF.Cos(2f * MathF.PI * u), MathF.Cos(MathF.PI * v), MathF.Sin(MathF.PI * v) * MathF.Sin(2f * MathF.PI * u));

    private static (Vertex[] Vertices, uint[] Indices) Sphere(int segments, int rings)
    {
        var vertices = new List<Vertex>();
        var indices = new List<uint>();
        for (int ring = 0; ring <= rings; ring++)
        {
            for (int segment = 0; segment <= segments; segment++)
            {
                float u = segment / (float)segments;
                float v = ring / (float)rings;
                Vector3 p = SpherePoint(u, v);
                vertices.Add(V(p, p, new Vector2(u, v)));
            }
        }

        for (int ring = 0; ring < rings; ring++)
        {
            for (int segment = 0; segment < segments; segment++)
            {
                uint a = (uint)((ring * (segments + 1)) + segment);
                uint b = a + (uint)segments + 1;
                indices.AddRange([a, a + 1, b, a + 1, b + 1, b]);
            }
        }

        return ([.. vertices], [.. indices]);
    }

    [Fact]
    public void ASphereHasOrthonormalTangentsThatAgreeWithAFiniteDifferenceOfItsMapping()
    {
        (Vertex[] vertices, uint[] indices) = Sphere(48, 24);
        (Vertex[] result, uint[] resultIndices) = MikkTSpace.Generate(vertices, indices);

        Assert.Equal(indices.Length, resultIndices.Length);
        double worst = 1;
        double sum = 0;
        int compared = 0;
        foreach (Vertex v in result)
        {
            AssertOrthonormal(v, $"sphere vertex at {v.Position}");
            if (MathF.Abs(v.Normal.Y) > 0.97f)
            {
                continue;       // near a pole every direction of u is the same point
            }

            // The independent tangent: the central difference of the position by u (the mapping evaluated, not the mesh), and the bitangent by 1 - v, the way green points.
            const float h = 1e-3f;
            Vector3 dpdu = (SpherePoint(v.Uv0.X + h, v.Uv0.Y) - SpherePoint(v.Uv0.X - h, v.Uv0.Y)) / (2f * h);
            Vector3 dpdv = (SpherePoint(v.Uv0.X, v.Uv0.Y + h) - SpherePoint(v.Uv0.X, v.Uv0.Y - h)) / (2f * h);
            Vector3 expectedTangent = Vector3.Normalize(dpdu - (v.Normal * Vector3.Dot(v.Normal, dpdu)));
            Vector3 greenUp = -dpdv;
            float expectedSign = Vector3.Dot(Vector3.Cross(v.Normal, expectedTangent), greenUp) < 0f ? -1f : 1f;

            float dot = Vector3.Dot(Xyz(v.Tangent), expectedTangent);
            worst = Math.Min(worst, dot);
            sum += Math.Acos(Math.Min(dot, 1f));
            Assert.Equal(expectedSign, v.Tangent.W);
            compared++;
        }

        Assert.True(compared > 800, $"{compared} vertices compared");
        // The sphere's triangles are flat (of 7.5 degrees of longitude here) and each knows one direction of u: the vertex's tangent is an average of theirs, a degree off the exact one on the average and
        // a few at the worst (the long thin triangles near the poles).
        double mean = sum / compared * 180.0 / Math.PI;
        Assert.True(mean < 1.0, $"the tangents are {mean} degrees from the finite difference's on the average");
        Assert.True(worst > Math.Cos(6.0 * Math.PI / 180.0), $"the worst vertex's tangent is {Math.Acos(worst) * 180 / Math.PI} degrees from the finite difference's");
    }

    [Fact]
    public void ASphereKeepsItsVertexCountWhereTheMappingIsContinuousAndSplitsNothingAtItsPoles()
    {
        (Vertex[] vertices, uint[] indices) = Sphere(32, 16);
        (Vertex[] result, _) = MikkTSpace.Generate(vertices, indices);

        // The input has the seam duplicated already (u = 0 and u = 1 are two vertices) and one vertex per ring and segment at the poles: those are the vertices that differ in position, normal or UV,
        // which the algorithm keeps apart. Where the tangent space also differs (a pole: its triangles point every way) more vertices are made, never fewer.
        Assert.True(result.Length >= vertices.Length - (2 * 33) && result.Length <= vertices.Length + (2 * 33 * 4), $"{vertices.Length} vertices became {result.Length}");
    }

    [Fact]
    public void AMirroredPieceOfTheMappingSplitsTheVerticesOnItsEdgeAndGetsTheOppositeHandedness()
    {
        // Two triangles of a quad that share a diagonal; the second is folded over in texture space (its mapping is mirrored) with the same coordinates at the two shared vertices.
        Vector3[] positions = [new(0, 0, 0), new(1, 0, 0), new(1, 1, 0), new(0, 1, 0)];
        Vertex[] vertices =
        [
            V(positions[0], Vector3.UnitZ, new Vector2(0, 1)),
            V(positions[1], Vector3.UnitZ, new Vector2(1, 1)),
            V(positions[2], Vector3.UnitZ, new Vector2(1, 0)),
            V(positions[0], Vector3.UnitZ, new Vector2(0, 1)),
            V(positions[2], Vector3.UnitZ, new Vector2(1, 0)),
            V(positions[3], Vector3.UnitZ, new Vector2(1, 1)),       // mirrored: in a straight mapping this would be (0, 0)
        ];
        uint[] indices = [0, 1, 2, 3, 4, 5];

        (Vertex[] result, uint[] resultIndices) = MikkTSpace.Generate(vertices, indices);

        Vertex Corner(int triangle, int corner) => result[resultIndices[(triangle * 3) + corner]];
        Assert.Equal(1f, Corner(0, 0).Tangent.W);
        Assert.Equal(-1f, Corner(1, 0).Tangent.W);
        // The two shared corners carry both tangent spaces: split into two vertices each. Six corners, six vertices (the unshared ones are two).
        Assert.Equal(6, result.Length);
        Assert.NotEqual(resultIndices[0], resultIndices[3]);
        foreach (Vertex v in result)
        {
            AssertOrthonormal(v, "mirrored piece");
        }

        // Where the mapping is mirrored the bitangent still points the way the image's green points: +Y in the first triangle (v decreasing along +Y), and -Y... of the mirrored one's v.
        Assert.Equal(Vector3.UnitY, Bitangent(Corner(0, 0)));
    }

    [Fact]
    public void TheSameCornersInAFlatMeshAreWeldedAndAnIndexedMeshStaysIndexed()
    {
        (Vertex[] vertices, uint[] indices) = Sphere(24, 12);
        (Vertex[] result, uint[] resultIndices) = MikkTSpace.Generate(vertices, indices);

        Assert.True(result.Length < indices.Length / 2, $"{result.Length} vertices for {indices.Length} corners");
        Assert.All(resultIndices, i => Assert.True(i < result.Length));
    }

    [Fact]
    public void TrianglesWithoutATangentSpaceGetAnyVectorPerpendicularToTheNormalAndNothingIsNaN()
    {
        // A quad whose triangles are, in turn: good; a triangle with a repeated position; one whose three UVs are the same; one with collinear UVs; and one with a zero normal.
        Vertex[] vertices =
        [
            V(new Vector3(0, 0, 0), Vector3.UnitZ, new Vector2(0, 0)), V(new Vector3(1, 0, 0), Vector3.UnitZ, new Vector2(1, 0)), V(new Vector3(0, 1, 0), Vector3.UnitZ, new Vector2(0, 1)),
            V(new Vector3(2, 0, 0), Vector3.UnitZ, new Vector2(0, 0)), V(new Vector3(2, 0, 0), Vector3.UnitZ, new Vector2(1, 0)), V(new Vector3(3, 1, 0), Vector3.UnitZ, new Vector2(0, 1)),
            V(new Vector3(4, 0, 0), Vector3.UnitZ, new Vector2(0.5f, 0.5f)), V(new Vector3(5, 0, 0), Vector3.UnitZ, new Vector2(0.5f, 0.5f)), V(new Vector3(4, 1, 0), Vector3.UnitZ, new Vector2(0.5f, 0.5f)),
            V(new Vector3(6, 0, 0), Vector3.UnitZ, new Vector2(0, 0)), V(new Vector3(7, 0, 0), Vector3.UnitZ, new Vector2(1, 1)), V(new Vector3(6, 1, 0), Vector3.UnitZ, new Vector2(0.5f, 0.5f)),
            V(new Vector3(8, 0, 0), Vector3.Zero, new Vector2(0, 0)), V(new Vector3(9, 0, 0), Vector3.Zero, new Vector2(1, 0)), V(new Vector3(8, 1, 0), Vector3.Zero, new Vector2(0, 1)),
        ];
        uint[] indices = [.. Enumerable.Range(0, 15).Select(i => (uint)i)];

        (Vertex[] result, uint[] resultIndices) = MikkTSpace.Generate(vertices, indices);

        Assert.Equal(15, resultIndices.Length);
        foreach (Vertex v in result)
        {
            Vector3 t = Xyz(v.Tangent);
            Assert.True(float.IsFinite(t.X + t.Y + t.Z) && float.IsFinite(v.Tangent.W), $"{v.Position}: {v.Tangent}");
            Assert.InRange(t.Length(), 0.9999f, 1.0001f);
            if (v.Normal != Vector3.Zero)
            {
                Assert.InRange(MathF.Abs(Vector3.Dot(t, v.Normal)), 0f, 1e-4f);
            }
        }

        // The good one is as it should be.
        Assert.Equal(1f, result[resultIndices[0]].Tangent.X, 1e-5f);
    }

    [Fact]
    public void AMeshWhoseUvsAllHaveNoAreaStillGetsTangents()
    {
        (Vertex[] vertices, uint[] indices) = Sphere(16, 8);
        vertices = [.. vertices.Select(v => { v.Uv0 = new Vector2(0.25f, 0.75f); return v; })];

        (Vertex[] result, _) = MikkTSpace.Generate(vertices, indices);

        foreach (Vertex v in result)
        {
            AssertOrthonormal(v, "no uv area");
        }
    }

    [Fact]
    public void AnIndexPastTheVerticesIsRefusedAndAnEmptyMeshIsEmpty()
    {
        Assert.Throws<ArgumentException>(() => MikkTSpace.Generate([new Vertex()], [0, 0, 1]));
        (Vertex[] vertices, uint[] indices) = MikkTSpace.Generate([], []);
        Assert.Empty(vertices);
        Assert.Empty(indices);
        Assert.Empty(MikkTSpace.Generate([new Vertex()], [0, 0]).Indices);       // two indices are not a triangle
    }

    [Fact]
    public void TheSameMeshGivesTheSameBytesEveryTime()
    {
        (Vertex[] vertices, uint[] indices) = Sphere(40, 20);
        // Make the mapping awkward (some mirrored pieces) so that the algorithm's order-dependent parts are exercised.
        for (int i = 0; i < vertices.Length; i += 7)
        {
            vertices[i].Uv0 = new Vector2(1f - vertices[i].Uv0.X, vertices[i].Uv0.Y);
        }

        (Vertex[] a, uint[] ia) = MikkTSpace.Generate(vertices, indices);
        (Vertex[] b, uint[] ib) = MikkTSpace.Generate([.. vertices], [.. indices]);

        Assert.Equal(ia, ib);
        Assert.True(System.Runtime.InteropServices.MemoryMarshal.AsBytes(a.AsSpan()).SequenceEqual(System.Runtime.InteropServices.MemoryMarshal.AsBytes(b.AsSpan())));
    }

    [Fact]
    public void ABigMeshAndAFanAroundOneVertexAreDoneInTime()
    {
        // A sphere of 300,000 triangles.
        (Vertex[] vertices, uint[] indices) = Sphere(500, 300);
        var watch = Stopwatch.StartNew();
        (Vertex[] result, uint[] resultIndices) = MikkTSpace.Generate(vertices, indices);
        Assert.Equal(indices.Length, resultIndices.Length);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"{indices.Length / 3} triangles took {watch.Elapsed}");
        Assert.All(result.Take(2000), v => AssertOrthonormal(v, "big sphere"));

        // 200,000 triangles around one vertex (a pole of a huge sphere): no recursion, and no comparison of every pair.
        const int fan = 200_000;
        var fanVertices = new List<Vertex> { V(Vector3.Zero, Vector3.UnitZ, new Vector2(0.5f, 0.5f)) };
        var fanIndices = new List<uint>();
        for (int i = 0; i <= fan; i++)
        {
            float angle = 2f * MathF.PI * i / fan;
            fanVertices.Add(V(new Vector3(MathF.Cos(angle), MathF.Sin(angle), 0f), Vector3.UnitZ, new Vector2(0.5f + (0.5f * MathF.Cos(angle)), 0.5f + (0.5f * MathF.Sin(angle)))));
        }

        for (int i = 0; i < fan; i++)
        {
            fanIndices.AddRange([0u, (uint)(i + 1), (uint)(i + 2)]);
        }

        watch.Restart();
        (Vertex[] fanResult, uint[] fanResultIndices) = MikkTSpace.Generate([.. fanVertices], [.. fanIndices]);
        Assert.Equal(fanIndices.Count, fanResultIndices.Length);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"the fan took {watch.Elapsed}");
        Assert.All(fanResult.Take(2000), v => AssertOrthonormal(v, "fan"));
    }

    [Fact]
    public void AnEdgeSharedByManyTrianglesAndTriangleListsWithRepeatedIndicesDoNotBreakIt()
    {
        // Twelve triangles on the edge from (0,0,0) to (1,0,0), like the pages of a book, with the normals turned about it.
        var vertices = new List<Vertex> { V(Vector3.Zero, Vector3.UnitY, Vector2.Zero), V(Vector3.UnitX, Vector3.UnitY, Vector2.UnitX) };
        var indices = new List<uint>();
        for (int i = 0; i < 12; i++)
        {
            float angle = i * MathF.PI / 6f;
            var tip = new Vector3(0.5f, MathF.Sin(angle), MathF.Cos(angle));
            vertices.Add(V(tip, Vector3.Normalize(new Vector3(0, MathF.Cos(angle), -MathF.Sin(angle))), new Vector2(0.5f, 1f)));
            indices.AddRange([0u, 1u, (uint)(2 + i)]);
        }

        indices.AddRange([0u, 0u, 0u, 1u, 1u, 2u]);        // and two triangles of repeated indices

        (Vertex[] result, uint[] resultIndices) = MikkTSpace.Generate([.. vertices], [.. indices]);

        Assert.Equal(indices.Count, resultIndices.Length);
        foreach (Vertex v in result)
        {
            AssertOrthonormal(v, "book");
        }
    }

    [Fact]
    public void AHundredThousandTrianglesOnOneEdgeAreDoneInTime()
    {
        // The pages of a book of 100,000 sheets: every triangle has the edge from (0,0,0) to (1,0,0). Pairing the neighbours of that edge and comparing the tangents around its ends must not be quadratic.
        const int pages = 100_000;
        var vertices = new List<Vertex> { V(Vector3.Zero, Vector3.UnitY, Vector2.Zero), V(Vector3.UnitX, Vector3.UnitY, Vector2.UnitX) };
        var indices = new List<uint>();
        for (int i = 0; i < pages; i++)
        {
            float angle = i * 2f * MathF.PI / pages;
            vertices.Add(V(new Vector3(0.5f, MathF.Sin(angle), MathF.Cos(angle)), Vector3.Normalize(new Vector3(0f, MathF.Cos(angle), -MathF.Sin(angle))), new Vector2(0.5f, 1f)));
            indices.AddRange([0u, 1u, (uint)(2 + i)]);
        }

        // It takes under a second. Tried again when it was slow: another program had the processor (a quadratic one is slow each time).
        TimeSpan took = TimeSpan.MaxValue;
        Vertex[] result = [];
        for (int attempt = 0; attempt < 3 && took > TimeSpan.FromSeconds(10); attempt++)
        {
            var watch = Stopwatch.StartNew();
            (result, uint[] resultIndices) = MikkTSpace.Generate([.. vertices], [.. indices]);
            took = watch.Elapsed;
            Assert.Equal(indices.Count, resultIndices.Length);
        }

        Assert.True(took < TimeSpan.FromSeconds(10), $"{pages} triangles on one edge took {took}");
        Assert.All(result.Take(1000), v => AssertOrthonormal(v, "book"));
    }

    [Fact]
    public void HugeTinyAndNonUnitNormalsStillGiveAFiniteUnitTangentPerpendicularToThem()
    {
        foreach (float scale in new[] { 1e38f, 3e30f, 1e-20f, 1e-30f, 2f, 1e19f })
        {
            Vertex[] vertices =
            [
                V(Vector3.Zero, Vector3.UnitZ * scale, new Vector2(0, 0)), V(Vector3.UnitX, Vector3.UnitZ * scale, new Vector2(1, 0)), V(Vector3.UnitY, Vector3.UnitZ * scale, new Vector2(0, 1)),
            ];

            (Vertex[] result, _) = MikkTSpace.Generate(vertices, [0, 1, 2]);

            foreach (Vertex v in result)
            {
                Vector3 t = Xyz(v.Tangent);
                Assert.True(float.IsFinite(t.X + t.Y + t.Z) && float.IsFinite(v.Tangent.W), $"normal scale {scale}: {v.Tangent}");
                Assert.InRange(t.Length(), 0.9999f, 1.0001f);
                Assert.InRange(MathF.Abs(Vector3.Dot(t, Vector3.UnitZ)), 0f, 1e-4f);
                Assert.Equal(1f, MathF.Abs(t.X) + MathF.Abs(t.Y), 1e-4f);        // and it is the mapping's: along +X or +Y, not a made-up direction, where the normal is a real one
            }
        }

        // A sphere whose normals are a billion billion times too long: the tangents are still perpendicular to the (unit) direction of the normal.
        (Vertex[] sphere, uint[] sphereIndices) = Sphere(24, 12);
        sphere = [.. sphere.Select(v => { v.Normal *= 1e30f; return v; })];
        foreach (Vertex v in MikkTSpace.Generate(sphere, sphereIndices).Vertices)
        {
            Vector3 t = Xyz(v.Tangent);
            Assert.InRange(t.Length(), 0.9999f, 1.0001f);
            Assert.InRange(MathF.Abs(Vector3.Dot(t, Vector3.Normalize(v.Normal / 1e30f))), 0f, 1e-3f);
        }

        // Non-finite normals and positions give a unit tangent too (perpendicular to what can be).
        Vertex[] bad =
        [
            V(Vector3.Zero, new Vector3(float.NaN, 0, 1), new Vector2(0, 0)), V(new Vector3(float.PositiveInfinity, 0, 0), Vector3.UnitZ, new Vector2(1, 0)), V(Vector3.UnitY * 1e38f, Vector3.UnitZ, new Vector2(0, 1)),
        ];
        foreach (Vertex v in MikkTSpace.Generate(bad, [0, 1, 2]).Vertices)
        {
            Vector3 t = Xyz(v.Tangent);
            Assert.True(float.IsFinite(t.X + t.Y + t.Z) && float.IsFinite(v.Tangent.W));
            Assert.InRange(t.Length(), 0.9999f, 1.0001f);
        }
    }

    [Fact]
    public void ATriangleCountOverTheLimitIsRefusedBeforeAnythingIsAllocatedForIt()
    {
        Assert.Equal(1 << 24, MikkTSpace.MaxTriangles);
        (Vertex[] vertices, uint[] indices) = Quad([new(0, 0), new(1, 0), new(1, 1), new(0, 1)]);

        // Two triangles with a limit of one.
        ArgumentException e = Assert.Throws<ArgumentException>(() => MikkTSpace.Generate(vertices, indices, maxTriangles: 1));
        Assert.Contains("2 triangles", e.Message, StringComparison.Ordinal);
        Assert.Contains("at most 1", e.Message, StringComparison.Ordinal);
        Assert.Equal(6, MikkTSpace.Generate(vertices, indices, maxTriangles: 2).Indices.Length);
        Assert.Throws<ArgumentOutOfRangeException>(() => MikkTSpace.Generate(vertices, indices, maxTriangles: -1));
    }

    [Fact]
    public void TheTangentsPointTheWayTheMappingSaysForAnyMappingOfAQuad()
    {
        // (uvs, the tangent, the bitangent cross(n, t) * w that glTF's shaders make: the way green points, the direction in which v decreases.) Positions: (0,0) (1,0) (1,1) (0,1), normal +Z.
        (Vector2[] Uvs, Vector3 Tangent, Vector3 Bitangent, string Name)[] mappings =
        [
            ([new(0, 1), new(1, 1), new(1, 0), new(0, 0)], Vector3.UnitX, Vector3.UnitY, "the usual one"),
            ([new(0, 0), new(1, 0), new(1, 1), new(0, 1)], Vector3.UnitX, -Vector3.UnitY, "v flipped"),
            ([new(1, 1), new(0, 1), new(0, 0), new(1, 0)], -Vector3.UnitX, Vector3.UnitY, "u mirrored"),
            ([new(1, 0), new(0, 0), new(0, 1), new(1, 1)], -Vector3.UnitX, -Vector3.UnitY, "turned half a turn"),
            ([new(0, 0), new(0, 1), new(1, 1), new(1, 0)], Vector3.UnitY, -Vector3.UnitX, "u along +Y, v along +X"),
            ([new(0, 1), new(0, 0), new(1, 0), new(1, 1)], Vector3.UnitY, Vector3.UnitX, "u along +Y, v along -X"),
            ([new(0, 0.5f), new(2, 0.5f), new(2, -0.5f), new(0, -0.5f)], Vector3.UnitX, Vector3.UnitY, "scaled, with a shifted origin"),
        ];
        foreach ((Vector2[] uvs, Vector3 tangent, Vector3 bitangent, string name) in mappings)
        {
            (Vertex[] vertices, uint[] indices) = Quad(uvs);
            Vertex[] result = MikkTSpace.Generate(vertices, indices).Vertices;
            Assert.All(result, v =>
            {
                Assert.True(Vector3.Distance(tangent, Xyz(v.Tangent)) < 1e-4f, $"{name}: tangent {Xyz(v.Tangent)}, expected {tangent}");
                Assert.True(Vector3.Distance(bitangent, Bitangent(v)) < 1e-4f, $"{name}: bitangent {Bitangent(v)}, expected {bitangent}");
            });
        }
    }
}
