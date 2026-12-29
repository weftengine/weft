using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using Weft.Core.Diagnostics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Native.Jolt;
using Weft.Reflection;
using JoltApi = Weft.Native.Jolt.Jolt;

namespace Weft.Physics;

/// <summary>
/// The physics simulation of one ECS <see cref="World"/>: Jolt Physics with double-precision positions, stepped at a fixed rate. Entities get a <see cref="Body"/> with
/// <see cref="AddBody"/>; a dynamic body's entity follows the simulation (its <see cref="Transform"/> is written, local to its parent, so the world's transform system
/// then fills in the <see cref="WorldTransform"/>), and a kinematic body follows its entity.
/// </summary>
/// <remarks>
/// A frame calls <see cref="Update"/> once, <b>before</b> <c>World.Progress</c>, so that the transforms the physics wrote are the ones the frame's systems see and the transform system
/// composes. Everything runs on the thread that calls it (Jolt's workers run inside <see cref="Update"/> and never call managed code). A body's ancestors must not be dynamic bodies.
/// </remarks>
[WeftClass]
public sealed unsafe partial class PhysicsWorld : EngineObject, IDisposable
{
    private const int EventBatch = 256;

    private readonly World _ecs;
    private readonly PhysicsOptions _options;
    private readonly float _step;
    private readonly AjWorld* _native;
    private readonly Entity _removeObserver;
    private readonly PhysicsSync _sync;
    private readonly JointSync _joints;
    private readonly RagdollSync _ragdolls;
    private readonly ForceZones _forceZones;
    private readonly List<CharacterController> _characters = [];
    private readonly Dictionary<ulong, CharacterController> _characterOf = [];
    private readonly List<Vehicle> _vehicles = [];
    private readonly List<Hitch> _hitches = [];
    private readonly List<Hitch> _attached = [];
    private Vehicle[]? _steppedVehicles; // copies of the two lists for a step, whose callbacks may change them; null when the list changed since
    private Hitch[]? _steppedHitches;
    private readonly Dictionary<BodyRecord, MountedBody> _mounted = [];
    private readonly Dictionary<uint, BodyRecord> _byBodyId = [];
    private readonly Dictionary<ulong, BodyRecord> _byEntity = [];
    private readonly AjEvent[] _eventBuffer = new AjEvent[EventBatch];
    private readonly List<QueuedEvent> _stepEvents = [];
    private readonly List<QueuedEvent> _queue = [];
    private readonly Dictionary<(ulong, ulong, bool), Touching> _touching = [];
    private readonly Dictionary<(uint, uint), (ulong, ulong, bool)> _contacts = [];
    private HashSet<uint> _moving = [];             // the bodies that were awake after the last step
    private HashSet<uint> _movingBefore = [];
    private readonly HashSet<uint> _rested = [];    // the ones that fell asleep since the last write back
    private uint[] _activeIds = new uint[64];
    private double _accumulator;
    private bool _disposed;
    private long _steps;
    private uint _dropped;
    private bool _warnedDropped;

    /// <summary>Makes the physics world of <paramref name="ecs"/>. Dispose it before the ECS world.</summary>
    public PhysicsWorld(World ecs, PhysicsOptions? options = null)
    {
        _ecs = ecs;
        _options = options ?? new PhysicsOptions();
        _step = 1f / Math.Max(1, _options.StepRate);
        PhysicsLibrary.EnsureInitialized();

        var desc = new AjWorldDesc
        {
            MaxBodies = (uint)_options.MaxBodies,
            MaxBodyPairs = (uint)_options.MaxBodyPairs,
            MaxContactConstraints = (uint)_options.MaxContactConstraints,
            TempBufferBytes = (uint)_options.TempBufferBytes,
            Threads = _options.ResolvedThreads,
            EventCapacity = (uint)_options.EventCapacity,
            VelocitySteps = (uint)_options.VelocitySteps,
            PositionSteps = (uint)_options.PositionSteps,
            Gravity = Convert.ToJolt(_options.Gravity),
        };
        _native = JoltApi.WorldCreate(&desc);
        if (_native == null)
        {
            throw new PhysicsException("Jolt could not make the physics world.");
        }

        Interpolate = _options.Interpolate;

        _ecs.Component<Body>();
        _removeObserver = _ecs.AddObserver<Body>("PhysicsBodyRemoved", ObserverEvent.OnRemove, (Entity entity, ref Body _) => OnBodyRemoved(entity));
        _sync = new PhysicsSync(this, _ecs);
        _joints = new JointSync(this, _ecs);
        _ragdolls = new RagdollSync(this, _ecs);
        _forceZones = new ForceZones(this, _ecs);
    }

    /// <summary>Makes the physics of an ECS world from a script (a game's own is the global <c>physics</c>). Destroy it, or let the script drop it, before the ECS world goes.</summary>
    // A step first takes 480 bytes of the temp buffer for each of MaxContactConstraints, used or not: with the default of 20480 that is more than the buffer has, and every step would allocate.
    [Method]
    public static PhysicsWorld Create(World ecs) => new(ecs, new PhysicsOptions { ThreadCount = 1, TempBufferBytes = 8 * 1024 * 1024, MaxBodies = 2048, MaxContactConstraints = 10240 });

    /// <summary>The ECS world this one simulates.</summary>
    public World Ecs => _ecs;

    /// <summary>
    /// What <see cref="Collider"/> components that name a model or a physics material need to know about them (a game session sets it). Without one a collider is a box, sphere, capsule or cylinder, whose size
    /// is its own, and its material and model are not used.
    /// </summary>
    public IPhysicsAssets? Assets
    {
        get => _sync.Assets;
        set => _sync.Assets = value;
    }

    /// <summary>Seconds per step (<see cref="PhysicsOptions.StepRate"/>).</summary>
    [Property]
    public float StepSeconds => _step;

    /// <summary>The number of steps taken so far.</summary>
    [Property]
    public long Steps => _steps;

    /// <summary>How many of the bodies come from <see cref="Rigidbody"/> and <see cref="Collider"/> components rather than from a script (<see cref="AddBody"/>).</summary>
    [Property]
    public int AuthoredBodyCount => _sync.BodyCount;

    /// <summary>How many bodies the world has.</summary>
    [Property]
    public int BodyCount => _byEntity.Count;

    /// <summary>How many constraints Jolt holds: the joints that are made, drawbars and vehicles.</summary>
    [Property]
    public int ConstraintCount
    {
        get
        {
            ThrowIfDisposed();
            return (int)JoltApi.WorldGetConstraintCount(_native);
        }
    }

    /// <summary>How many of those are <see cref="Joint"/> components'.</summary>
    [Property]
    public int JointCount => _joints.Count;

    /// <summary>Bodies that woke or fell asleep and were not reported, because a step had too many events (see <see cref="PhysicsOptions.EventCapacity"/>). No start or end of a contact is ever lost.</summary>
    [Property]
    public long DroppedEvents => _dropped;

    /// <summary>While true <see cref="Update"/> does nothing: no time is added and no step runs, so a pause menu stops the world and the bodies stay where they are.</summary>
    [Property]
    public bool Paused { get; set; }

    /// <summary>Show bodies between their last two steps instead of at the last one: smooth at any frame rate, at the price of showing the past by up to a step.</summary>
    [Property]
    public bool Interpolate { get; set; }

    [Property]
    public Vector3 Gravity
    {
        get
        {
            ThrowIfDisposed();
            return Convert.FromJolt(JoltApi.WorldGetGravity(_native));
        }

        set
        {
            ThrowIfDisposed();
            JoltApi.WorldSetGravity(_native, Convert.ToJolt(value));
        }
    }

    // ---- Signals ----------------------------------------------------------------------------------------------------------------

    /// <summary>Emitted before each fixed step with its length. Vehicle controllers and anything else that must act once per step belongs here, not in a frame callback.</summary>
    [Signal]
    public Signal<float> Stepping { get; } = new();

    /// <summary>Two bodies started touching, at least one of them with <see cref="BodyDesc.Events"/>: the two entities, the contact point and the normal (pointing from the first to the second).</summary>
    [Signal]
    public Signal<Entity, Entity, Double3, Vector3> ContactBegan { get; } = new();

    /// <summary>
    /// The same as <see cref="ContactBegan"/> with more about the contact (<see cref="ContactInfo"/>: how fast the bodies came together, the surface of each). The behaviours' <c>on_collision_enter</c> is made from this one.
    /// It is emitted first, then <see cref="ContactBegan"/>.
    /// </summary>
    public Signal<Entity, Entity, ContactInfo> Collided { get; } = new();

    /// <summary>Two bodies that were touching (<see cref="ContactBegan"/>) stopped: the two entities. One of them may be gone: its body was removed or its entity destroyed, and this is then the last that is heard of the pair.</summary>
    [Signal]
    public Signal<Entity, Entity> ContactEnded { get; } = new();

    /// <summary>A body came into a sensor: the sensor's entity, then the other.</summary>
    [Signal]
    public Signal<Entity, Entity> SensorEntered { get; } = new();

    /// <summary>A body that was in a sensor (<see cref="SensorEntered"/>) left it, or was removed: the sensor's entity, then the other.</summary>
    [Signal]
    public Signal<Entity, Entity> SensorExited { get; } = new();

    /// <summary>A <see cref="Joint"/> broke (it held more than its <see cref="Joint.BreakForce"/> or <see cref="Joint.BreakTorque"/>): the entity of the component, once for each time it breaks.</summary>
    [Signal]
    public Signal<Entity> JointBroken { get; } = new();

    /// <summary>A body with <see cref="BodyDesc.Events"/> woke up or went to sleep.</summary>
    [Signal]
    public Signal<Entity> BodyWoke { get; } = new();

    [Signal]
    public Signal<Entity> BodySlept { get; } = new();

    // ---- Native access for the rest of the library --------------------------------------------------------------------------------

    internal AjWorld* Native => _native;

    internal PhysicsOptions Options => _options;

    internal ForceZones ForceZones => _forceZones;

    internal void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    internal BodyRecord? RecordOf(Entity entity) => _byEntity.GetValueOrDefault(entity.Id);

    internal BodyRecord? RecordOfBody(uint bodyId) => _byBodyId.GetValueOrDefault(bodyId);

    internal bool IsBodyAwakeAndDynamic(uint bodyId, [NotNullWhen(true)] out BodyRecord? body)
    {
        if (_byBodyId.TryGetValue(bodyId, out body) && !body.Sensor && body.Motion == MotionKind.Dynamic && JoltApi.BodyIsActive(_native, bodyId))
        {
            return true;
        }

        body = null;
        return false;
    }

    private BodyRecord Require(Entity entity) => RecordOf(entity) ?? throw new ValueException($"entity {entity.Id} has no physics body");

    // ---- Bodies -----------------------------------------------------------------------------------------------------------------

    /// <summary>Whether <paramref name="entity"/> has a body here.</summary>
    [Method]
    public bool HasBody(Entity entity) => _byEntity.ContainsKey(entity.Id);

    /// <summary>
    /// Gives <paramref name="entity"/> a body made as <paramref name="desc"/> describes, where its transform puts it now (its scale scales the shape). The entity gets a <see cref="Transform"/> if it has none.
    /// </summary>
    [Method]
    public void AddBody(Entity entity, BodyDesc desc) => AddBodyCore(entity, desc, authored: false);

    /// <summary>
    /// Gives <paramref name="entity"/> a body made as <paramref name="desc"/> describes at <paramref name="position"/> in the world, not turned and not scaled, whatever the entity's own transform is: what a body is that
    /// is placed by something other than the entity's rotation and scale (a terrain's ground, which is axis-aligned). It does not follow the entity afterwards, so a body that does not move (<see cref="MotionKind.Static"/>)
    /// is what it is for. C# only.
    /// </summary>
    /// <param name="entity">The entity that gets the body.</param>
    /// <param name="desc">The body.</param>
    /// <param name="position">Where the body's origin is, in the world.</param>
    public void AddBodyAt(Entity entity, BodyDesc desc, Double3 position) => AddBodyCore(entity, desc, authored: false, new Trs(position, Quaternion.Identity, Vector3.One));

    // authored: the body of a Rigidbody or Collider component (PhysicsSync): its shape is made in the world's scale already, so the entity's scale is not applied again, and a kinematic body (a trigger of a moving
    // body) may be under a dynamic one, which follows.
    internal void AddBodyCore(Entity entity, BodyDesc desc, bool authored, Trs? placed = null)
    {
        ThrowIfDisposed();
        if (!_ecs.IsAlive(entity))
        {
            throw new ValueException($"entity {entity.Id} does not exist");
        }

        if (_byEntity.ContainsKey(entity.Id))
        {
            throw new ValueException($"entity {entity.Id} has a physics body already");
        }

        PhysicsShape shape = desc.Shape ?? throw new ValueException("a body needs a shape");
        if (desc.Motion == MotionKind.Dynamic && shape.MustBeStatic)
        {
            throw new ValueException(shape.Kind is "mesh" or "height_field"
                ? $"a {shape.Kind} can only be the shape of a static or kinematic body"
                : $"a {shape.Kind} with a mesh or a height_field in it can only be the shape of a static or kinematic body");
        }

        if (!(desc.Mass >= 0) || !(desc.Density > 0) || !float.IsFinite(desc.Mass) || !float.IsFinite(desc.Density))
        {
            throw new ValueException("mass cannot be negative and density must be positive");
        }

        if (!_ecs.Has<Transform>(entity))
        {
            _ecs.Set(entity, Transform.Identity);
        }

        for (Entity ancestor = _ecs.GetParent(entity); ancestor.Id != 0 && !(authored && desc.Motion != MotionKind.Dynamic); ancestor = _ecs.GetParent(ancestor))
        {
            if (_byEntity.TryGetValue(ancestor.Id, out BodyRecord? parentBody) && parentBody.Motion == MotionKind.Dynamic)
            {
                throw new ValueException($"entity {entity.Id} is under the dynamic body {ancestor.Id}; a body's ancestors must not be dynamic bodies");
            }
        }

        Trs pose = placed ?? _ecs.ComputeWorldTransform(entity);
        AjShape* native = shape.Native;
        AjShape* scaledShape = null;
        AjShape* centered = null;
        try
        {
            if (!authored && pose.Scale != Vector3.One)
            {
                if (!shape.IsValidScale(pose.Scale))
                {
                    throw new ValueException($"the entity's scale ({pose.Scale.X}, {pose.Scale.Y}, {pose.Scale.Z}) cannot be applied to a {shape.Kind}");
                }

                scaledShape = JoltApi.ShapeScaled(native, Convert.ToJolt(pose.Scale));
                native = scaledShape;
            }

            if (desc.CenterOfMass is { } wanted)
            {
                Vector3 natural = Convert.FromJolt(JoltApi.ShapeCenterOfMass(native));
                centered = JoltApi.ShapeOffsetCenterOfMass(native, Convert.ToJolt(wanted - natural));
                native = centered;
            }

            var settings = new BodySettings
            {
                Motion = desc.Motion,
                Mass = desc.Mass,
                Friction = Convert.Finite(desc.Friction),
                Restitution = Convert.Finite(desc.Restitution),
                LinearDamping = Convert.Finite(desc.LinearDamping),
                AngularDamping = Convert.Finite(desc.AngularDamping),
                GravityFactor = Convert.Finite(desc.GravityFactor),
                Layers = desc.Layers,
                Mask = desc.Mask,
                Sensor = desc.IsSensor,
                Events = desc.Events,
                Authored = authored,
                AllowSleeping = desc.AllowSleeping,
                Bullet = desc.Bullet,
                LockedAxes = (uint)desc.LockPosition | ((uint)desc.LockRotation << 3),
                StartAsleep = desc.StartAsleep,
                Surface = desc.Material?.Surface ?? "",
            };
            if (settings.LockedAxes == 0x3F && settings.Motion == MotionKind.Dynamic)
            {
                settings.Motion = MotionKind.Kinematic; // a body with no degree of freedom is not a simulated one (Jolt refuses it)
                settings.LockedAxes = 0;
            }

            if (settings.Mass <= 0 && desc.Density != 1000)
            {
                settings.Mass = desc.Density * JoltApi.ShapeVolume(native); // the engine's default density is Jolt's; another one gives a mass
            }

            CreateBody(entity, settings, native, pose, desc.LinearVelocity, desc.AngularVelocity);
        }
        finally
        {
            JoltApi.ShapeRelease(centered); // the body holds its own reference
            JoltApi.ShapeRelease(scaledShape);
        }
    }

    // Makes the Jolt body, its record and the entity's Body component. `shape` is final (scaled, centered): the body takes its own reference.
    internal BodyRecord CreateBody(Entity entity, BodySettings settings, AjShape* shape, Trs pose, Vector3 linearVelocity, Vector3 angularVelocity)
    {
        AjRVec3 position = Convert.ToJolt(pose.Position, "the entity's position");
        AjQuat rotation = Convert.ToJolt(pose.Rotation, "the entity's rotation");
        AjVec3 linear = Convert.ToJolt(linearVelocity);
        AjVec3 angular = Convert.ToJolt(angularVelocity);

        var record = new BodyRecord
        {
            Entity = entity,
            Motion = settings.Motion,
            Sensor = settings.Sensor,
            Events = settings.Events,
            Authored = settings.Authored,
            Settings = settings,
            CurrentPosition = pose.Position,
            CurrentRotation = pose.Rotation,
            PreviousPosition = pose.Position,
            PreviousRotation = pose.Rotation,
        };

        var desc = new AjBodyDesc
        {
            Shape = shape,
            Position = position,
            Rotation = rotation,
            Motion = (AjMotionType)settings.Motion,
            Layers = settings.Layers,
            Mask = settings.Mask,
            Friction = settings.Friction,
            Restitution = settings.Restitution,
            LinearDamping = settings.LinearDamping,
            AngularDamping = settings.AngularDamping,
            GravityFactor = settings.GravityFactor,
            Mass = settings.Mass,
            Sensor = settings.Sensor,
            Events = settings.Events,
            AllowSleeping = settings.AllowSleeping,
            Bullet = settings.Bullet,
            LinearVelocity = linear,
            AngularVelocity = angular,
            LockedAxes = settings.LockedAxes,
            StartAsleep = settings.StartAsleep,
        };
        uint id = JoltApi.BodyCreate(_native, &desc);
        if (id == unchecked((uint)JoltApi.InvalidBody))
        {
            throw new PhysicsException("Jolt could not create the body (the world is full: PhysicsOptions.MaxBodies).");
        }

        record.BodyId = id;
        _byBodyId[record.BodyId] = record;
        _byEntity[entity.Id] = record;
        _ecs.Set(entity, new Body { Id = record.BodyId, Motion = (byte)settings.Motion });
        _forceZones.OnBodyCreated(record);
        return record;
    }

    /// <summary>
    /// Makes the bodies of the <see cref="Rigidbody"/> and <see cref="Collider"/> components that were added, changed or removed since the last time, now instead of at the next <see cref="Update"/>: a script that sets
    /// a collider and wants to push the body straight away calls it. Bodies of components are otherwise made, rebuilt and removed by <see cref="Update"/>.
    /// </summary>
    [Method]
    public void SyncComponents()
    {
        ThrowIfDisposed();
        _sync.Apply();
        _joints.Apply();
        _ragdolls.Apply();
        _forceZones.Apply();
    }

    /// <summary>Takes the body off <paramref name="entity"/> (the entity stays, where the body left it).</summary>
    [Method]
    public void RemoveBody(Entity entity)
    {
        ThrowIfDisposed();
        if (_ecs.IsAlive(entity) && _ecs.Has<Body>(entity))
        {
            _ecs.Remove<Body>(entity);
        }
    }

    // Runs when the Body component goes: removed, or its entity deleted.
    private void OnBodyRemoved(Entity entity)
    {
        if (_disposed || !_byEntity.TryGetValue(entity.Id, out BodyRecord? record))
        {
            return;
        }

        _sync.BodyRemoved(entity);
        EndContactsOf(record);

        // What holds the body (a hitch, a vehicle's constraint) goes before the body does, while the world still knows the body.
        foreach (Hitch hitch in _hitches.ToArray())
        {
            if (hitch.Involves(record))
            {
                hitch.Release(restoreBody: true);
            }
        }

        _joints.BodyGone(record); // the constraints that hold the body go before it does
        foreach (Vehicle vehicle in _vehicles.ToArray())
        {
            if (vehicle.UsesBody(record))
            {
                vehicle.Destroy();
            }
        }

        _byEntity.Remove(entity.Id);
        _byBodyId.Remove(record.BodyId);
        _moving.Remove(record.BodyId);
        _forceZones.OnBodyRemoved(record.BodyId);
        JoltApi.BodyDestroy(_native, record.BodyId);
    }

    // ---- Joints -----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// What the joint on <paramref name="entity"/> is doing: its angle or position, how fast that changes, and the force and torque it held with in the last step. False when the entity has no <see cref="Joint"/> or the
    /// joint has no constraint yet (a body is missing).
    /// </summary>
    public bool TryGetJointState(Entity entity, out JointState state)
    {
        ThrowIfDisposed();
        return _joints.TryGetState(entity, out state);
    }

    /// <summary>
    /// What the joint on <c>entity</c> is doing, as a table, or nil when it has no constraint (no <c>Joint</c>, or a body is missing): <c>kind</c>, <c>angle</c> in degrees (hinge, cone, swing-twist) or <c>position</c> in metres
    /// (slider, distance: the length), <c>velocity</c> (degrees or metres per second), <c>force</c> in newtons and <c>torque</c> in newton metres (what held the joint together during the last step), and <c>broken</c>.
    /// </summary>
    [Method]
    public ScriptTable? GetJointState(Entity entity)
    {
        if (!TryGetJointState(entity, out JointState state))
        {
            return null;
        }

        bool turns = state.Kind is JointKind.Hinge or JointKind.Cone or JointKind.SwingTwist;
        return new ScriptRecord()
            .With("kind", Value.String(state.Kind switch { JointKind.SwingTwist => "swing_twist", JointKind.SixDof => "six_dof", _ => state.Kind.ToString().ToLowerInvariant() }))
            .With(turns ? "angle" : "position", state.Kind is JointKind.Slider or JointKind.Distance || turns ? Value.Float(state.Value) : default)
            .With("velocity", Value.Float(state.Velocity))
            .With("force", Value.Float(state.Force))
            .With("torque", Value.Float(state.Torque))
            .With("broken", Value.Bool(state.Broken));
    }

    // ---- Moving bodies ----------------------------------------------------------------------------------------------------------

    /// <summary>The exact pose of the body in the world after the last step (the entity's own transform may show a blend between two steps, see <see cref="Interpolate"/>).</summary>
    [Method]
    public (Double3 Position, Quaternion Rotation) Pose(Entity entity)
    {
        BodyRecord record = Require(entity);
        return (record.CurrentPosition, record.CurrentRotation);
    }

    /// <summary>
    /// Puts the body at this world pose at once, keeping its velocity, and its entity too (no blend). For a static body this is how it moves at all.
    /// </summary>
    [Method]
    public void Teleport(Entity entity, Double3 position, Quaternion rotation)
    {
        ThrowIfDisposed();
        BodyRecord record = Require(entity);
        JoltApi.BodySetPose(_native, record.BodyId, Convert.ToJolt(position), Convert.ToJolt(rotation));
        record.CurrentPosition = record.PreviousPosition = position;
        record.CurrentRotation = record.PreviousRotation = rotation;
        WriteTransform(record.Entity, position, rotation);
        _forceZones.OnBodyTeleported(record);
    }

    [Method]
    public Vector3 GetLinearVelocity(Entity entity)
    {
        return Convert.FromJolt(JoltApi.BodyGetLinearVelocity(_native, Require(entity).BodyId));
    }

    [Method]
    public void SetLinearVelocity(Entity entity, Vector3 velocity)
    {
        JoltApi.BodySetLinearVelocity(_native, Require(entity).BodyId, Convert.ToJolt(velocity));
    }

    [Method]
    public Vector3 GetAngularVelocity(Entity entity)
    {
        return Convert.FromJolt(JoltApi.BodyGetAngularVelocity(_native, Require(entity).BodyId));
    }

    [Method]
    public void SetAngularVelocity(Entity entity, Vector3 velocity)
    {
        JoltApi.BodySetAngularVelocity(_native, Require(entity).BodyId, Convert.ToJolt(velocity));
    }

    /// <summary>A force in newtons through the center of mass, applied during the next step only (call it every step to push continuously).</summary>
    [Method]
    public void AddForce(Entity entity, Vector3 force)
    {
        JoltApi.BodyAddForce(_native, Require(entity).BodyId, Convert.ToJolt(force));
    }

    [Method]
    public void AddTorque(Entity entity, Vector3 torque)
    {
        JoltApi.BodyAddTorque(_native, Require(entity).BodyId, Convert.ToJolt(torque));
    }

    /// <summary>An instant change of momentum in newton seconds through the center of mass.</summary>
    [Method]
    public void AddImpulse(Entity entity, Vector3 impulse)
    {
        JoltApi.BodyAddImpulse(_native, Require(entity).BodyId, Convert.ToJolt(impulse));
    }

    [Method]
    public void Wake(Entity entity) => JoltApi.BodyActivate(_native, Require(entity).BodyId);

    [Method]
    public bool IsAwake(Entity entity) => JoltApi.BodyIsActive(_native, Require(entity).BodyId);

    // ---- Stepping ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Advances the simulation by <paramref name="deltaSeconds"/> of game time in fixed steps (at most <see cref="PhysicsOptions.MaxSubsteps"/> a call; a slower frame loses time), then
    /// writes the bodies' poses to their entities. Call it once a frame, before <c>World.Progress</c>.
    /// </summary>
    [Method]
    public void Update(float deltaSeconds)
    {
        ThrowIfDisposed();
        using ProfilerZone update = Profiler.Zone(s_updateZone);
        using (Profiler.Zone(s_applyZone))
        {
            _sync.Apply();
            _joints.Apply();
            _ragdolls.Apply();
            _forceZones.Apply();
        }

        if (Paused)
        {
            foreach (CharacterController character in _characters)
            {
                character.ForgetWay(); // nothing walks it now, and it is not to be made up for
            }

            DispatchEvents(); // the ends of contacts of bodies that were removed
            return;
        }

        double maxTime = _step * _options.MaxSubsteps;
        _accumulator = Math.Min(_accumulator + (deltaSeconds > 0 ? deltaSeconds : 0), maxTime + (_step * 0.001));
        int steps = (int)(_accumulator / _step);
        _accumulator -= steps * (double)_step;

        _ragdolls.Update(deltaSeconds, steps * _step); // the modes of the ragdolls, and the hitboxes' follow of the animation, before the steps

        if (steps > 0)
        {
            FollowKinematics(steps * _step);
            for (int i = 0; i < steps; i++)
            {
                Stepping.Emit(_step);
                foreach (Hitch hitch in _steppedHitches ??= [.. _attached])
                {
                    hitch.Prepare(); // a mounted attachment follows its hitch
                }

                foreach (Vehicle vehicle in _steppedVehicles ??= [.. _vehicles])
                {
                    vehicle.Prepare(_step); // the vehicle's own stepping signal, then its inputs reach Jolt
                }

                Vector3 gravity = Gravity;
                foreach (CharacterController character in _characters)
                {
                    character.Step(_step, gravity);
                }

                _forceZones.ApplyForces(_step);

                uint error;
                using (Profiler.Zone(s_stepZone))
                {
                    error = JoltApi.WorldUpdate(_native, _step);
                }

                if (error != 0)
                {
                    Weft.Core.Logging.Log.Warn("Physics", $"Jolt step {_steps}: error {error} (raise PhysicsOptions.MaxBodyPairs or MaxContactConstraints)");
                }

                _steps++;
                ReadPoses();
                using (Profiler.Zone(s_drainZone))
                {
                    DrainEvents();
                }

                _joints.AfterStep(_step);
            }
        }

        using (Profiler.Zone(s_writeBackZone))
        {
            _ragdolls.AfterStep();
            WriteBack((float)(_accumulator / _step));
        }

        using (Profiler.Zone(s_dispatchZone))
        {
            DispatchEvents();
            foreach (Entity joint in _joints.TakeBroken())
            {
                if (_ecs.IsAlive(joint))
                {
                    JointBroken.Emit(joint);
                }
            }
        }
    }

    private static readonly ProfilerSite s_updateZone = Profiler.Site("Physics update");
    private static readonly ProfilerSite s_applyZone = Profiler.Site("Physics apply changes");
    private static readonly ProfilerSite s_stepZone = Profiler.Site("Physics step");
    private static readonly ProfilerSite s_drainZone = Profiler.Site("Physics drain events");
    private static readonly ProfilerSite s_writeBackZone = Profiler.Site("Physics write back poses");
    private static readonly ProfilerSite s_dispatchZone = Profiler.Site("Physics dispatch events");

    // Kinematic bodies go to where their entity is by the end of the steps this frame covers.
    private void FollowKinematics(float time)
    {
        foreach (BodyRecord record in _byEntity.Values)
        {
            if (record.Motion != MotionKind.Kinematic)
            {
                continue;
            }

            Trs pose = _ecs.ComputeWorldTransform(record.Entity);
            if (!Convert.IsFinite(pose.Position) || !Convert.IsFinite(pose.Rotation))
            {
                continue; // the body stays where it is until its entity is somewhere again
            }

            JoltApi.BodyMoveKinematic(_native, record.BodyId, Convert.ToJolt(pose.Position), Convert.ToJolt(pose.Rotation), time);
        }
    }

    private ReadOnlySpan<uint> ActiveBodies()
    {
        uint count;
        fixed (uint* ids = _activeIds)
        {
            count = JoltApi.WorldGetActiveBodies(_native, ids, (uint)_activeIds.Length);
        }

        if (count > _activeIds.Length)
        {
            _activeIds = new uint[Math.Max((int)count, _activeIds.Length * 2)];
            fixed (uint* ids = _activeIds)
            {
                count = JoltApi.WorldGetActiveBodies(_native, ids, (uint)_activeIds.Length);
            }
        }

        return _activeIds.AsSpan(0, (int)count);
    }

    // After every step: where each body that moves was (one end of the interpolation) and is now (the other end, and what the next step's callbacks, vehicles, hitches and joints read).
    private void ReadPoses()
    {
        (_moving, _movingBefore) = (_movingBefore, _moving);
        _moving.Clear();
        foreach (uint id in ActiveBodies())
        {
            if (_byBodyId.TryGetValue(id, out BodyRecord? record) && record.Motion != MotionKind.Static && record.Part < 0)
            {
                _moving.Add(id);
                _rested.Remove(id);
                record.PreviousPosition = record.CurrentPosition;
                record.PreviousRotation = record.CurrentRotation;
                ReadPose(record);
            }
        }

        // A body that stopped moving is exactly where it came to rest, not in a blend.
        foreach (uint id in _movingBefore)
        {
            if (!_moving.Contains(id) && _byBodyId.TryGetValue(id, out BodyRecord? asleep))
            {
                _rested.Add(id);
                ReadPose(asleep);
                asleep.PreviousPosition = asleep.CurrentPosition;
                asleep.PreviousRotation = asleep.CurrentRotation;
            }
        }
    }

    // The entities of the dynamic bodies that move, or did until now, go where their bodies are (a kinematic body follows its entity instead).
    private void WriteBack(float alpha)
    {
        foreach (uint id in _moving)
        {
            if (!_byBodyId.TryGetValue(id, out BodyRecord? record) || record.Motion != MotionKind.Dynamic)
            {
                continue;
            }

            if (Interpolate)
            {
                WriteTransform(record.Entity, Double3.Lerp(record.PreviousPosition, record.CurrentPosition, alpha), Quaternion.Slerp(record.PreviousRotation, record.CurrentRotation, alpha));
            }
            else
            {
                WriteTransform(record.Entity, record.CurrentPosition, record.CurrentRotation);
            }
        }

        foreach (uint id in _rested)
        {
            if (_byBodyId.TryGetValue(id, out BodyRecord? asleep) && asleep.Motion == MotionKind.Dynamic)
            {
                WriteTransform(asleep.Entity, asleep.CurrentPosition, asleep.CurrentRotation);
            }
        }

        _rested.Clear();

        foreach (Vehicle vehicle in _vehicles)
        {
            vehicle.WriteWheels();
        }

        for (int i = _characters.Count - 1; i >= 0; i--)
        {
            CharacterController character = _characters[i];
            if (!_ecs.IsAlive(character.Entity))
            {
                character.Destroy(); // a character ends with its entity, as a body does
                continue;
            }

            character.EndFrame();
            WriteTransform(
                character.Entity,
                Interpolate ? Double3.Lerp(character.PreviousPosition, character.CurrentPosition, alpha) : character.CurrentPosition,
                character.CurrentRotation);
        }
    }

    /// <summary>
    /// Makes a walking character for <paramref name="entity"/>: a capsule of this height (feet to top, at least twice the radius) and radius, standing with its feet at the entity's position.
    /// <paramref name="layers"/> and <paramref name="mask"/> are the collision layers it is in and collides with. The character lasts as long as its entity: destroying the entity ends it.
    /// </summary>
    [Method]
    public CharacterController CreateCharacter(Entity entity, float height, float radius, uint layers = PhysicsLayers.Default, uint mask = PhysicsLayers.All)
    {
        ThrowIfDisposed();
        if (!_ecs.IsAlive(entity))
        {
            throw new ValueException($"entity {entity.Id} does not exist");
        }

        if (!(radius > 0) || !(height >= 2 * radius))
        {
            throw new ValueException($"a character needs a radius above zero and a height of at least twice the radius, got {height} and {radius}");
        }

        if (!_ecs.Has<Transform>(entity))
        {
            _ecs.Set(entity, Transform.Identity);
        }

        Trs pose = _ecs.ComputeWorldTransform(entity);
        var desc = new AjCharacterDesc
        {
            Height = height,
            Radius = radius,
            MaxSlopeRadians = CharacterController.MaxSlopeDegreesValue * MathF.PI / 180,
            Mass = 70,
            MaxStrength = 100,
            Position = Convert.ToJolt(pose.Position),
            Rotation = Convert.ToJolt(pose.Rotation),
            Layers = layers,
            Mask = mask,
        };
        AjCharacter* native = JoltApi.CharacterCreate(_native, &desc);
        if (native == null)
        {
            throw new PhysicsException("Jolt could not create the character.");
        }

        var character = new CharacterController(this, entity, native, height, radius, layers, mask, pose.Position, pose.Rotation);
        _characters.Add(character);
        _characterOf[entity.Id] = character;
        return character;
    }

    /// <summary>The character that <see cref="CreateCharacter"/> made for <paramref name="entity"/> (the last one), if it has one.</summary>
    public bool TryGetCharacter(Entity entity, [NotNullWhen(true)] out CharacterController? character) => _characterOf.TryGetValue(entity.Id, out character);

    /// <summary>The game time that has passed since the last fixed step, in seconds.</summary>
    internal float TimeAhead => (float)_accumulator;

    internal void ForgetCharacter(CharacterController character)
    {
        _ = _characters.Remove(character);
        if (_characterOf.TryGetValue(character.Entity.Id, out CharacterController? known) && known == character)
        {
            _ = _characterOf.Remove(character.Entity.Id);
        }
    }

    internal void ForgetVehicle(Vehicle vehicle)
    {
        _vehicles.Remove(vehicle);
        _steppedVehicles = null;
    }

    internal bool IsVehicle(BodyRecord record) => _vehicles.Exists(v => v.UsesBody(record));

    internal void Register(Hitch hitch)
    {
        if (!_attached.Contains(hitch))
        {
            _attached.Add(hitch);
            _steppedHitches = null;
        }
    }

    internal void Unregister(Hitch hitch)
    {
        _attached.Remove(hitch);
        _steppedHitches = null;
    }

    internal void AdoptAuthored(Entity entity) => _sync.Adopt(entity);

    // Whether the entity is mounted on a hitch: its shape is a part of the vehicle's body, and it has none of its own.
    internal bool IsMounted(Entity entity) => _attached.Exists(hitch => hitch.Kind == HitchKind.Mount && hitch.Attached == entity);

    internal void ForgetHitch(Hitch hitch)
    {
        Unregister(hitch);
        _hitches.Remove(hitch);
    }

    internal MountedBody MountedOf(BodyRecord body)
    {
        if (!_mounted.TryGetValue(body, out MountedBody? mounted))
        {
            _mounted[body] = mounted = new MountedBody(this, body);
        }

        return mounted;
    }

    internal void ForgetMounted(BodyRecord body) => _mounted.Remove(body);

    /// <summary>Makes two bodies pass through each other (the truck and its trailer) until <see cref="AllowCollisions"/>.</summary>
    internal void IgnoreCollisions(BodyRecord a, BodyRecord b) => JoltApi.IgnorePair(_native, a.BodyId, b.BodyId);

    internal void AllowCollisions(BodyRecord a, BodyRecord b) => JoltApi.AllowPair(_native, a.BodyId, b.BodyId);

    /// <summary>
    /// Makes a hitch of <paramref name="kind"/> on <paramref name="hitchEntity"/>, which must be under the entity of a dynamic body (the vehicle): its transform is the hitch's frame in the
    /// vehicle's space. Move the entity to lift what a mount hitch carries.
    /// </summary>
    [Method]
    public Hitch CreateHitch(Entity hitchEntity, HitchKind kind)
    {
        ThrowIfDisposed();
        if (!_ecs.IsAlive(hitchEntity))
        {
            throw new ValueException($"entity {hitchEntity.Id} does not exist");
        }

        BodyRecord? parent = null;
        for (Entity up = _ecs.GetParent(hitchEntity); up.Id != 0 && parent is null; up = _ecs.GetParent(up))
        {
            parent = RecordOf(up);
        }

        if (parent is null || parent.Motion != MotionKind.Dynamic)
        {
            throw new ValueException("a hitch goes under the entity of a dynamic body (the vehicle it is on)");
        }

        if (!_ecs.Has<Transform>(hitchEntity))
        {
            _ecs.Set(hitchEntity, Transform.Identity);
        }

        var hitch = new Hitch(this, hitchEntity, parent, kind);
        _hitches.Add(hitch);
        return hitch;
    }

    /// <summary>
    /// Makes a vehicle of <paramref name="desc"/> on the dynamic body of <paramref name="entity"/>. The vehicle's space is the entity's, +Z forward, +Y up, +X left. Set its inputs, <c>drive_ratio</c> and
    /// <c>clutch</c> in its <c>stepping</c> signal (or the world's); destroying the vehicle, its body or its entity ends it.
    /// </summary>
    [Method]
    public Vehicle CreateVehicle(Entity entity, VehicleDesc desc)
    {
        ThrowIfDisposed();
        BodyRecord record = Require(entity);
        if (record.Motion != MotionKind.Dynamic)
        {
            throw new ValueException("a vehicle needs a dynamic body");
        }

        foreach (Vehicle existing in _vehicles)
        {
            if (existing.UsesBody(record))
            {
                throw new ValueException($"entity {entity.Id} is a vehicle already");
            }
        }

        var vehicle = new Vehicle(this, record, desc);
        _vehicles.Add(vehicle);
        _steppedVehicles = null;
        return vehicle;
    }

    /// <summary>The mass of the body of <paramref name="entity"/> in kilograms (0 for a static or kinematic one).</summary>
    [Method]
    public float GetMass(Entity entity)
    {
        BodyRecord record = Require(entity);
        if (record.Motion != MotionKind.Dynamic)
        {
            return 0;
        }

        return JoltApi.BodyGetMass(_native, record.BodyId);
    }

    /// <summary>The surface name the body of <paramref name="entity"/> was made with (<see cref="PhysicsMaterial.Surface"/> of its <see cref="BodyDesc.Material"/>), or an empty string when it has none.</summary>
    [Method]
    public string GetSurface(Entity entity) => Require(entity).Settings.Surface;

    private void ReadPose(BodyRecord record)
    {
        AjRVec3 position;
        AjQuat rotation;
        JoltApi.BodyGetPose(_native, record.BodyId, &position, &rotation);
        record.CurrentPosition = Convert.FromJolt(position);
        record.CurrentRotation = Convert.FromJolt(rotation);
    }

    // Sets the entity's local transform so that its world pose is the given one; its scale stays.
    internal void WriteTransform(Entity entity, Double3 position, Quaternion rotation)
    {
        Entity parent = _ecs.GetParent(entity);
        ref Transform local = ref _ecs.Ensure<Transform>(entity);
        if (parent.Id == 0)
        {
            local.Position = position;
            local.Rotation = rotation;
            return;
        }

        Trs placed = new Trs(position, rotation, Vector3.One).InLocalOf(_ecs.ComputeParentSpace(entity), local.ToTrs());
        local.Position = placed.Position;
        local.Rotation = placed.Rotation;
    }

    // ---- Lifetime ---------------------------------------------------------------------------------------------------------------

    public void Dispose() => Destroy();

    protected override void OnDestroyed()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        // A script that drops both the ECS world and this one has them destroyed in either order: if the ECS world is gone its observer went with it.
        if (!_ecs.IsDestroyed && _ecs.IsAlive(_removeObserver))
        {
            _ecs.Destroy(_removeObserver);
        }

        if (!_ecs.IsDestroyed)
        {
            _sync.Destroy();
            _joints.Destroy();
            _ragdolls.Destroy();
            _forceZones.Destroy();
        }
        else
        {
            _joints.DestroyAll();
            _forceZones.DestroyAll();
        }

        _ragdolls.DestroyAll();

        foreach (CharacterController character in _characters.ToArray())
        {
            character.Destroy();
        }

        foreach (Hitch hitch in _hitches.ToArray())
        {
            hitch.Destroy();
        }

        foreach (Vehicle vehicle in _vehicles.ToArray())
        {
            vehicle.Destroy();
        }

        ClearQueryShapes();
        JoltApi.WorldDestroy(_native); // takes the bodies and the constraints with it
        _byEntity.Clear();
        _byBodyId.Clear();
        _queue.Clear();
        _touching.Clear();
        _contacts.Clear();
    }
}
