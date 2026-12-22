using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Native.Meshopt;
using MeshoptApi = Weft.Native.Meshopt.Meshopt;

namespace Weft.Content;

/// <summary>
/// One cluster of a mesh's cluster hierarchy (<see cref="ClusterHierarchy"/>): up to <see cref="ClusterLod.MaxTriangles"/> triangles of one level of detail, with the error of that level where it is and the error of the
/// coarser level that replaces it. A renderer draws a cluster when its own error, seen from the camera, is under the threshold and its parent's is not: every cluster decides alone, and the clusters drawn cover the mesh
/// without cracks.
/// </summary>
/// <param name="FirstIndex">Where its triangles begin in the mesh's indices followed by <see cref="ClusterHierarchy.LodIndices"/> (level 0's are in the mesh's own <see cref="MeshData.Indices"/>).</param>
/// <param name="IndexCount">Its indices: three to a triangle.</param>
/// <param name="Level">Its level of detail: 0 is the mesh as it is, each level about half the triangles of the one below.</param>
/// <param name="Bounds">The sphere its error is measured from (xyz the centre in the mesh's space, w the radius): for level 0 the sphere around its triangles, above it the sphere of the group it was made from.</param>
/// <param name="Error">How far, in the mesh's units, its triangles may be from the mesh's surface: 0 at level 0.</param>
/// <param name="ParentBounds">The sphere of the group of clusters that replaces it at the next level (the same for every cluster of its group).</param>
/// <param name="ParentError">The error of that group: <see cref="float.PositiveInfinity"/> for a cluster nothing replaces (the coarsest level of its part of the mesh).</param>
public readonly record struct ClusterData(uint FirstIndex, uint IndexCount, int Level, Vector4 Bounds, float Error, Vector4 ParentBounds, float ParentError);

/// <summary>
/// The levels of detail of a mesh as clusters of triangles (Docs/engine/graphics/cluster-lod.md), built at import by <see cref="ClusterLod.Build"/>: level 0 is the mesh itself, in the order of its clusters; each level
/// above is groups of the clusters below simplified to half and split into clusters again, until one group is left or the simplification stops. Every level shares the mesh's vertices.
/// </summary>
/// <param name="clusters">Every cluster, level by level (level 0 first).</param>
/// <param name="lodIndices">The indices of the levels above 0, which follow the mesh's own indices.</param>
public sealed class ClusterHierarchy(ClusterData[] clusters, uint[] lodIndices)
{
    /// <summary>Every cluster, level by level (level 0 first, in the order of the mesh's indices).</summary>
    public ClusterData[] Clusters { get; } = clusters;

    /// <summary>The indices of the levels above 0: a renderer puts them after <see cref="MeshData.Indices"/>, where <see cref="ClusterData.FirstIndex"/> counts them from.</summary>
    public uint[] LodIndices { get; } = lodIndices;

    /// <summary>How many levels there are: one more than the highest <see cref="ClusterData.Level"/>.</summary>
    public int Levels
    {
        get
        {
            int highest = 0;
            foreach (ClusterData cluster in Clusters)
            {
                highest = Math.Max(highest, cluster.Level);
            }

            return highest + 1;
        }
    }

    /// <summary>
    /// What is wrong with the hierarchy of a mesh of <paramref name="indexCount"/> indices, as the end of a sentence ("… whose cluster 3 is …"); null when nothing is. The levels go up from 0; level 0's clusters
    /// follow one another through the mesh's indices and cover them, the others lie in <see cref="LodIndices"/>; every cluster is whole triangles, at most <see cref="ClusterLod.MaxTriangles"/>; every sphere and
    /// error is a number (a parent's error may be infinite), no radius or error is negative and no cluster's error is larger than its parent's. A renderer that selects clusters relies on all of it.
    /// </summary>
    internal string? Problem(int indexCount)
    {
        long total = (long)indexCount + LodIndices.Length;
        long covered = 0;
        int level = 0;
        for (int i = 0; i < Clusters.Length; i++)
        {
            ClusterData cluster = Clusters[i];
            if (cluster.Level < level || cluster.Level >= ClusterLod.MaxLevels)
            {
                return $"cluster {i} is at level {cluster.Level} after level {level} (the levels go up from 0, under {ClusterLod.MaxLevels})";
            }

            level = cluster.Level;
            if (cluster.IndexCount == 0 || cluster.IndexCount % 3 != 0 || cluster.FirstIndex % 3 != 0 || cluster.IndexCount > ClusterLod.MaxTriangles * 3)
            {
                return $"cluster {i} is not 1 to {ClusterLod.MaxTriangles} whole triangles";
            }

            long end = (long)cluster.FirstIndex + cluster.IndexCount;
            if (level == 0 ? cluster.FirstIndex != covered || end > indexCount : cluster.FirstIndex < indexCount || end > total)
            {
                return level == 0
                    ? $"cluster {i} of level 0 does not follow the one before it in the mesh's indices"
                    : $"cluster {i} of level {level} is not in the indices of the levels of detail";
            }

            if (level == 0)
            {
                covered = end;
            }

            if (!Finite(cluster.Bounds) || !Finite(cluster.ParentBounds) || cluster.Bounds.W < 0 || cluster.ParentBounds.W < 0 || !float.IsFinite(cluster.Error) || cluster.Error < 0 || !(cluster.ParentError >= cluster.Error))
            {
                return $"cluster {i} has a sphere or an error that is not a number, is negative, or is larger than its parent's";
            }
        }

        return covered == indexCount ? null : "clusters of level 0 do not cover the mesh's indices";

        static bool Finite(Vector4 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z) && float.IsFinite(v.W);
    }
}

/// <summary>
/// Builds a mesh's <see cref="ClusterHierarchy"/> with meshoptimizer: clusters of up to <see cref="MaxTriangles"/> triangles and <see cref="MaxVertices"/> vertices; groups of about <see cref="GroupSize"/> clusters
/// (<c>meshopt_partitionClusters</c>), each simplified to half its triangles with its border locked (so the groups beside it, simplified or not, still meet it), then split into clusters again. The errors are made
/// monotonic: a group's error is at least the largest of its clusters', and its sphere holds theirs, so a coarser level never looks better than a finer one from anywhere. The same mesh always gives the same hierarchy.
/// </summary>
public static unsafe class ClusterLod
{
    /// <summary>The meshes that get a hierarchy: more triangles than this. A smaller one is drawn whole (its clusters would not save anything).</summary>
    public const int MinMeshTriangles = 4096;

    /// <summary>The most triangles of a cluster.</summary>
    public const int MaxTriangles = 128;

    /// <summary>The most vertices a cluster uses.</summary>
    public const int MaxVertices = 128;

    /// <summary>The clusters a group is made of, about.</summary>
    public const int GroupSize = 16;

    /// <summary>The most levels: a mesh's levels halve its triangles, so this is far more than any mesh needs; it only bounds a simplification that would not stop.</summary>
    public const int MaxLevels = 32;

    /// <summary>A group whose simplification keeps more than this share of its triangles has stopped simplifying: its clusters are the coarsest of their part of the mesh (as are those of a group whose simplified triangles would take more clusters than it has).</summary>
    public const float StallRatio = 0.85f;

    /// <summary>
    /// How much a change of the normals weighs in a simplification's error, against one of the positions (meshoptimizer measures both against the mesh's size). Without it a curved surface simplified within its error
    /// still has its normals spread over larger triangles: the light it is shaded with (the global illumination above all, which is looked up by the normal) shifts, in blotches, where the shape barely moves.
    /// </summary>
    public const float NormalWeight = 0.5f;

    /// <summary>
    /// The hierarchy of a mesh with more than <see cref="MinMeshTriangles"/> triangles, and its indices in the order of the level-0 clusters (the same triangles: what <see cref="MeshData.Indices"/> becomes); for a
    /// smaller mesh, its indices as they are and no hierarchy.
    /// </summary>
    public static (uint[] Indices, ClusterHierarchy? Hierarchy) Build(Vertex[] vertices, uint[] indices)
    {
        if (indices.Length / 3 <= MinMeshTriangles || vertices.Length == 0)
        {
            return (indices, null);
        }

        fixed (Vertex* vertexData = vertices)
        {
            var mesh = new Geometry((float*)vertexData, (nuint)vertices.Length);
            var clusters = new List<ClusterData>();
            var lodIndices = new List<uint>();

            // Level 0: the mesh's own triangles, in the clusters' order.
            List<uint[]> level0 = mesh.Split(indices);
            var reordered = new uint[indices.Length];
            var current = new List<int>(level0.Count);
            uint cursor = 0;
            foreach (uint[] cluster in level0)
            {
                cluster.CopyTo(reordered, cursor);
                current.Add(clusters.Count);
                clusters.Add(new ClusterData(cursor, (uint)cluster.Length, 0, mesh.ClusterSphere(cluster), 0f, default, float.PositiveInfinity));
                cursor += (uint)cluster.Length;
            }

            var triangles = new Dictionary<int, uint[]>(level0.Count);
            for (int i = 0; i < level0.Count; i++)
            {
                triangles[current[i]] = level0[i];
            }

            uint lodBase = (uint)indices.Length;
            for (int level = 1; level < MaxLevels && current.Count > 1; level++)
            {
                var next = new List<int>();
                foreach (List<int> group in mesh.Partition(current, triangles))
                {
                    int merged = 0;
                    foreach (int c in group)
                    {
                        merged += triangles[c].Length;
                    }

                    var groupIndices = new uint[merged];
                    int at = 0;
                    float childError = 0f;
                    var spheres = new Vector4[group.Count];
                    for (int g = 0; g < group.Count; g++)
                    {
                        uint[] own = triangles[group[g]];
                        own.CopyTo(groupIndices, at);
                        at += own.Length;
                        childError = MathF.Max(childError, clusters[group[g]].Error);
                        spheres[g] = clusters[group[g]].Bounds;
                    }

                    // A group stops when it no longer simplifies, or when its triangles would take more clusters than it has: its clusters keep a parent error of infinity. The second keeps every cut of the
                    // hierarchy to at most as many clusters as level 0 has, which is the room a renderer makes for a mesh's draws.
                    (uint[] simplified, float simplifyError) = mesh.Simplify(groupIndices);
                    List<uint[]> split = simplified.Length > merged * StallRatio ? [] : mesh.Split(simplified);
                    if (split.Count == 0 || split.Count > group.Count)
                    {
                        continue;
                    }

                    float error = MathF.Max(simplifyError, childError);
                    Vector4 sphere = Geometry.SphereAround(spheres);
                    foreach (int c in group)
                    {
                        clusters[c] = clusters[c] with { ParentBounds = sphere, ParentError = error };
                        triangles.Remove(c);
                    }

                    foreach (uint[] cluster in split)
                    {
                        next.Add(clusters.Count);
                        triangles[clusters.Count] = cluster;
                        clusters.Add(new ClusterData(lodBase + (uint)lodIndices.Count, (uint)cluster.Length, level, sphere, error, default, float.PositiveInfinity));
                        lodIndices.AddRange(cluster);
                    }
                }

                current = next;
            }

            return (reordered, new ClusterHierarchy([.. clusters], [.. lodIndices]));
        }
    }

    /// <summary>The mesh's positions and normals, for meshoptimizer: the first three floats of each <see cref="Vertex"/>, and the three after them.</summary>
    private readonly struct Geometry
    {
        private static readonly nuint Stride = (nuint)sizeof(Vertex);

        /// <summary>Where a <see cref="Vertex"/>'s normal starts, in floats.</summary>
        private const int NormalOffset = 3;
        private readonly float* _positions;
        private readonly nuint _vertexCount;

        public Geometry(float* positions, nuint vertexCount)
        {
            _positions = positions;
            _vertexCount = vertexCount;
        }

        /// <summary>Splits triangles into clusters (<c>meshopt_buildMeshlets</c>), each as indices into the mesh's vertices.</summary>
        public List<uint[]> Split(uint[] indices)
        {
            nuint bound = MeshoptApi.BuildMeshletsBound((nuint)indices.Length, MaxVertices, MaxTriangles);
            var meshlets = new Meshlet[bound];
            var meshletVertices = new uint[bound * MaxVertices];
            var meshletTriangles = new byte[bound * MaxTriangles * 3];
            nuint count;
            fixed (Meshlet* meshletData = meshlets)
            fixed (uint* vertexData = meshletVertices)
            fixed (byte* triangleData = meshletTriangles)
            fixed (uint* indexData = indices)
            {
                count = MeshoptApi.BuildMeshlets(meshletData, vertexData, triangleData, indexData, (nuint)indices.Length, _positions, _vertexCount, Stride, MaxVertices, MaxTriangles, 0f);
            }

            var clusters = new List<uint[]>((int)count);
            for (int m = 0; m < (int)count; m++)
            {
                Meshlet meshlet = meshlets[m];
                var cluster = new uint[meshlet.TriangleCount * 3];
                for (int i = 0; i < cluster.Length; i++)
                {
                    cluster[i] = meshletVertices[meshlet.VertexOffset + meshletTriangles[meshlet.TriangleOffset + i]];
                }

                clusters.Add(cluster);
            }

            return clusters;
        }

        /// <summary>Groups the clusters <paramref name="ids"/> by where they are and what they share (<c>meshopt_partitionClusters</c>), in the order of the groups' numbers.</summary>
        public List<List<int>> Partition(List<int> ids, Dictionary<int, uint[]> triangles)
        {
            int total = 0;
            foreach (int id in ids)
            {
                total += triangles[id].Length;
            }

            var all = new uint[total];
            var counts = new uint[ids.Count];
            int at = 0;
            for (int i = 0; i < ids.Count; i++)
            {
                uint[] own = triangles[ids[i]];
                own.CopyTo(all, at);
                at += own.Length;
                counts[i] = (uint)own.Length;
            }

            var partition = new uint[ids.Count];
            nuint groups;
            fixed (uint* partitionData = partition)
            fixed (uint* indexData = all)
            fixed (uint* countData = counts)
            {
                groups = MeshoptApi.PartitionClusters(partitionData, indexData, (nuint)total, countData, (nuint)ids.Count, _positions, _vertexCount, Stride, GroupSize);
            }

            var result = new List<List<int>>((int)groups);
            for (int g = 0; g < (int)groups; g++)
            {
                result.Add([]);
            }

            for (int i = 0; i < ids.Count; i++)
            {
                result[(int)partition[i]].Add(ids[i]);
            }

            result.RemoveAll(static group => group.Count == 0);
            return result;
        }

        /// <summary>
        /// The triangles of a group simplified toward half their number, with the group's border locked (its open edges: where it meets the other groups, and the mesh's own borders), and the error of the result in the
        /// mesh's units: how far the surface moved, with how far its normals turned (<see cref="NormalWeight"/>).
        /// </summary>
        public (uint[] Indices, float Error) Simplify(uint[] indices)
        {
            nuint target = (nuint)(indices.Length / 6 * 3);
            var destination = new uint[indices.Length];
            float error;
            nuint written;
            fixed (uint* destinationData = destination)
            fixed (uint* indexData = indices)
            {
                const uint options = MeshoptApi.SimplifyLockBorder | MeshoptApi.SimplifySparse | MeshoptApi.SimplifyErrorAbsolute;
                float* weights = stackalloc float[3] { NormalWeight, NormalWeight, NormalWeight };
                written = MeshoptApi.SimplifyWithAttributes(destinationData, indexData, (nuint)indices.Length, _positions, _vertexCount, Stride, _positions + NormalOffset, Stride, weights, 3, null, target, float.MaxValue, options, &error);
            }

            return (destination[..(int)written], error);
        }

        /// <summary>The sphere around a cluster's triangles (<c>meshopt_computeClusterBounds</c>).</summary>
        public Vector4 ClusterSphere(uint[] indices)
        {
            fixed (uint* indexData = indices)
            {
                Bounds bounds = MeshoptApi.ComputeClusterBounds(indexData, (nuint)indices.Length, _positions, _vertexCount, Stride);
                return new Vector4(bounds.Center[0], bounds.Center[1], bounds.Center[2], bounds.Radius);
            }
        }

        /// <summary>The sphere around <paramref name="spheres"/> (<c>meshopt_computeSphereBounds</c>), made a little larger if it must, so that it holds every one of them whatever the rounding.</summary>
        public static Vector4 SphereAround(Vector4[] spheres)
        {
            Bounds bounds;
            fixed (Vector4* data = spheres)
            {
                bounds = MeshoptApi.ComputeSphereBounds((float*)data, (nuint)spheres.Length, (nuint)sizeof(Vector4), (float*)data + 3, (nuint)sizeof(Vector4));
            }

            var center = new Vector3(bounds.Center[0], bounds.Center[1], bounds.Center[2]);
            float radius = bounds.Radius;
            foreach (Vector4 sphere in spheres)
            {
                radius = MathF.Max(radius, Vector3.Distance(center, new Vector3(sphere.X, sphere.Y, sphere.Z)) + sphere.W);
            }

            return new Vector4(center, radius);
        }
    }
}
