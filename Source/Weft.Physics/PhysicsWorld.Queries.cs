using System;
using System.Numerics;
using Weft.Core.Numerics;
using Weft.Native.Jolt;
using Weft.Reflection;
using JoltApi = Weft.Native.Jolt.Jolt;

namespace Weft.Physics;

public sealed unsafe partial class PhysicsWorld
{
    private static uint NoBody => unchecked((uint)JoltApi.InvalidBody);

    private uint IgnoredBody(Entity ignore) => ignore.Id == 0 ? NoBody : RecordOf(ignore)?.BodyId ?? NoBody;

    /// <summary>
    /// Casts a ray and returns the nearest hit: whether there was one, the entity, the hit point, the surface normal and the distance. <paramref name="mask"/> picks the collision layers
    /// that count; <paramref name="ignore"/> is an entity (the shooter's own body) the ray passes through. Sensors are never hit.
    /// </summary>
    [Method]
    public (bool Hit, Entity Entity, Double3 Point, Vector3 Normal, float Distance) Raycast(Double3 origin, Vector3 direction, float maxDistance, uint mask = PhysicsLayers.All, Entity ignore = default)
    {
        ThrowIfDisposed();
        float length = direction.Length();
        if (!(maxDistance > 0) || length < 1e-9f)
        {
            return default;
        }

        Vector3 unit = direction / length;
        AjRayHit hit;
        if (!JoltApi.Raycast(_native, Convert.ToJolt(origin), Convert.ToJolt(unit * maxDistance), mask, IgnoredBody(ignore), &hit) || RecordOfBody(hit.Body) is not { } record)
        {
            return default;
        }

        float distance = maxDistance * hit.Fraction;
        return (true, record.Entity, origin + (Double3)(unit * distance), Convert.FromJolt(hit.Normal), distance);
    }

    /// <summary>Sweeps a sphere along <paramref name="direction"/> and returns the first body it touches: whether there was one, the entity, the point of contact, the normal and how far the sphere got.</summary>
    [Method]
    public (bool Hit, Entity Entity, Double3 Point, Vector3 Normal, float Distance) CastSphere(Double3 origin, Vector3 direction, float radius, float maxDistance, uint mask = PhysicsLayers.All, Entity ignore = default)
    {
        ThrowIfDisposed();
        float length = direction.Length();
        if (!(radius > 0) || !(maxDistance > 0) || length < 1e-9f)
        {
            return default;
        }

        AjCastHit hit;
        if (!JoltApi.CastSphere(_native, Convert.ToJolt(origin), Convert.ToJolt(direction / length * maxDistance), Convert.Finite(radius), mask, IgnoredBody(ignore), &hit) || RecordOfBody(hit.Body) is not { } record)
        {
            return default;
        }

        return (true, record.Entity, Convert.FromJolt(hit.Point), Convert.FromJolt(hit.Normal), maxDistance * hit.Fraction);
    }

    /// <summary>The entities of the bodies that touch this sphere (sensors excluded), each once.</summary>
    [Method]
    public Entity[] OverlapSphere(Double3 center, float radius, uint mask = PhysicsLayers.All, Entity ignore = default)
    {
        ThrowIfDisposed();
        if (!(radius > 0))
        {
            return [];
        }

        return Overlapping((ids, capacity) => JoltApi.OverlapSphere(_native, Convert.ToJolt(center), Convert.Finite(radius), mask, IgnoredBody(ignore), ids, capacity));
    }

    /// <summary>The entities of the bodies that touch this box (centered on <paramref name="center"/>, turned by <paramref name="rotation"/>), each once.</summary>
    [Method]
    public Entity[] OverlapBox(Double3 center, Quaternion rotation, Vector3 halfExtents, uint mask = PhysicsLayers.All, Entity ignore = default)
    {
        ThrowIfDisposed();
        if (!(halfExtents.X > 0 && halfExtents.Y > 0 && halfExtents.Z > 0))
        {
            return [];
        }

        return Overlapping((ids, capacity) => JoltApi.OverlapBox(_native, Convert.ToJolt(center), Convert.ToJolt(rotation), Convert.ToJolt(halfExtents), mask, IgnoredBody(ignore), ids, capacity));
    }

    /// <summary>How the body of <paramref name="entity"/> moves: what a tool that reads the world's collision (a navigation bake) needs to leave moving bodies out. False when the entity has no body.</summary>
    public bool TryGetMotion(Entity entity, out MotionKind motion)
    {
        ThrowIfDisposed();
        if (RecordOf(entity) is { } record)
        {
            motion = record.Motion;
            return true;
        }

        motion = MotionKind.Static;
        return false;
    }

    /// <summary>
    /// Appends the triangles of the shape of <paramref name="entity"/>'s body to <paramref name="triangles"/>, three points each, in world space with the body's pose and the shape's scale applied (compound, scaled and mesh
    /// shapes included, through Jolt's own triangle iteration), as positions relative to <paramref name="origin"/> (so that a body far from the world's origin keeps its precision in floats). Only the triangles whose bounds touch the
    /// box from <paramref name="boxMin"/> to <paramref name="boxMax"/> (relative to <paramref name="origin"/>, too) are written. Each is wound counter-clockwise seen from outside: the normal of (b - a) x (c - a) points out.
    /// </summary>
    /// <param name="entity">The entity of the body.</param>
    /// <param name="origin">The point the positions are relative to.</param>
    /// <param name="boxMin">The low corner of the box that the triangles must touch.</param>
    /// <param name="boxMax">The high corner of the box.</param>
    /// <param name="triangles">The list that the points are added to.</param>
    /// <returns>How many triangles were added; 0 for an entity that has no body.</returns>
    public int GetBodyTriangles(Entity entity, Double3 origin, Vector3 boxMin, Vector3 boxMax, System.Collections.Generic.List<Vector3> triangles)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(triangles);
        if (RecordOf(entity) is not { } record)
        {
            return 0;
        }

        AjRVec3 from = Convert.ToJolt(origin);
        AjVec3 min = Convert.ToJolt(boxMin);
        AjVec3 max = Convert.ToJolt(boxMax);
        uint count = JoltApi.BodyGetTriangles(_native, record.BodyId, from, min, max, null, 0);
        if (count == 0)
        {
            return 0;
        }

        var points = new AjVec3[checked((int)count * 3)];
        fixed (AjVec3* data = points)
        {
            count = Math.Min(count, JoltApi.BodyGetTriangles(_native, record.BodyId, from, min, max, data, count));
        }

        triangles.EnsureCapacity(triangles.Count + ((int)count * 3));
        for (int i = 0; i < count * 3; i++)
        {
            triangles.Add(Convert.FromJolt(points[i]));
        }

        return (int)count;
    }

    private unsafe delegate uint OverlapCall(uint* ids, uint capacity);

    // Asks with room for 64; if there were more, once more with room for all of them.
    private Entity[] Overlapping(OverlapCall call)
    {
        uint* ids = stackalloc uint[64];
        uint count = call(ids, 64);
        var bodies = new uint[count];
        if (count <= 64)
        {
            for (int i = 0; i < count; i++)
            {
                bodies[i] = ids[i];
            }
        }
        else
        {
            fixed (uint* all = bodies)
            {
                call(all, count);
            }
        }

        var result = new System.Collections.Generic.List<Entity>((int)count);
        foreach (uint id in bodies)
        {
            if (RecordOfBody(id) is { } record)
            {
                result.Add(record.Entity);
            }
        }

        return [.. result];
    }
}
