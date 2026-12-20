using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using Weft.Content.Import;
using VhacdApi = Weft.Native.Vhacd.Vhacd;

namespace Weft.Content.Models;

/// <summary>Which collision shape a model has, as its sidecar's <c>&lt;Collision kind="…"/&gt;</c> names it. A byte, which is what the model file stores.</summary>
public enum CollisionKind : byte
{
    /// <summary>No shape: the model has no collision (the default).</summary>
    None = 0,

    /// <summary>The model's bounding box.</summary>
    Box = 1,

    /// <summary>The smallest convex shape around the model (<c>convex_hull</c>).</summary>
    ConvexHull = 2,

    /// <summary>Several convex hulls that follow a concave model: what a dynamic body of that model is made of.</summary>
    Decomposed = 3,

    /// <summary>The model's triangles: exact, and for static and kinematic bodies only.</summary>
    Mesh = 4,
}

/// <summary>
/// The collision shape of a model, in the model's own space: what <see cref="Bake"/> makes from its geometry when the model is imported, what the <c>.wmdl</c> stores (<see cref="WmdlFile"/>, the <c>COLL</c> block)
/// and what <c>PhysicsShape</c> is built from. Only the fields of its <see cref="Kind"/> are meaningful.
/// </summary>
public sealed class ModelCollision
{
    /// <summary>The most hulls a decomposed shape has.</summary>
    public const int MaxHulls = 1024;

    /// <summary>The most points a hull has.</summary>
    public const int MaxHullPoints = 1024;

    /// <summary>The most vertices a triangle mesh shape has.</summary>
    public const int MaxMeshVertices = 1 << 24;

    /// <summary>The most indices a triangle mesh shape has (three to a triangle).</summary>
    public const int MaxMeshIndices = 3 * (1 << 24);

    /// <summary>A model without a shape.</summary>
    public static ModelCollision None { get; } = new(CollisionKind.None);

    private ModelCollision(CollisionKind kind) => Kind = kind;

    /// <summary>Which shape it is.</summary>
    public CollisionKind Kind { get; }

    /// <summary>Box: the middle of the box.</summary>
    public Vector3 BoxCenter { get; private init; }

    /// <summary>Box: half its size along each axis.</summary>
    public Vector3 BoxHalfExtents { get; private init; }

    /// <summary>Convex hull (one) and decomposed (several): the points of each convex hull.</summary>
    public IReadOnlyList<Vector3[]> Hulls { get; private init; } = [];

    /// <summary>Mesh: the vertices of the triangles.</summary>
    public Vector3[] MeshVertices { get; private init; } = [];

    /// <summary>Mesh: three indices into <see cref="MeshVertices"/> for each triangle.</summary>
    public uint[] MeshIndices { get; private init; } = [];

    /// <summary>A box.</summary>
    public static ModelCollision FromBox(Vector3 center, Vector3 halfExtents)
    {
        if (!IsFinite(center) || !IsFinite(halfExtents) || halfExtents.X < 0 || halfExtents.Y < 0 || halfExtents.Z < 0)
        {
            throw new ArgumentException("A box shape needs finite numbers and half extents that are not negative.");
        }

        return new ModelCollision(CollisionKind.Box) { BoxCenter = center, BoxHalfExtents = halfExtents };
    }

    /// <summary>One convex hull (<see cref="CollisionKind.ConvexHull"/>) or several (<see cref="CollisionKind.Decomposed"/>).</summary>
    /// <param name="kind">One of the two.</param>
    /// <param name="hulls">The points of each hull: at least 4, at most <see cref="MaxHullPoints"/>, all numbers; one hull for the convex hull, at most <see cref="MaxHulls"/> otherwise.</param>
    public static ModelCollision FromHulls(CollisionKind kind, IReadOnlyList<Vector3[]> hulls)
    {
        ArgumentNullException.ThrowIfNull(hulls);
        if (kind is not (CollisionKind.ConvexHull or CollisionKind.Decomposed))
        {
            throw new ArgumentException("Hulls make a convex hull shape or a decomposed one.", nameof(kind));
        }

        if (hulls.Count == 0 || hulls.Count > MaxHulls || (kind == CollisionKind.ConvexHull && hulls.Count != 1))
        {
            throw new ArgumentException($"A {(kind == CollisionKind.ConvexHull ? "convex hull has one hull" : $"decomposed shape has 1 to {MaxHulls} hulls")}, not {hulls.Count}.", nameof(hulls));
        }

        foreach (Vector3[] hull in hulls)
        {
            if (hull.Length is < 4 or > MaxHullPoints)
            {
                throw new ArgumentException($"A hull has 4 to {MaxHullPoints} points, not {hull.Length}.", nameof(hulls));
            }

            foreach (Vector3 point in hull)
            {
                if (!IsFinite(point))
                {
                    throw new ArgumentException("A hull has a point that is not a number.", nameof(hulls));
                }
            }
        }

        return new ModelCollision(kind) { Hulls = hulls };
    }

    /// <summary>The triangles themselves.</summary>
    public static ModelCollision FromMesh(Vector3[] vertices, uint[] indices)
    {
        ArgumentNullException.ThrowIfNull(vertices);
        ArgumentNullException.ThrowIfNull(indices);
        if (vertices.Length is 0 or > MaxMeshVertices || indices.Length is 0 or > MaxMeshIndices || indices.Length % 3 != 0)
        {
            throw new ArgumentException($"A mesh shape has 1 to {MaxMeshVertices} vertices and a multiple of 3 indices (3 to {MaxMeshIndices}); this one has {vertices.Length} and {indices.Length}.");
        }

        foreach (Vector3 vertex in vertices)
        {
            if (!IsFinite(vertex))
            {
                throw new ArgumentException("A mesh shape has a vertex that is not a number.", nameof(vertices));
            }
        }

        foreach (uint index in indices)
        {
            if (index >= (uint)vertices.Length)
            {
                throw new ArgumentException($"A mesh shape has an index ({index}) past its {vertices.Length} vertices.", nameof(indices));
            }
        }

        return new ModelCollision(CollisionKind.Mesh) { MeshVertices = vertices, MeshIndices = indices };
    }

    private static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    /// <summary>
    /// Makes the shape the settings ask for from the model's geometry: every mesh of the model where its nodes place it, in the model's space, with identical positions merged. The convex hull and the decomposition run
    /// in the <c>vhacd</c> native library; the decomposition is slow (seconds for a model of many triangles at a high resolution) and gives the same hulls every time.
    /// </summary>
    /// <param name="model">The model.</param>
    /// <param name="settings">What to make; <see cref="CollisionKind.None"/> gives <see cref="None"/>.</param>
    /// <exception cref="ContentException">The model has no triangles, is flat (no volume to hull or decompose), or the <c>vhacd</c> library is not there.</exception>
    public static unsafe ModelCollision Bake(ModelData model, ImportCollision settings)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.Kind == CollisionKind.None)
        {
            return None;
        }

        (Vector3[] vertices, uint[] indices) = Merge(model);
        if (indices.Length == 0)
        {
            throw new ContentException($"'{model.Name}' has no triangles to make a collision shape from.");
        }

        switch (settings.Kind)
        {
            case CollisionKind.Box:
            {
                Vector3 min = new(float.MaxValue);
                Vector3 max = new(float.MinValue);
                foreach (Vector3 vertex in vertices)
                {
                    min = Vector3.Min(min, vertex);
                    max = Vector3.Max(max, vertex);
                }

                return FromBox((min + max) * 0.5f, (max - min) * 0.5f);
            }

            case CollisionKind.Mesh:
                if (vertices.Length > MaxMeshVertices || indices.Length > MaxMeshIndices)
                {
                    throw new ContentException($"'{model.Name}' has {indices.Length / 3} triangles; a mesh collision shape has at most {MaxMeshIndices / 3}. Use a box, a hull or a decomposition.");
                }

                return FromMesh(vertices, indices);

            case CollisionKind.ConvexHull:
            {
                float[] points = Flatten(vertices);
                try
                {
                    fixed (float* data = points)
                    {
                        Weft.Native.Vhacd.VhResult* result = VhacdApi.ConvexHull(data, (uint)vertices.Length, (uint)settings.MaxVerticesPerHull);
                        return result == null
                            ? throw new ContentException($"'{model.Name}' has no volume: its points are all in one plane or fewer than four, so there is no convex hull to make.")
                            : FromResult(CollisionKind.ConvexHull, result);
                    }
                }
                catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
                {
                    throw Missing(e);
                }
            }

            case CollisionKind.Decomposed:
            {
                float[] points = Flatten(vertices);
                try
                {
                    Weft.Native.Vhacd.VhSettings native = VhacdApi.DefaultSettings();
                    native.MaxHulls = (uint)settings.MaxHulls;
                    native.Resolution = (uint)settings.Resolution;
                    native.MaxVerticesPerHull = (uint)settings.MaxVerticesPerHull;
                    fixed (float* data = points)
                    fixed (uint* index = indices)
                    {
                        Weft.Native.Vhacd.VhResult* result = VhacdApi.Decompose(data, (uint)vertices.Length, index, (uint)(indices.Length / 3), &native);
                        return result == null
                            ? throw new ContentException($"'{model.Name}' could not be decomposed: it has no volume (a flat or empty mesh) or its settings are out of range (maxHulls {settings.MaxHulls}, resolution {settings.Resolution}, maxVerticesPerHull {settings.MaxVerticesPerHull}).")
                            : FromResult(CollisionKind.Decomposed, result);
                    }
                }
                catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
                {
                    throw Missing(e);
                }
            }

            default:
                throw new ContentException($"'{model.Name}': {settings.Kind} is not a collision shape this engine makes.");
        }
    }

    private static ContentException Missing(Exception inner) =>
        new("The native library 'vhacd' (convex hulls and decomposition) is not next to the program: build the native libraries (./build.sh native) or use a box or mesh collision shape.", inner);

    private static unsafe ModelCollision FromResult(CollisionKind kind, Weft.Native.Vhacd.VhResult* result)
    {
        try
        {
            uint count = VhacdApi.ResultHullCount(result);
            var hulls = new List<Vector3[]>((int)count);
            for (uint h = 0; h < count; h++)
            {
                uint pointCount = VhacdApi.HullVertexCount(result, h);
                float* points = VhacdApi.HullVertices(result, h);
                if (pointCount < 4 || points == null)
                {
                    continue;
                }

                var hull = new Vector3[pointCount];
                for (int p = 0; p < hull.Length; p++)
                {
                    hull[p] = new Vector3(points[p * 3], points[(p * 3) + 1], points[(p * 3) + 2]);
                }

                hulls.Add(hull);
            }

            if (hulls.Count == 0)
            {
                throw new ContentException("The decomposition made no hull.");
            }

            return FromHulls(kind, hulls);
        }
        finally
        {
            VhacdApi.ResultFree(result);
        }
    }

    private static float[] Flatten(Vector3[] vertices)
    {
        var flat = new float[vertices.Length * 3];
        for (int i = 0; i < vertices.Length; i++)
        {
            flat[i * 3] = vertices[i].X;
            flat[(i * 3) + 1] = vertices[i].Y;
            flat[(i * 3) + 2] = vertices[i].Z;
        }

        return flat;
    }

    /// <summary>
    /// Every mesh of the model once for each node that places it, with the node's matrix applied, as one vertex list (identical positions merged) and one triangle list. A node that mirrors (a negative determinant) has its
    /// triangles turned round so that they still face out. Triangles with a repeated vertex, and with an area of nothing, are dropped, and so are the vertices that no triangle uses.
    /// </summary>
    private static (Vector3[] Vertices, uint[] Indices) Merge(ModelData model)
    {
        var positions = new List<Vector3>();
        var indices = new List<uint>();
        var welded = new Dictionary<Vector3, uint>();
        foreach (MeshInstance instance in model.Instances)
        {
            MeshData mesh = model.Meshes[instance.Mesh];
            bool mirrored = instance.World.GetDeterminant() < 0;
            var map = new uint[mesh.Vertices.Length];
            for (int i = 0; i < map.Length; i++)
            {
                Vector3 position = Vector3.Transform(mesh.Vertices[i].Position, instance.World);
                if (!welded.TryGetValue(position, out uint index))
                {
                    index = (uint)positions.Count;
                    welded.Add(position, index);
                    positions.Add(position);
                }

                map[i] = index;
            }

            for (int i = 0; i + 2 < mesh.Indices.Length; i += 3)
            {
                uint a = map[mesh.Indices[i]];
                uint b = map[mesh.Indices[i + 1]];
                uint c = map[mesh.Indices[i + 2]];
                if (a == b || b == c || a == c || Vector3.Cross(positions[(int)b] - positions[(int)a], positions[(int)c] - positions[(int)a]).LengthSquared() == 0f)
                {
                    continue;
                }

                indices.Add(a);
                indices.Add(mirrored ? c : b);
                indices.Add(mirrored ? b : c);
            }
        }

        // A vertex that no triangle uses (a stray point, or one of a triangle that was dropped) is not part of the shape: it would stretch a box or a hull.
        var remap = new uint[positions.Count];
        Array.Fill(remap, uint.MaxValue);
        var kept = new List<Vector3>(positions.Count);
        for (int i = 0; i < indices.Count; i++)
        {
            if (remap[indices[i]] == uint.MaxValue)
            {
                remap[indices[i]] = (uint)kept.Count;
                kept.Add(positions[(int)indices[i]]);
            }

            indices[i] = remap[indices[i]];
        }

        return ([.. kept], [.. indices]);
    }

    /// <summary>A short text of what it is, for messages and dumps: <c>decomposed, 7 hulls</c>.</summary>
    public override string ToString() => Kind switch
    {
        CollisionKind.Box => $"box, half extents {BoxHalfExtents.X.ToString("R", CultureInfo.InvariantCulture)} {BoxHalfExtents.Y.ToString("R", CultureInfo.InvariantCulture)} {BoxHalfExtents.Z.ToString("R", CultureInfo.InvariantCulture)}",
        CollisionKind.ConvexHull => $"convex hull, {Hulls[0].Length} points",
        CollisionKind.Decomposed => $"decomposed, {Hulls.Count} hulls",
        CollisionKind.Mesh => $"mesh, {MeshIndices.Length / 3} triangles",
        _ => "none",
    };
}
