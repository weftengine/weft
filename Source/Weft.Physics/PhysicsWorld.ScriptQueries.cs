using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Core.Numerics;
using Weft.Reflection;

namespace Weft.Physics;

// The queries as Luau calls them: shapes and options are tables, results are tables ({ entity, point, normal, distance, fraction, penetration }). The typed forms are in PhysicsWorld.Casts.cs.
public sealed unsafe partial class PhysicsWorld
{
    // What a shape description says: a shape made from its size, or an entity whose collider is the shape, and how it is turned if the description says.
    private readonly record struct ScriptShape(PhysicsShape? Shape, Entity Entity, Quaternion? Rotation);

    private static Value Field(ScriptTable? table, string name) => table?.GetValueAt([DataPathSegment.Field(name)]) ?? default;

    private static Entity EntityOf(Value value, string what) =>
        value.Kind is ValueKind.Int or ValueKind.Float or ValueKind.Entity ? new Entity(value.ToUInt64()) : throw new ValueException($"{what} must be an entity id");

    private static float Number(ScriptTable table, string name, string shape)
    {
        Value value = Field(table, name);
        if (value.Kind is not (ValueKind.Int or ValueKind.Float))
        {
            throw new ValueException($"a {shape} shape needs a number '{name}'");
        }

        return value.ToSingle();
    }

    private ScriptShape ParseShape(ScriptTable description)
    {
        ArgumentNullException.ThrowIfNull(description);
        Quaternion? rotation = Field(description, "rotation") is { IsNil: false } turn ? turn.Kind == ValueKind.Quaternion ? turn.ToQuaternion() : throw new ValueException("a shape's 'rotation' must be a Quat") : null;
        Value entity = Field(description, "entity");
        if (!entity.IsNil)
        {
            return new ScriptShape(null, EntityOf(entity, "a shape's 'entity'"), rotation);
        }

        Value kind = Field(description, "kind");
        if (kind.Kind != ValueKind.String)
        {
            throw new ValueException("a shape description needs a 'kind' (\"box\", \"sphere\", \"capsule\" or \"cylinder\") or an 'entity' whose collider is the shape");
        }

        switch (kind.ToStringValue())
        {
            case "box":
                Value size = Field(description, "size");
                if (size.Kind != ValueKind.Vector3)
                {
                    throw new ValueException("a box shape needs a vector 'size' (the full size along each axis)");
                }

                return new ScriptShape(BoxQueryShape(size.ToVector3() / 2), default, rotation);
            case "sphere":
                return new ScriptShape(SphereQueryShape(Number(description, "radius", "sphere")), default, rotation);
            case "capsule":
                return new ScriptShape(CapsuleQueryShape(Number(description, "radius", "capsule"), Number(description, "height", "capsule")), default, rotation);
            case "cylinder":
                return new ScriptShape(CylinderQueryShape(Number(description, "radius", "cylinder"), Number(description, "height", "cylinder")), default, rotation);
            default:
                throw new ValueException($"'{kind.ToStringValue()}' is not a shape kind; use \"box\", \"sphere\", \"capsule\" or \"cylinder\", or an 'entity'");
        }
    }

    private static QueryOptions ParseOptions(ScriptTable? table)
    {
        if (table is null)
        {
            return default;
        }

        uint mask = 0;
        Value maskValue = Field(table, "mask");
        if (!maskValue.IsNil)
        {
            mask = maskValue.Kind is ValueKind.Int or ValueKind.Float ? maskValue.ToUInt32() : throw new ValueException("the option 'mask' must be a number (a bit for each layer)");
        }

        int limit = 0;
        Value limitValue = Field(table, "limit");
        if (!limitValue.IsNil)
        {
            limit = limitValue.Kind is ValueKind.Int or ValueKind.Float ? limitValue.ToInt32() : throw new ValueException("the option 'limit' must be a number");
        }

        List<Entity>? ignore = null;
        DataPathSegment ignorePath = DataPathSegment.Field("ignore");
        switch (table.KindAt([ignorePath]))
        {
            case ScriptDataKind.Array:
                int count = table.LengthAt([ignorePath]);
                ignore = new List<Entity>(count);
                for (int i = 0; i < count; i++)
                {
                    ignore.Add(EntityOf(table.GetValueAt([ignorePath, DataPathSegment.Element(i)]), "the option 'ignore' holds entity ids; each one"));
                }

                break;
            case ScriptDataKind.Scalar:
                ignore = [EntityOf(table.GetValueAt([ignorePath]), "the option 'ignore'")];
                break;
            case ScriptDataKind.Missing:
                break;
            default:
                throw new ValueException("the option 'ignore' must be a list of entity ids");
        }

        return new QueryOptions(mask, ignore, Flag(table, "triggers"), Flag(table, "back_faces"), limit);
    }

    private static bool Flag(ScriptTable table, string name)
    {
        Value value = Field(table, name);
        return value.IsNil ? false : value.Kind == ValueKind.Bool ? value.ToBool() : throw new ValueException($"the option '{name}' must be true or false");
    }

    private static ScriptRecord HitTable(in PhysicsHit hit) => new ScriptRecord()
        .With("entity", Value.Entity(hit.Entity))
        .With("point", Value.Vector((Vector3)hit.Point))
        .With("normal", Value.Vector(hit.Normal))
        .With("distance", Value.Float(hit.Distance))
        .With("fraction", Value.Float(hit.Fraction))
        .With("penetration", Value.Float(hit.Penetration))
        .With("part", hit.Part is null ? default : Value.String(hit.Part));

    private static ScriptTable[] HitTables(List<PhysicsHit> hits)
    {
        var tables = new ScriptTable[hits.Count];
        for (int i = 0; i < tables.Length; i++)
        {
            tables[i] = HitTable(hits[i]);
        }

        return tables;
    }

    /// <summary>
    /// Every surface a ray crosses, nearest first, as a list of tables <c>{ entity, point, normal, distance, fraction }</c>: a laser that goes through panes of glass and stops at the wall. <c>options</c> is
    /// <c>{ mask = layers, ignore = { entities }, triggers = true to hit sensors, back_faces = true to hit the back of mesh triangles, limit = the most hits }</c>, every field optional.
    /// </summary>
    [Method(Name = "raycast_all")]
    public ScriptTable[] ScriptRaycastAll(Double3 origin, Vector3 direction, float distance, ScriptTable? options = null)
    {
        var hits = new List<PhysicsHit>();
        _ = RaycastAll(origin, direction, distance, hits, ParseOptions(options));
        return HitTables(hits);
    }

    /// <summary>
    /// Sweeps a shape along a direction and returns the first thing it touches as a table <c>{ entity, point, normal, distance, fraction, penetration }</c>, or nil. The shape is a table: <c>{ kind = "box", size = Vector3 }</c>
    /// (the full size), <c>{ kind = "sphere", radius = r }</c>, <c>{ kind = "capsule", radius = r, height = h }</c> or <c>{ kind = "cylinder", radius = r, height = h }</c> (standing along Y, <c>height</c> from end to end), or <c>{ entity = e }</c>
    /// for the shape of an entity's body (which the query passes through), placed at <c>origin</c> with the entity's current turn. Any of them may have a <c>rotation = Quat</c>. For the <c>options</c> see <c>raycast_all</c>.
    /// </summary>
    [Method(Name = "cast")]
    public ScriptTable? ScriptCast(ScriptTable shape, Double3 origin, Vector3 direction, float distance, ScriptTable? options = null)
    {
        ThrowIfDisposed();
        ScriptShape spec = ParseShape(shape);
        QueryOptions query = ParseOptions(options);
        PhysicsHit hit;
        bool found = spec.Shape is { } made
            ? CastShape(made, origin, spec.Rotation ?? Quaternion.Identity, direction, distance, out hit, query)
            : CastCollider(spec.Entity, origin, spec.Rotation ?? Require(spec.Entity).CurrentRotation, direction, distance, out hit, query);
        return found ? HitTable(hit) : null;
    }

    /// <summary>Sweeps a shape along a direction and returns every body it touches on its way, nearest first, one table each: see <c>cast</c> for the shape and <c>raycast_all</c> for the options.</summary>
    [Method(Name = "cast_all")]
    public ScriptTable[] ScriptCastAll(ScriptTable shape, Double3 origin, Vector3 direction, float distance, ScriptTable? options = null)
    {
        ThrowIfDisposed();
        ScriptShape spec = ParseShape(shape);
        QueryOptions query = ParseOptions(options);
        var hits = new List<PhysicsHit>();
        _ = spec.Shape is { } made
            ? CastShapeAll(made, origin, spec.Rotation ?? Quaternion.Identity, direction, distance, hits, query)
            : CastColliderAll(spec.Entity, origin, spec.Rotation ?? Require(spec.Entity).CurrentRotation, direction, distance, hits, query);
        return HitTables(hits);
    }

    /// <summary>
    /// The bodies that a shape overlaps where it is placed, deepest first, one table each with the deepest contact: <c>{ entity, point, normal, penetration }</c>. The shape is a table as for <c>cast</c>;
    /// <c>rotation</c> turns it (the shape's own <c>rotation</c> field when nil, then no turn; for <c>{ entity = e }</c> the entity's current turn). For the <c>options</c> see <c>raycast_all</c>.
    /// </summary>
    [Method(Name = "overlap")]
    public ScriptTable[] ScriptOverlap(ScriptTable shape, Double3 position, Quaternion? rotation = null, ScriptTable? options = null)
    {
        ThrowIfDisposed();
        ScriptShape spec = ParseShape(shape);
        QueryOptions query = ParseOptions(options);
        var hits = new List<PhysicsHit>();
        _ = spec.Shape is { } made
            ? OverlapShape(made, position, rotation ?? spec.Rotation ?? Quaternion.Identity, hits, query)
            : OverlapCollider(spec.Entity, position, rotation ?? spec.Rotation ?? Require(spec.Entity).CurrentRotation, hits, query);
        return HitTables(hits);
    }

    /// <summary>
    /// The point of the surface of an entity's body that is nearest to a point, as a table <c>{ point, normal, distance, inside }</c>, or nil when the body is farther than <c>max_distance</c> (100 m by default).
    /// A point inside a solid body gives <c>inside = true</c> and a distance of 0.
    /// </summary>
    [Method(Name = "closest_point")]
    public ScriptTable? ScriptClosestPoint(Entity entity, Double3 point, float maxDistance = 100)
    {
        if (!ClosestPoint(entity, point, maxDistance, out PhysicsClosestPoint result))
        {
            return null;
        }

        return new ScriptRecord()
            .With("point", Value.Vector((Vector3)result.Point))
            .With("normal", Value.Vector(result.Normal))
            .With("distance", Value.Float(result.Distance))
            .With("inside", Value.Bool(result.Inside));
    }

    /// <summary>
    /// The entities of the bodies whose shape contains a point, each once. Sensors count with <c>options = { triggers = true }</c> (which zone is the player in); a triangle mesh contains nothing. See <c>raycast_all</c> for the
    /// other options.
    /// </summary>
    [Method(Name = "entities_at")]
    public Entity[] ScriptEntitiesAt(Double3 point, ScriptTable? options = null) => EntitiesAt(point, ParseOptions(options));
}
