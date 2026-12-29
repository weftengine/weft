using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Native.Recast;
using Weft.Reflection;

namespace Weft.Navigation;

public sealed partial class NavigationSystem
{
    // ---- Which volume ---------------------------------------------------------------------------------------------------------------

    // The volume a query asks: the one given, else the first (by entity id) that has a mesh and whose box holds the point. Null when there is none.
    private VolumeState? Pick(Entity given, Double3 point, bool anywhere = false)
    {
        if (given.Id != 0)
        {
            return _volumes.TryGetValue(given.Id, out VolumeState? chosen) && chosen.Mesh is not null ? chosen : null;
        }

        foreach (VolumeState state in _ordered)
        {
            if (state.Mesh is null)
            {
                continue;
            }

            if (anywhere)
            {
                return state;
            }

            Vector3 half = state.Settings.Size / 2;
            var at = (Vector3)(point - state.Centre);
            if (MathF.Abs(at.X) <= half.X && MathF.Abs(at.Y) <= half.Y && MathF.Abs(at.Z) <= half.Z)
            {
                return state;
            }
        }

        return null;
    }

    private static Vector3 Local(VolumeState state, Double3 point) => (Vector3)(point - state.Centre);

    private static Double3 World(VolumeState state, Vector3 local) => state.Centre + local;

    // The areas' costs of every volume, from the NavArea and NavLink components as they are now; they are looked at once for each frame.
    private void RefreshCosts()
    {
        if (!_costsDirty)
        {
            return;
        }

        _costsDirty = false;
        _foundAreas.Clear();
        _areaQuery.Each(_findArea);
        Span<bool> set = stackalloc bool[Weft.Native.Recast.Recast.AreaCount];
        foreach (VolumeState state in _ordered)
        {
            Array.Fill(state.Costs, 1f);
            set.Clear();
            Vector3 half = state.Settings.Size / 2;
            foreach ((NavArea area, Double3 position) in _foundAreas)
            {
                AddCost(state, set, area.Area, area.Cost, position, half);
            }

            foreach (FoundLink link in _foundLinks)
            {
                // Plain ground has no cost of a link's: it would be the cost of all of it.
                if (link.Link.Area > 1)
                {
                    AddCost(state, set, link.Link.Area, link.Link.Cost, link.Start, half);
                }
            }
        }
    }

    private static void AddCost(VolumeState state, Span<bool> set, byte area, float cost, Double3 position, Vector3 half)
    {
        if (area == 0 || !(cost > 0) || !float.IsFinite(cost) || area >= state.Costs.Length)
        {
            return;
        }

        var at = (Vector3)(position - state.Centre);
        if (MathF.Abs(at.X) > half.X || MathF.Abs(at.Y) > half.Y || MathF.Abs(at.Z) > half.Z)
        {
            return;
        }

        // Two of one area with different costs: the dearer wins, whichever was found first.
        state.Costs[area] = set[area] ? MathF.Max(state.Costs[area], cost) : cost;
        set[area] = true;
    }

    private NvFilter FilterOf(VolumeState state, NavQueryOptions? options)
    {
        RefreshCosts();
        return (options ?? DefaultOptions).FilterFor(state.Costs);
    }

    private static readonly NavQueryOptions DefaultOptions = new();

    // ---- Queries (C#) ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The shortest path from <paramref name="from"/> to <paramref name="to"/>, pulled tight into the points where it turns, with both ends moved onto the mesh (within <see cref="QueryExtents"/>). The path is in
    /// <paramref name="path"/>, which is cleared first.
    /// </summary>
    /// <param name="from">Where the path starts, in the world.</param>
    /// <param name="to">Where it should end.</param>
    /// <param name="path">Receives the points, the first of them at the start.</param>
    /// <param name="partial">True when the path ends short of <paramref name="to"/> (it cannot be reached): it leads to the nearest point that can be.</param>
    /// <param name="volume">The volume to ask; none is the first volume (by entity id) that has a mesh and whose box holds <paramref name="from"/>.</param>
    /// <param name="options">The areas' costs and the areas to leave out; none is the volume's own costs.</param>
    /// <returns>False, with an empty path, when there is no volume with a mesh for the query or either end is not near it.</returns>
    public bool TryFindPath(Double3 from, Double3 to, List<Double3> path, out bool partial, Entity volume = default, NavQueryOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        ThrowIfDisposed();
        path.Clear();
        partial = false;
        if (Pick(volume, from) is not { } state)
        {
            return false;
        }

        var points = new List<Vector3>();
        NvFilter filter = FilterOf(state, options);
        if (!state.Mesh!.FindPath(filter, Local(state, from), Local(state, to), QueryExtents, points, out partial))
        {
            return false;
        }

        foreach (Vector3 point in points)
        {
            path.Add(World(state, point));
        }

        return true;
    }

    /// <summary>The point of the mesh nearest to <paramref name="position"/> within the box of half size <paramref name="extents"/> round it (<see cref="QueryExtents"/> when none is given); false when there is none.</summary>
    public bool TryNearestPoint(Double3 position, out Double3 point, Vector3? extents = null, Entity volume = default)
    {
        ThrowIfDisposed();
        point = default;
        if (Pick(volume, position) is not { } state)
        {
            return false;
        }

        NvFilter filter = FilterOf(state, null);
        if (!state.Mesh!.NearestPoint(filter, Local(state, position), extents ?? QueryExtents, out Vector3 found))
        {
            return false;
        }

        point = World(state, found);
        return true;
    }

    /// <summary>Whether a walkable path leads from <paramref name="from"/> to <paramref name="to"/>.</summary>
    public bool IsReachable(Double3 from, Double3 to, Entity volume, NavQueryOptions? options)
    {
        ThrowIfDisposed();
        if (Pick(volume, from) is not { } state)
        {
            return false;
        }

        return state.Mesh!.IsReachable(FilterOf(state, options), Local(state, from), Local(state, to), QueryExtents);
    }

    /// <summary>
    /// Walks the straight line from <paramref name="from"/> to <paramref name="to"/> on the mesh. <paramref name="hit"/> is true when the line leaves the mesh (a wall or an edge) before <paramref name="to"/>: <paramref name="position"/>
    /// is where, and <paramref name="normal"/> the horizontal direction of the edge's outside. When the whole line is walkable <paramref name="position"/> is <paramref name="to"/>. A start that is not on the mesh is a hit at the start.
    /// </summary>
    public void CastRay(Double3 from, Double3 to, out bool hit, out Double3 position, out Vector3 normal, Entity volume = default)
    {
        ThrowIfDisposed();
        hit = true;
        position = from;
        normal = default;
        if (Pick(volume, from) is not { } state)
        {
            return;
        }

        NvFilter filter = FilterOf(state, null);
        if (!state.Mesh!.Raycast(filter, Local(state, from), Local(state, to), QueryExtents, out bool blocked, out Vector3 point, out normal))
        {
            return;
        }

        hit = blocked;
        position = blocked ? World(state, point) : to;
    }

    /// <summary>
    /// A random point of the mesh, or one within <paramref name="radius"/> of <paramref name="center"/> that can be walked to from it when the radius is above 0. Without a radius the point is drawn from the volume
    /// <paramref name="volume"/>, else the first one that has a mesh. The numbers come from the system's own generator: <see cref="Seed"/> makes them repeat.
    /// </summary>
    /// <returns>False when there is no mesh to draw from.</returns>
    public bool TryRandomPoint(out Double3 point, Double3 center = default, float radius = 0, Entity volume = default)
    {
        ThrowIfDisposed();
        point = default;
        bool around = radius > 0;
        if (Pick(volume, center, anywhere: !around) is not { } state)
        {
            return false;
        }

        NvFilter filter = FilterOf(state, null);
        if (!state.Mesh!.RandomPoint(filter, (uint)_random.Next(), Local(state, center), radius, QueryExtents, out Vector3 found))
        {
            return false;
        }

        point = World(state, found);
        return true;
    }

    /// <summary>Makes the random points repeat: the same seed, and the same queries in the same order, give the same points. A new system draws from a seed of its own.</summary>
    [Method]
    public void Seed(int seed) => _random = new Random(seed);

    // ---- Queries (scripts) ----------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The shortest path from <c>from</c> to <c>to</c> as a list of points where it turns (the first is the start, moved onto the mesh), and whether it is partial (<c>to</c> cannot be reached: the path leads to the nearest
    /// point that can). An empty list when there is no path (no volume with a mesh holds <c>from</c>, or an end is not near the mesh). <c>volume</c> is the entity of the volume to ask; without it the first volume that holds
    /// <c>from</c> is used. <c>options</c> is a table: <c>costs</c>, a list whose n-th number is what area n costs (a multiple of the distance; 0 keeps the area's own), and <c>exclude</c>, a list of areas (1 to 15) to avoid.
    /// </summary>
    [Method]
    public (Double3[] Path, bool Partial) FindPath(Double3 from, Double3 to, Entity? volume = null, ScriptTable? options = null)
    {
        var path = new List<Double3>();
        _ = TryFindPath(from, to, path, out bool partial, volume ?? default, ReadOptions(options));
        return ([.. path], partial);
    }

    /// <summary>Whether a walkable path leads from <c>from</c> to <c>to</c> (the same options as <c>find_path</c>); false too when no volume with a mesh holds <c>from</c>.</summary>
    [Method]
    public bool IsReachable(Double3 from, Double3 to, Entity? volume = null, ScriptTable? options = null) => IsReachable(from, to, volume ?? default, ReadOptions(options));

    /// <summary>The point of the mesh nearest to <c>position</c>, or nil when there is none within <c>extents</c> (a vector of half sizes; the default is 2 by 4 by 2 metres) of it.</summary>
    [Method]
    public Double3? NearestPoint(Double3 position, Vector3? extents = null, Entity? volume = null) => TryNearestPoint(position, out Double3 point, extents, volume ?? default) ? point : null;

    /// <summary>
    /// Walks the straight line from <c>from</c> to <c>to</c> on the mesh: <c>hit</c> is true when the line leaves the mesh (a wall or an edge) before <c>to</c>, with the point where and the edge's horizontal normal;
    /// when the whole line is walkable it is false and the point is <c>to</c>.
    /// </summary>
    [Method]
    public (bool Hit, Double3 Position, Vector3 Normal) Raycast(Double3 from, Double3 to, Entity? volume = null)
    {
        CastRay(from, to, out bool hit, out Double3 position, out Vector3 normal, volume ?? default);
        return (hit, position, normal);
    }

    /// <summary>A random point of the mesh, or nil when there is none. With <c>center</c> and a <c>radius</c> above 0, one within that radius that can be walked to from the centre.</summary>
    [Method]
    public Double3? RandomPoint(Double3 center = default, float radius = 0, Entity? volume = null) => TryRandomPoint(out Double3 point, center, radius, volume ?? default) ? point : null;

    private static NavQueryOptions? ReadOptions(ScriptTable? table)
    {
        if (table is null)
        {
            return null;
        }

        Dictionary<int, float>? costs = null;
        if (table.KindAt([DataPathSegment.Field("costs")]) == ScriptDataKind.Array)
        {
            int count = table.LengthAt([DataPathSegment.Field("costs")]);
            for (int i = 0; i < count && i < Weft.Native.Recast.Recast.AreaCount - 1; i++)
            {
                Value value = table.GetAt([DataPathSegment.Field("costs"), DataPathSegment.Element(i)]);
                if (value.Kind is ValueKind.Float or ValueKind.Int && value.ToSingle() > 0)
                {
                    (costs ??= [])[i + 1] = value.ToSingle();
                }
            }
        }

        List<int>? exclude = null;
        if (table.KindAt([DataPathSegment.Field("exclude")]) == ScriptDataKind.Array)
        {
            int count = table.LengthAt([DataPathSegment.Field("exclude")]);
            for (int i = 0; i < count; i++)
            {
                Value value = table.GetAt([DataPathSegment.Field("exclude"), DataPathSegment.Element(i)]);
                if (value.Kind is not (ValueKind.Float or ValueKind.Int) || value.ToDouble() is < 1 or > 15 || value.ToDouble() != Math.Floor(value.ToDouble()))
                {
                    throw new ValueException("exclude lists areas, numbers from 1 to 15");
                }

                (exclude ??= []).Add((int)value.ToDouble());
            }
        }

        return costs is null && exclude is null ? null : new NavQueryOptions { AreaCosts = costs, ExcludeAreas = exclude };
    }
}
