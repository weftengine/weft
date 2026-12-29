using System;
using System.Collections.Generic;
using System.Linq;
using Weft.Interop;
using Weft.Native.Recast;
using Xunit;
using RecastApi = Weft.Native.Recast.Recast;

namespace Weft.Native.Tests;

/// <summary>Our C API over Recast Navigation bakes a navmesh from triangles, finds paths on it, steers a crowd along it and rebuilds tiles round obstacles.</summary>
public unsafe class RecastSmokeTests
{
    private static void Require() => NativeRequirements.Require(typeof(RecastApi).Assembly, "recast");

    /// <summary>A world of triangles: a flat plane of 20 by 20 metres and what stands on it.</summary>
    private sealed class World
    {
        public readonly List<float> Vertices = [];
        public readonly List<int> Indices = [];
        public readonly List<byte> Areas = [];

        public World(bool plane = true)
        {
            if (plane)
            {
                // Faces up: (-,-), (-,+), (+,+) seen from above.
                Quad((-10, 0, -10), (-10, 0, 10), (10, 0, 10), (10, 0, -10), RecastApi.AreaDefault);
            }
        }

        private int Vertex((float X, float Y, float Z) p)
        {
            Vertices.AddRange([p.X, p.Y, p.Z]);
            return (Vertices.Count / 3) - 1;
        }

        public void Quad((float, float, float) a, (float, float, float) b, (float, float, float) c, (float, float, float) d, int area)
        {
            int ia = Vertex(a), ib = Vertex(b), ic = Vertex(c), id = Vertex(d);
            Indices.AddRange([ia, ib, ic, ia, ic, id]);
            Areas.AddRange([(byte)area, (byte)area]);
        }

        /// <summary>A closed box, which blocks the walk (its sides are walls) and has a top that is out of an agent's reach.</summary>
        public World Box(float x0, float z0, float x1, float z1, float height)
        {
            const float Floor = -0.5f;
            Quad((x0, height, z0), (x0, height, z1), (x1, height, z1), (x1, height, z0), RecastApi.AreaDefault);
            Quad((x0, Floor, z0), (x1, Floor, z0), (x1, Floor, z1), (x0, Floor, z1), 0);
            Quad((x0, Floor, z0), (x0, Floor, z1), (x0, height, z1), (x0, height, z0), 0);
            Quad((x1, Floor, z0), (x1, height, z0), (x1, height, z1), (x1, Floor, z1), 0);
            Quad((x0, Floor, z0), (x0, height, z0), (x1, height, z0), (x1, Floor, z0), 0);
            Quad((x0, Floor, z1), (x1, Floor, z1), (x1, height, z1), (x0, height, z1), 0);
            return this;
        }
    }

    private static NvBakeConfig Config()
    {
        NvBakeConfig config = RecastApi.BakeConfigDefault();
        // 96 cells of 0.3 m each way: three tiles of 32 cells, a little wider than the 20 m plane.
        config.BoundsMin = new NvVec3 { X = -14.4f, Y = -1, Z = -14.4f };
        config.BoundsMax = new NvVec3 { X = 14.4f, Y = 5, Z = 14.4f };
        return config;
    }

    private static NvAreaVolume Volume(float x, float z, float halfX, float halfZ, int area) =>
        new() { Center = new NvVec3 { X = x, Y = 0, Z = z }, HalfExtents = new NvVec3 { X = halfX, Y = 1, Z = halfZ }, Yaw = 0, Area = (byte)area };

    private static NvVec3 Point(float x, float z) => new() { X = x, Y = 0, Z = z };

    private static NvVec3 Extents => new() { X = 1, Y = 2, Z = 1 };

    /// <summary>The tile data of every tile of a bake, in order; null where the tile has nothing walkable.</summary>
    private static List<byte[]?> BakeTiles(NvBakeConfig config, World world, NvAreaVolume[]? volumes = null)
    {
        int tilesX, tilesZ;
        Assert.Equal((int)NvStatus.Ok, RecastApi.BakeGrid(&config, &tilesX, &tilesZ));
        var tiles = new List<byte[]?>();
        float[] vertices = [.. world.Vertices];
        int[] indices = [.. world.Indices];
        byte[] areas = [.. world.Areas];
        volumes ??= [];
        fixed (float* v = vertices)
        fixed (int* i = indices)
        fixed (byte* a = areas)
        fixed (NvAreaVolume* vol = volumes)
        {
            var geometry = new NvGeometry { Vertices = v, VertexCount = (uint)(vertices.Length / 3), Indices = i, TriangleCount = (uint)(indices.Length / 3), Areas = a };
            for (int ty = 0; ty < tilesZ; ty++)
            {
                for (int tx = 0; tx < tilesX; tx++)
                {
                    int status;
                    NvBlob* blob = RecastApi.BakeTile(&config, &geometry, vol, (uint)volumes.Length, tx, ty, &status);
                    if (blob == null)
                    {
                        Assert.Equal((int)NvStatus.Empty, status);
                        tiles.Add(null);
                        continue;
                    }

                    Assert.Equal((int)NvStatus.Ok, status);
                    tiles.Add(new ReadOnlySpan<byte>(RecastApi.BlobData(blob), (int)RecastApi.BlobSize(blob)).ToArray());
                    RecastApi.BlobFree(blob);
                }
            }
        }

        return tiles;
    }

    /// <summary>A navmesh and a query on it, freed together.</summary>
    private sealed class Navigation : IDisposable
    {
        public NvNavMesh* Mesh;
        public NvQuery* Query;
        public NvFilter Filter = RecastApi.FilterDefault();

        public Navigation(NvNavMesh* mesh)
        {
            Assert.True(mesh != null);
            Mesh = mesh;
            Query = RecastApi.QueryCreate(Mesh, 2048, 256);
            Assert.True(Query != null);
        }

        public static Navigation From(NvBakeConfig config, World world, NvAreaVolume[]? volumes = null, uint polygonsPerTile = 0)
        {
            NvNavMeshDesc desc;
            Assert.Equal((int)NvStatus.Ok, RecastApi.NavmeshDesc(&config, 1, &desc));
            desc.MaxPolysPerTile = polygonsPerTile == 0 ? desc.MaxPolysPerTile : polygonsPerTile;
            NvNavMesh* mesh = RecastApi.NavmeshCreate(&desc);
            Assert.True(mesh != null);
            foreach (byte[]? tile in BakeTiles(config, world, volumes))
            {
                if (tile is null)
                {
                    continue;
                }

                fixed (byte* data = tile)
                {
                    Assert.Equal((int)NvStatus.Ok, RecastApi.NavmeshAddTile(mesh, data, (uint)tile.Length));
                }
            }

            return new Navigation(mesh);
        }

        /// <summary>The path from <paramref name="a"/> to <paramref name="b"/> as points of the XZ plane (the status is returned).</summary>
        public NvStatus FindPath(NvVec3 a, NvVec3 b, out List<NvVec3> points)
        {
            var buffer = new NvVec3[256];
            uint count;
            NvStatus status;
            fixed (NvVec3* p = buffer)
            fixed (NvFilter* filter = &Filter)
            {
                status = (NvStatus)RecastApi.QueryFindPath(Query, filter, a, b, Extents, p, 256, &count);
            }

            points = [.. buffer.Take((int)count)];
            return status;
        }

        public void Dispose()
        {
            RecastApi.QueryDestroy(Query);
            RecastApi.NavmeshDestroy(Mesh);
        }
    }

    private static float Length(List<NvVec3> points)
    {
        float length = 0;
        for (int i = 1; i < points.Count; i++)
        {
            length += MathF.Sqrt(MathF.Pow(points[i].X - points[i - 1].X, 2) + MathF.Pow(points[i].Y - points[i - 1].Y, 2) + MathF.Pow(points[i].Z - points[i - 1].Z, 2));
        }

        return length;
    }

    /// <summary>Whether the segment a-b crosses the inside of the box [x0, x1] x [z0, z1] (by sampling it finely).</summary>
    private static bool Crosses(NvVec3 a, NvVec3 b, float x0, float z0, float x1, float z1)
    {
        for (int i = 0; i <= 200; i++)
        {
            float t = i / 200f;
            float x = a.X + ((b.X - a.X) * t);
            float z = a.Z + ((b.Z - a.Z) * t);
            if (x > x0 && x < x1 && z > z0 && z < z1)
            {
                return true;
            }
        }

        return false;
    }

    private static bool PathCrosses(List<NvVec3> points, float x0, float z0, float x1, float z1)
    {
        for (int i = 1; i < points.Count; i++)
        {
            if (Crosses(points[i - 1], points[i], x0, z0, x1, z1))
            {
                return true;
            }
        }

        return false;
    }

    [Fact]
    public void ADefaultConfigIsValidAndCutsTheWorldIntoTiles()
    {
        Require();
        NvBakeConfig config = Config();
        int tilesX, tilesZ;
        Assert.Equal((int)NvStatus.Ok, RecastApi.BakeGrid(&config, &tilesX, &tilesZ));
        Assert.Equal(3, tilesX);
        Assert.Equal(3, tilesZ);
        Assert.Equal((ushort)RecastApi.FlagWalk, config.AreaFlags[1]);
        Assert.Equal((ushort)0, config.AreaFlags[0]);

        NvVec3 min, max;
        Assert.Equal((int)NvStatus.Ok, RecastApi.BakeTileBounds(&config, 1, 2, &min, &max));
        Assert.Equal(-4.8f, min.X, 3);
        Assert.Equal(14.4f, max.Z, 3);

        Assert.Equal((int)NvStatus.ErrArgument, RecastApi.BakeTileBounds(&config, 3, 0, &min, &max));
        config.CellSize = 0;
        Assert.Equal((int)NvStatus.ErrArgument, RecastApi.BakeGrid(&config, &tilesX, &tilesZ));
    }

    [Fact]
    public void ABakeRefusesBadInputAndReportsAnEmptyTile()
    {
        Require();
        NvBakeConfig config = Config();
        int status;
        var empty = new NvGeometry();
        // No triangles at all: nothing is walkable.
        Assert.True(RecastApi.BakeTile(&config, &empty, null, 0, 0, 0, &status) == null);
        Assert.Equal((int)NvStatus.Empty, status);

        float[] vertices = [0, 0, 0, 1, 0, 0, 0, 0, 1];
        int[] badIndices = [0, 1, 7];
        fixed (float* v = vertices)
        fixed (int* i = badIndices)
        {
            var geometry = new NvGeometry { Vertices = v, VertexCount = 3, Indices = i, TriangleCount = 1 };
            Assert.True(RecastApi.BakeTile(&config, &geometry, null, 0, 0, 0, &status) == null);
            Assert.Equal((int)NvStatus.ErrArgument, status);
            Assert.True(RecastApi.BakeTile(&config, &geometry, null, 0, 9, 9, &status) == null);
            Assert.Equal((int)NvStatus.ErrArgument, status);
        }

        Assert.True(RecastApi.BakeTile(&config, null, null, 0, 0, 0, &status) == null);
        Assert.Equal((int)NvStatus.ErrArgument, status);
    }

    [Fact]
    public void ABoxThatSplitsTheWorldMakesAPartialPath()
    {
        Require();
        using Navigation nav = Navigation.From(Config(), new World().Box(-1, -12, 1, 12, 2));
        Assert.Equal(NvStatus.Partial, nav.FindPath(Point(-8, 0), Point(8, 0), out List<NvVec3> path));
        Assert.True(path.Count >= 2);
        Assert.True(path[^1].X < -1, "it leads to the nearest point it could reach, on its own side");
        fixed (NvFilter* filter = &nav.Filter)
        {
            Assert.False(RecastApi.QueryIsReachable(nav.Query, filter, Point(-8, 0), Point(8, 0), Extents));
            Assert.True(RecastApi.QueryIsReachable(nav.Query, filter, Point(-8, 0), Point(-8, 5), Extents));
        }
    }

    [Fact]
    public void AreaCostsChangeThePath()
    {
        Require();
        // A band of area 2 across the way, 4 m wide and 12 m long.
        using Navigation nav = Navigation.From(Config(), new World(), [Volume(0, 0, 2, 6, 2)]);
        fixed (NvFilter* filter = &nav.Filter)
        {
            Assert.Equal(2, RecastApi.QueryAreaAt(nav.Query, filter, Point(0, 0), Extents));
            Assert.Equal(1, RecastApi.QueryAreaAt(nav.Query, filter, Point(-8, 0), Extents));
        }

        Assert.Equal(NvStatus.Ok, nav.FindPath(Point(-8, 0), Point(8, 0), out List<NvVec3> cheap));
        Assert.Equal(2, cheap.Count); // straight through
        Assert.InRange(Length(cheap), 15.9f, 16.1f);

        nav.Filter.AreaCost[2] = 10;
        Assert.Equal(NvStatus.Ok, nav.FindPath(Point(-8, 0), Point(8, 0), out List<NvVec3> costly));
        Assert.True(costly.Count > 2);
        Assert.True(costly.Max(p => MathF.Abs(p.Z)) > 5f, "it goes round the end of the band");
        Assert.True(Length(costly) > 19f);

        // Excluding the band's flag makes it a wall.
        nav.Filter = RecastApi.FilterDefault();
        NvBakeConfig config = Config();
        config.AreaFlags[2] = 2; // not the walk flag
        using Navigation flagged = Navigation.From(config, new World(), [Volume(0, 0, 2, 6, 2)]);
        flagged.Filter.ExcludeFlags = 2;
        Assert.Equal(NvStatus.Ok, flagged.FindPath(Point(-8, 0), Point(8, 0), out List<NvVec3> round));
        Assert.True(round.Max(p => MathF.Abs(p.Z)) > 5f);
    }

    [Fact]
    public void ARayStopsAtTheBoxWall()
    {
        Require();
        using Navigation nav = Navigation.From(Config(), new World().Box(-2, -2, 2, 2, 2));
        NvRaycastHit hit;
        fixed (NvFilter* filter = &nav.Filter)
        {
            Assert.Equal((int)NvStatus.Ok, RecastApi.QueryRaycast(nav.Query, filter, Point(-8, 0), Point(8, 0), Extents, &hit));
            Assert.True(hit.Hit);
            Assert.InRange(hit.T, 0.2f, 0.45f);
            Assert.InRange(hit.Point.X, -4.5f, -2f);
            Assert.True(hit.Normal.X < -0.5f, "the wall faces back along the ray");

            Assert.Equal((int)NvStatus.Ok, RecastApi.QueryRaycast(nav.Query, filter, Point(-8, -8), Point(8, -8), Extents, &hit));
            Assert.False(hit.Hit);
            Assert.Equal(1f, hit.T);
        }
    }

    [Fact]
    public void RandomPointsAreOnTheMeshAndFollowTheirSeed()
    {
        Require();
        using Navigation nav = Navigation.From(Config(), new World().Box(-2, -2, 2, 2, 2));
        List<NvVec3> Draw(uint seed)
        {
            var points = new List<NvVec3>();
            RecastApi.QuerySeed(nav.Query, seed);
            fixed (NvFilter* filter = &nav.Filter)
            {
                for (int i = 0; i < 8; i++)
                {
                    NvVec3 p;
                    Assert.Equal((int)NvStatus.Ok, RecastApi.QueryRandomPoint(nav.Query, filter, &p));
                    points.Add(p);
                }
            }

            return points;
        }

        List<NvVec3> first = Draw(7), again = Draw(7), other = Draw(8);
        Assert.Equal(first, again);
        Assert.NotEqual(first, other);
        foreach (NvVec3 p in first)
        {
            Assert.InRange(p.X, -10f, 10f);
            Assert.InRange(p.Y, -0.5f, 2.5f);
            if (p.Y < 1)
            {
                Assert.False(p.X > -2 && p.X < 2 && p.Z > -2 && p.Z < 2, "on the ground, not inside the box");
            }
            else
            {
                Assert.InRange(p.X, -2f, 2f); // the box's top is an island of its own
            }
        }

        NvVec3 near;
        fixed (NvFilter* filter = &nav.Filter)
        {
            Assert.Equal((int)NvStatus.Ok, RecastApi.QueryRandomPointAround(nav.Query, filter, Point(-8, 0), 1.5f, Extents, &near));
        }

        Assert.True(MathF.Sqrt(MathF.Pow(near.X + 8, 2) + MathF.Pow(near.Z, 2)) <= 1.6f);
    }

    [Fact]
    public void ASerializedNavmeshComesBackTheSame()
    {
        Require();
        using Navigation nav = Navigation.From(Config(), new World().Box(-2, -2, 2, 2, 2));
        NvBlob* blob = RecastApi.NavmeshSerialize(nav.Mesh);
        Assert.True(blob != null);
        byte[] bytes = new ReadOnlySpan<byte>(RecastApi.BlobData(blob), (int)RecastApi.BlobSize(blob)).ToArray();
        RecastApi.BlobFree(blob);
        Assert.Equal((byte)'N', bytes[0]);
        Assert.Equal((byte)'S', bytes[3]);
        Assert.Equal(1, bytes[4]);

        int status;
        NvNavMesh* loaded;
        fixed (byte* data = bytes)
        {
            loaded = RecastApi.NavmeshDeserialize(data, (uint)bytes.Length, &status);
        }

        Assert.Equal((int)NvStatus.Ok, status);
        using var copy = new Navigation(loaded);
        Assert.Equal(RecastApi.NavmeshPolyCount(nav.Mesh), RecastApi.NavmeshPolyCount(copy.Mesh));
        Assert.Equal(RecastApi.NavmeshTileCount(nav.Mesh), RecastApi.NavmeshTileCount(copy.Mesh));
        Assert.Equal(RecastApi.NavmeshTriangleCount(nav.Mesh, -1, 0, 0), RecastApi.NavmeshTriangleCount(copy.Mesh, -1, 0, 0));
        Assert.Equal(NvStatus.Ok, nav.FindPath(Point(-8, 0), Point(8, 0), out List<NvVec3> a));
        Assert.Equal(NvStatus.Ok, copy.FindPath(Point(-8, 0), Point(8, 0), out List<NvVec3> b));
        Assert.Equal(a, b);

        // The bytes of the copy are the bytes of the original.
        NvBlob* again = RecastApi.NavmeshSerialize(copy.Mesh);
        Assert.Equal(bytes, new ReadOnlySpan<byte>(RecastApi.BlobData(again), (int)RecastApi.BlobSize(again)).ToArray());
        RecastApi.BlobFree(again);

        // Truncated, with a wrong magic or a wrong version: refused.
        foreach (byte[] bad in new[] { bytes[..(bytes.Length / 2)], bytes[..10], [.. bytes.Select((b, i) => i == 0 ? (byte)'X' : b)], [.. bytes.Select((b, i) => i == 4 ? (byte)9 : b)] })
        {
            fixed (byte* data = bad)
            {
                Assert.True(RecastApi.NavmeshDeserialize(data, (uint)bad.Length, &status) == null);
                Assert.Equal((int)NvStatus.ErrData, status);
            }
        }
    }

    [Fact]
    public void TheSameInputBakesTheSameBytes()
    {
        Require();
        World Build() => new World().Box(-2, -2, 2, 2, 2);
        NvAreaVolume[] volumes = [Volume(5, 5, 1, 1, 3)];
        List<byte[]?> first = BakeTiles(Config(), Build(), volumes);
        List<byte[]?> second = BakeTiles(Config(), Build(), volumes);
        Assert.Equal(first.Count, second.Count);
        Assert.Contains(first, t => t is not null);
        for (int i = 0; i < first.Count; i++)
        {
            Assert.Equal(first[i], second[i]);
        }
    }

    [Fact]
    public void TilesBakeTheSameOnSeveralThreadsAtOnce()
    {
        Require();
        World Build() => new World().Box(-2, -2, 2, 2, 2);
        List<byte[]?> sequential = BakeTiles(Config(), Build());
        var results = new List<byte[]?>[4];
        System.Threading.Tasks.Parallel.For(0, results.Length, new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = 4 }, i => results[i] = BakeTiles(Config(), Build()));
        foreach (List<byte[]?> parallel in results)
        {
            Assert.Equal(sequential.Count, parallel.Count);
            for (int i = 0; i < sequential.Count; i++)
            {
                Assert.Equal(sequential[i], parallel[i]);
            }
        }
    }

    [Fact]
    public void ATileCanBeRemovedAndAddedAgain()
    {
        Require();
        NvBakeConfig config = Config();
        using Navigation nav = Navigation.From(config, new World());
        uint tiles = RecastApi.NavmeshTileCount(nav.Mesh);
        Assert.Equal(9u, tiles);
        Assert.Equal((int)NvStatus.Ok, RecastApi.NavmeshRemoveTile(nav.Mesh, 1, 1, 0));
        Assert.Equal((int)NvStatus.ErrNotFound, RecastApi.NavmeshRemoveTile(nav.Mesh, 1, 1, 0));
        Assert.Equal(tiles - 1, RecastApi.NavmeshTileCount(nav.Mesh));

        // The middle is gone: a path from one side to the other goes round, or ends short.
        Assert.NotEqual(NvStatus.ErrNoPoly, nav.FindPath(Point(-8, 0), Point(8, 0), out List<NvVec3> path));
        Assert.True(Length(path) > 16.1f);

        var infos = new NvTileInfo[16];
        fixed (NvTileInfo* p = infos)
        {
            Assert.Equal(tiles - 1, RecastApi.NavmeshGetTiles(nav.Mesh, p, 16));
        }

        Assert.True(infos[0].Y <= infos[1].Y);
        Assert.True(infos.Take((int)tiles - 1).All(t => t.PolyCount > 0));
    }

    [Fact]
    public void TheDebugTrianglesCoverTheWalkableGround()
    {
        Require();
        using Navigation nav = Navigation.From(Config(), new World().Box(-2, -2, 2, 2, 2));
        uint count = RecastApi.NavmeshTriangleCount(nav.Mesh, -1, 0, 0);
        Assert.True(count > 8);
        var triangles = new NvDebugTriangle[count];
        fixed (NvDebugTriangle* p = triangles)
        {
            Assert.Equal(count, RecastApi.NavmeshGetTriangles(nav.Mesh, -1, 0, 0, p, count));
        }

        double area = 0;
        foreach (NvDebugTriangle t in triangles)
        {
            Assert.Equal(1, t.Area);
            area += Math.Abs(((t.B.X - t.A.X) * (t.C.Z - t.A.Z)) - ((t.C.X - t.A.X) * (t.B.Z - t.A.Z))) / 2;
        }

        // The plane (400 m2) less the box (16 m2) and the strip that the agent's radius keeps off the plane's edge and the box.
        Assert.InRange(area, 250.0, 384.0);

        // One tile alone.
        uint tileCount = RecastApi.NavmeshTriangleCount(nav.Mesh, 0, 0, 0);
        Assert.InRange(tileCount, 1u, count - 1);
    }

    [Fact]
    public void ACrowdAgentWalksToItsTarget()
    {
        Require();
        using Navigation nav = Navigation.From(Config(), new World().Box(-2, -2, 2, 2, 2));
        NvCrowd* crowd = RecastApi.CrowdCreate(nav.Mesh, 8, 0.5f);
        Assert.True(crowd != null);
        try
        {
            Assert.Equal(8u, RecastApi.CrowdCapacity(crowd));
            NvAgentParams parameters = RecastApi.AgentParamsDefault();
            int agent = RecastApi.CrowdAddAgent(crowd, Point(-8, 0), &parameters);
            Assert.True(agent >= 0);
            Assert.Equal((int)NvStatus.ErrNoPoly, RecastApi.CrowdAddAgent(crowd, new NvVec3 { X = 100, Y = 0, Z = 100 }, &parameters));
            Assert.Equal((int)NvStatus.Ok, RecastApi.CrowdSetTarget(crowd, agent, Point(8, 0), Extents));

            NvAgentState state = default;
            int updates = 0;
            float closest = float.MaxValue;
            for (; updates < 900; updates++)
            {
                RecastApi.CrowdUpdate(crowd, 1f / 30f);
                Assert.Equal((int)NvStatus.Ok, RecastApi.CrowdGetAgent(crowd, agent, &state));
                // It never walks into the box.
                Assert.False(state.Position.X > -2 && state.Position.X < 2 && state.Position.Z > -2 && state.Position.Z < 2);
                closest = MathF.Min(closest, MathF.Sqrt(MathF.Pow(state.Position.X - 8, 2) + MathF.Pow(state.Position.Z, 2)));
                if (closest < 0.3f)
                {
                    break;
                }
            }

            Assert.True(closest < 0.3f, $"reached within {updates} updates: {closest} m away at {state.Position.X}, {state.Position.Z}");
            Assert.True(updates > 60, "it takes time to cross 16 m at 3.5 m/s");
            Assert.True(updates < 600);

            Assert.Equal((int)NvStatus.Ok, RecastApi.CrowdResetTarget(crowd, agent));
            Assert.Equal((int)NvStatus.Ok, RecastApi.CrowdRemoveAgent(crowd, agent));
            Assert.Equal((int)NvStatus.ErrNotFound, RecastApi.CrowdGetAgent(crowd, agent, &state));
        }
        finally
        {
            RecastApi.CrowdDestroy(crowd);
        }
    }

    private static byte[] Saved(NvNavMesh* mesh)
    {
        NvBlob* blob = RecastApi.NavmeshSerialize(mesh);
        Assert.True(blob != null);
        byte[] bytes = new ReadOnlySpan<byte>(RecastApi.BlobData(blob), (int)RecastApi.BlobSize(blob)).ToArray();
        RecastApi.BlobFree(blob);
        return bytes;
    }

    private static NvLink Link(uint id, NvVec3 start, NvVec3 end) => new() { Id = id, Start = start, End = end, Radius = 0.5f, Flags = (ushort)RecastApi.FlagWalk, Area = 1, Bidirectional = true };

    [Fact]
    public void LinksLeadOverAWallAndAreNotInTheSavedBytes()
    {
        Require();
        using Navigation nav = Navigation.From(Config(), new World().Box(-2, -10, 2, 10, 2)); // a wall from one side to the other
        byte[] before = Saved(nav.Mesh);
        uint polygons = RecastApi.NavmeshPolyCount(nav.Mesh);
        Assert.Equal(NvStatus.Partial, nav.FindPath(Point(-8, 0), Point(8, 0), out _));

        NvLink[] links = [Link(7, Point(-3, 1), Point(3, 1)), Link(9, Point(-3, -6), Point(3, -6)), Link(8, Point(-3, 1), new NvVec3 { X = 0, Y = 50, Z = 0 })];
        fixed (NvLink* at = links)
        {
            Assert.Equal((int)NvStatus.Ok, RecastApi.NavmeshSetLinks(nav.Mesh, at, 3));
            Assert.True(RecastApi.NavmeshLinkConnected(nav.Mesh, 7));
            Assert.False(RecastApi.NavmeshLinkConnected(nav.Mesh, 8));
            Assert.True(RecastApi.NavmeshLinkConnected(nav.Mesh, 9));
            Assert.False(RecastApi.NavmeshLinkConnected(nav.Mesh, 10));
            Assert.Equal(NvStatus.Ok, nav.FindPath(Point(-8, 0), Point(8, 0), out _));
            Assert.Equal(polygons, RecastApi.NavmeshPolyCount(nav.Mesh));
            Assert.Equal(before, Saved(nav.Mesh));

            // Not valid: nothing changes.
            NvLink[] bad = [links[0], links[0]];
            fixed (NvLink* twice = bad)
            {
                Assert.Equal((int)NvStatus.ErrArgument, RecastApi.NavmeshSetLinks(nav.Mesh, twice, 2));
                bad[0].Start.X = float.NaN;
                Assert.Equal((int)NvStatus.ErrArgument, RecastApi.NavmeshSetLinks(nav.Mesh, twice, 1));
                bad[0] = links[0] with { Area = 64 };
                Assert.Equal((int)NvStatus.ErrArgument, RecastApi.NavmeshSetLinks(nav.Mesh, twice, 1));
                bad[0] = links[0] with { Radius = 0 };
                Assert.Equal((int)NvStatus.ErrArgument, RecastApi.NavmeshSetLinks(nav.Mesh, twice, 1));
            }

            Assert.Equal((int)NvStatus.ErrArgument, RecastApi.NavmeshSetLinks(nav.Mesh, null, 1));
            Assert.True(RecastApi.NavmeshLinkConnected(nav.Mesh, 7));

            // One goes, the other stays.
            Assert.Equal((int)NvStatus.Ok, RecastApi.NavmeshSetLinks(nav.Mesh, at + 1, 1));
            Assert.False(RecastApi.NavmeshLinkConnected(nav.Mesh, 7));
            Assert.Equal(NvStatus.Ok, nav.FindPath(Point(-8, 0), Point(8, 0), out _));
        }

        Assert.Equal((int)NvStatus.Ok, RecastApi.NavmeshSetLinks(nav.Mesh, null, 0));
        Assert.Equal(NvStatus.Partial, nav.FindPath(Point(-8, 0), Point(8, 0), out _));
        Assert.Equal(before, Saved(nav.Mesh));
    }

    [Fact]
    public void ManyLinksFromOneTileToTheNextAreAllConnected()
    {
        Require();
        using Navigation nav = Navigation.From(Config(), new World()); // tiles meet at x = 4.8
        NvLink[] links = [.. Enumerable.Range(0, 40).Select(i => Link((uint)i + 1, Point(3, -4 + (i * 0.2f)), Point(6, -4 + (i * 0.2f))))];
        fixed (NvLink* at = links)
        {
            Assert.Equal((int)NvStatus.Ok, RecastApi.NavmeshSetLinks(nav.Mesh, at, (uint)links.Length));
        }

        Assert.All(links, link => Assert.True(RecastApi.NavmeshLinkConnected(nav.Mesh, link.Id), $"the link {link.Id}"));
    }

    [Fact]
    public void ATileWithoutRoomForAllOfItsLinksHasSomeAndNoneThatWasTakenAway()
    {
        Require();
        uint most = BakeTiles(Config(), new World()).Max(tile => tile is null ? 0u : BitConverter.ToUInt32(tile, PolygonCountAt));
        using Navigation nav = Navigation.From(Config(), new World(), polygonsPerTile: most + 3);
        bool Connected(uint id) => RecastApi.NavmeshLinkConnected(nav.Mesh, id);
        NvLink gone = Link(9, Point(-2, 0), Point(2, 0));
        Assert.Equal((int)NvStatus.Ok, RecastApi.NavmeshSetLinks(nav.Mesh, &gone, 1));
        Assert.True(Connected(9));

        NvLink[] links = [.. Enumerable.Range(0, 20).Select(i => Link((uint)i + 10, Point(-2, -4 + (i * 0.4f)), Point(2, -4 + (i * 0.4f))))];
        fixed (NvLink* at = links)
        {
            Assert.Equal((int)NvStatus.ErrFull, RecastApi.NavmeshSetLinks(nav.Mesh, at, (uint)links.Length));
        }

        Assert.False(Connected(9));
        Assert.All(links, link => Assert.Equal(link.Id < links[0].Id + 3, Connected(link.Id)));
        Assert.Equal((int)NvStatus.Ok, RecastApi.NavmeshSetLinks(nav.Mesh, null, 0));
        Assert.False(Connected(10));
    }

    [Fact]
    public void AnAgentWaitsAtALinkUntilItIsTakenOver()
    {
        Require();
        using Navigation nav = Navigation.From(Config(), new World().Box(-2, -10, 2, 10, 2));
        NvLink link = Link(7, Point(-3, 1), Point(3, 1));
        Assert.Equal((int)NvStatus.Ok, RecastApi.NavmeshSetLinks(nav.Mesh, &link, 1));
        NvCrowd* crowd = RecastApi.CrowdCreate(nav.Mesh, 8, 0.5f);
        Assert.True(crowd != null);
        try
        {
            NvAgentParams parameters = RecastApi.AgentParamsDefault();
            int agent = RecastApi.CrowdAddAgent(crowd, Point(-8, 0), &parameters);
            Assert.Equal((int)NvStatus.Ok, RecastApi.CrowdSetTarget(crowd, agent, Point(8, 0), Extents));
            NvAgentLink on;
            Assert.Equal((int)NvStatus.ErrNotFound, RecastApi.CrowdGetLink(crowd, agent, &on));
            Assert.Equal((int)NvStatus.ErrNotFound, RecastApi.CrowdLeaveLink(crowd, agent));
            NvAgentState state = default;
            for (int i = 0; i < 400; i++)
            {
                RecastApi.CrowdUpdate(crowd, 1f / 30f);
            }

            // It has stood at the link for a while by now.
            Assert.Equal((int)NvStatus.Ok, RecastApi.CrowdGetAgent(crowd, agent, &state));
            Assert.Equal((int)NvAgentMode.Offmesh, state.State);
            Assert.InRange(state.Position.X, -4.5f, -2.5f);
            Assert.Equal((int)NvStatus.Ok, RecastApi.CrowdGetLink(crowd, agent, &on));
            Assert.Equal(7u, on.Id);
            Assert.Equal(-3, on.Start.X, 0.1f);
            Assert.Equal(3, on.End.X, 0.1f);

            Assert.Equal((int)NvStatus.Ok, RecastApi.CrowdPlaceOnLink(crowd, agent, new NvVec3 { X = 0, Y = 3, Z = 1 }));
            RecastApi.CrowdUpdate(crowd, 1f / 30f);
            Assert.Equal((int)NvStatus.Ok, RecastApi.CrowdGetAgent(crowd, agent, &state));
            Assert.Equal(3, state.Position.Y);
            Assert.Equal((int)NvStatus.Ok, RecastApi.CrowdLeaveLink(crowd, agent));
            for (int i = 0; i < 200; i++)
            {
                RecastApi.CrowdUpdate(crowd, 1f / 30f);
            }

            Assert.Equal((int)NvStatus.Ok, RecastApi.CrowdGetAgent(crowd, agent, &state));
            Assert.Equal((int)NvAgentMode.Walking, state.State);
            Assert.Equal(8, state.Position.X, 0.3f);
        }
        finally
        {
            RecastApi.CrowdDestroy(crowd);
        }
    }

    [Fact]
    public void AnObstacleInTheTileCacheMakesTheNextPathGoRound()
    {
        Require();
        NvBakeConfig config = Config();
        NvTileCache* cache = RecastApi.TilecacheCreate(&config, 32, 16);
        Assert.True(cache != null);
        NvNavMeshDesc desc;
        Assert.Equal((int)NvStatus.Ok, RecastApi.NavmeshDesc(&config, 2, &desc));
        using var nav = new Navigation(RecastApi.NavmeshCreate(&desc));
        try
        {
            var world = new World();
            float[] vertices = [.. world.Vertices];
            int[] indices = [.. world.Indices];
            byte[] areas = [.. world.Areas];
            fixed (float* v = vertices)
            fixed (int* i = indices)
            fixed (byte* a = areas)
            {
                var geometry = new NvGeometry { Vertices = v, VertexCount = (uint)(vertices.Length / 3), Indices = i, TriangleCount = (uint)(indices.Length / 3), Areas = a };
                for (int ty = 0; ty < 3; ty++)
                {
                    for (int tx = 0; tx < 3; tx++)
                    {
                        int status;
                        NvBlobList* layers = RecastApi.BakeTileLayers(&config, &geometry, null, 0, tx, ty, &status);
                        Assert.True(layers != null, $"tile {tx}, {ty}: status {status}");
                        Assert.Equal(1u, RecastApi.BloblistCount(layers));
                        Assert.Equal((int)NvStatus.Ok, RecastApi.TilecacheAddLayer(cache, RecastApi.BloblistData(layers, 0), RecastApi.BloblistSize(layers, 0)));
                        RecastApi.BloblistFree(layers);
                        Assert.Equal((int)NvStatus.Ok, RecastApi.TilecacheBuildTile(cache, nav.Mesh, tx, ty));
                    }
                }
            }

            Assert.Equal(9u, RecastApi.TilecacheLayerCount(cache));
            Assert.Equal(9u, RecastApi.NavmeshTileCount(nav.Mesh));
            Assert.Equal(NvStatus.Ok, nav.FindPath(Point(-8, 0), Point(8, 0), out List<NvVec3> open));
            Assert.Equal(2, open.Count);

            uint id;
            Assert.Equal((int)NvStatus.Ok, RecastApi.TilecacheAddBox(cache, new NvVec3 { X = 0, Y = 0.5f, Z = 0 }, new NvVec3 { X = 2, Y = 1, Z = 2 }, 0, &id));
            CBool upToDate;
            Assert.Equal((int)NvStatus.Ok, RecastApi.TilecacheUpdate(cache, nav.Mesh, 0, &upToDate));
            Assert.True(upToDate);

            Assert.Equal(NvStatus.Ok, nav.FindPath(Point(-8, 0), Point(8, 0), out List<NvVec3> round));
            Assert.True(round.Count >= 3);
            Assert.True(Length(round) > 16.1f);
            Assert.False(PathCrosses(round, -2, -2, 2, 2));

            // Taking the obstacle away opens the way again.
            Assert.Equal((int)NvStatus.Ok, RecastApi.TilecacheRemoveObstacle(cache, id));
            Assert.Equal((int)NvStatus.Ok, RecastApi.TilecacheUpdate(cache, nav.Mesh, 0, &upToDate));
            Assert.True(upToDate);
            Assert.Equal(NvStatus.Ok, nav.FindPath(Point(-8, 0), Point(8, 0), out List<NvVec3> again));
            Assert.Equal(2, again.Count);
            Assert.Equal((int)NvStatus.ErrNotFound, RecastApi.TilecacheRemoveObstacle(cache, id));

            // A cylinder as well, and spread over calls: one tile at a time.
            Assert.Equal((int)NvStatus.Ok, RecastApi.TilecacheAddCylinder(cache, Point(0, 0), 1.5f, 2, &id));
            int calls = 0;
            do
            {
                Assert.Equal((int)NvStatus.Ok, RecastApi.TilecacheUpdate(cache, nav.Mesh, 1, &upToDate));
                calls++;
            }
            while (!upToDate && calls < 20);
            Assert.True(upToDate);
            Assert.Equal(NvStatus.Ok, nav.FindPath(Point(-8, 0), Point(8, 0), out List<NvVec3> cylinder));
            Assert.True(cylinder.Count >= 3);
            Assert.False(PathCrosses(cylinder, -1, -1, 1, 1));

            // A tile can go with its layers.
            Assert.Equal((int)NvStatus.Ok, RecastApi.TilecacheRemoveTile(cache, nav.Mesh, 2, 2));
            Assert.Equal(8u, RecastApi.NavmeshTileCount(nav.Mesh));
            Assert.Equal((int)NvStatus.ErrNotFound, RecastApi.TilecacheRemoveTile(cache, nav.Mesh, 2, 2));
        }
        finally
        {
            RecastApi.TilecacheDestroy(cache);
        }
    }

    [Fact]
    public void ThePolygonEdgesAreTheBordersPortalsAndSharedEdgesOfTheMesh()
    {
        Require();
        using Navigation nav = Navigation.From(Config(), new World().Box(-2, -2, 2, 2, 2));
        uint total = RecastApi.NavmeshEdgeCount(nav.Mesh, -1, 0, 0);
        Assert.True(total > 40);
        var edges = new NvDebugEdge[total];
        fixed (NvDebugEdge* p = edges)
        {
            Assert.Equal(total, RecastApi.NavmeshGetEdges(nav.Mesh, -1, 0, 0, p, total));

            // A buffer that is too small is filled as far as it goes and the answer is still how many there are.
            Assert.Equal(total, RecastApi.NavmeshGetEdges(nav.Mesh, -1, 0, 0, p, 3));
        }

        Assert.Contains(edges, e => (e.Flags & RecastApi.EdgeBorder) != 0);
        Assert.Contains(edges, e => (e.Flags & RecastApi.EdgePortal) != 0);
        Assert.Contains(edges, e => e.Flags == 0);
        foreach (NvDebugEdge e in edges)
        {
            Assert.InRange(e.A.Y, -1f, 3f);
            Assert.True(e.A.X != e.B.X || e.A.Z != e.B.Z);
        }

        // The tiles add up to the whole.
        uint sum = 0;
        for (int ty = 0; ty < 3; ty++)
        {
            for (int tx = 0; tx < 3; tx++)
            {
                sum += RecastApi.NavmeshEdgeCount(nav.Mesh, tx, ty, 0);
            }
        }

        Assert.Equal(total, sum);
        Assert.Equal(0u, RecastApi.NavmeshEdgeCount(nav.Mesh, 40, 40, 0));
        Assert.Equal(0u, RecastApi.NavmeshEdgeCount(null, -1, 0, 0));
    }

    [Fact]
    public void ACrowdAgentsCornersLeadAroundTheBoxToItsTarget()
    {
        Require();
        using Navigation nav = Navigation.From(Config(), new World().Box(-2, -2, 2, 2, 2));
        NvCrowd* crowd = RecastApi.CrowdCreate(nav.Mesh, 4, 0.5f);
        try
        {
            NvAgentParams parameters = RecastApi.AgentParamsDefault();
            int agent = RecastApi.CrowdAddAgent(crowd, Point(-8, 0), &parameters);
            var corners = new NvVec3[8];
            fixed (NvVec3* c = corners)
            {
                Assert.Equal(0u, RecastApi.CrowdGetCorners(crowd, agent, c, 8));   // no path yet
                Assert.Equal((int)NvStatus.Ok, RecastApi.CrowdSetTarget(crowd, agent, Point(8, 0), Extents));
                uint count = 0;
                for (int i = 0; i < 30 && count == 0; i++)
                {
                    RecastApi.CrowdUpdate(crowd, 1f / 30f);
                    count = RecastApi.CrowdGetCorners(crowd, agent, c, 8);
                }

                Assert.InRange(count, 1u, 4u);
                Assert.True(corners[0].X > -8f, "the first corner is ahead of the agent");
                Assert.True(corners[0].X <= 8.1f);
                Assert.Equal(count, RecastApi.CrowdGetCorners(crowd, agent, c, 1));   // the answer is how many there are, the buffer is filled as far as it goes
                Assert.Equal(0u, RecastApi.CrowdGetCorners(crowd, agent + 1, c, 8));    // not an agent
                Assert.Equal(0u, RecastApi.CrowdGetCorners(crowd, -1, c, 8));
            }
        }
        finally
        {
            RecastApi.CrowdDestroy(crowd);
        }
    }

    [Fact]
    public void AnEvenNumberOfAvoidanceDivisionsRepeatsBitForBit()
    {
        Require();
        using Navigation nav = Navigation.From(Config(), new World());
        float[] first = Walk(nav, 6);
        float[] second = Walk(nav, 6);
        float[] other = Walk(nav, 8);

        Assert.Equal(first, second);
        Assert.Equal(other.Length, first.Length);

        static float[] Walk(Navigation nav, int divisions)
        {
            NvCrowd* crowd = RecastApi.CrowdCreate(nav.Mesh, 8, 0.5f);
            try
            {
                NvAvoidanceParams avoidance = RecastApi.AvoidancePreset(3);
                avoidance.AdaptiveDivs = divisions;
                Assert.Equal((int)NvStatus.Ok, RecastApi.CrowdSetAvoidance(crowd, 3, &avoidance));
                NvAgentParams parameters = RecastApi.AgentParamsDefault();
                var ids = new List<int>();
                for (int i = 0; i < 6; i++)
                {
                    ids.Add(RecastApi.CrowdAddAgent(crowd, Point(-6, -2.5f + i), &parameters));
                    Assert.Equal((int)NvStatus.Ok, RecastApi.CrowdSetTarget(crowd, ids[i], Point(6, 2.5f - i), Extents));
                }

                var positions = new List<float>();
                for (int step = 0; step < 90; step++)
                {
                    RecastApi.CrowdUpdate(crowd, 1f / 30f);
                    foreach (int id in ids)
                    {
                        NvAgentState state;
                        Assert.Equal((int)NvStatus.Ok, RecastApi.CrowdGetAgent(crowd, id, &state));
                        positions.AddRange([state.Position.X, state.Position.Z]);
                    }
                }

                return [.. positions];
            }
            finally
            {
                RecastApi.CrowdDestroy(crowd);
            }
        }
    }

    [Fact]
    public void TileCacheLayersThatAreNotLayersAreRefused()
    {
        Require();
        NvBakeConfig config = Config();
        NvTileCache* cache = RecastApi.TilecacheCreate(&config, 4, 4);
        try
        {
            byte[] junk = new byte[200];
            fixed (byte* data = junk)
            {
                Assert.Equal((int)NvStatus.ErrData, RecastApi.TilecacheAddLayer(cache, data, (uint)junk.Length));
                Assert.Equal((int)NvStatus.ErrArgument, RecastApi.NavmeshAddTile(null, data, (uint)junk.Length));
            }

            config.TileSize = 300;
            Assert.True(RecastApi.TilecacheCreate(&config, 4, 4) == null, "a tile cache layer is at most 255 cells wide");
        }
        finally
        {
            RecastApi.TilecacheDestroy(cache);
        }
    }

    [Fact]
    public void TileDataThatIsNotTileDataIsRefused()
    {
        Require();
        NvBakeConfig config = Config();
        NvNavMeshDesc desc;
        Assert.Equal((int)NvStatus.Ok, RecastApi.NavmeshDesc(&config, 1, &desc));
        NvNavMesh* mesh = RecastApi.NavmeshCreate(&desc);
        try
        {
            byte[] junk = new byte[300];
            fixed (byte* data = junk)
            {
                Assert.Equal((int)NvStatus.ErrData, RecastApi.NavmeshAddTile(mesh, data, (uint)junk.Length));
            }

            byte[] real = BakeTiles(config, new World())[4]!;
            fixed (byte* data = real)
            {
                Assert.Equal((int)NvStatus.ErrData, RecastApi.NavmeshAddTile(mesh, data, (uint)real.Length - 4)); // the size does not add up
                Assert.Equal((int)NvStatus.Ok, RecastApi.NavmeshAddTile(mesh, data, (uint)real.Length));
                Assert.Equal((int)NvStatus.Ok, RecastApi.NavmeshAddTile(mesh, data, (uint)real.Length)); // again: replaces itself
            }

            Assert.Equal(1u, RecastApi.NavmeshTileCount(mesh));
            desc.MaxTiles = 0;
            Assert.True(RecastApi.NavmeshCreate(&desc) == null);
        }
        finally
        {
            RecastApi.NavmeshDestroy(mesh);
        }
    }

    // Where things are in Detour's tile data: a header of 100 bytes with the counts, the vertices (12 bytes each), the polygons (32 bytes each: vertices at 4, neighbours at 16, the vertex count at 30).
    private const int PolygonCountAt = 24, VertexCountAt = 28, LinkCountAt = 32, HeaderBytes = 100;

    /// <summary>Damage to the first tile that leaves its sizes as they were, and that Detour itself would use as an index or a coordinate.</summary>
    public static TheoryData<string> TileDamage => ["neighbour", "vertex", "vertex count", "coordinate", "detail", "tree"];

    [Theory]
    [MemberData(nameof(TileDamage))]
    public void ATileWithAnIndexOutsideItsArraysIsRefused(string damage)
    {
        Require();
        byte[] tile = BakeTiles(Config(), new World().Box(-2, -2, 2, 2, 2)).First(t => t is not null)!;
        int vertices = BitConverter.ToInt32(tile, VertexCountAt), polygons = BitConverter.ToInt32(tile, PolygonCountAt), links = BitConverter.ToInt32(tile, LinkCountAt);
        int polygon = HeaderBytes + (vertices * 12), details = polygon + (polygons * 32) + (links * 12);
        int treeNodes = BitConverter.ToInt32(tile, 48);
        switch (damage)
        {
            case "neighbour":
                BitConverter.TryWriteBytes(tile.AsSpan(polygon + 16), (ushort)(polygons + 1));
                break;
            case "vertex":
                BitConverter.TryWriteBytes(tile.AsSpan(polygon + 4), (ushort)vertices);
                break;
            case "vertex count":
                tile[polygon + 30] = 7;
                break;
            case "coordinate":
                BitConverter.TryWriteBytes(tile.AsSpan(HeaderBytes), float.NaN);
                break;
            case "detail":
                BitConverter.TryWriteBytes(tile.AsSpan(details + 4), 1_000_000);
                break;
            case "tree":
                Assert.True(treeNodes > 0);
                BitConverter.TryWriteBytes(tile.AsSpan(tile.Length - (treeNodes * 16) + 12), -1_000_000);
                break;
        }

        NvBakeConfig config = Config();
        NvNavMeshDesc desc;
        Assert.Equal((int)NvStatus.Ok, RecastApi.NavmeshDesc(&config, 1, &desc));
        NvNavMesh* mesh = RecastApi.NavmeshCreate(&desc);
        fixed (byte* data = tile)
        {
            Assert.Equal((int)NvStatus.ErrData, RecastApi.NavmeshAddTile(mesh, data, (uint)tile.Length));
        }

        Assert.Equal(0u, RecastApi.NavmeshTileCount(mesh));
        RecastApi.NavmeshDestroy(mesh);
    }

    [Fact]
    public void ADamagedNavmeshDoesNotEndTheProcess()
    {
        Require();
        byte[] good;
        using (Navigation nav = Navigation.From(Config(), new World().Box(-2, -2, 2, 2, 2)))
        {
            NvBlob* blob = RecastApi.NavmeshSerialize(nav.Mesh);
            good = new ReadOnlySpan<byte>(RecastApi.BlobData(blob), (int)RecastApi.BlobSize(blob)).ToArray();
            RecastApi.BlobFree(blob);
        }

        var random = new Random(11);
        for (int run = 0; run < 1500; run++)
        {
            byte[] bytes = [.. good];
            for (int i = random.Next(1, 4); i > 0; i--)
            {
                bytes[random.Next(40, bytes.Length)] = (byte)(random.Next(3) == 0 ? 0xFF : random.Next(256));
            }

            int status;
            NvNavMesh* mesh;
            fixed (byte* data = bytes)
            {
                mesh = RecastApi.NavmeshDeserialize(data, (uint)bytes.Length, &status);
            }

            if (mesh == null)
            {
                Assert.Equal((int)NvStatus.ErrData, status);
                continue;
            }

            using var damaged = new Navigation(mesh);
            damaged.FindPath(Point(-8, 0), Point(8, 0), out _);
        }
    }

    [Theory]
    [InlineData("area")]
    [InlineData("connection")]
    public void ALayerThatLeavesItsGridIsRefused(string damage)
    {
        Require();
        NvBakeConfig config = Config();
        var world = new World();
        byte[] layer;
        float[] vertices = [.. world.Vertices];
        int[] indices = [.. world.Indices];
        fixed (float* v = vertices)
        fixed (int* i = indices)
        {
            var geometry = new NvGeometry { Vertices = v, VertexCount = (uint)(vertices.Length / 3), Indices = i, TriangleCount = (uint)(indices.Length / 3) };
            int status;
            NvBlobList* list = RecastApi.BakeTileLayers(&config, &geometry, null, 0, 1, 1, &status);
            Assert.True(list != null);
            layer = new ReadOnlySpan<byte>(RecastApi.BloblistData(list, 0), (int)RecastApi.BloblistSize(list, 0)).ToArray();
            RecastApi.BloblistFree(list);
        }

        NvTileCache* cache = RecastApi.TilecacheCreate(&config, 16, 16);
        fixed (byte* data = layer)
        {
            Assert.Equal((int)NvStatus.Ok, RecastApi.TilecacheAddLayer(cache, data, (uint)layer.Length));
        }

        // The grids are the end of the layer: heights, areas and connections, a byte for each cell.
        int cells = config.TileSize * config.TileSize;
        if (damage == "area")
        {
            layer[^(2 * cells)] = 200;
        }
        else
        {
            layer[^cells] |= 1; // the first cell is connected to the one before it
        }

        fixed (byte* data = layer)
        {
            Assert.Equal((int)NvStatus.ErrData, RecastApi.TilecacheAddLayer(cache, data, (uint)layer.Length));
        }

        RecastApi.TilecacheDestroy(cache);
    }
}
