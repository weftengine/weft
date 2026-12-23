using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Native.Recast;
using RecastApi = Weft.Native.Recast.Recast;

namespace Weft.Navigation;

/// <summary>
/// A baked mesh loaded into Recast, with the query that asks it things: what a <see cref="NavigationSystem"/> keeps for each volume. Every position here is a float, relative to the centre of the volume (the system
/// converts the world's doubles); it is used from one thread at a time, the one that runs the system.
/// </summary>
internal sealed unsafe class NavMeshInstance : IDisposable
{
    private const int MaxPathPoints = 512;

    private NvNavMesh* _mesh;
    private NvQuery* _query;
    private readonly NvVec3[] _points = new NvVec3[MaxPathPoints];

    private NavMeshInstance(NavMeshData data, NvNavMesh* mesh, NvQuery* query)
    {
        Data = data;
        _mesh = mesh;
        _query = query;
    }

    /// <summary>The data the mesh was loaded from.</summary>
    public NavMeshData Data { get; }

    /// <summary>How many tiles the mesh has.</summary>
    public int TileCount => (int)RecastApi.NavmeshTileCount(_mesh);

    /// <summary>How many polygons the mesh has.</summary>
    public int PolygonCount => (int)RecastApi.NavmeshPolyCount(_mesh);

    /// <summary>Loads the mesh of <paramref name="data"/>.</summary>
    /// <exception cref="NavigationException">The native library did not load, or the bytes are not a mesh.</exception>
    public static NavMeshInstance Create(NavMeshData data)
    {
        try
        {
            int status;
            NvNavMesh* mesh;
            fixed (byte* bytes = data.Mesh)
            {
                mesh = RecastApi.NavmeshDeserialize(bytes, (uint)data.Mesh.Length, &status);
            }

            if (mesh == null)
            {
                throw new NavigationException($"The navigation mesh bytes are not valid ({(NvStatus)status}).");
            }

            NvQuery* query = RecastApi.QueryCreate(mesh, 2048, 256);
            if (query == null)
            {
                RecastApi.NavmeshDestroy(mesh);
                throw new NavigationException("Recast could not make a query for the navigation mesh.");
            }

            return new NavMeshInstance(data, mesh, query);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            throw new NavigationException("The navigation library (recast) did not load: " + e.Message, e);
        }
    }

    public void Dispose()
    {
        if (_query != null)
        {
            RecastApi.QueryDestroy(_query);
            _query = null;
        }

        if (_mesh != null)
        {
            RecastApi.NavmeshDestroy(_mesh);
            _mesh = null;
        }
    }

    private static NvVec3 ToNative(Vector3 v) => new() { X = v.X, Y = v.Y, Z = v.Z };

    private static Vector3 FromNative(NvVec3 v) => new(v.X, v.Y, v.Z);

    /// <summary>The shortest path between two points, pulled tight. <paramref name="partial"/> is true when it ends short of <paramref name="to"/>. False (and no points) when either end is not near the mesh.</summary>
    public bool FindPath(in NvFilter filter, Vector3 from, Vector3 to, Vector3 extents, List<Vector3> points, out bool partial)
    {
        partial = false;
        uint count;
        int status;
        NvFilter f = filter;
        fixed (NvVec3* buffer = _points)
        {
            status = RecastApi.QueryFindPath(_query, &f, ToNative(from), ToNative(to), ToNative(extents), buffer, MaxPathPoints, &count);
        }

        if (status < 0 || count == 0)
        {
            return false;
        }

        partial = status == (int)NvStatus.Partial;
        for (int i = 0; i < count; i++)
        {
            points.Add(FromNative(_points[i]));
        }

        return true;
    }

    /// <summary>Whether a walkable path leads from one point to the other.</summary>
    public bool IsReachable(in NvFilter filter, Vector3 from, Vector3 to, Vector3 extents)
    {
        NvFilter f = filter;
        return RecastApi.QueryIsReachable(_query, &f, ToNative(from), ToNative(to), ToNative(extents));
    }

    /// <summary>The point of the mesh nearest to <paramref name="position"/> within the box of half size <paramref name="extents"/>.</summary>
    public bool NearestPoint(in NvFilter filter, Vector3 position, Vector3 extents, out Vector3 point)
    {
        NvVec3 found;
        NvFilter f = filter;
        bool ok = RecastApi.QueryNearestPoint(_query, &f, ToNative(position), ToNative(extents), &found, null) >= 0;
        point = ok ? FromNative(found) : default;

        // Detour looks at the polygons whose bounds touch the box and gives the nearest point of any of them, which on a big polygon can be a good way off: only a point in the box counts.
        Vector3 away = Vector3.Abs(point - position);
        ok = ok && away.X <= extents.X && away.Y <= extents.Y && away.Z <= extents.Z;
        point = ok ? point : default;
        return ok;
    }

    /// <summary>Walks the straight segment on the mesh: the point where it leaves the mesh (or <paramref name="to"/>), and the edge's normal when it did.</summary>
    public bool Raycast(in NvFilter filter, Vector3 from, Vector3 to, Vector3 extents, out bool hit, out Vector3 point, out Vector3 normal)
    {
        NvRaycastHit result;
        NvFilter f = filter;
        bool ok = RecastApi.QueryRaycast(_query, &f, ToNative(from), ToNative(to), ToNative(extents), &result) >= 0;
        hit = ok && result.Hit;
        point = ok ? FromNative(result.Point) : default;
        normal = ok ? FromNative(result.Normal) : default;
        return ok;
    }

    /// <summary>A random point of the mesh, or one within <paramref name="radius"/> of <paramref name="center"/> when the radius is above 0, drawn from the generator <paramref name="seed"/> starts.</summary>
    public bool RandomPoint(in NvFilter filter, uint seed, Vector3 center, float radius, Vector3 extents, out Vector3 point)
    {
        NvFilter f = filter;
        RecastApi.QuerySeed(_query, seed);
        NvVec3 found;
        int status = radius > 0
            ? RecastApi.QueryRandomPointAround(_query, &f, ToNative(center), radius, ToNative(extents), &found)
            : RecastApi.QueryRandomPoint(_query, &f, &found);
        point = status >= 0 ? FromNative(found) : default;
        return status >= 0;
    }
}
