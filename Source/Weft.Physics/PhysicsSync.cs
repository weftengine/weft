using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Core.Logging;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Reflection;

namespace Weft.Physics;

/// <summary>
/// Makes the bodies of the <see cref="Rigidbody"/> and <see cref="Collider"/> components, and takes them away again. The components' observers only note which entities changed; <see cref="Apply"/> (called by
/// <see cref="PhysicsWorld.Update"/> before the world steps, so a scene that was just loaded, and anything a script set, is seen as a whole) rebuilds the body of each group that changed. A group is a
/// <see cref="Rigidbody"/> with the colliders on its entity and on its children that have no rigidbody of their own (one body, the colliders merged into one shape), or a collider alone (a static body).
/// </summary>
/// <remarks>
/// Once a body exists, the world does the rest: a dynamic body writes its entity's transform, a kinematic one follows it. A body that a script made for the same entity is never touched.
/// Changing a component, adding or removing one on the entity or on a collider of the body, or destroying an entity, rebuilds or removes the body of its group at the next update (its velocity is kept);
/// moving an entity to another parent does not (set the component again).
/// </remarks>
internal sealed class PhysicsSync
{
    private const float MinimumSize = 0.005f;

    private readonly PhysicsWorld _physics;
    private readonly World _ecs;
    private readonly List<Entity> _observers = [];
    private readonly HashSet<ulong> _dirty = [];
    private readonly Dictionary<ulong, Group> _groups = [];
    private readonly Dictionary<ulong, ulong> _groupOf = [];
    private readonly HashSet<ulong> _started = [];
    private readonly HashSet<ulong> _moved = [];
    private readonly HashSet<ulong> _owned = [];
    private readonly Action<Entity, Entity, Entity> _onParentChanged;

    /// <summary>What was built for one group: the entities that got a body, and the colliders in them.</summary>
    private sealed class Group
    {
        public readonly List<Entity> Bodies = [];
        public readonly List<Entity> Members = [];
    }

    public PhysicsSync(PhysicsWorld physics, World ecs)
    {
        _physics = physics;
        _ecs = ecs;
        foreach (ObserverEvent trigger in new[] { ObserverEvent.OnAdd, ObserverEvent.OnSet, ObserverEvent.OnRemove })
        {
            _observers.Add(ecs.AddObserver<Collider>($"PhysicsCollider{trigger}", trigger, (Entity entity, ref Collider _) => _dirty.Add(entity.Id)));
            _observers.Add(ecs.AddObserver<Rigidbody>($"PhysicsRigidbody{trigger}", trigger, (Entity entity, ref Rigidbody _) => _dirty.Add(entity.Id)));
        }

        _onParentChanged = (entity, _, _) => _ = _moved.Add(entity.Id);
        ecs.ParentChanged += _onParentChanged;

        // What a world already had when its physics was made.
        using Query<Collider> colliders = ecs.Query<Collider>();
        colliders.Each((Entity entity, ref Collider _) => _dirty.Add(entity.Id));
        using Query<Rigidbody> bodies = ecs.Query<Rigidbody>();
        bodies.Each((Entity entity, ref Rigidbody _) => _dirty.Add(entity.Id));
    }

    /// <summary>The ids of what the host knows (models, materials), or null: a world without them still has the shapes that need none.</summary>
    public IPhysicsAssets? Assets { get; set; }

    /// <summary>How many bodies this system made.</summary>
    public int BodyCount
    {
        get
        {
            int count = 0;
            foreach (Group group in _groups.Values)
            {
                count += group.Bodies.Count;
            }

            return count;
        }
    }

    /// <summary>
    /// A body went (its <c>Body</c> component was removed, or its entity destroyed). When it was one this system made nothing is to be done; when a script's went, the entity's components are looked at again,
    /// since they were being skipped for it.
    /// </summary>
    public void BodyRemoved(Entity entity)
    {
        if (!_owned.Remove(entity.Id))
        {
            _ = _dirty.Add(entity.Id);
        }
    }

    public void Destroy()
    {
        _ecs.ParentChanged -= _onParentChanged;
        foreach (Entity observer in _observers)
        {
            if (_ecs.IsAlive(observer))
            {
                _ecs.Destroy(observer);
            }
        }

        _observers.Clear();
    }

    /// <summary>Makes, rebuilds and removes the bodies of what changed since the last call.</summary>
    public void Apply()
    {
        if (_dirty.Count == 0 && _moved.Count == 0)
        {
            return;
        }

        ulong[] changed = [.. _dirty, .. _moved];
        ulong[] moved = [.. _moved];
        _dirty.Clear();
        _moved.Clear();
        var groups = new HashSet<ulong>();
        foreach (ulong id in changed)
        {
            var entity = new Entity(id);
            if (_groupOf.TryGetValue(id, out ulong before))
            {
                groups.Add(before);
            }

            if (_groups.ContainsKey(id))
            {
                groups.Add(id);
            }

            if (!_ecs.IsAlive(entity))
            {
                continue;
            }

            Entity now = GroupOf(entity);
            if (!now.IsNull)
            {
                groups.Add(now.Id);
            }

            if (_ecs.Has<Rigidbody>(entity) || _groups.ContainsKey(id) || Array.IndexOf(moved, id) >= 0)
            {
                RegroupBelow(entity, groups); // a rigidbody that came or went moves the colliders below it from one body to another
            }
        }

        var velocities = new Dictionary<ulong, (Vector3 Linear, Vector3 Angular)>();
        foreach (ulong group in groups)
        {
            TearDown(group, velocities);
        }

        foreach (ulong group in groups)
        {
            (Vector3, Vector3)? carried = velocities.TryGetValue(group, out (Vector3, Vector3) found) ? found : null;
            Build(new Entity(group), carried);
        }
    }

    // The entity whose body the entity's collider belongs to: the nearest rigidbody from the entity up, else the entity itself when it is a collider.
    private Entity GroupOf(Entity entity)
    {
        for (Entity up = entity; !up.IsNull; up = _ecs.GetParent(up))
        {
            if (_ecs.Has<Rigidbody>(up))
            {
                return up;
            }
        }

        return _ecs.Has<Collider>(entity) ? entity : default;
    }

    private void RegroupBelow(Entity entity, HashSet<ulong> groups)
    {
        foreach (Entity child in _ecs.Children(entity))
        {
            if (_groupOf.TryGetValue(child.Id, out ulong before))
            {
                groups.Add(before);
            }

            if (_ecs.Has<Collider>(child) && GroupOf(child) is { IsNull: false } now)
            {
                groups.Add(now.Id);
            }

            RegroupBelow(child, groups);
        }
    }

    private void TearDown(ulong id, Dictionary<ulong, (Vector3, Vector3)> velocities)
    {
        if (!_groups.Remove(id, out Group? group))
        {
            return;
        }

        foreach (Entity member in group.Members)
        {
            _ = _groupOf.Remove(member.Id);
        }

        foreach (Entity body in group.Bodies)
        {
            if (!_ecs.IsAlive(body) || !_physics.HasBody(body))
            {
                continue;
            }

            if (body.Id == id && _physics.RecordOf(body) is { Motion: MotionKind.Dynamic })
            {
                velocities[id] = (_physics.GetLinearVelocity(body), _physics.GetAngularVelocity(body));
            }

            _physics.RemoveBody(body);
        }

        if (!_ecs.IsAlive(new Entity(id)))
        {
            _ = _started.Remove(id);
        }
    }

    // Adds the colliders of the body at `node`: its own, and those of the children that have no rigidbody of their own.
    private void Collect(Entity node, List<Entity> into)
    {
        if (_ecs.Has<Collider>(node))
        {
            into.Add(node);
        }

        foreach (Entity child in _ecs.Children(node))
        {
            if (!_ecs.Has<Rigidbody>(child))
            {
                Collect(child, into);
            }
        }
    }

    private string Describe(Entity entity) => _ecs.GetName(entity) is { Length: > 0 } name ? $"'{name}' ({entity.Id})" : $"entity {entity.Id}";

    private void Build(Entity entity, (Vector3 Linear, Vector3 Angular)? carried)
    {
        if (!_ecs.IsAlive(entity))
        {
            return;
        }

        bool hasRigidbody = _ecs.Has<Rigidbody>(entity);
        if (!hasRigidbody && !_ecs.Has<Collider>(entity))
        {
            _ = _started.Remove(entity.Id);
            return;
        }

        if (_physics.HasBody(entity))
        {
            Log.Warn("Physics", $"{Describe(entity)} has a body made by a script, so its Rigidbody and Collider components are not used; remove the script's body to use them");
            return;
        }

        Rigidbody rigidbody = hasRigidbody ? _ecs.Get<Rigidbody>(entity) : default;
        var members = new List<Entity>();
        if (hasRigidbody)
        {
            Collect(entity, members);
        }
        else
        {
            members.Add(entity);
        }

        if (members.Count == 0)
        {
            Log.Warn("Physics", $"{Describe(entity)} has a Rigidbody but no Collider on it or on a child without a Rigidbody: it has no body");
            return;
        }

        // A trigger does not block, so it cannot share a body with a solid collider: where there are both, the triggers below the body become sensors of their own that follow it.
        var solid = new List<Entity>();
        var triggers = new List<Entity>();
        foreach (Entity member in members)
        {
            (_ecs.Get<Collider>(member).IsTrigger ? triggers : solid).Add(member);
        }

        bool sensor = solid.Count == 0;
        var separate = new List<Entity>();
        List<Entity> main = sensor ? triggers : solid;
        if (!sensor)
        {
            foreach (Entity trigger in triggers)
            {
                if (trigger == entity)
                {
                    Log.Warn("Physics", $"{Describe(entity)} has a trigger Collider and solid colliders on its children: a body cannot be both, so the trigger collider on the entity itself blocks");
                    main.Add(trigger);
                }
                else
                {
                    separate.Add(trigger);
                }
            }
        }

        MotionKind motion = !hasRigidbody ? MotionKind.Static : rigidbody.Motion switch
        {
            RigidbodyMotion.Kinematic => MotionKind.Kinematic,
            RigidbodyMotion.Static => MotionKind.Static,
            _ => MotionKind.Dynamic,
        };

        var group = new Group();
        var temporaries = new List<PhysicsShape>();
        try
        {
            if (!_ecs.Has<Transform>(entity))
            {
                _ecs.Set(entity, Transform.Identity);
            }

            if (MakeBodyShape(entity, main, motion == MotionKind.Dynamic, temporaries, out PhysicsShape? shape, out List<Entity>? used) && shape is not null)
            {
                BodyDesc desc = MakeDesc(rigidbody, hasRigidbody, motion, used!, shape, _ecs.ComputeWorldTransform(entity).Scale);
                if (motion == MotionKind.Dynamic)
                {
                    desc.LinearVelocity = carried?.Linear ?? rigidbody.InitialLinearVelocity;
                    desc.AngularVelocity = carried?.Angular ?? rigidbody.InitialAngularVelocity;
                }

                desc.StartAsleep = rigidbody.StartAsleep && !_started.Contains(entity.Id);
                desc.IsSensor = sensor;
                if (TryAddBody(entity, desc))
                {
                    group.Bodies.Add(entity);
                    group.Members.AddRange(used!);
                }
            }

            foreach (Entity trigger in separate)
            {
                if (_physics.HasBody(trigger))
                {
                    Log.Warn("Physics", $"{Describe(trigger)} has a body made by a script, so its trigger Collider is not used");
                    continue;
                }

                if (!_ecs.Has<Transform>(trigger))
                {
                    _ecs.Set(trigger, Transform.Identity);
                }

                if (MakeBodyShape(trigger, [trigger], false, temporaries, out PhysicsShape? triggerShape, out List<Entity>? _) && triggerShape is not null)
                {
                    BodyDesc desc = MakeDesc(default, false, MotionKind.Kinematic, [trigger], triggerShape, Vector3.One);
                    desc.IsSensor = true;
                    if (TryAddBody(trigger, desc))
                    {
                        group.Bodies.Add(trigger);
                        group.Members.Add(trigger);
                    }
                }
            }
        }
        finally
        {
            foreach (PhysicsShape temporary in temporaries)
            {
                temporary.Destroy(); // the bodies hold their own references
            }
        }

        if (group.Bodies.Count == 0)
        {
            return;
        }

        _groups[entity.Id] = group;
        foreach (Entity member in group.Members)
        {
            _groupOf[member.Id] = entity.Id;
        }

        _ = _started.Add(entity.Id);
    }

    private bool TryAddBody(Entity entity, BodyDesc desc)
    {
        try
        {
            _physics.AddBodyCore(entity, desc, authored: true);
            _ = _owned.Add(entity.Id);
            return true;
        }
        catch (Exception exception) when (exception is ValueException or PhysicsException)
        {
            Log.Warn("Physics", $"{Describe(entity)}: no body: {exception.Message}");
            return false;
        }
    }

    // The description of a body from its rigidbody (none: a static body), its colliders' layers and surface, and its shape (in the world's scale already).
    private BodyDesc MakeDesc(Rigidbody rigidbody, bool hasRigidbody, MotionKind motion, List<Entity> colliders, PhysicsShape shape, Vector3 scale)
    {
        uint layers = 0;
        uint mask = 0;
        PhysicsMaterial? material = null;
        foreach (Entity collider in colliders)
        {
            Collider value = _ecs.Get<Collider>(collider);
            int layer = Math.Min((int)value.Layer, PhysicsLayers.Count - 1);
            layers |= 1u << layer;
            mask |= value.Mask == 0 ? PhysicsLayers.All : value.Mask & PhysicsLayers.All;
            if (material is null && value.Material != 0)
            {
                material = Assets?.Material(value.Material);
            }
        }

        var desc = new BodyDesc
        {
            Shape = shape,
            Motion = motion,
            Material = material,
            Layers = layers,
            Mask = mask == 0 ? PhysicsLayers.All : mask,
        };
        if (hasRigidbody)
        {
            desc.Mass = Math.Max(rigidbody.Mass, 0);
            desc.LinearDamping = Math.Max(rigidbody.LinearDamping, 0);
            desc.AngularDamping = Math.Max(rigidbody.AngularDamping, 0);
            desc.GravityFactor = rigidbody.NoGravity ? 0 : rigidbody.GravityScale == 0 ? 1 : rigidbody.GravityScale;
            desc.AllowSleeping = !rigidbody.NeverSleep;
            desc.Bullet = rigidbody.Bullet;
            desc.LockPosition = rigidbody.LockPosition;
            desc.LockRotation = rigidbody.LockRotation;
            if (rigidbody.CenterOfMassOffset != Vector3.Zero)
            {
                desc.CenterOfMass = shape.CenterOfMass + (rigidbody.CenterOfMassOffset * scale); // the offset is in the body's own space, which the entity's scale stretches like the shapes
            }
        }

        return desc;
    }

    // ---- Shapes -----------------------------------------------------------------------------------------------------------------

    // The shape of a body: its colliders' shapes, each at its place relative to the body entity. `used` is the colliders that made it into the shape.
    private bool MakeBodyShape(Entity body, List<Entity> colliders, bool dynamic, List<PhysicsShape> temporaries, out PhysicsShape? shape, out List<Entity>? used)
    {
        shape = null;
        used = null;
        Trs bodyPose = _ecs.ComputeWorldTransform(body);
        Quaternion inverse = Quaternion.Inverse(bodyPose.Rotation);
        var shapes = new List<PhysicsShape>();
        var positions = new List<Vector3>();
        var rotations = new List<Quaternion>();
        var made = new List<Entity>();
        foreach (Entity collider in colliders)
        {
            PhysicsShape? one = MakeColliderShape(collider, dynamic, temporaries);
            if (one is null)
            {
                continue;
            }

            Vector3 position = Vector3.Zero;
            Quaternion rotation = Quaternion.Identity;
            if (collider != body)
            {
                Trs pose = _ecs.ComputeWorldTransform(collider);
                position = Vector3.Transform((Vector3)(pose.Position - bodyPose.Position), inverse);
                rotation = Quaternion.Concatenate(pose.Rotation, inverse);
            }

            shapes.Add(one);
            positions.Add(position);
            rotations.Add(rotation);
            made.Add(collider);
        }

        if (shapes.Count == 0)
        {
            Log.Warn("Physics", $"{Describe(body)}: none of its colliders has a shape, so it has no body");
            return false;
        }

        try
        {
            if (shapes.Count == 1)
            {
                shape = positions[0] == Vector3.Zero && rotations[0] == Quaternion.Identity ? shapes[0] : PhysicsShape.Offset(shapes[0], positions[0], rotations[0]);
            }
            else
            {
                shape = PhysicsShape.Compound([.. shapes], [.. positions], [.. rotations]);
            }
        }
        catch (Exception exception) when (exception is ValueException or PhysicsException)
        {
            Log.Warn("Physics", $"{Describe(body)}: its colliders make no shape: {exception.Message}");
            return false;
        }

        if (shape != shapes[0])
        {
            temporaries.Add(shape);
        }

        used = made;
        return true;
    }

    // One collider's shape in the world's scale, in the space of its entity (the shape's own offset and turn applied). Null, with a warning, when it cannot be made.
    private PhysicsShape? MakeColliderShape(Entity entity, bool dynamic, List<PhysicsShape> temporaries)
    {
        Collider collider = _ecs.Get<Collider>(entity);
        uint model = collider.Model != 0 ? collider.Model : Assets?.ModelOf(entity) ?? 0;
        bool hasBounds = false;
        Vector3 boundsMin = default;
        Vector3 boundsMax = default;
        if (model != 0 && Assets is not null)
        {
            hasBounds = Assets.TryGetBounds(model, out boundsMin, out boundsMax);
        }

        Vector3 boundsCenter = hasBounds ? (boundsMin + boundsMax) / 2 : Vector3.Zero;
        Vector3 boundsSize = hasBounds ? boundsMax - boundsMin : Vector3.Zero;
        Vector3 center = collider.Center;
        PhysicsShape? shape;
        try
        {
            switch (collider.Shape)
            {
                case ColliderShape.Box:
                {
                    float x = Axis(collider.Size.X, boundsSize.X, 1, hasBounds, ref center.X, boundsCenter.X);
                    float y = Axis(collider.Size.Y, boundsSize.Y, 1, hasBounds, ref center.Y, boundsCenter.Y);
                    float z = Axis(collider.Size.Z, boundsSize.Z, 1, hasBounds, ref center.Z, boundsCenter.Z);
                    shape = Track(PhysicsShape.Box(new Vector3(x, y, z) / 2), temporaries);
                    break;
                }

                case ColliderShape.Sphere:
                {
                    float radius = collider.Radius;
                    if (radius <= 0)
                    {
                        radius = hasBounds ? Math.Max(boundsSize.X, Math.Max(boundsSize.Y, boundsSize.Z)) / 2 : 0.5f;
                        center += boundsCenter;
                    }

                    shape = Track(PhysicsShape.Sphere(Math.Max(radius, MinimumSize)), temporaries);
                    break;
                }

                case ColliderShape.Capsule:
                case ColliderShape.Cylinder:
                {
                    bool capsule = collider.Shape == ColliderShape.Capsule;
                    float radius = collider.Radius;
                    if (radius <= 0)
                    {
                        radius = hasBounds ? Math.Max(boundsSize.X, boundsSize.Z) / 2 : 0.5f;
                        center.X += boundsCenter.X;
                        center.Z += boundsCenter.Z;
                    }

                    float height = collider.Height;
                    if (height <= 0)
                    {
                        height = hasBounds ? boundsSize.Y : capsule ? 2 : 1;
                        center.Y += boundsCenter.Y;
                    }

                    radius = Math.Max(radius, MinimumSize);
                    shape = Track(
                        capsule ? PhysicsShape.Capsule(Math.Max((height - (2 * radius)) / 2, MinimumSize / 5), radius) : PhysicsShape.Cylinder(Math.Max(height, MinimumSize) / 2, radius),
                        temporaries);
                    break;
                }

                default:
                {
                    if (model == 0 || Assets is null)
                    {
                        Log.Warn("Physics", $"{Describe(entity)}: a Collider of shape model needs a model (its Model, or a ModelRenderer on the entity)");
                        return null;
                    }

                    shape = Assets.ModelShape(model); // the host's, shared: not ours to destroy
                    if (dynamic && shape.Kind == "mesh")
                    {
                        Log.Warn("Physics", $"{Describe(entity)}: the model's collision shape is a triangle mesh, which only a static or kinematic Rigidbody (or none) can have; import it as 'decomposed' or 'convex_hull' to use it on a dynamic one");
                        return null;
                    }

                    break;
                }
            }

            Quaternion turn = collider.Rotation == Vector3.Zero ? Quaternion.Identity : EulerDegrees(collider.Rotation);
            if (center != Vector3.Zero || turn != Quaternion.Identity)
            {
                shape = Track(PhysicsShape.Offset(shape, center, turn), temporaries);
            }

            Vector3 scale = _ecs.ComputeWorldTransform(entity).Scale;
            if (scale != Vector3.One)
            {
                if (Math.Abs(scale.X) < 1e-4f || Math.Abs(scale.Y) < 1e-4f || Math.Abs(scale.Z) < 1e-4f)
                {
                    Log.Warn("Physics", $"{Describe(entity)}: its scale ({scale.X}, {scale.Y}, {scale.Z}) has a side of 0, so its Collider has no shape");
                    return null;
                }

                if (!shape.IsValidScale(scale))
                {
                    float even = (Math.Abs(scale.X) + Math.Abs(scale.Y) + Math.Abs(scale.Z)) / 3;
                    Log.Warn("Physics", $"{Describe(entity)}: the scale ({scale.X}, {scale.Y}, {scale.Z}) cannot stretch a {collider.Shape.ToString().ToLowerInvariant()} collider that way: it is scaled evenly by {even} instead");
                    scale = new Vector3(even);
                }

                shape = Track(PhysicsShape.Scaled(shape, scale), temporaries);
            }

            return shape;
        }
        catch (Exception exception) when (exception is ValueException or PhysicsException)
        {
            Log.Warn("Physics", $"{Describe(entity)}: its Collider has no shape: {exception.Message}");
            return null;
        }
    }

    // One side of a box: what the component says, else the model's bounds (the box is then centered on them), else 1.
    private static float Axis(float size, float bounds, float fallback, bool hasBounds, ref float center, float boundsCenter)
    {
        if (size != 0)
        {
            return Math.Max(Math.Abs(size), MinimumSize);
        }

        if (!hasBounds)
        {
            return fallback;
        }

        center += boundsCenter;
        return Math.Max(bounds, MinimumSize);
    }

    private static PhysicsShape Track(PhysicsShape shape, List<PhysicsShape> temporaries)
    {
        temporaries.Add(shape);
        return shape;
    }

    private static Quaternion EulerDegrees(Vector3 degrees)
    {
        const float ToRadians = MathF.PI / 180;
        return Quaternion.CreateFromYawPitchRoll(degrees.Y * ToRadians, degrees.X * ToRadians, degrees.Z * ToRadians);
    }
}
