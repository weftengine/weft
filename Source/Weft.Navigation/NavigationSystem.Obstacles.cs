using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Core.Logging;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Native.Recast;
using Weft.Reflection;

namespace Weft.Navigation;

public sealed partial class NavigationSystem
{
    /// <summary>How far an obstacle has to move before its hole is moved with it, in metres.</summary>
    private const float ObstacleMoveThreshold = 0.1f;

    /// <summary>How far an obstacle has to turn before its hole is turned with it, in radians (3 degrees).</summary>
    private const float ObstacleTurnThreshold = 3 * MathF.PI / 180;

    private readonly HashSet<ulong> _ignoredObstacles = [];

    /// <summary>What a hole in a mesh is made of: the shape in the volume's own space (relative to its centre).</summary>
    private readonly record struct ObstacleShape(NavObstacleShape Kind, Vector3 Centre, Vector3 HalfExtents, float Radius, float Height, float Yaw);

    /// <summary>An obstacle a volume's tile cache holds, or is about to.</summary>
    private sealed class ObstacleState
    {
        /// <summary>The shape that was last asked for, and the tile cache's id for it (0 while the request waits).</summary>
        public ObstacleShape Shape;
        public uint Id;

        /// <summary>Set when the obstacle went: a request for it that is still waiting is dropped.</summary>
        public bool Gone;
    }

    /// <summary>A change that waits for room in the tile cache's list of requests.</summary>
    private readonly record struct ObstacleOp(ObstacleState Obstacle, uint RemoveId);

    /// <summary>How many tiles the last <see cref="Update"/> rebuilt for obstacles, of the volume that rebuilt most: never more than <see cref="TilesPerUpdate"/>.</summary>
    [Property]
    public int TilesRebuilt { get; private set; }

    private int _tilesPerUpdate = 4;

    /// <summary>The most tiles of a dynamic mesh that an <see cref="Update"/> rebuilds for each volume (at least 1; the default is 4). Obstacles that move carve their tiles over several frames when it is small; a tile of 64 cells takes about a millisecond.</summary>
    [Property]
    public int TilesPerUpdate
    {
        get => _tilesPerUpdate;
        set => _tilesPerUpdate = Math.Max(1, value);
    }

    /// <summary>How many obstacles the dynamic mesh of a volume holds (or is about to hold).</summary>
    public int ObstacleCount(Entity volume) => _volumes.TryGetValue(volume.Id, out VolumeState? state) ? state.Obstacles.Count : 0;

    /// <summary>Whether the dynamic mesh of a volume has taken in every obstacle change: nothing waits for a free request or a tile to be rebuilt.</summary>
    public bool ObstaclesUpToDate(Entity volume) => !_volumes.TryGetValue(volume.Id, out VolumeState? state) || (state.ObstacleOps.Count == 0 && !state.ObstaclesDirty);

    // Brings the obstacles of every dynamic mesh up to date with the NavObstacle components, and rebuilds some of the tiles they touch.
    private void SyncObstacles()
    {
        TilesRebuilt = 0;
        var found = new List<(Entity Entity, NavObstacle Obstacle, Trs World)>();
        _obstacleQuery.Each((Entity entity, ref NavObstacle obstacle) => found.Add((entity, obstacle, _ecs.ComputeWorldTransform(entity))));
        found.Sort(static (a, b) => a.Entity.Id.CompareTo(b.Entity.Id));

        foreach (VolumeState volume in _ordered)
        {
            if (volume.Mesh is not { } mesh)
            {
                continue;
            }

            if (volume.ObstacleMesh != mesh)
            {
                // A mesh that was swapped in has none of the obstacles: they are made again, in its tile cache.
                volume.Obstacles.Clear();
                volume.ObstacleOps.Clear();
                volume.ObstaclesDirty = false;
                volume.ObstacleMesh = mesh;
            }

            if (!mesh.IsDynamic)
            {
                NoteIgnored(volume, found);
                continue;
            }

            Track(volume, found);
            TilesRebuilt = Math.Max(TilesRebuilt, Apply(volume, mesh));
        }
    }

    // A static volume cannot be carved: the obstacles in it are told about once.
    private void NoteIgnored(VolumeState volume, List<(Entity Entity, NavObstacle Obstacle, Trs World)> found)
    {
        foreach ((Entity entity, _, Trs world) in found)
        {
            if (Contains(volume, world.Position) && _ignoredObstacles.Add(entity.Id))
            {
                Log.Warn("Navigation", $"the NavObstacle {entity.Id} is in the volume {volume.Entity.Id}, whose mesh is not dynamic: it is ignored. Set Dynamic on the volume and bake it again to let obstacles carve its mesh.");
            }
        }
    }

    private static bool Contains(VolumeState volume, Double3 point)
    {
        Vector3 half = volume.Settings.Size / 2;
        Vector3 at = Local(volume, point);
        return MathF.Abs(at.X) <= half.X && MathF.Abs(at.Y) <= half.Y && MathF.Abs(at.Z) <= half.Z;
    }

    // Compares what the components say with what the tile cache holds, and queues what differs.
    private static void Track(VolumeState volume, List<(Entity Entity, NavObstacle Obstacle, Trs World)> found)
    {
        var seen = new HashSet<ulong>();
        foreach ((Entity entity, NavObstacle obstacle, Trs world) in found)
        {
            if (!Contains(volume, world.Position))
            {
                continue;
            }

            seen.Add(entity.Id);
            ObstacleShape wanted = ShapeOf(volume, obstacle, world);
            if (!volume.Obstacles.TryGetValue(entity.Id, out ObstacleState? held))
            {
                held = new ObstacleState { Shape = wanted };
                volume.Obstacles[entity.Id] = held;
                volume.ObstacleOps.Enqueue(new ObstacleOp(held, 0));
            }
            else if (Differs(held.Shape, wanted))
            {
                // Moved: the old hole goes and a new one is made (the tile cache has no move). One that is still waiting to be made is made where it is now.
                if (held.Id != 0)
                {
                    volume.ObstacleOps.Enqueue(new ObstacleOp(held, held.Id));
                    held.Id = 0;
                    volume.ObstacleOps.Enqueue(new ObstacleOp(held, 0));
                }

                held.Shape = wanted;
            }
        }

        foreach (ulong id in new List<ulong>(volume.Obstacles.Keys))
        {
            if (seen.Contains(id))
            {
                continue;
            }

            ObstacleState gone = volume.Obstacles[id];
            gone.Gone = true;
            if (gone.Id != 0)
            {
                volume.ObstacleOps.Enqueue(new ObstacleOp(gone, gone.Id));
            }

            _ = volume.Obstacles.Remove(id);
        }
    }

    private static ObstacleShape ShapeOf(VolumeState volume, in NavObstacle obstacle, in Trs world)
    {
        Vector3 centre = Local(volume, world.Position);
        Vector3 along = Vector3.Transform(Vector3.UnitX, world.Rotation);
        float yaw = MathF.Atan2(-along.Z, along.X);
        if (obstacle.Shape == NavObstacleShape.Box)
        {
            Vector3 size = new(Side(obstacle.Size.X, NavObstacle.DefaultSize.X), Side(obstacle.Size.Y, NavObstacle.DefaultSize.Y), Side(obstacle.Size.Z, NavObstacle.DefaultSize.Z));
            return new ObstacleShape(NavObstacleShape.Box, centre, size / 2, 0, 0, yaw);
        }

        return new ObstacleShape(NavObstacleShape.Cylinder, centre, default, Side(obstacle.Radius, NavObstacle.DefaultRadius), Side(obstacle.Height, NavObstacle.DefaultHeight), 0);

        static float Side(float value, float fallback) => float.IsFinite(value) && value > 0 ? value : fallback;
    }

    private static bool Differs(in ObstacleShape a, in ObstacleShape b)
    {
        if (a.Kind != b.Kind || Vector3.DistanceSquared(a.Centre, b.Centre) > ObstacleMoveThreshold * ObstacleMoveThreshold)
        {
            return true;
        }

        if (a.Kind == NavObstacleShape.Cylinder)
        {
            return a.Radius != b.Radius || a.Height != b.Height;
        }

        float turn = MathF.Abs(a.Yaw - b.Yaw);
        turn = MathF.Min(turn, (2 * MathF.PI) - turn);
        return a.HalfExtents != b.HalfExtents || turn > ObstacleTurnThreshold;
    }

    // Gives the waiting changes to the tile cache and has it rebuild tiles, within the volume's budget for the frame.
    private int Apply(VolumeState volume, NavMeshInstance mesh)
    {
        int budget = TilesPerUpdate;
        int used = 0;
        while (volume.ObstacleOps.Count > 0)
        {
            ObstacleOp op = volume.ObstacleOps.Peek();
            if (op.RemoveId == 0 && op.Obstacle.Gone)
            {
                _ = volume.ObstacleOps.Dequeue();
                continue;
            }

            int status = Submit(mesh, op, volume.Settings.CellHeight * 2);
            if (status == (int)NvStatus.ErrFull)
            {
                // The tile cache holds 64 requests until an update takes them: let it, if there are tiles to spend, and ask again.
                if (budget == 0)
                {
                    break;
                }

                volume.ObstaclesDirty = !mesh.UpdateObstacles(1);
                budget--;
                used++;
                status = Submit(mesh, op, volume.Settings.CellHeight * 2);
                if (status == (int)NvStatus.ErrFull)
                {
                    if (volume.ObstaclesDirty)
                    {
                        break;
                    }

                    // Nothing waits and it is still full: the table of obstacles has no free place.
                    Log.Error("Navigation", $"the dynamic mesh of the volume {volume.Entity.Id} has {NavMeshInstance.MaxObstacles} obstacles: the others are ignored.");
                    op.Obstacle.Gone = true;
                    _ = volume.ObstacleOps.Dequeue();
                    continue;
                }
            }

            _ = volume.ObstacleOps.Dequeue();
            volume.ObstaclesDirty = true;
        }

        while (volume.ObstaclesDirty && budget > 0)
        {
            volume.ObstaclesDirty = !mesh.UpdateObstacles(1);
            budget--;
            used++;
        }

        // Ops still wait when the requests were full and the budget gone: the next frame goes on.
        return used;
    }

    // `down` is how far the hole reaches below the shape: an obstacle that stands on the ground has its base exactly at it, and the voxels of the ground just under that must be inside too.
    private static int Submit(NavMeshInstance mesh, in ObstacleOp op, float down)
    {
        if (op.RemoveId != 0)
        {
            int removed = mesh.RemoveObstacle(op.RemoveId);
            return removed == (int)NvStatus.ErrNotFound ? (int)NvStatus.Ok : removed;
        }

        ObstacleShape shape = op.Obstacle.Shape;
        int status = shape.Kind == NavObstacleShape.Box
            ? mesh.AddBox(shape.Centre - new Vector3(0, down / 2, 0), shape.HalfExtents + new Vector3(0, down / 2, 0), shape.Yaw, out uint id)
            : mesh.AddCylinder(shape.Centre - new Vector3(0, (shape.Height / 2) + down, 0), shape.Radius, shape.Height + down, out id);
        if (status >= 0)
        {
            op.Obstacle.Id = id;
        }
        else if (status != (int)NvStatus.ErrFull)
        {
            op.Obstacle.Gone = true;
            return (int)NvStatus.Ok;
        }

        return status;
    }
}
