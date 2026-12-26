using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Weft.Core.Numerics;
using Weft.Native.Jolt;
using Weft.Reflection;
using JoltApi = Weft.Native.Jolt.Jolt;

namespace Weft.Physics;

// The full form of the queries: every hit along a ray, any shape swept or placed in the world, the contact data, the closest point of a body, the bodies at a point. The Luau forms are in
// PhysicsWorld.ScriptQueries.cs, what they draw for the debug view in PhysicsWorld.DebugQueries.cs.
public sealed unsafe partial class PhysicsWorld
{
    private const int IgnoreStack = 32;
    private const int FirstBatch = 64;
    private const int MaxQueryShapes = 64;

    private enum QueryKind
    {
        Ray,
        Cast,
        CastAll,
        Overlap,
    }

    // What one native query is asked: the native call is chosen by the kind. `Position` is the ray's origin or the shape's position.
    private readonly struct NativeQuery(QueryKind kind, AjRVec3 position, AjVec3 direction, AjShape* shape, AjQuat rotation, AjQueryFilter filter)
    {
        public readonly QueryKind Kind = kind;
        public readonly AjRVec3 Position = position;
        public readonly AjVec3 Direction = direction;
        public readonly AjShape* Shape = shape;
        public readonly AjQuat Rotation = rotation;
        public readonly AjQueryFilter Filter = filter;
    }

    private readonly record struct QueryShapeKey(byte Kind, float A, float B, float C);

    // One buffer of native hits for all the queries of the world, on the pinned heap so that its address is stable; it only grows.
    private AjQueryHit[]? _hitBuffer;

    // The ignored bodies of a query that has more than fit the stack, the same way. In a field, not only behind the filter's pointer: pinned memory with no reference to it is collected all the same.
    private uint[]? _ignoreBuffer;

    // The shapes that queries made from a size ("a box of this size") are cached by it, so that asking the same thing every frame makes no shape every frame.
    private readonly Dictionary<QueryShapeKey, PhysicsShape> _queryShapes = [];

    private AjQueryHit* HitBuffer(int capacity)
    {
        if (_hitBuffer is null || _hitBuffer.Length < capacity)
        {
            _hitBuffer = GC.AllocateUninitializedArray<AjQueryHit>(Math.Max(capacity, FirstBatch), pinned: true);
        }

        return (AjQueryHit*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(_hitBuffer));
    }

    // The native filter of the options (and one more body to pass through, or NoBody). Up to IgnoreStack ignored bodies go in `stack`, more in _ignoreBuffer.
    private AjQueryFilter MakeFilter(in QueryOptions options, uint extraIgnore, uint* stack)
    {
        IReadOnlyList<Entity>? ignore = options.Ignore;
        int count = 0;
        uint* ids = stack;
        int wanted = (ignore?.Count ?? 0) + 1;
        if (wanted > IgnoreStack)
        {
            if (_ignoreBuffer is null || _ignoreBuffer.Length < wanted)
            {
                _ignoreBuffer = GC.AllocateUninitializedArray<uint>(wanted, pinned: true);
            }

            ids = (uint*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(_ignoreBuffer));
        }

        if (extraIgnore != NoBody)
        {
            ids[count++] = extraIgnore;
        }

        if (ignore is not null)
        {
            for (int i = 0; i < ignore.Count; i++)
            {
                uint body = IgnoredBody(ignore[i]);
                if (body != NoBody)
                {
                    ids[count++] = body;
                }
            }
        }

        return new AjQueryFilter
        {
            Mask = options.Mask == 0 ? PhysicsLayers.All : options.Mask & PhysicsLayers.All,
            Flags = (options.Triggers ? (uint)JoltApi.QueryTriggers : 0) | (options.BackFaces ? (uint)JoltApi.QueryBackFaces : 0),
            Ignore = count == 0 ? null : ids,
            IgnoreCount = (uint)count,
        };
    }

    private uint RunQuery(in NativeQuery query, AjQueryHit* hits, uint capacity)
    {
        AjQueryFilter filter = query.Filter;
        switch (query.Kind)
        {
            case QueryKind.Ray:
                return JoltApi.RaycastAll(_native, query.Position, query.Direction, &filter, hits, capacity);
            case QueryKind.Cast:
                return JoltApi.CastShape(_native, query.Shape, query.Position, query.Rotation, query.Direction, &filter, hits) ? 1u : 0u;
            case QueryKind.CastAll:
                return JoltApi.CastShapeAll(_native, query.Shape, query.Position, query.Rotation, query.Direction, &filter, hits, capacity);
            default:
                return JoltApi.OverlapShape(_native, query.Shape, query.Position, query.Rotation, &filter, hits, capacity);
        }
    }

    private static PhysicsHit ToHit(in AjQueryHit hit, BodyRecord record, float scale) =>
        new(record.Entity, Convert.FromJolt(hit.Point), Convert.FromJolt(hit.Normal), hit.Fraction * scale, hit.Fraction, hit.Penetration, hit.SubShape, record.PartName);

    // Runs the query into `into` (which it clears), asking for at most `limit` hits or, with no limit, for room for all of them. Returns how many there are in all.
    private int Collect(in NativeQuery query, float scale, int limit, List<PhysicsHit> into)
    {
        into.Clear();
        int capacity = limit > 0 ? limit : FirstBatch;
        AjQueryHit* buffer = HitBuffer(capacity);
        uint total = RunQuery(in query, buffer, (uint)capacity);
        if (limit <= 0 && total > capacity)
        {
            capacity = (int)total;
            buffer = HitBuffer(capacity);
            total = RunQuery(in query, buffer, (uint)capacity);
        }

        int written = (int)Math.Min(total, (uint)capacity);
        for (int i = 0; i < written; i++)
        {
            if (RecordOfBody(buffer[i].Body) is { } record)
            {
                into.Add(ToHit(in buffer[i], record, scale));
            }
        }

        return (int)total;
    }

    // The nearest hit of a cast, if there is one that belongs to an entity.
    private bool CollectOne(in NativeQuery query, float scale, out PhysicsHit hit)
    {
        AjQueryHit* buffer = HitBuffer(1);
        if (RunQuery(in query, buffer, 1) != 0 && RecordOfBody(buffer[0].Body) is { } record)
        {
            hit = ToHit(in buffer[0], record, scale);
            return true;
        }

        hit = default;
        return false;
    }

    // A direction and a range that make a query: the direction as a vector of the range's length, or false for no query (no range, no direction).
    private static bool TryReach(Vector3 direction, float maxDistance, out Vector3 reach)
    {
        float length = direction.Length();
        if (!(maxDistance > 0) || !(length > 1e-9f) || !float.IsFinite(length) || !float.IsFinite(maxDistance))
        {
            reach = default;
            return false;
        }

        reach = direction / length * maxDistance;
        return true;
    }

    private static Quaternion Unit(Quaternion rotation)
    {
        float length = rotation.Length();
        return length > 1e-6f && float.IsFinite(length) ? (MathF.Abs(length - 1) < 1e-4f ? rotation : Quaternion.Normalize(rotation)) : Quaternion.Identity;
    }

    // ---- Rays -------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Casts a ray and collects every surface it crosses, nearest first: a laser through panes of glass, a shot that goes through a wall. A body is hit once for each surface of it the ray crosses (a mesh the ray goes
    /// in and out of twice gives four hits); a convex shape is hit once on its way in, or at distance 0 when the ray starts inside it.
    /// </summary>
    /// <param name="origin">Where the ray starts.</param>
    /// <param name="direction">Which way it goes (need not be a unit vector).</param>
    /// <param name="maxDistance">How far it goes, in meters.</param>
    /// <param name="hits">Receives the hits, nearest first; its contents are replaced.</param>
    /// <param name="options">The layers, ignored entities, triggers, back faces and the most hits (the nearest are kept).</param>
    /// <returns>How many surfaces the ray crosses in all, also when <paramref name="options"/> limited the list.</returns>
    public int RaycastAll(Double3 origin, Vector3 direction, float maxDistance, List<PhysicsHit> hits, QueryOptions options = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(hits);
        hits.Clear();
        if (!TryReach(direction, maxDistance, out Vector3 reach))
        {
            return 0;
        }

        uint* ids = stackalloc uint[IgnoreStack];
        var query = new NativeQuery(QueryKind.Ray, Convert.ToJolt(origin), Convert.ToJolt(reach), null, default, MakeFilter(in options, NoBody, ids));
        int total = Collect(in query, maxDistance, options.Limit, hits);
        if (DebugQueries)
        {
            DebugRay(origin, reach, hits);
        }

        return total;
    }

    /// <summary>The same as <see cref="RaycastAll(Double3, Vector3, float, List{PhysicsHit}, QueryOptions)"/>, into a new array.</summary>
    public PhysicsHit[] RaycastAll(Double3 origin, Vector3 direction, float maxDistance, QueryOptions options = default)
    {
        var hits = new List<PhysicsHit>();
        _ = RaycastAll(origin, direction, maxDistance, hits, options);
        return [.. hits];
    }

    // ---- Shape casts ------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Sweeps a shape along a direction and returns the first body it touches. The shape is in its own space, placed at <paramref name="position"/> turned by <paramref name="rotation"/>; it starts there and moves
    /// <paramref name="maxDistance"/> along <paramref name="direction"/>. A shape that already overlaps something is hit at distance 0 with the depth in <see cref="PhysicsHit.Penetration"/>.
    /// </summary>
    /// <param name="shape">The shape (a <see cref="PhysicsShape"/> as made for a body, not scaled).</param>
    /// <param name="position">Where the shape's origin starts.</param>
    /// <param name="rotation">How it is turned.</param>
    /// <param name="direction">Which way it moves (need not be a unit vector).</param>
    /// <param name="maxDistance">How far, in meters.</param>
    /// <param name="hit">The first hit: <see cref="PhysicsHit.Point"/> is where the shape touched, <see cref="PhysicsHit.Distance"/> how far its origin got.</param>
    /// <param name="options">The layers, ignored entities, triggers and back faces.</param>
    /// <returns>Whether the shape touched anything.</returns>
    public bool CastShape(PhysicsShape shape, Double3 position, Quaternion rotation, Vector3 direction, float maxDistance, out PhysicsHit hit, QueryOptions options = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(shape);
        return CastCore(shape.Native, position, rotation, direction, maxDistance, NoBody, out hit, options);
    }

    /// <summary>Sweeps a box of these half extents (centered on <paramref name="position"/>, turned by <paramref name="rotation"/>) along a direction: see <see cref="CastShape"/>.</summary>
    public bool CastBox(Double3 position, Quaternion rotation, Vector3 halfExtents, Vector3 direction, float maxDistance, out PhysicsHit hit, QueryOptions options = default) =>
        CastShape(BoxQueryShape(halfExtents), position, rotation, direction, maxDistance, out hit, options);

    /// <summary>
    /// Sweeps a capsule standing along Y (a cylinder with a half sphere on each end, <paramref name="height"/> from end to end like <see cref="Collider.Height"/>) along a direction: see <see cref="CastShape"/>. A ground check is
    /// this, a little way down from the feet.
    /// </summary>
    public bool CastCapsule(Double3 position, Quaternion rotation, float radius, float height, Vector3 direction, float maxDistance, out PhysicsHit hit, QueryOptions options = default) =>
        CastShape(CapsuleQueryShape(radius, height), position, rotation, direction, maxDistance, out hit, options);

    /// <summary>Sweeps a cylinder standing along Y (<paramref name="height"/> from end to end) along a direction: see <see cref="CastShape"/>.</summary>
    public bool CastCylinder(Double3 position, Quaternion rotation, float radius, float height, Vector3 direction, float maxDistance, out PhysicsHit hit, QueryOptions options = default) =>
        CastShape(CylinderQueryShape(radius, height), position, rotation, direction, maxDistance, out hit, options);

    /// <summary>
    /// Sweeps the shape of <paramref name="entity"/>'s own body (all its colliders, at the entity's scale) from its current pose along a direction: "can I move here". The entity's own body is passed through.
    /// </summary>
    /// <param name="entity">An entity that has a body.</param>
    /// <param name="direction">Which way it moves (need not be a unit vector).</param>
    /// <param name="maxDistance">How far, in meters.</param>
    /// <param name="hit">The first thing in the way.</param>
    /// <param name="options">The layers, ignored entities, triggers and back faces.</param>
    /// <returns>Whether the shape touched anything.</returns>
    public bool CastCollider(Entity entity, Vector3 direction, float maxDistance, out PhysicsHit hit, QueryOptions options = default)
    {
        ThrowIfDisposed();
        BodyRecord record = Require(entity);
        return CastCollider(entity, record.CurrentPosition, record.CurrentRotation, direction, maxDistance, out hit, options);
    }

    /// <summary>The same, from another pose: where the entity would stand and how it would be turned.</summary>
    public bool CastCollider(Entity entity, Double3 position, Quaternion rotation, Vector3 direction, float maxDistance, out PhysicsHit hit, QueryOptions options = default)
    {
        ThrowIfDisposed();
        BodyRecord record = Require(entity);
        return CastCore(JoltApi.BodyGetShape(_native, record.BodyId), position, rotation, direction, maxDistance, record.BodyId, out hit, options);
    }

    /// <summary>
    /// Sweeps a shape along a direction and collects every body it touches on the way, the nearest first, one hit for each body (where that body was first touched). <see cref="CastShape"/> has what the arguments mean.
    /// </summary>
    /// <param name="shape">The shape.</param>
    /// <param name="position">Where the shape's origin starts.</param>
    /// <param name="rotation">How it is turned.</param>
    /// <param name="direction">Which way it moves.</param>
    /// <param name="maxDistance">How far, in meters.</param>
    /// <param name="hits">Receives the hits; its contents are replaced.</param>
    /// <param name="options">The layers, ignored entities, triggers, back faces and the most hits (the nearest are kept).</param>
    /// <returns>How many bodies it touches in all, also when <paramref name="options"/> limited the list.</returns>
    public int CastShapeAll(PhysicsShape shape, Double3 position, Quaternion rotation, Vector3 direction, float maxDistance, List<PhysicsHit> hits, QueryOptions options = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(shape);
        return CastAllCore(shape.Native, position, rotation, direction, maxDistance, NoBody, hits, options);
    }

    /// <summary>The same as <see cref="CastShapeAll(PhysicsShape, Double3, Quaternion, Vector3, float, List{PhysicsHit}, QueryOptions)"/>, into a new array.</summary>
    public PhysicsHit[] CastShapeAll(PhysicsShape shape, Double3 position, Quaternion rotation, Vector3 direction, float maxDistance, QueryOptions options = default)
    {
        var hits = new List<PhysicsHit>();
        _ = CastShapeAll(shape, position, rotation, direction, maxDistance, hits, options);
        return [.. hits];
    }

    /// <summary>Every body a box touches on its way: see <see cref="CastShapeAll(PhysicsShape, Double3, Quaternion, Vector3, float, List{PhysicsHit}, QueryOptions)"/>.</summary>
    public int CastBoxAll(Double3 position, Quaternion rotation, Vector3 halfExtents, Vector3 direction, float maxDistance, List<PhysicsHit> hits, QueryOptions options = default) =>
        CastShapeAll(BoxQueryShape(halfExtents), position, rotation, direction, maxDistance, hits, options);

    /// <summary>Every body a capsule touches on its way: see <see cref="CastShapeAll(PhysicsShape, Double3, Quaternion, Vector3, float, List{PhysicsHit}, QueryOptions)"/>.</summary>
    public int CastCapsuleAll(Double3 position, Quaternion rotation, float radius, float height, Vector3 direction, float maxDistance, List<PhysicsHit> hits, QueryOptions options = default) =>
        CastShapeAll(CapsuleQueryShape(radius, height), position, rotation, direction, maxDistance, hits, options);

    /// <summary>Every body a cylinder touches on its way: see <see cref="CastShapeAll(PhysicsShape, Double3, Quaternion, Vector3, float, List{PhysicsHit}, QueryOptions)"/>.</summary>
    public int CastCylinderAll(Double3 position, Quaternion rotation, float radius, float height, Vector3 direction, float maxDistance, List<PhysicsHit> hits, QueryOptions options = default) =>
        CastShapeAll(CylinderQueryShape(radius, height), position, rotation, direction, maxDistance, hits, options);

    /// <summary>Every body the shape of <paramref name="entity"/>'s body touches on its way, from its current pose: see <see cref="CastCollider(Entity, Vector3, float, out PhysicsHit, QueryOptions)"/>.</summary>
    public int CastColliderAll(Entity entity, Vector3 direction, float maxDistance, List<PhysicsHit> hits, QueryOptions options = default)
    {
        ThrowIfDisposed();
        BodyRecord record = Require(entity);
        return CastColliderAll(entity, record.CurrentPosition, record.CurrentRotation, direction, maxDistance, hits, options);
    }

    /// <summary>The same, from another pose.</summary>
    public int CastColliderAll(Entity entity, Double3 position, Quaternion rotation, Vector3 direction, float maxDistance, List<PhysicsHit> hits, QueryOptions options = default)
    {
        ThrowIfDisposed();
        BodyRecord record = Require(entity);
        return CastAllCore(JoltApi.BodyGetShape(_native, record.BodyId), position, rotation, direction, maxDistance, record.BodyId, hits, options);
    }

    private bool CastCore(AjShape* shape, Double3 position, Quaternion rotation, Vector3 direction, float maxDistance, uint ignoreBody, out PhysicsHit hit, in QueryOptions options)
    {
        if (!TryReach(direction, maxDistance, out Vector3 reach))
        {
            hit = default;
            return false;
        }

        rotation = Unit(rotation);
        uint* ids = stackalloc uint[IgnoreStack];
        var query = new NativeQuery(QueryKind.Cast, Convert.ToJolt(position), Convert.ToJolt(reach), shape, Convert.ToJolt(rotation), MakeFilter(in options, ignoreBody, ids));
        bool found = CollectOne(in query, maxDistance, out hit);
        if (DebugQueries)
        {
            DebugCast(shape, position, rotation, reach, found ? hit : null);
        }

        return found;
    }

    private int CastAllCore(AjShape* shape, Double3 position, Quaternion rotation, Vector3 direction, float maxDistance, uint ignoreBody, List<PhysicsHit> hits, in QueryOptions options)
    {
        ArgumentNullException.ThrowIfNull(hits);
        hits.Clear();
        if (!TryReach(direction, maxDistance, out Vector3 reach))
        {
            return 0;
        }

        rotation = Unit(rotation);
        uint* ids = stackalloc uint[IgnoreStack];
        var query = new NativeQuery(QueryKind.CastAll, Convert.ToJolt(position), Convert.ToJolt(reach), shape, Convert.ToJolt(rotation), MakeFilter(in options, ignoreBody, ids));
        int total = Collect(in query, maxDistance, options.Limit, hits);
        if (DebugQueries)
        {
            DebugCast(shape, position, rotation, reach, hits.Count > 0 ? hits[0] : null, hits);
        }

        return total;
    }

    // ---- Overlaps ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Collects the bodies that a shape overlaps where it is placed, one hit for each body with the deepest contact (point, normal and <see cref="PhysicsHit.Penetration"/>), the deepest body first. Shapes that only touch
    /// do not overlap. The shape is in its own space, placed at <paramref name="position"/> turned by <paramref name="rotation"/>.
    /// </summary>
    /// <param name="shape">The shape.</param>
    /// <param name="position">Where its origin is.</param>
    /// <param name="rotation">How it is turned.</param>
    /// <param name="hits">Receives the hits; its contents are replaced.</param>
    /// <param name="options">The layers, ignored entities, triggers, back faces and the most hits (the deepest are kept).</param>
    /// <returns>How many bodies overlap it in all, also when <paramref name="options"/> limited the list.</returns>
    public int OverlapShape(PhysicsShape shape, Double3 position, Quaternion rotation, List<PhysicsHit> hits, QueryOptions options = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(shape);
        return OverlapCore(shape.Native, position, rotation, NoBody, hits, options);
    }

    /// <summary>The same as <see cref="OverlapShape(PhysicsShape, Double3, Quaternion, List{PhysicsHit}, QueryOptions)"/>, into a new array.</summary>
    public PhysicsHit[] OverlapShape(PhysicsShape shape, Double3 position, Quaternion rotation, QueryOptions options = default)
    {
        var hits = new List<PhysicsHit>();
        _ = OverlapShape(shape, position, rotation, hits, options);
        return [.. hits];
    }

    /// <summary>The bodies that a capsule standing along Y (<paramref name="height"/> from end to end) overlaps: see <see cref="OverlapShape(PhysicsShape, Double3, Quaternion, List{PhysicsHit}, QueryOptions)"/>.</summary>
    public int OverlapCapsule(Double3 position, Quaternion rotation, float radius, float height, List<PhysicsHit> hits, QueryOptions options = default) =>
        OverlapShape(CapsuleQueryShape(radius, height), position, rotation, hits, options);

    /// <summary>The bodies that a cylinder standing along Y (<paramref name="height"/> from end to end) overlaps: see <see cref="OverlapShape(PhysicsShape, Double3, Quaternion, List{PhysicsHit}, QueryOptions)"/>.</summary>
    public int OverlapCylinder(Double3 position, Quaternion rotation, float radius, float height, List<PhysicsHit> hits, QueryOptions options = default) =>
        OverlapShape(CylinderQueryShape(radius, height), position, rotation, hits, options);

    /// <summary>
    /// The bodies that the shape of <paramref name="entity"/>'s own body overlaps at its current pose, other than itself: what is in the way where it stands.
    /// </summary>
    /// <param name="entity">An entity that has a body.</param>
    /// <param name="hits">Receives the hits; its contents are replaced.</param>
    /// <param name="options">The layers, ignored entities, triggers, back faces and the most hits.</param>
    /// <returns>How many bodies overlap it in all.</returns>
    public int OverlapCollider(Entity entity, List<PhysicsHit> hits, QueryOptions options = default)
    {
        ThrowIfDisposed();
        BodyRecord record = Require(entity);
        return OverlapCollider(entity, record.CurrentPosition, record.CurrentRotation, hits, options);
    }

    /// <summary>The same, with the entity's shape placed at another pose.</summary>
    public int OverlapCollider(Entity entity, Double3 position, Quaternion rotation, List<PhysicsHit> hits, QueryOptions options = default)
    {
        ThrowIfDisposed();
        BodyRecord record = Require(entity);
        return OverlapCore(JoltApi.BodyGetShape(_native, record.BodyId), position, rotation, record.BodyId, hits, options);
    }

    private int OverlapCore(AjShape* shape, Double3 position, Quaternion rotation, uint ignoreBody, List<PhysicsHit> hits, in QueryOptions options)
    {
        ArgumentNullException.ThrowIfNull(hits);
        rotation = Unit(rotation);
        uint* ids = stackalloc uint[IgnoreStack];
        var query = new NativeQuery(QueryKind.Overlap, Convert.ToJolt(position), default, shape, Convert.ToJolt(rotation), MakeFilter(in options, ignoreBody, ids));
        int total = Collect(in query, 0, options.Limit, hits);
        if (DebugQueries)
        {
            DebugOverlap(shape, position, rotation, hits);
        }

        return total;
    }

    // ---- Closest point and points -----------------------------------------------------------------------------------------------

    /// <summary>The point of the surface of <paramref name="entity"/>'s body that is nearest to <paramref name="point"/>.</summary>
    /// <param name="entity">An entity that has a body.</param>
    /// <param name="point">A point in world space.</param>
    /// <param name="maxDistance">How far to look, in meters: a body farther away than this has no closest point.</param>
    /// <param name="result">The point on the body, the surface's normal there, the distance and whether <paramref name="point"/> is inside.</param>
    /// <returns>Whether the body is within <paramref name="maxDistance"/> of the point (a point inside the body is).</returns>
    public bool ClosestPoint(Entity entity, Double3 point, float maxDistance, out PhysicsClosestPoint result)
    {
        ThrowIfDisposed();
        BodyRecord record = Require(entity);
        AjClosestPoint native = default;
        bool found = maxDistance >= 0 && JoltApi.ClosestPoint(_native, record.BodyId, Convert.ToJolt(point), maxDistance, &native);
        result = found ? new PhysicsClosestPoint(Convert.FromJolt(native.Point), Convert.FromJolt(native.Normal), native.Distance, native.Inside) : default;
        if (DebugQueries)
        {
            DebugClosestPoint(point, found ? result.Point : null);
        }

        return found;
    }

    /// <summary>The same with a range of 100 meters.</summary>
    public bool ClosestPoint(Entity entity, Double3 point, out PhysicsClosestPoint result) => ClosestPoint(entity, point, 100, out result);

    /// <summary>
    /// Collects the entities of the bodies whose shape contains a point, each once. A triangle mesh contains nothing (it has no inside); only <paramref name="options"/>'s layers, ignored entities and triggers count.
    /// </summary>
    /// <param name="point">A point in world space.</param>
    /// <param name="entities">Receives the entities; its contents are replaced.</param>
    /// <param name="options">The layers, ignored entities and triggers (sensors: a zone the point is in), and the most entities.</param>
    /// <returns>How many bodies contain the point in all.</returns>
    public int EntitiesAt(Double3 point, List<Entity> entities, QueryOptions options = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(entities);
        entities.Clear();
        uint* ignoreIds = stackalloc uint[IgnoreStack];
        AjQueryFilter filter = MakeFilter(in options, NoBody, ignoreIds);
        int capacity = options.Limit > 0 ? options.Limit : FirstBatch;
        uint* ids = stackalloc uint[FirstBatch];
        uint[]? heap = null;
        uint* buffer = ids;
        if (capacity > FirstBatch)
        {
            heap = GC.AllocateUninitializedArray<uint>(capacity, pinned: true);
            buffer = (uint*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(heap));
        }

        uint total = JoltApi.CollidePoint(_native, Convert.ToJolt(point), &filter, buffer, (uint)capacity);
        if (options.Limit <= 0 && total > capacity)
        {
            capacity = (int)total;
            heap = GC.AllocateUninitializedArray<uint>(capacity, pinned: true);
            buffer = (uint*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(heap));
            total = JoltApi.CollidePoint(_native, Convert.ToJolt(point), &filter, buffer, (uint)capacity);
        }

        int written = (int)Math.Min(total, (uint)capacity);
        for (int i = 0; i < written; i++)
        {
            if (RecordOfBody(buffer[i]) is { } record)
            {
                entities.Add(record.Entity);
            }
        }

        GC.KeepAlive(heap);
        if (DebugQueries)
        {
            DebugPoint(point, entities.Count);
        }

        return (int)total;
    }

    /// <summary>The same as <see cref="EntitiesAt(Double3, List{Entity}, QueryOptions)"/>, into a new array.</summary>
    public Entity[] EntitiesAt(Double3 point, QueryOptions options = default)
    {
        var entities = new List<Entity>();
        _ = EntitiesAt(point, entities, options);
        return [.. entities];
    }

    // ---- Shapes made for queries ------------------------------------------------------------------------------------------------

    private PhysicsShape BoxQueryShape(Vector3 halfExtents) =>
        QueryShape(new QueryShapeKey(0, halfExtents.X, halfExtents.Y, halfExtents.Z), static key => PhysicsShape.Box(new Vector3(key.A, key.B, key.C), 0));

    private PhysicsShape SphereQueryShape(float radius) =>
        QueryShape(new QueryShapeKey(1, radius, 0, 0), static key => PhysicsShape.Sphere(key.A));

    private PhysicsShape CapsuleQueryShape(float radius, float height) =>
        QueryShape(new QueryShapeKey(2, radius, height, 0), static key => PhysicsShape.Capsule(Math.Max((key.B - (2 * key.A)) / 2, ColliderGeometry.MinimumSize / 5), key.A));

    private PhysicsShape CylinderQueryShape(float radius, float height) =>
        QueryShape(new QueryShapeKey(3, radius, height, 0), static key => PhysicsShape.Cylinder(key.B / 2, key.A));

    private PhysicsShape QueryShape(QueryShapeKey key, Func<QueryShapeKey, PhysicsShape> make)
    {
        if (_queryShapes.TryGetValue(key, out PhysicsShape? shape))
        {
            return shape;
        }

        if (_queryShapes.Count >= MaxQueryShapes)
        {
            ClearQueryShapes();
        }

        shape = make(key); // a size that is not a size throws, naming what is wrong
        _queryShapes[key] = shape;
        return shape;
    }

    private void ClearQueryShapes()
    {
        foreach (PhysicsShape shape in _queryShapes.Values)
        {
            shape.Destroy();
        }

        _queryShapes.Clear();
    }
}
