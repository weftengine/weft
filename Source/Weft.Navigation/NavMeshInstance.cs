using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Core.Logging;
using Weft.Interop;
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

    /// <summary>The most obstacles a dynamic mesh holds at once (the tile cache's table; a moved obstacle holds two until the next update has taken the old one out).</summary>
    public const int MaxObstacles = 1024;

    /// <summary>The most levels one tile of a dynamic mesh has room for (a bridge over a road is two).</summary>
    private const int LayersPerTile = 3;

    private NvNavMesh* _mesh;
    private NvQuery* _query;
    private NvTileCache* _cache;
    private readonly NvVec3[] _points = new NvVec3[MaxPathPoints];

    private NavMeshInstance(NavMeshData data, NvNavMesh* mesh, NvQuery* query, NvTileCache* cache)
    {
        Data = data;
        _mesh = mesh;
        _query = query;
        _cache = cache;
    }

    /// <summary>Whether the mesh is kept in a tile cache, so that obstacles can carve it.</summary>
    public bool IsDynamic => _cache != null;

    /// <summary>The native mesh, for the crowd made on it.</summary>
    internal NvNavMesh* Mesh => _mesh;

    /// <summary>The crowd of agents that walk this mesh, once there is one (it goes with the mesh).</summary>
    public NavCrowd? Crowd { get; set; }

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
            NvTileCache* cache = null;
            NvNavMesh* mesh;
            if (data.IsDynamic)
            {
                mesh = CreateDynamic(data, out cache);
            }
            else
            {
                int status;
                fixed (byte* bytes = data.Mesh)
                {
                    mesh = RecastApi.NavmeshDeserialize(bytes, (uint)data.Mesh.Length, &status);
                }

                if (mesh == null)
                {
                    throw new NavigationException($"The navigation mesh bytes are not valid ({(NvStatus)status}).");
                }
            }

            NvQuery* query = RecastApi.QueryCreate(mesh, 2048, 256);
            if (query == null)
            {
                RecastApi.TilecacheDestroy(cache);
                RecastApi.NavmeshDestroy(mesh);
                throw new NavigationException("Recast could not make a query for the navigation mesh.");
            }

            return new NavMeshInstance(data, mesh, query, cache);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            throw new NavigationException("The navigation library (recast) did not load: " + e.Message, e);
        }
    }

    // The navmesh of a dynamic mesh: its layers go into a tile cache, which builds every tile of the grid.
    private static NvNavMesh* CreateDynamic(NavMeshData data, out NvTileCache* cache)
    {
        NvBakeConfig config = NavMeshBaker.ConfigOf(data.Settings);
        int tilesX, tilesZ;
        NvNavMeshDesc desc;
        if (RecastApi.BakeGrid(&config, &tilesX, &tilesZ) < 0 || RecastApi.NavmeshDesc(&config, LayersPerTile, &desc) < 0)
        {
            throw new NavigationException("The settings of the dynamic navigation mesh are not valid.");
        }

        cache = RecastApi.TilecacheCreate(&config, (uint)Math.Clamp(data.LayerCount, 1, 65536), MaxObstacles);
        NvNavMesh* mesh = cache == null ? null : RecastApi.NavmeshCreate(&desc);
        if (mesh == null)
        {
            RecastApi.TilecacheDestroy(cache);
            cache = null;
            throw new NavigationException("Recast could not make a tile cache for the dynamic navigation mesh.");
        }

        try
        {
            foreach (byte[] layer in data.Layers)
            {
                fixed (byte* bytes = layer)
                {
                    int status = RecastApi.TilecacheAddLayer(cache, bytes, (uint)layer.Length);
                    if (status < 0)
                    {
                        throw new NavigationException($"The navigation mesh has a layer that is not valid ({(NvStatus)status}).");
                    }
                }
            }

            for (int z = 0; z < tilesZ; z++)
            {
                for (int x = 0; x < tilesX; x++)
                {
                    int status = RecastApi.TilecacheBuildTile(cache, mesh, x, z);
                    if (status < 0 && status != (int)NvStatus.ErrNotFound)
                    {
                        Log.Warn("Navigation", $"the tile {x}, {z} of a dynamic navigation mesh could not be built ({(NvStatus)status}): it has more than {LayersPerTile} levels or too many polygons.");
                    }
                }
            }

            return mesh;
        }
        catch
        {
            RecastApi.TilecacheDestroy(cache);
            RecastApi.NavmeshDestroy(mesh);
            cache = null;
            throw;
        }
    }

    // ---- Obstacles -------------------------------------------------------------------------------------------------------------------

    /// <summary>Asks for a vertical cylinder obstacle whose base is at <paramref name="position"/>; the status is <see cref="NvStatus"/> and the id is the obstacle's. It takes effect in <see cref="UpdateObstacles"/>.</summary>
    public int AddCylinder(Vector3 position, float radius, float height, out uint id)
    {
        uint made = 0;
        int status = RecastApi.TilecacheAddCylinder(_cache, ToNative(position), radius, height, &made);
        id = made;
        return status;
    }

    /// <summary>Asks for a box obstacle (<paramref name="yaw"/> about the up axis).</summary>
    public int AddBox(Vector3 centre, Vector3 halfExtents, float yaw, out uint id)
    {
        uint made = 0;
        int status = RecastApi.TilecacheAddBox(_cache, ToNative(centre), ToNative(halfExtents), yaw, &made);
        id = made;
        return status;
    }

    /// <summary>Asks for an obstacle to be taken out.</summary>
    public int RemoveObstacle(uint id) => RecastApi.TilecacheRemoveObstacle(_cache, id);

    /// <summary>Rebuilds the tiles that waiting obstacle changes touch, at most <paramref name="maxTiles"/> of them. True when nothing is left to do.</summary>
    public bool UpdateObstacles(int maxTiles)
    {
        Revision++;
        CBool upToDate;
        _ = RecastApi.TilecacheUpdate(_cache, _mesh, (uint)maxTiles, &upToDate);
        return upToDate;
    }

    // ---- Links -----------------------------------------------------------------------------------------------------------------------

    /// <summary>Makes <paramref name="links"/> the links of the mesh; the tiles where one came, went or changed are put in again. The status is <see cref="NvStatus"/>.</summary>
    public int SetLinks(ReadOnlySpan<NvLink> links)
    {
        fixed (NvLink* at = links)
        {
            return RecastApi.NavmeshSetLinks(_mesh, at, (uint)links.Length);
        }
    }

    /// <summary>Whether the link with that id has ground at both ends now.</summary>
    public bool IsLinkConnected(uint id) => RecastApi.NavmeshLinkConnected(_mesh, id);

    // ---- Debug -----------------------------------------------------------------------------------------------------------------------

    /// <summary>Counts the times the tile cache was asked to rebuild tiles: what a drawing of the mesh made earlier is checked against.</summary>
    public int Revision { get; private set; }

    private NvDebugTriangle[]? _triangles;
    private NvDebugEdge[]? _edges;
    private int _drawnRevision = -1;

    /// <summary>The triangles of every polygon, for drawing (positions relative to the volume's centre); the same array until the mesh changes.</summary>
    public NvDebugTriangle[] GetTriangles()
    {
        Refresh();
        return _triangles!;
    }

    /// <summary>The edges of every polygon, for drawing.</summary>
    public NvDebugEdge[] GetEdges()
    {
        Refresh();
        return _edges!;
    }

    private void Refresh()
    {
        if (_drawnRevision == Revision && _triangles is not null)
        {
            return;
        }

        _drawnRevision = Revision;
        _triangles = new NvDebugTriangle[RecastApi.NavmeshTriangleCount(_mesh, -1, 0, 0)];
        fixed (NvDebugTriangle* at = _triangles)
        {
            _ = RecastApi.NavmeshGetTriangles(_mesh, -1, 0, 0, at, (uint)_triangles.Length);
        }

        _edges = new NvDebugEdge[RecastApi.NavmeshEdgeCount(_mesh, -1, 0, 0)];
        fixed (NvDebugEdge* at = _edges)
        {
            _ = RecastApi.NavmeshGetEdges(_mesh, -1, 0, 0, at, (uint)_edges.Length);
        }
    }

    public void Dispose()
    {
        // The crowd and the tile cache work on the mesh: they go first.
        Crowd?.Dispose();
        Crowd = null;
        if (_cache != null)
        {
            RecastApi.TilecacheDestroy(_cache);
            _cache = null;
        }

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
