using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Weft.Core.Numerics;
using Weft.Reflection;
using Weft.Native.Recast;
using Weft.Physics;
using RecastApi = Weft.Native.Recast.Recast;

namespace Weft.Navigation;

/// <summary>A box that sets the area of the ground inside it, in the space of a bake (relative to the volume's centre): what a <see cref="NavArea"/> becomes.</summary>
/// <param name="Center">The centre of the box, relative to the centre of the volume.</param>
/// <param name="HalfExtents">Half the size of the box along its own axes.</param>
/// <param name="Yaw">The turn of the box about the up axis, in radians (<c>Quaternion.CreateFromAxisAngle(Vector3.UnitY, Yaw)</c>).</param>
/// <param name="Area">The area of the ground inside: 0 is not walkable.</param>
public readonly record struct NavAreaBox(Vector3 Center, Vector3 HalfExtents, float Yaw, byte Area)
{
    /// <summary>
    /// The box of <paramref name="area"/> placed at <paramref name="world"/>: its size (a side of 0 is 4) times the entity's scale, turned by the entity's yaw, with its centre at <paramref name="center"/> (what the caller makes
    /// of the entity's position: relative to a volume for a bake, a world position for a picture).
    /// </summary>
    public static NavAreaBox Of(in NavArea area, in Trs world, Vector3 center)
    {
        Vector3 size = new(Side(area.Size.X), Side(area.Size.Y), Side(area.Size.Z));
        Vector3 extent = Vector3.Abs(size * world.Scale) / 2;
        Vector3 along = Vector3.Transform(Vector3.UnitX, world.Rotation);
        return new NavAreaBox(center, extent, MathF.Atan2(-along.Z, along.X), Math.Min(area.Area, (byte)(RecastApi.AreaCount - 1)));

        static float Side(float value) => float.IsFinite(value) && value > 0 ? value : NavArea.DefaultSize.X;
    }
}

/// <summary>
/// What a bake works from, gathered on the main thread (<see cref="NavMeshBaker.Gather"/>): the settings, where the volume is, the triangles of the collision inside it and the area boxes. It holds no native memory and is
/// not changed after it is made, so a worker thread can bake it while the game goes on.
/// </summary>
public sealed class NavBakeInput
{
    internal NavBakeInput(NavBakeSettings settings, Double3 centre, Vector3[] triangles, NavAreaBox[] areas)
    {
        Settings = settings;
        Centre = centre;
        Triangles = triangles;
        Areas = areas;
    }

    /// <summary>What the mesh is baked with.</summary>
    public NavBakeSettings Settings { get; }

    /// <summary>The centre of the box in the world: every position below is relative to it.</summary>
    public Double3 Centre { get; }

    /// <summary>The triangles, three points each, relative to <see cref="Centre"/>, in an order that depends only on where they are (so that the bake does not depend on how the bodies were made).</summary>
    internal Vector3[] Triangles { get; }

    /// <summary>The area boxes, in the order they are applied.</summary>
    internal NavAreaBox[] Areas { get; }

    /// <summary>How many triangles the collision of the volume has.</summary>
    public int TriangleCount => Triangles.Length / 3;
}

/// <summary>How a bake runs, and where it says how far it got.</summary>
public sealed class NavBakeOptions
{
    /// <summary>The most worker threads that bake tiles at once; 0 is a good number for this machine (the processors but one, at most 8), 1 bakes on the calling thread alone. The mesh is the same whatever the number.</summary>
    public int MaxThreads { get; init; }

    /// <summary>Stops the bake: it throws <see cref="OperationCanceledException"/> once the tiles that were being baked are done.</summary>
    public CancellationToken Cancellation { get; init; }

    /// <summary>Where the bake counts its tiles; it may be read from any thread while the bake runs.</summary>
    public NavBakeProgress? Progress { get; init; }
}

/// <summary>How many tiles of a bake are done (read it from any thread).</summary>
public sealed class NavBakeProgress
{
    private int _total;
    private int _done;

    /// <summary>How many tiles the bake has in all (0 until it has begun).</summary>
    public int Total => Volatile.Read(ref _total);

    /// <summary>How many tiles are done.</summary>
    public int Done => Volatile.Read(ref _done);

    /// <summary>The fraction that is done, 0 to 1.</summary>
    public float Fraction => Total == 0 ? 0 : (float)Done / Total;

    internal void Begin(int total)
    {
        Volatile.Write(ref _done, 0);
        Volatile.Write(ref _total, total);
    }

    internal void TileDone() => Interlocked.Increment(ref _done);
}

/// <summary>
/// Bakes a navigation mesh from the static collision of a physics world, in two steps: <see cref="Gather"/> reads the world on the main thread (Jolt is not touched by anything else then) and <see cref="Bake"/> turns what it
/// read into tiles on worker threads, which may run while the game goes on. Both are usable from the editor and from a running game.
/// </summary>
/// <remarks>
/// The result depends only on what the physics world holds: the bodies are told apart by where their triangles are, never by their ids, and the tiles are put together in grid order whichever finished first, so the same
/// world bakes to the same bytes whatever the order of its bodies, the number of threads and the machine's speed.
/// </remarks>
public static unsafe class NavMeshBaker
{
    /// <summary>
    /// The query flags baked into the polygons of an area: <see cref="RecastApi.FlagWalk"/> for every walkable area, and for the areas 1 to 15 also the bit <c>1 &lt;&lt; area</c>, so that a query can leave one of them out.
    /// </summary>
    public static ushort FlagsOfArea(int area) => area is >= 1 and <= 15 ? (ushort)(RecastApi.FlagWalk | (1 << area)) : (ushort)RecastApi.FlagWalk;

    /// <summary>
    /// Reads the collision of the physics world inside the box of a volume: the triangles of the static bodies (and of the kinematic ones when <paramref name="includeKinematic"/> is set) that touch the box, and the area boxes.
    /// Call it on the thread that runs the physics world. Bodies that are dynamic, and sensors, are left out: what a character walks on is what does not move.
    /// </summary>
    /// <param name="physics">The world whose collision is walked on.</param>
    /// <param name="centre">The centre of the volume's box in the world.</param>
    /// <param name="settings">The bake settings (the box is <see cref="NavBakeSettings.Size"/>).</param>
    /// <param name="areas">The area boxes, relative to <paramref name="centre"/>; they are put in a fixed order here.</param>
    /// <param name="includeKinematic">Whether bodies the game moves count (doors, lifts: they are where they are now).</param>
    /// <exception cref="NavigationException">The settings cannot be baked (<see cref="NavBakeSettings.Problem"/>).</exception>
    public static NavBakeInput Gather(PhysicsWorld physics, Double3 centre, NavBakeSettings settings, IEnumerable<NavAreaBox>? areas = null, bool includeKinematic = false)
    {
        ArgumentNullException.ThrowIfNull(physics);
        if (settings.Problem() is { } problem)
        {
            throw new NavigationException(problem);
        }

        // The tiles read a border of cells round them, and an agent needs its height above the ground: the triangles a little outside the box matter too.
        float grow = (MathF.Ceiling(settings.AgentRadius / settings.CellSize) + 4) * settings.CellSize;
        Vector3 half = (settings.Size / 2) + new Vector3(grow, settings.AgentHeight, grow);
        var triangles = new List<Vector3>();
        foreach (Entity body in physics.OverlapBox(centre, Quaternion.Identity, half))
        {
            if (!physics.TryGetMotion(body, out MotionKind motion) || motion == MotionKind.Dynamic || (motion == MotionKind.Kinematic && !includeKinematic))
            {
                continue;
            }

            physics.GetBodyTriangles(body, centre, -half, half, triangles);
        }

        return new NavBakeInput(settings, centre, Sorted(triangles), Ordered(areas));
    }

    /// <summary>The same triangles in an order that depends only on their coordinates: the order the bodies were made in, and Jolt's own order of them, must not decide the bytes of a bake.</summary>
    private static Vector3[] Sorted(List<Vector3> points)
    {
        var triangles = new Triangle[points.Count / 3];
        for (int i = 0; i < triangles.Length; i++)
        {
            triangles[i] = new Triangle(points[i * 3], points[(i * 3) + 1], points[(i * 3) + 2]);
        }

        Array.Sort(triangles, static (a, b) => a.CompareTo(b));
        var sorted = new Vector3[points.Count];
        for (int i = 0; i < triangles.Length; i++)
        {
            sorted[i * 3] = triangles[i].A;
            sorted[(i * 3) + 1] = triangles[i].B;
            sorted[(i * 3) + 2] = triangles[i].C;
        }

        return sorted;
    }

    private readonly record struct Triangle(Vector3 A, Vector3 B, Vector3 C) : IComparable<Triangle>
    {
        public int CompareTo(Triangle other)
        {
            Span<float> mine = [A.X, A.Y, A.Z, B.X, B.Y, B.Z, C.X, C.Y, C.Z];
            Span<float> theirs = [other.A.X, other.A.Y, other.A.Z, other.B.X, other.B.Y, other.B.Z, other.C.X, other.C.Y, other.C.Z];
            for (int i = 0; i < mine.Length; i++)
            {
                int order = mine[i].CompareTo(theirs[i]);
                if (order != 0)
                {
                    return order;
                }
            }

            return 0;
        }
    }

    // The boxes are applied in order and a later one wins: the cuts last, and before them the higher area; boxes alike in both go by where they are.
    private static NavAreaBox[] Ordered(IEnumerable<NavAreaBox>? areas)
    {
        if (areas is null)
        {
            return [];
        }

        var boxes = new List<NavAreaBox>(areas);
        boxes.Sort(static (a, b) =>
        {
            int order = (a.Area == 0).CompareTo(b.Area == 0);
            order = order != 0 ? order : a.Area.CompareTo(b.Area);
            float[] mine = [a.Center.X, a.Center.Y, a.Center.Z, a.HalfExtents.X, a.HalfExtents.Y, a.HalfExtents.Z, a.Yaw];
            float[] theirs = [b.Center.X, b.Center.Y, b.Center.Z, b.HalfExtents.X, b.HalfExtents.Y, b.HalfExtents.Z, b.Yaw];
            for (int i = 0; order == 0 && i < mine.Length; i++)
            {
                order = mine[i].CompareTo(theirs[i]);
            }

            return order;
        });
        return [.. boxes];
    }

    /// <summary>The bake config of a volume's settings: the grid, the agent, the flags of every area and the box (relative to its centre).</summary>
    internal static NvBakeConfig ConfigOf(in NavBakeSettings settings)
    {
        NvBakeConfig config = RecastApi.BakeConfigDefault();
        config.CellSize = settings.CellSize;
        config.CellHeight = settings.CellHeight;
        config.AgentHeight = settings.AgentHeight;
        config.AgentRadius = settings.AgentRadius;
        config.AgentMaxClimb = settings.MaxClimb;
        config.AgentMaxSlope = settings.MaxSlope;
        config.TileSize = settings.BakeTileSize;
        config.BoundsMin = new NvVec3 { X = -settings.Size.X / 2, Y = -settings.Size.Y / 2, Z = -settings.Size.Z / 2 };
        config.BoundsMax = new NvVec3 { X = settings.Size.X / 2, Y = settings.Size.Y / 2, Z = settings.Size.Z / 2 };
        for (int area = 1; area < RecastApi.AreaCount; area++)
        {
            config.AreaFlags[area] = FlagsOfArea(area);
        }

        return config;
    }

    /// <summary>
    /// Bakes the mesh: every tile on a worker thread, put together in grid order. It is a plain call that returns when the mesh is done; run it on a worker thread to bake while the game goes on.
    /// </summary>
    /// <param name="input">What <see cref="Gather"/> read.</param>
    /// <param name="options">The number of threads, the cancellation and the progress; none is the defaults.</param>
    /// <returns>The mesh, to save as a <c>.wnav</c> (<see cref="NavMeshData.ToBytes"/>) or to give to <see cref="NavigationSystem"/>. It has no tiles when nothing in the box can be walked on.</returns>
    /// <exception cref="OperationCanceledException">The bake was cancelled.</exception>
    /// <exception cref="NavigationException">The native library did not load, or Recast could not build a tile.</exception>
    public static NavMeshData Bake(NavBakeInput input, NavBakeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        options ??= new NavBakeOptions();
        if (input.Settings.Problem() is { } problem)
        {
            throw new NavigationException(problem);
        }

        try
        {
            return BakeTiles(input, options);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            throw new NavigationException("The navigation library (recast) did not load: " + e.Message, e);
        }
    }

    private static NavMeshData BakeTiles(NavBakeInput input, NavBakeOptions options)
    {
        NvBakeConfig config = ConfigOf(input.Settings);
        int tilesX, tilesZ;
        Check(RecastApi.BakeGrid(&config, &tilesX, &tilesZ), "the volume's settings");
        int count = tilesX * tilesZ;
        options.Progress?.Begin(count);

        // Each tile is given the triangles that reach it (and the border that its bake reads); they are found once, here, in the order of the sorted list.
        List<int>[] byTile = Bucket(input, config, tilesX, tilesZ);
        var tiles = new byte[count][][];
        bool layered = input.Settings.Dynamic;
        int threads = options.MaxThreads > 0 ? options.MaxThreads : Math.Clamp(Environment.ProcessorCount - 1, 1, 8);
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = threads, CancellationToken = options.Cancellation };
        NvBakeConfig shared = config;
        int columns = tilesX;
        try
        {
            Parallel.For(0, count, parallel, index =>
            {
                tiles[index] = BakeTile(input, shared, byTile[index], index % columns, index / columns, layered);
                options.Progress?.TileDone();
            });
        }
        catch (AggregateException e) when (e.InnerExceptions.Count > 0)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerExceptions[0]).Throw();
        }

        if (layered)
        {
            // A dynamic mesh is its layers, in the order of the grid: the tile cache makes the navmesh from them when it is loaded.
            var layers = new List<byte[]>();
            foreach (byte[][] tile in tiles)
            {
                layers.AddRange(tile);
            }

            return new NavMeshData(input.Settings, input.Centre, [], [.. layers]);
        }

        NvNavMeshDesc desc;
        Check(RecastApi.NavmeshDesc(&config, 1, &desc), "the volume's settings");
        NvNavMesh* mesh = RecastApi.NavmeshCreate(&desc);
        if (mesh == null)
        {
            throw new NavigationException("Recast could not make a navigation mesh for the volume's settings.");
        }

        try
        {
            foreach (byte[][] tile in tiles)
            {
                if (tile.Length > 0)
                {
                    fixed (byte* data = tile[0])
                    {
                        Check(RecastApi.NavmeshAddTile(mesh, data, (uint)tile[0].Length), "a baked tile");
                    }
                }
            }

            NvBlob* blob = RecastApi.NavmeshSerialize(mesh);
            if (blob == null)
            {
                throw new NavigationException("Recast could not write the navigation mesh.");
            }

            try
            {
                return new NavMeshData(input.Settings, input.Centre, new ReadOnlySpan<byte>(RecastApi.BlobData(blob), (int)RecastApi.BlobSize(blob)).ToArray());
            }
            finally
            {
                RecastApi.BlobFree(blob);
            }
        }
        finally
        {
            RecastApi.NavmeshDestroy(mesh);
        }
    }

    private static List<int>[] Bucket(NavBakeInput input, in NvBakeConfig config, int tilesX, int tilesZ)
    {
        var byTile = new List<int>[tilesX * tilesZ];
        for (int i = 0; i < byTile.Length; i++)
        {
            byTile[i] = [];
        }

        float tileWorld = config.TileSize * config.CellSize;
        float border = (MathF.Ceiling(config.AgentRadius / config.CellSize) + 4) * config.CellSize;
        Vector3[] points = input.Triangles;
        for (int t = 0; t < points.Length / 3; t++)
        {
            Vector3 a = points[t * 3], b = points[(t * 3) + 1], c = points[(t * 3) + 2];
            float minX = MathF.Min(a.X, MathF.Min(b.X, c.X)) - border, maxX = MathF.Max(a.X, MathF.Max(b.X, c.X)) + border;
            float minZ = MathF.Min(a.Z, MathF.Min(b.Z, c.Z)) - border, maxZ = MathF.Max(a.Z, MathF.Max(b.Z, c.Z)) + border;
            int x0 = Math.Max(0, (int)MathF.Floor((minX - config.BoundsMin.X) / tileWorld)), x1 = Math.Min(tilesX - 1, (int)MathF.Floor((maxX - config.BoundsMin.X) / tileWorld));
            int z0 = Math.Max(0, (int)MathF.Floor((minZ - config.BoundsMin.Z) / tileWorld)), z1 = Math.Min(tilesZ - 1, (int)MathF.Floor((maxZ - config.BoundsMin.Z) / tileWorld));
            for (int z = z0; z <= z1; z++)
            {
                for (int x = x0; x <= x1; x++)
                {
                    byTile[(z * tilesX) + x].Add(t);
                }
            }
        }

        return byTile;
    }

    // One tile's Detour data (a tile cache layer for each level of the tile when `layered`), or no array when nothing in it is walkable.
    private static byte[][] BakeTile(NavBakeInput input, NvBakeConfig config, List<int> triangles, int tx, int tz, bool layered)
    {
        if (triangles.Count == 0)
        {
            return [];
        }

        var vertices = new float[triangles.Count * 9];
        var indices = new int[triangles.Count * 3];
        for (int i = 0; i < triangles.Count; i++)
        {
            for (int v = 0; v < 3; v++)
            {
                Vector3 p = input.Triangles[(triangles[i] * 3) + v];
                vertices[(i * 9) + (v * 3)] = p.X;
                vertices[(i * 9) + (v * 3) + 1] = p.Y;
                vertices[(i * 9) + (v * 3) + 2] = p.Z;
                indices[(i * 3) + v] = (i * 3) + v;
            }
        }

        NvAreaVolume[] areas = AreasOf(input, config, tx, tz);
        fixed (float* v = vertices)
        fixed (int* ix = indices)
        fixed (NvAreaVolume* a = areas)
        {
            var geometry = new NvGeometry { Vertices = v, VertexCount = (uint)(vertices.Length / 3), Indices = ix, TriangleCount = (uint)triangles.Count, Areas = null };
            int status;
            if (layered)
            {
                NvBlobList* list = RecastApi.BakeTileLayers(&config, &geometry, a, (uint)areas.Length, tx, tz, &status);
                if (list == null)
                {
                    return status == (int)NvStatus.Empty ? [] : throw new NavigationException($"Recast could not bake the layers of the tile {tx}, {tz} ({(NvStatus)status}).");
                }

                try
                {
                    var layers = new byte[RecastApi.BloblistCount(list)][];
                    for (uint i = 0; i < layers.Length; i++)
                    {
                        layers[i] = new ReadOnlySpan<byte>(RecastApi.BloblistData(list, i), (int)RecastApi.BloblistSize(list, i)).ToArray();
                    }

                    return layers;
                }
                finally
                {
                    RecastApi.BloblistFree(list);
                }
            }

            NvBlob* blob = RecastApi.BakeTile(&config, &geometry, a, (uint)areas.Length, tx, tz, &status);
            if (blob == null)
            {
                return status == (int)NvStatus.Empty ? [] : throw new NavigationException($"Recast could not bake the tile {tx}, {tz} ({(NvStatus)status}).");
            }

            try
            {
                return [new ReadOnlySpan<byte>(RecastApi.BlobData(blob), (int)RecastApi.BlobSize(blob)).ToArray()];
            }
            finally
            {
                RecastApi.BlobFree(blob);
            }
        }
    }

    // The boxes that reach a tile (with its border), in the order they are applied.
    private static NvAreaVolume[] AreasOf(NavBakeInput input, in NvBakeConfig config, int tx, int tz)
    {
        if (input.Areas.Length == 0)
        {
            return [];
        }

        float tileWorld = config.TileSize * config.CellSize;
        float border = (MathF.Ceiling(config.AgentRadius / config.CellSize) + 4) * config.CellSize;
        float minX = config.BoundsMin.X + (tx * tileWorld) - border, maxX = config.BoundsMin.X + ((tx + 1) * tileWorld) + border;
        float minZ = config.BoundsMin.Z + (tz * tileWorld) - border, maxZ = config.BoundsMin.Z + ((tz + 1) * tileWorld) + border;
        var volumes = new List<NvAreaVolume>();
        foreach (NavAreaBox box in input.Areas)
        {
            // The box's reach on the ground, whatever its turn: the circle that holds it.
            float reach = MathF.Sqrt((box.HalfExtents.X * box.HalfExtents.X) + (box.HalfExtents.Z * box.HalfExtents.Z));
            if (box.Center.X + reach < minX || box.Center.X - reach > maxX || box.Center.Z + reach < minZ || box.Center.Z - reach > maxZ)
            {
                continue;
            }

            volumes.Add(new NvAreaVolume
            {
                Center = new NvVec3 { X = box.Center.X, Y = box.Center.Y, Z = box.Center.Z },
                HalfExtents = new NvVec3 { X = box.HalfExtents.X, Y = box.HalfExtents.Y, Z = box.HalfExtents.Z },
                Yaw = box.Yaw,
                Area = box.Area,
            });
        }

        return [.. volumes];
    }

    private static void Check(int status, string what)
    {
        if (status < 0)
        {
            throw new NavigationException($"Recast refused {what} ({(NvStatus)status}).");
        }
    }
}
