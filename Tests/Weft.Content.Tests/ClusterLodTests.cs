using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Weft.Content.Formats;
using Weft.Content.Models;
using Xunit;

namespace Weft.Content.Tests;

/// <summary>The cluster hierarchy of a mesh (<see cref="ClusterLod"/>) and its place in the model file (version 5).</summary>
public sealed class ClusterLodTests
{
    private static readonly (Vertex[] Vertices, uint[] Indices) s_grid = Grid(80);

    /// <summary>A rolling heightfield of <paramref name="n"/> by <paramref name="n"/> quads: open at its edges, curved enough that simplifying it has an error.</summary>
    private static (Vertex[] Vertices, uint[] Indices) Grid(int n)
    {
        var vertices = new Vertex[(n + 1) * (n + 1)];
        for (int z = 0; z <= n; z++)
        {
            for (int x = 0; x <= n; x++)
            {
                vertices[(z * (n + 1)) + x] = new Vertex { Position = new Vector3(x * 0.1f, 0.4f * MathF.Sin(x * 0.15f) * MathF.Cos(z * 0.11f), z * 0.1f), Normal = Vector3.UnitY };
            }
        }

        var indices = new List<uint>();
        for (int z = 0; z < n; z++)
        {
            for (int x = 0; x < n; x++)
            {
                uint a = (uint)((z * (n + 1)) + x), b = a + 1, c = a + (uint)(n + 1), d = c + 1;
                indices.AddRange([a, c, b, b, c, d]);
            }
        }

        return (vertices, [.. indices]);
    }

    private static (uint[] Indices, ClusterHierarchy Hierarchy) Built()
    {
        (uint[] indices, ClusterHierarchy? hierarchy) = ClusterLod.Build(s_grid.Vertices, s_grid.Indices);
        Assert.NotNull(hierarchy);
        return (indices, hierarchy);
    }

    /// <summary>The clusters a renderer would draw if every cluster's error were seen as <paramref name="threshold"/> wherever it is: its own error at most that, its parent's over it.</summary>
    private static ClusterData[] Cut(ClusterHierarchy hierarchy, float threshold) => [.. hierarchy.Clusters.Where(c => c.Error <= threshold && threshold < c.ParentError)];

    private static uint[] TrianglesOf(IEnumerable<ClusterData> clusters, uint[] indices, ClusterHierarchy hierarchy)
    {
        uint[] all = [.. indices, .. hierarchy.LodIndices];
        return [.. clusters.SelectMany(c => all.Skip((int)c.FirstIndex).Take((int)c.IndexCount))];
    }

    /// <summary>Each edge of the triangles (by the positions of its ends) and how many triangles use it.</summary>
    private static Dictionary<(Vector3, Vector3), int> Edges(uint[] triangles, Vertex[] vertices)
    {
        var edges = new Dictionary<(Vector3, Vector3), int>();
        for (int t = 0; t < triangles.Length; t += 3)
        {
            for (int e = 0; e < 3; e++)
            {
                Vector3 p = vertices[triangles[t + e]].Position, q = vertices[triangles[t + ((e + 1) % 3)]].Position;
                (Vector3, Vector3) key = Less(p, q) ? (p, q) : (q, p);
                edges[key] = edges.GetValueOrDefault(key) + 1;
            }
        }

        return edges;

        static bool Less(Vector3 a, Vector3 b) => a.X != b.X ? a.X < b.X : a.Y != b.Y ? a.Y < b.Y : a.Z < b.Z;
    }

    private static HashSet<(Vector3, Vector3)> OpenEdges(uint[] triangles, Vertex[] vertices) => [.. Edges(triangles, vertices).Where(e => e.Value == 1).Select(e => e.Key)];

    /// <summary>A triangle as its corners from the lowest index, keeping the winding: the same triangle whichever corner a list starts it at.</summary>
    private static IEnumerable<(uint, uint, uint)> Canonical(uint[] indices)
    {
        for (int t = 0; t < indices.Length; t += 3)
        {
            uint a = indices[t], b = indices[t + 1], c = indices[t + 2];
            yield return a <= b && a <= c ? (a, b, c) : b <= c ? (b, c, a) : (c, a, b);
        }
    }

    [Fact]
    public void ASmallMeshGetsNoHierarchyAndKeepsItsIndices()
    {
        (Vertex[] vertices, uint[] indices) = Grid(40); // 3200 triangles

        (uint[] result, ClusterHierarchy? hierarchy) = ClusterLod.Build(vertices, indices);

        Assert.Null(hierarchy);
        Assert.Same(indices, result);
    }

    [Fact]
    public void LevelZeroIsTheMeshItsTrianglesInTheClustersOrder()
    {
        (uint[] indices, ClusterHierarchy hierarchy) = Built();

        Assert.Equal(Canonical(s_grid.Indices).Order(), Canonical(indices).Order());
        ClusterData[] level0 = [.. hierarchy.Clusters.TakeWhile(c => c.Level == 0)];
        Assert.Equal(indices.Length, level0.Sum(c => (int)c.IndexCount));
        Assert.All(level0, c => Assert.InRange((int)c.IndexCount, 3, ClusterLod.MaxTriangles * 3));
        Assert.All(level0, c => Assert.Equal(0f, c.Error));
        Assert.Null(hierarchy.Problem(indices.Length));
    }

    [Fact]
    public void EachLevelHasFewerTrianglesAndTheErrorsGrowTowardTheRoot()
    {
        (uint[] indices, ClusterHierarchy hierarchy) = Built();

        int[] triangles = [.. Enumerable.Range(0, hierarchy.Levels).Select(l => hierarchy.Clusters.Where(c => c.Level == l).Sum(c => (int)c.IndexCount / 3))];
        Assert.True(hierarchy.Levels >= 4, $"{hierarchy.Levels} levels");
        for (int l = 1; l < triangles.Length; l++)
        {
            Assert.True(triangles[l] < triangles[l - 1] * ClusterLod.StallRatio, $"level {l} has {triangles[l]} triangles, level {l - 1} {triangles[l - 1]}");
        }

        // The error of a cluster is never more than its parent's, and the parent's sphere holds its own: a coarser level never looks better than a finer one from anywhere.
        foreach (ClusterData cluster in hierarchy.Clusters.Where(c => float.IsFinite(c.ParentError)))
        {
            Assert.True(cluster.ParentError >= cluster.Error);
            float reach = Vector3.Distance(Center(cluster.Bounds), Center(cluster.ParentBounds)) + cluster.Bounds.W;
            Assert.True(reach <= cluster.ParentBounds.W * 1.0001f, $"a sphere reaching {reach} out of its parent's {cluster.ParentBounds.W}");
        }

        Assert.Contains(hierarchy.Clusters, c => c.Error > 0);
        Assert.All(hierarchy.Clusters.Where(c => c.Level > 0), c => Assert.True(c.FirstIndex >= indices.Length));

        static Vector3 Center(Vector4 sphere) => new(sphere.X, sphere.Y, sphere.Z);
    }

    [Fact]
    public void EveryCutCoversTheMeshWithoutCracksOrOverlaps()
    {
        (uint[] indices, ClusterHierarchy hierarchy) = Built();
        HashSet<(Vector3, Vector3)> border = OpenEdges(indices, s_grid.Vertices);
        float largest = hierarchy.Clusters.Max(c => c.Error);
        int level0 = hierarchy.Clusters.Count(c => c.Level == 0);

        int previous = int.MaxValue;
        foreach (float threshold in new[] { 0f, largest / 64, largest / 16, largest / 4, largest, float.MaxValue })
        {
            uint[] triangles = TrianglesOf(Cut(hierarchy, threshold), indices, hierarchy);

            // The open edges of the cut are the mesh's own border (locked by every simplification): a crack between two levels would open more, two levels over each other would use an edge three times.
            Assert.True(border.SetEquals(OpenEdges(triangles, s_grid.Vertices)), $"the cut at {threshold} has open edges the mesh does not");
            Assert.All(Edges(triangles, s_grid.Vertices).Values, uses => Assert.InRange(uses, 1, 2));
            Assert.True(triangles.Length / 3 <= previous, $"the cut at {threshold} has more triangles ({triangles.Length / 3}) than a finer one ({previous})");
            Assert.True(Cut(hierarchy, threshold).Length <= level0, $"the cut at {threshold} has more clusters than level 0 ({level0}): more draws than a renderer makes room for");
            previous = triangles.Length / 3;
        }

        Assert.True(previous * 8 < indices.Length / 3, $"the coarsest cut keeps {previous} of {indices.Length / 3} triangles");
    }

    [Fact]
    public void TheErrorCountsHowFarTheNormalsTurn()
    {
        // A flat grid: simplifying it moves no point of its surface. Its normals are either all up, or rolling as if it were curved (a surface shaded smooth); only the second's levels look different from far away.
        (Vertex[] flat, uint[] indices) = Grid(80);
        for (int i = 0; i < flat.Length; i++)
        {
            flat[i].Position.Y = 0f;
        }

        Vertex[] rolling = [.. flat.Select(v => v with { Normal = Vector3.Normalize(new Vector3(0.6f * MathF.Sin(v.Position.X * 1.5f), 1f, 0.6f * MathF.Cos(v.Position.Z * 1.1f))) })];

        (_, ClusterHierarchy? plain) = ClusterLod.Build(flat, indices);
        (_, ClusterHierarchy? shaded) = ClusterLod.Build(rolling, indices);

        Assert.NotNull(plain);
        Assert.NotNull(shaded);
        // The flat grid's errors are the rounding of the simplifier's sums (millimetres on a grid 8 m across); the rolling normals' grow to the size of the grid.
        float flatError = plain.Clusters.Max(c => c.Error);
        float rollingError = shaded.Clusters.Max(c => c.Error);
        Assert.True(flatError < 0.01f, $"a flat grid has an error of {flatError}");
        Assert.True(rollingError > 1000 * flatError, $"the rolling normals give an error of {rollingError}, the flat grid {flatError}");
    }

    [Fact]
    public void TheSameMeshGivesTheSameHierarchy()
    {
        (uint[] indices, ClusterHierarchy hierarchy) = Built();
        (uint[] again, ClusterHierarchy other) = Built();

        Assert.Equal(indices, again);
        Assert.Equal(hierarchy.Clusters, other.Clusters);
        Assert.Equal(hierarchy.LodIndices, other.LodIndices);
    }

    [Fact]
    public void TheLoaderBuildsTheLevelsOnlyWhenAsked()
    {
        var builder = new GltfBuilder().AddMesh([.. s_grid.Vertices.Select(v => v.Position)], indices: s_grid.Indices);

        MeshData plain = Assert.Single(GltfLoader.Load(builder.ToBytes(), "", null, "grid").Meshes);
        MeshData clustered = Assert.Single(GltfLoader.Load(builder.ToBytes(), "", new ContentOptions { BuildClusters = true }, "grid").Meshes);

        Assert.Null(plain.Clusters);
        Assert.NotNull(clustered.Clusters);
        Assert.Null(clustered.Clusters.Problem(clustered.Indices.Length));
        Assert.Equal(Canonical(plain.Indices).Order(), Canonical(clustered.Indices).Order());
    }

    // ---- The file ---------------------------------------------------------------------------------------------------------------------

    private static ModelData Model(params MeshData[] meshes) => new()
    {
        Name = "m",
        Meshes = meshes,
        Instances = [.. meshes.Select((_, i) => new MeshInstance(i, Matrix4x4.Identity))],
        Materials = [],
        Textures = [],
        Lights = [],
        BoundsMin = Vector3.Zero,
        BoundsMax = Vector3.One,
    };

    private static MeshData Clustered(string name = "grid")
    {
        (uint[] indices, ClusterHierarchy hierarchy) = Built();
        return new MeshData(name, s_grid.Vertices, indices, -1, Vector3.Zero, Vector3.One) { Clusters = hierarchy };
    }

    private static MeshData Triangle() => new("t", [new Vertex(), new Vertex { Position = Vector3.UnitX }, new Vertex { Position = Vector3.UnitY }], [0, 1, 2], -1, Vector3.Zero, Vector3.One);

    /// <summary>The same file as another version, with another META and other bytes in the blocks where asked; the checksums are right, so the reader has to judge the content.</summary>
    private static byte[] Rewrap(byte[] file, int version, Func<byte[], byte[]> meta, Func<uint, byte[], byte[]?>? block = null)
    {
        BinaryAsset asset = BinaryAsset.Read(file, "x");
        var writer = new BinaryAssetWriter(WmdlFile.Magic, version);
        writer.AddMeta(meta(asset.Meta.ToArray()));
        for (int i = 1; i < asset.Blocks.Count; i++)
        {
            BinaryBlock b = asset.Blocks[i];
            byte[] raw = asset.ReadBlock(i).ToArray();
            if ((block is null ? raw : block(b.Kind, raw)) is { } bytes)
            {
                writer.AddBlock(b.Kind, bytes, b.Codec, b.AlignmentLog2, b.Stride, b.Flags);
            }
        }

        return writer.ToArray();
    }

    private static string Refused(byte[] file) => Assert.Throws<ContentException>(() => WmdlFile.Read(file, "x.wmdl").ToModelData([])).Message;

    [Fact]
    public void TheHierarchyComesBackFromTheFileExactly()
    {
        MeshData mesh = Clustered();
        ModelData model = Model(Triangle(), mesh);

        byte[] file = WmdlFile.Write(model);
        WmdlFile read = WmdlFile.Read(file, "grid.wmdl");
        ModelData loaded = read.ToModelData([]);

        Assert.Equal(WmdlFile.FormatVersion, read.Container.FormatVersion);
        Assert.Equal(file, WmdlFile.Write(model)); // the same bytes every time
        Assert.Contains(read.Container.Blocks, b => b.Kind == WmdlFile.ClusterKindId);
        Assert.Null(loaded.Meshes[0].Clusters);
        Assert.Equal(Canonical(mesh.Indices), Canonical(loaded.Meshes[1].Indices)); // the index codec keeps the triangles and their order, and may start a triangle at another corner
        Assert.Equal(mesh.Clusters!.Clusters, loaded.Meshes[1].Clusters!.Clusters);
        Assert.Equal(Canonical(mesh.Clusters.LodIndices), Canonical(loaded.Meshes[1].Clusters!.LodIndices));

        using var output = new System.IO.StringWriter();
        AssetDumpers.Dump(file, "grid.wmdl", output);
        Assert.Contains($"mesh 1 clusters = {mesh.Clusters.Clusters.Length} in CLUS, {mesh.Clusters.LodIndices.Length} indices of levels of detail after its own in I001", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void AVersion4FileIsReadAsAModelWithNoClusters()
    {
        byte[] file = WmdlFile.Write(Model(Triangle()));

        WmdlFile read = WmdlFile.Read(Rewrap(file, 4, meta => meta[..^(8 + 12 + 4)]), "old.wmdl"); // version 5 added a mesh's two cluster counts at the end of META (and version 6 three numbers after them, version 8 an empty name)

        Assert.Equal(4, read.Container.FormatVersion);
        Assert.Null(Assert.Single(read.ToModelData([]).Meshes).Clusters);
        Assert.DoesNotContain(read.Container.Blocks, b => b.Kind == WmdlFile.ClusterKindId);
    }

    [Fact]
    public void ClustersThatARendererCouldNotTrustAreRefused()
    {
        byte[] file = WmdlFile.Write(Model(Clustered()));
        byte[] Changed(Action<Span<byte>> change) => Rewrap(file, WmdlFile.FormatVersion, m => m, (kind, raw) =>
        {
            if (kind == WmdlFile.ClusterKindId)
            {
                change(raw);
            }

            return raw;
        });

        // An error over its parent's: a coarser level would be drawn where a finer one is.
        Assert.Contains("cluster 0 has a sphere or an error", Refused(Changed(raw => BitConverter.TryWriteBytes(raw[28..], 1e9f))), StringComparison.Ordinal);
        Assert.Contains("cluster 0 has a sphere or an error", Refused(Changed(raw => BitConverter.TryWriteBytes(raw[12..], float.NaN))), StringComparison.Ordinal);

        // Level 0 must be the mesh's own indices, cluster after cluster; the levels above, the indices after them.
        Assert.Contains("cluster 1 of level 0 does not follow", Refused(Changed(raw => BitConverter.TryWriteBytes(raw[WmdlFile.ClusterRecordSize..], 3u))), StringComparison.Ordinal);
        Assert.Contains("not 1 to 128 whole triangles", Refused(Changed(raw => BitConverter.TryWriteBytes(raw[4..], 4u))), StringComparison.Ordinal);
        Assert.Contains("is at level 0 after level", Refused(Changed(raw => BitConverter.TryWriteBytes(raw[(raw.Length - WmdlFile.ClusterRecordSize + 8)..], 0))), StringComparison.Ordinal);

        // The blocks must be the ones the counts ask for.
        Assert.Contains("blocks", Assert.Throws<ContentException>(() => WmdlFile.Read(Rewrap(file, WmdlFile.FormatVersion, m => m, (kind, raw) => kind == WmdlFile.ClusterKindId ? null : raw), "x.wmdl")).Message, StringComparison.Ordinal);
        byte[] plain = WmdlFile.Write(Model(Triangle()));
        Assert.Contains("indices of levels of detail and no clusters", Assert.Throws<ContentException>(() => WmdlFile.Read(Rewrap(plain, WmdlFile.FormatVersion, m => [.. m[..^(8 + 12 + 4)], 3, 0, 0, 0, 0, 0, 0, 0, .. m[^(12 + 4)..]]), "x.wmdl")).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AHierarchyThatDoesNotFitItsMeshIsNotWritten()
    {
        MeshData good = Clustered();
        ClusterData[] clusters = [.. good.Clusters!.Clusters];
        clusters[0] = clusters[0] with { Level = 1 };
        var bad = new MeshData("grid", good.Vertices, good.Indices, -1, Vector3.Zero, Vector3.One) { Clusters = new ClusterHierarchy(clusters, good.Clusters.LodIndices) };

        Assert.Contains("cluster hierarchy whose", Assert.Throws<ArgumentException>(() => WmdlFile.Write(Model(bad))).Message, StringComparison.Ordinal);
    }
}
