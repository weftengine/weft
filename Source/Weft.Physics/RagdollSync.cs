using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Core.Logging;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Native.Jolt;
using Weft.Reflection;
using JoltApi = Weft.Native.Jolt.Jolt;

namespace Weft.Physics;

/// <summary>
/// Makes the bodies of the <see cref="Ragdoll"/> components from the ragdoll of the entity's model (<see cref="IPhysicsAssets.RagdollOf"/>), changes them as <see cref="Ragdoll.Mode"/> changes, and takes them away. Like
/// <see cref="PhysicsSync"/> the component's observers only note which entities changed; <see cref="Apply"/> does the work. The parts are one Jolt ragdoll (<c>aj_ragdoll_*</c>); each part's body has a <see cref="BodyRecord"/>
/// whose entity is the ragdoll's, which is how queries and collision events report it.
/// </summary>
/// <remarks>
/// The animation gives the poses (<see cref="SetAnimationPose"/>, once a frame, in the model's space) and takes them back (<see cref="TryGetPose"/>). The bodies are made at the bind pose, so that the limits of
/// the joints are measured from it whatever the animation was doing, and then put in the pose of the animation. Off with hitboxes the parts are kinematic bodies that follow the animation; simulated they are dynamic and start
/// with the speeds the last two animation poses imply; powered, their joints' motors are driven towards the animation's rotations. While they are dynamic the entity follows the pelvis.
/// </remarks>
internal sealed unsafe class RagdollSync
{
    private const float DefaultBlendTime = 0.2f;
    private const float DefaultStrength = 0.5f;
    private const float MaxLinearSpeed = 25f;
    private const float MaxAngularSpeed = 40f;

    private readonly PhysicsWorld _physics;
    private readonly World _ecs;
    private readonly List<Entity> _observers = [];
    private readonly HashSet<ulong> _dirty = [];
    private readonly SortedDictionary<ulong, Instance> _instances = [];
    private Instance[]? _stepped; // the instances in their order, for a frame; null when they changed since
    private readonly HashSet<ulong> _warned = [];

    private enum State : byte
    {
        None,
        Hitboxes,
        Dynamic,
    }

    private readonly record struct Pose(Double3 Position, Quaternion Rotation);

    /// <summary>What was made for one ragdoll component.</summary>
    private sealed class Instance
    {
        public Entity Entity;
        public RagdollTemplate Template = null!;
        public uint Model;
        public Ragdoll Applied;
        public AjRagdoll* Native;
        public State State;
        public BodyRecord[] Records = [];
        public float Weight;
        public bool Driven;
        public byte Layer;

        // Where each part is, in the model's space, relative to its skeleton joint's bind pose: the joint's pose gives the part's by joint * offset.
        public Vector3[] OffsetPosition = [];
        public Quaternion[] OffsetRotation = [];

        // The animation's part poses in the world at the last two updates, and the time between them.
        public Pose[] Latest = [];
        public Pose[] Previous = [];
        public int Samples;
        public float SampleSeconds;

        // Where the parts were after the last step, and the pelvis then and now (the entity follows it).
        public Pose[] Current = [];

        // What goes to Jolt and comes from it each frame.
        public AjPartPose[] Poses = [];
        public AjQuat[] Targets = [];
        public Double3 Pelvis;
    }

    public RagdollSync(PhysicsWorld physics, World ecs)
    {
        _physics = physics;
        _ecs = ecs;
        foreach (ObserverEvent trigger in new[] { ObserverEvent.OnAdd, ObserverEvent.OnSet, ObserverEvent.OnRemove })
        {
            _observers.Add(ecs.AddObserver<Ragdoll>($"PhysicsRagdoll{trigger}", trigger, (Entity entity, ref Ragdoll _) => _dirty.Add(entity.Id)));
        }

        using Query<Ragdoll> ragdolls = ecs.Query<Ragdoll>();
        ragdolls.Each((Entity entity, ref Ragdoll _) => _dirty.Add(entity.Id));
    }

    /// <summary>How many ragdolls are made (components with a ragdoll that was found).</summary>
    public int Count => _instances.Count;

    /// <summary>How many ragdolls have bodies now.</summary>
    public int BodyCount
    {
        get
        {
            int count = 0;
            foreach (Instance instance in _instances.Values)
            {
                count += instance.Native != null ? instance.Records.Length : 0;
            }

            return count;
        }
    }

    public bool Has(Entity entity) => _instances.ContainsKey(entity.Id);

    public bool IsSimulated(Entity entity) => _instances.TryGetValue(entity.Id, out Instance? instance) && instance.State == State.Dynamic;

    /// <summary>The bodies that the ragdoll of this entity has in the world now.</summary>
    public ReadOnlySpan<BodyRecord> PartsOf(Entity entity) => _instances.TryGetValue(entity.Id, out Instance? instance) ? instance.Records : [];

    public void Destroy()
    {
        foreach (Entity observer in _observers)
        {
            if (_ecs.IsAlive(observer))
            {
                _ecs.Destroy(observer);
            }
        }

        _observers.Clear();
    }

    /// <summary>Takes every body off (the world is going).</summary>
    public void DestroyAll()
    {
        foreach (Instance instance in new List<Instance>(_instances.Values))
        {
            DestroyBodies(instance);
        }

        _instances.Clear();
        _stepped = null;
    }

    // ---- Making and changing -----------------------------------------------------------------------------------------------------

    /// <summary>Makes and removes the ragdolls of what changed since the last call.</summary>
    public void Apply()
    {
        if (_dirty.Count == 0)
        {
            return;
        }

        ulong[] ids = [.. new SortedSet<ulong>(_dirty)];
        _dirty.Clear();
        foreach (ulong id in ids)
        {
            Reconcile(new Entity(id));
        }
    }

    private void Reconcile(Entity entity)
    {
        if (!_ecs.IsAlive(entity) || !_ecs.TryGet(entity, out Ragdoll component))
        {
            Drop(entity.Id);
            _ = _warned.Remove(entity.Id);
            return;
        }

        uint model = _physics.Assets?.ModelOf(entity) ?? 0;
        RagdollTemplate? template = model == 0 ? null : _physics.Assets?.RagdollOf(model);
        if (template is null || template.Parts.Count == 0)
        {
            Drop(entity.Id);
            if (_warned.Add(entity.Id))
            {
                Log.Warn("Physics", $"{Describe(entity)} has a Ragdoll but its model has no ragdoll: add <Ragdoll/> to the model's import settings (and import it again)");
            }

            return;
        }

        _ = _warned.Remove(entity.Id);
        if (_instances.TryGetValue(entity.Id, out Instance? existing))
        {
            if (ReferenceEquals(existing.Template, template) && existing.Model == model)
            {
                existing.Applied = component;
                return;
            }

            Drop(entity.Id); // another model: a new ragdoll
        }

        var instance = new Instance { Entity = entity, Template = template, Model = model, Applied = component };
        int count = template.Parts.Count;
        instance.OffsetPosition = new Vector3[count];
        instance.OffsetRotation = new Quaternion[count];
        for (int i = 0; i < count; i++)
        {
            RagdollPartTemplate part = template.Parts[i];
            Quaternion inverse = Quaternion.Inverse(part.JointRotation);
            instance.OffsetPosition[i] = Vector3.Transform(part.Position - part.JointPosition, inverse);
            instance.OffsetRotation[i] = Quaternion.Normalize(inverse * part.Rotation);
        }

        instance.Latest = new Pose[count];
        instance.Previous = new Pose[count];
        instance.Current = new Pose[count];
        instance.Poses = new AjPartPose[count];
        instance.Targets = new AjQuat[count];
        _instances[entity.Id] = instance;
        _stepped = null;
    }

    private void Drop(ulong id)
    {
        if (_instances.Remove(id, out Instance? instance))
        {
            _stepped = null;
            DestroyBodies(instance);
        }
    }

    private string Describe(Entity entity) => _ecs.GetName(entity) is { Length: > 0 } name ? $"'{name}' ({entity.Id})" : $"entity {entity.Id}";

    // ---- Each frame --------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Before the world steps: moves each ragdoll towards what its component says (makes its bodies, makes them dynamic or kinematic, drives or releases them, takes them away) and has the hitboxes follow the animation.
    /// <paramref name="frameSeconds"/> is the game time of the frame (the blend goes by it), <paramref name="stepSeconds"/> the time the steps of this frame cover (the kinematic parts get to the animation's pose by then).
    /// </summary>
    public void Update(float frameSeconds, float stepSeconds)
    {
        foreach (Instance instance in _stepped ??= [.. _instances.Values])
        {
            if (!_ecs.IsAlive(instance.Entity))
            {
                _ = _instances.Remove(instance.Entity.Id);
                _stepped = null;
                DestroyBodies(instance);
                continue;
            }

            if (!_ecs.TryGet(instance.Entity, out Ragdoll component))
            {
                continue;
            }

            if ((_physics.Assets?.ModelOf(instance.Entity) ?? 0) != instance.Model)
            {
                _ = _dirty.Add(instance.Entity.Id); // another model is drawn: the next Apply makes its ragdoll
            }

            instance.Applied = component;
            Evaluate(instance, component, frameSeconds, stepSeconds);
        }
    }

    private void Evaluate(Instance instance, Ragdoll component, float frameSeconds, float stepSeconds)
    {
        bool on = component.Mode != RagdollMode.Off;
        float blend = component.BlendTime > 0 ? component.BlendTime : DefaultBlendTime;
        float target = on ? 1f : 0f;
        float change = float.IsFinite(frameSeconds) && frameSeconds > 0 ? frameSeconds / blend : 0f;
        instance.Weight = instance.Weight < target ? Math.Min(target, instance.Weight + change) : Math.Max(target, instance.Weight - change);

        if (on || instance.Weight > 0)
        {
            if (instance.State != State.Dynamic)
            {
                MakeDynamic(instance, component);
            }

            if (instance.Native == null)
            {
                return;
            }

            if (component.Mode == RagdollMode.Powered)
            {
                Drive(instance, component.Strength > 0 ? component.Strength : DefaultStrength);
            }
            else if (instance.Driven)
            {
                JoltApi.RagdollRelease(instance.Native);
                instance.Driven = false;
            }
        }
        else if (component.Hitboxes)
        {
            if (instance.State == State.Dynamic)
            {
                if (instance.Driven)
                {
                    JoltApi.RagdollRelease(instance.Native);
                    instance.Driven = false;
                }

                JoltApi.RagdollSetKinematic(instance.Native, true);
                SetMotion(instance, MotionKind.Kinematic);
                instance.State = State.Hitboxes;
            }
            else if (instance.State == State.None)
            {
                if (!CreateBodies(instance, component, kinematic: true))
                {
                    return;
                }

                instance.State = State.Hitboxes;
            }

            Follow(instance, stepSeconds);
        }
        else if (instance.State != State.None)
        {
            DestroyBodies(instance);
        }

        if (instance.Native != null && instance.Layer != component.Layer)
        {
            instance.Layer = component.Layer;
            JoltApi.RagdollSetLayers(instance.Native, LayersOf(component), PhysicsLayers.All);
        }
    }

    private static uint LayersOf(Ragdoll component) => 1u << Math.Min((int)component.Layer, PhysicsLayers.Count - 1);

    // The bodies are dynamic, in the pose of the animation and moving as it was.
    private void MakeDynamic(Instance instance, Ragdoll component)
    {
        if (instance.State == State.None && !CreateBodies(instance, component, kinematic: false))
        {
            return;
        }

        bool wasKinematic = instance.State == State.Hitboxes;
        if (wasKinematic)
        {
            JoltApi.RagdollSetKinematic(instance.Native, false);
            SetMotion(instance, MotionKind.Dynamic);
        }

        instance.State = State.Dynamic;
        int count = instance.Records.Length;
        var linear = new AjVec3[count];
        var angular = new AjVec3[count];
        if (instance.Samples >= 2 && instance.SampleSeconds > 1e-5f)
        {
            for (int i = 0; i < count; i++)
            {
                Vector3 speed = (Vector3)(instance.Latest[i].Position - instance.Previous[i].Position) / instance.SampleSeconds;
                Quaternion delta = instance.Latest[i].Rotation * Quaternion.Inverse(instance.Previous[i].Rotation);
                if (delta.W < 0)
                {
                    delta = new Quaternion(-delta.X, -delta.Y, -delta.Z, -delta.W);
                }

                var axis = new Vector3(delta.X, delta.Y, delta.Z);
                float sine = axis.Length();
                Vector3 turn = sine > 1e-6f ? axis / sine * (2f * MathF.Atan2(sine, delta.W) / instance.SampleSeconds) : Vector3.Zero;
                linear[i] = Convert.ToJolt(Clamp(speed, MaxLinearSpeed));
                angular[i] = Convert.ToJolt(Clamp(turn, MaxAngularSpeed));
            }
        }

        fixed (AjVec3* l = linear)
        fixed (AjVec3* a = angular)
        {
            JoltApi.RagdollSetVelocities(instance.Native, l, a);
        }

        JoltApi.RagdollActivate(instance.Native);
        instance.Pelvis = instance.Current[0].Position;
    }

    private static Vector3 Clamp(Vector3 v, float max)
    {
        float length = v.Length();
        return !float.IsFinite(length) ? Vector3.Zero : length > max ? v / length * max : v;
    }

    private static void SetMotion(Instance instance, MotionKind motion)
    {
        foreach (BodyRecord record in instance.Records)
        {
            record.Motion = motion;
            record.Settings.Motion = motion;
        }
    }

    private void Follow(Instance instance, float stepSeconds)
    {
        if (instance.Samples == 0 || instance.Native == null)
        {
            return;
        }

        int count = instance.Records.Length;
        AjPartPose[] poses = instance.Poses;
        for (int i = 0; i < count; i++)
        {
            poses[i] = new AjPartPose { Position = Convert.ToJolt(instance.Latest[i].Position), Rotation = Convert.ToJolt(instance.Latest[i].Rotation) };
        }

        fixed (AjPartPose* p = poses)
        {
            JoltApi.RagdollFollow(instance.Native, p, stepSeconds);
        }

        for (int i = 0; i < count; i++)
        {
            instance.Current[i] = instance.Latest[i];
        }
    }

    private void Drive(Instance instance, float strength)
    {
        if (instance.Samples == 0)
        {
            return;
        }

        int count = instance.Records.Length;
        AjQuat[] targets = instance.Targets;
        for (int i = 0; i < count; i++)
        {
            targets[i] = Convert.ToJolt(instance.Latest[i].Rotation);
        }

        fixed (AjQuat* t = targets)
        {
            JoltApi.RagdollDrive(instance.Native, t, strength);
        }

        instance.Driven = true;
    }

    /// <summary>After the world stepped: reads where the parts are, and moves the entity with the pelvis while they are simulated.</summary>
    public void AfterStep()
    {
        foreach (Instance instance in _stepped ??= [.. _instances.Values])
        {
            if (instance.Native == null || instance.State == State.None)
            {
                continue;
            }

            int count = instance.Records.Length;
            AjPartPose[] poses = instance.Poses;
            fixed (AjPartPose* p = poses)
            {
                JoltApi.RagdollGetPose(instance.Native, p);
            }

            for (int i = 0; i < count; i++)
            {
                instance.Current[i] = new Pose(Convert.FromJolt(poses[i].Position), Convert.FromJolt(poses[i].Rotation));
                instance.Records[i].CurrentPosition = instance.Current[i].Position;
                instance.Records[i].CurrentRotation = instance.Current[i].Rotation;
            }

            if (instance.State == State.Dynamic && _ecs.IsAlive(instance.Entity))
            {
                Double3 moved = instance.Current[0].Position - instance.Pelvis;
                instance.Pelvis = instance.Current[0].Position;
                if (moved.LengthSquared() > 0)
                {
                    Trs world = _ecs.ComputeWorldTransform(instance.Entity);
                    _physics.WriteTransform(instance.Entity, world.Position + moved, world.Rotation);
                }
            }
        }
    }

    // ---- Poses --------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Gives the ragdoll of <paramref name="entity"/> the pose the animation put the skeleton in: each joint's matrix in the model's space (the skin's joint order), and the seconds since the last pose. The parts that follow
    /// the animation (hitboxes, a powered ragdoll's targets) and the speeds a simulated one starts with come from the last two. Does nothing for an entity without a ragdoll.
    /// </summary>
    public void SetAnimationPose(Entity entity, ReadOnlySpan<Matrix4x4> joints, float deltaSeconds)
    {
        if (!_instances.TryGetValue(entity.Id, out Instance? instance) || joints.Length < instance.Template.JointCount || !_ecs.IsAlive(entity))
        {
            return;
        }

        Trs world = _ecs.ComputeWorldTransform(entity);
        (instance.Previous, instance.Latest) = (instance.Latest, instance.Previous);
        for (int i = 0; i < instance.Template.Parts.Count; i++)
        {
            RagdollPartTemplate part = instance.Template.Parts[i];
            Pose pose;
            if (Matrix4x4.Decompose(joints[part.Joint], out _, out Quaternion rotation, out Vector3 position))
            {
                Quaternion partRotation = Quaternion.Normalize(rotation * instance.OffsetRotation[i]);
                Vector3 partPosition = position + Vector3.Transform(instance.OffsetPosition[i], rotation);
                pose = new Pose(world.TransformPoint(partPosition), Quaternion.Normalize(world.Rotation * partRotation));
            }
            else
            {
                pose = new Pose(world.TransformPoint(part.Position), Quaternion.Normalize(world.Rotation * part.Rotation));
            }

            if (!Convert.IsFinite(pose.Position) || !Convert.IsFinite(pose.Rotation))
            {
                (instance.Previous, instance.Latest) = (instance.Latest, instance.Previous); // the entity is nowhere: the last pose it had stays
                return;
            }

            instance.Latest[i] = pose;
        }

        instance.Samples = Math.Min(instance.Samples + 1, 2);
        instance.SampleSeconds = float.IsFinite(deltaSeconds) ? Math.Max(deltaSeconds, 0f) : 0f;
        if (instance.Samples == 1)
        {
            for (int i = 0; i < instance.Latest.Length; i++)
            {
                instance.Previous[i] = instance.Latest[i];
            }
        }

        if (instance.Native == null)
        {
            for (int i = 0; i < instance.Latest.Length; i++)
            {
                instance.Current[i] = instance.Latest[i];
            }
        }
    }

    /// <summary>
    /// Where the ragdoll puts the joints of the skeleton, in the model's space, and how much of it the skin takes (0 is the animation, 1 the bodies). False when the entity has no ragdoll, or none of it is simulated now.
    /// </summary>
    public bool TryGetPose(Entity entity, List<RagdollJointPose> into, out float weight)
    {
        weight = 0;
        into.Clear();
        if (!_instances.TryGetValue(entity.Id, out Instance? instance) || instance.State != State.Dynamic || !(instance.Weight > 0) || !_ecs.IsAlive(entity))
        {
            return false;
        }

        weight = instance.Weight;
        Trs world = _ecs.ComputeWorldTransform(entity);
        Quaternion inverse = Quaternion.Inverse(world.Rotation);
        for (int i = 0; i < instance.Template.Parts.Count; i++)
        {
            Quaternion partRotation = Quaternion.Normalize(inverse * instance.Current[i].Rotation);
            Vector3 partPosition = world.InverseTransformPoint(instance.Current[i].Position);
            Quaternion rotation = Quaternion.Normalize(partRotation * Quaternion.Inverse(instance.OffsetRotation[i]));
            into.Add(new RagdollJointPose(instance.Template.Parts[i].Joint, partPosition - Vector3.Transform(instance.OffsetPosition[i], rotation), rotation));
        }

        return true;
    }

    // ---- Queries ------------------------------------------------------------------------------------------------------------------

    /// <summary>The body of the part of <paramref name="entity"/>'s ragdoll that moves with the joint called <paramref name="joint"/>; null when there is none or the ragdoll has no bodies now.</summary>
    public BodyRecord? PartOf(Entity entity, string joint)
    {
        if (!_instances.TryGetValue(entity.Id, out Instance? instance) || instance.Native == null)
        {
            return null;
        }

        for (int i = 0; i < instance.Template.Parts.Count; i++)
        {
            if (instance.Template.Parts[i].Name == joint)
            {
                return instance.Records[i];
            }
        }

        return null;
    }

    /// <summary>The names of the joints of the parts, or an empty list.</summary>
    public IReadOnlyList<string> PartNames(Entity entity)
    {
        if (!_instances.TryGetValue(entity.Id, out Instance? instance))
        {
            return [];
        }

        var names = new List<string>(instance.Template.Parts.Count);
        foreach (RagdollPartTemplate part in instance.Template.Parts)
        {
            names.Add(part.Name);
        }

        return names;
    }

    /// <summary>How far the skin has gone from the animation to the bodies (0 to 1); 0 for an entity without a ragdoll.</summary>
    public float WeightOf(Entity entity) => _instances.TryGetValue(entity.Id, out Instance? instance) ? instance.Weight : 0f;

    // ---- Bodies -------------------------------------------------------------------------------------------------------------------

    // Makes the bodies at the bind pose, where the entity is (so that the joints' limits are measured from it), and puts them in the animation's pose.
    private bool CreateBodies(Instance instance, Ragdoll component, bool kinematic)
    {
        if (!_ecs.IsAlive(instance.Entity))
        {
            return false;
        }

        Trs world = _ecs.ComputeWorldTransform(instance.Entity);
        float scale = (Math.Abs(world.Scale.X) + Math.Abs(world.Scale.Y) + Math.Abs(world.Scale.Z)) / 3f;
        if (!(scale > 1e-4f))
        {
            Log.Warn("Physics", $"{Describe(instance.Entity)}: its scale is 0, so its Ragdoll has no bodies");
            return false;
        }

        int count = instance.Template.Parts.Count;
        var parts = new AjRagdollPartDesc[count];
        var shapes = new List<PhysicsShape>(count);
        var bind = new Pose[count];
        try
        {
            for (int i = 0; i < count; i++)
            {
                RagdollPartTemplate part = instance.Template.Parts[i];
                PhysicsShape shape = part.Shape switch
                {
                    RagdollPartShape.Box => PhysicsShape.Box(new Vector3(part.Radius, part.Length / 2, part.Radius) * scale, 0.01f),
                    RagdollPartShape.Sphere => PhysicsShape.Sphere(part.Radius * scale),
                    _ => PhysicsShape.Capsule(Math.Max(((part.Length / 2) - part.Radius) * scale, 0.001f), part.Radius * scale),
                };
                shapes.Add(shape);

                Quaternion rotation = Quaternion.Normalize(world.Rotation * part.Rotation);
                bind[i] = new Pose(world.TransformPoint(part.Position), rotation);
                parts[i] = new AjRagdollPartDesc
                {
                    Parent = part.Parent,
                    Shape = shape.Native,
                    Position = Convert.ToJolt(bind[i].Position),
                    Rotation = Convert.ToJolt(rotation),
                    Mass = part.Mass,
                    Anchor = Convert.ToJolt(world.TransformPoint(part.Anchor)),
                    TwistAxis = Convert.ToJolt(Vector3.Transform(part.TwistAxis, world.Rotation)),
                    PlaneAxis = Convert.ToJolt(Vector3.Transform(part.PlaneAxis, world.Rotation)),
                    TwistMin = part.TwistMin,
                    TwistMax = part.TwistMax,
                    SwingNormal = part.SwingNormal,
                    SwingPlane = part.SwingPlane,
                    FrictionTorque = 0.05f * part.Mass,
                };
            }

            bool events = _physics.WantsEvents(instance.Entity);
            AjRagdoll* native;
            fixed (AjRagdollPartDesc* p = parts)
            {
                var desc = new AjRagdollDesc
                {
                    Parts = p,
                    PartCount = (uint)count,
                    Layers = LayersOf(component),
                    Mask = PhysicsLayers.All,
                    UserData = 0,
                    Friction = 0.6f,
                    Restitution = 0f,
                    LinearDamping = 0.05f,
                    AngularDamping = 0.1f,
                    Events = events,
                    AllowSleeping = true,
                    Kinematic = kinematic,
                };
                native = JoltApi.RagdollCreate(_physics.Native, &desc);
            }

            if (native == null)
            {
                Log.Warn("Physics", $"{Describe(instance.Entity)}: Jolt could not make the bodies of its Ragdoll (the world is full: PhysicsOptions.MaxBodies)");
                return false;
            }

            instance.Native = native;
            instance.Layer = component.Layer;
            instance.Records = new BodyRecord[count];
            for (int i = 0; i < count; i++)
            {
                instance.Records[i] = new BodyRecord
                {
                    Entity = instance.Entity,
                    BodyId = JoltApi.RagdollGetBody(native, (uint)i),
                    Motion = kinematic ? MotionKind.Kinematic : MotionKind.Dynamic,
                    Events = events,
                    Authored = true,
                    Part = i,
                    PartName = instance.Template.Parts[i].Name,
                    Settings = new BodySettings { Motion = kinematic ? MotionKind.Kinematic : MotionKind.Dynamic, GravityFactor = 1f, Events = events, Authored = true, Layers = LayersOf(component), Mask = PhysicsLayers.All },
                    CurrentPosition = bind[i].Position,
                    CurrentRotation = bind[i].Rotation,
                    PreviousPosition = bind[i].Position,
                    PreviousRotation = bind[i].Rotation,
                };
                _physics.RegisterPart(instance.Records[i]);
                instance.Current[i] = bind[i];
            }

            // In the pose of the animation now, if it has given one: the joints keep the limits of the bind pose.
            Pose[] start = instance.Samples > 0 ? instance.Latest : bind;
            var poses = new AjPartPose[count];
            for (int i = 0; i < count; i++)
            {
                poses[i] = new AjPartPose { Position = Convert.ToJolt(start[i].Position), Rotation = Convert.ToJolt(start[i].Rotation) };
                instance.Current[i] = start[i];
                instance.Records[i].CurrentPosition = instance.Records[i].PreviousPosition = start[i].Position;
                instance.Records[i].CurrentRotation = instance.Records[i].PreviousRotation = start[i].Rotation;
            }

            fixed (AjPartPose* p = poses)
            {
                JoltApi.RagdollSetPose(native, p);
            }

            JoltApi.RagdollAdd(native, !kinematic);
            instance.Pelvis = start[0].Position;
            instance.Driven = false;
            return true;
        }
        catch (Exception exception) when (exception is ValueException or PhysicsException)
        {
            Log.Warn("Physics", $"{Describe(instance.Entity)}: no bodies for its Ragdoll: {exception.Message}");
            return false;
        }
        finally
        {
            foreach (PhysicsShape shape in shapes)
            {
                shape.Destroy(); // the bodies hold their own references
            }
        }
    }

    private void DestroyBodies(Instance instance)
    {
        if (instance.Native == null)
        {
            instance.State = State.None;
            return;
        }

        foreach (BodyRecord record in instance.Records)
        {
            _physics.UnregisterPart(record);
        }

        JoltApi.RagdollRemove(instance.Native);
        JoltApi.RagdollDestroy(instance.Native);
        instance.Native = null;
        instance.Records = [];
        instance.State = State.None;
        instance.Driven = false;
    }
}
