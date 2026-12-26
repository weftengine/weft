using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Weft.Core.Logging;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Native.Jolt;
using Weft.Reflection;
using JoltApi = Weft.Native.Jolt.Jolt;

namespace Weft.Physics;

/// <summary>
/// Makes the constraints of the <see cref="Joint"/> components, keeps them as the components change, and takes them away. Like <see cref="PhysicsSync"/> the components' observers only note which entities changed;
/// <see cref="Apply"/> (called by <see cref="PhysicsWorld.Update"/> after the bodies were made, and by <see cref="PhysicsWorld.SyncComponents"/>) does the work.
/// </summary>
/// <remarks>
/// A joint is made once both of its bodies exist: a joint whose body (or connected body) is missing waits, with one warning, and is made when the body appears. What is not changed in place (kind, connected entity, anchors, axis)
/// makes it again; limits, the motor, <see cref="Joint.Disabled"/>, <see cref="Joint.Broken"/> and <see cref="Joint.CollideConnected"/> change in place. A body that goes takes its joints with it, and they wait for it again.
/// After each step <see cref="AfterStep"/> compares the impulse a joint applied with its breaking thresholds.
/// </remarks>
internal sealed unsafe class JointSync
{
    private readonly PhysicsWorld _physics;
    private readonly World _ecs;
    private readonly List<Entity> _observers = [];
    private readonly HashSet<ulong> _dirty = [];
    private readonly SortedDictionary<ulong, JointRecord> _records = [];
    private JointRecord[]? _stepped; // the records in their order, for a step; null when they changed since
    private readonly SortedSet<ulong> _waiting = [];
    private readonly HashSet<ulong> _warned = [];
    private readonly List<Entity> _broken = [];
    private readonly Action<Entity, Entity, Entity> _onParentChanged;

    /// <summary>What was made for one joint component.</summary>
    private sealed class JointRecord
    {
        public Entity Entity;
        public Joint Applied;
        public AjConstraint* Native;
        public BodyRecord Self = null!;
        public BodyRecord? Other;
        public bool Ignored;
        public bool Enabled = true;
    }

    public JointSync(PhysicsWorld physics, World ecs)
    {
        _physics = physics;
        _ecs = ecs;
        foreach (ObserverEvent trigger in new[] { ObserverEvent.OnAdd, ObserverEvent.OnSet, ObserverEvent.OnRemove })
        {
            _observers.Add(ecs.AddObserver<Joint>($"PhysicsJoint{trigger}", trigger, (Entity entity, ref Joint _) => _dirty.Add(entity.Id)));
        }

        _onParentChanged = (entity, _, _) =>
        {
            if (_ecs.Has<Joint>(entity))
            {
                _ = _dirty.Add(entity.Id);
            }
        };
        ecs.ParentChanged += _onParentChanged;

        using Query<Joint> joints = ecs.Query<Joint>();
        joints.Each((Entity entity, ref Joint _) => _dirty.Add(entity.Id));
    }

    /// <summary>How many joints have a constraint now.</summary>
    public int Count => _records.Count;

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
        DestroyAll();
    }

    /// <summary>Takes every constraint off (the world is going).</summary>
    public void DestroyAll()
    {
        foreach (JointRecord record in new List<JointRecord>(_records.Values))
        {
            Remove(record);
        }

        _records.Clear();
        _waiting.Clear();
    }

    /// <summary>A body is about to be destroyed: the joints that hold it go first, and wait for the body to come back.</summary>
    public void BodyGone(BodyRecord body)
    {
        if (body.Joints is not { Count: > 0 } joints)
        {
            return;
        }

        ulong[] ids = [.. joints.Select(joint => joint.Id).Order()];
        foreach (ulong id in ids)
        {
            DropRecord(id);
            _ = _waiting.Add(id);
            _ = _warned.Add(id); // it was made once: no complaint while the body is made again
        }
    }

    // ---- Making and changing -----------------------------------------------------------------------------------------------------

    /// <summary>Makes, changes and removes the constraints of what changed since the last call, and tries again the joints that were waiting for a body.</summary>
    public void Apply()
    {
        if (_dirty.Count == 0 && _waiting.Count == 0)
        {
            return;
        }

        var ids = new SortedSet<ulong>(_dirty);
        ids.UnionWith(_waiting);
        _dirty.Clear();
        foreach (ulong id in ids)
        {
            Reconcile(new Entity(id));
        }
    }

    private void Reconcile(Entity entity)
    {
        if (!_ecs.IsAlive(entity) || !_ecs.TryGet(entity, out Joint joint))
        {
            DropRecord(entity.Id);
            _ = _waiting.Remove(entity.Id);
            _ = _warned.Remove(entity.Id);
            return;
        }

        if (_records.TryGetValue(entity.Id, out JointRecord? record))
        {
            if (JoltApi.ConstraintIsAlive(record.Native) && record.Applied.SameStructure(in joint))
            {
                try
                {
                    UpdateInPlace(record, in joint);
                }
                catch (ValueException e)
                {
                    Log.Warn("Physics", $"{Describe(entity)}: its Joint keeps its limits and motor: {e.Message}");
                }

                return;
            }

            DropRecord(entity.Id);
        }

        _ = _waiting.Remove(entity.Id);
        try
        {
            Make(entity, in joint);
        }
        catch (ValueException e)
        {
            Log.Warn("Physics", $"{Describe(entity)}: no Joint: {e.Message}");
        }
    }

    private void DropRecord(ulong id)
    {
        if (_records.Remove(id, out JointRecord? record))
        {
            Remove(record);
        }
    }

    private void Remove(JointRecord record)
    {
        if (record.Native != null)
        {
            JoltApi.ConstraintDestroy(record.Native);
            record.Native = null;
        }

        if (record.Ignored && record.Other is not null)
        {
            _physics.AllowCollisions(record.Self, record.Other);
            record.Ignored = false;
        }

        _ = record.Self.Joints?.Remove(record.Entity);
        _ = record.Other?.Joints?.Remove(record.Entity);
        _stepped = null;
    }

    private string Describe(Entity entity) => _ecs.GetName(entity) is { Length: > 0 } name ? $"'{name}' ({entity.Id})" : $"entity {entity.Id}";

    // A joint that cannot be made now: one warning, and it is tried again each update until it can.
    private void Wait(Entity entity, string reason)
    {
        _ = _waiting.Add(entity.Id);
        if (_warned.Add(entity.Id))
        {
            Log.Warn("Physics", $"{Describe(entity)}: its Joint {reason}; it is made when it can be");
        }
    }

    // The entity of the body an entity moves with: itself, or the nearest one above that has one.
    private BodyRecord? BodyOf(Entity entity, out Entity bodyEntity)
    {
        for (Entity up = entity; !up.IsNull; up = _ecs.GetParent(up))
        {
            if (_physics.RecordOf(up) is { } found)
            {
                bodyEntity = up;
                return found;
            }
        }

        bodyEntity = default;
        return null;
    }

    // The frame of an entity in the space of its body's entity (the locals between them composed, the body entity's own scale left out).
    private Trs InBodySpace(Entity entity, Entity bodyEntity)
    {
        Trs result = Trs.Identity;
        for (Entity up = entity; !up.IsNull && up != bodyEntity; up = _ecs.GetParent(up))
        {
            result = _ecs.TryGet(up, out Transform local) ? result.InWorldOf(local.ToTrs()) : result;
        }

        return result;
    }

    // A point and the unit axes of a frame in the world, from the exact pose the body has now: `anchor` is in the entity's space, `axis` is its axis (0 is X), and the frame's Y is the entity's own Y.
    private (Double3 Position, Vector3 AxisX, Vector3 AxisY) Frame(Entity entity, BodyRecord body, Entity bodyEntity, Vector3 anchor, Vector3 axis)
    {
        Trs inBody = InBodySpace(entity, bodyEntity);
        Vector3 scale = _ecs.ComputeWorldTransform(bodyEntity).Scale;
        Vector3 point = (Vector3)inBody.TransformPoint(anchor) * scale;
        Double3 position = body.CurrentPosition + Vector3.Transform(point, body.CurrentRotation);

        (Vector3 x, Vector3 y) = JointFrame.LocalAxes(axis);
        Quaternion toWorld = Quaternion.Concatenate(inBody.Rotation, body.CurrentRotation);
        return (position, Vector3.Normalize(Vector3.Transform(x, toWorld)), Vector3.Normalize(Vector3.Transform(y, toWorld)));
    }

    private void Make(Entity entity, in Joint joint)
    {
        BodyRecord? self = BodyOf(entity, out Entity selfEntity);
        if (self is null)
        {
            Wait(entity, "has no body (a Rigidbody and a Collider on its entity or above it)");
            return;
        }

        BodyRecord? other = null;
        Entity otherEntity = default;
        if (!joint.Connected.IsNull)
        {
            if (!_ecs.IsAlive(joint.Connected))
            {
                Wait(entity, $"is connected to entity {joint.Connected.Id}, which does not exist");
                return;
            }

            other = BodyOf(joint.Connected, out otherEntity);
            if (other is null)
            {
                Wait(entity, $"is connected to {Describe(joint.Connected)}, which has no body");
                return;
            }

            if (ReferenceEquals(other, self))
            {
                Wait(entity, "is connected to its own body");
                return;
            }
        }

        (Double3 position, Vector3 axisX, Vector3 axisY) = Frame(entity, self, selfEntity, joint.Anchor, joint.Axis);
        Double3 otherPosition = position;
        if (joint.ManualConnectedAnchor)
        {
            otherPosition = other is null
                ? (Double3)joint.ConnectedAnchor
                : Frame(joint.Connected, other, otherEntity, joint.ConnectedAnchor, Vector3.UnitX).Position;
        }

        var desc = new AjConstraintDesc
        {
            Kind = (int)joint.Kind,
            BodyA = other?.BodyId ?? unchecked((uint)JoltApi.InvalidBody),
            BodyB = self.BodyId,
            PositionA = Convert.ToJolt(otherPosition),
            AxisXA = Convert.ToJolt(axisX),
            AxisYA = Convert.ToJolt(axisY),
            PositionB = Convert.ToJolt(position),
            AxisXB = Convert.ToJolt(axisX),
            AxisYB = Convert.ToJolt(axisY),
            Limits = LimitsOf(in joint),
            Motor = MotorOf(in joint),
        };
        AjConstraint* native = JoltApi.ConstraintCreate(_physics.Native, &desc);
        if (native == null)
        {
            Log.Warn("Physics", $"{Describe(entity)}: Jolt could not make the Joint (kind {joint.Kind})");
            return;
        }

        var record = new JointRecord { Entity = entity, Applied = joint, Native = native, Self = self, Other = other };
        _records[entity.Id] = record;
        _ = (self.Joints ??= []).Add(entity);
        if (other is not null)
        {
            _ = (other.Joints ??= []).Add(entity);
        }

        _stepped = null;
        _ = _warned.Remove(entity.Id);
        if (!joint.CollideConnected && other is not null)
        {
            _physics.IgnoreCollisions(self, other);
            record.Ignored = true;
        }

        if (joint.Disabled || joint.Broken)
        {
            JoltApi.ConstraintSetEnabled(native, false);
            record.Enabled = false;
        }
    }

    private void UpdateInPlace(JointRecord record, in Joint joint)
    {
        Joint before = record.Applied;
        record.Applied = joint;
        if (!before.SameLimits(in joint))
        {
            AjConstraintLimits limits = LimitsOf(in joint);
            JoltApi.ConstraintSetLimits(record.Native, &limits);
        }

        if (!before.SameMotor(in joint))
        {
            AjConstraintMotor motor = MotorOf(in joint);
            JoltApi.ConstraintSetMotor(record.Native, &motor);
        }

        bool enabled = !joint.Disabled && !joint.Broken;
        if (enabled != record.Enabled)
        {
            JoltApi.ConstraintSetEnabled(record.Native, enabled);
            record.Enabled = enabled;
        }

        bool ignore = !joint.CollideConnected && record.Other is not null;
        if (ignore != record.Ignored && record.Other is not null)
        {
            if (ignore)
            {
                _physics.IgnoreCollisions(record.Self, record.Other);
            }
            else
            {
                _physics.AllowCollisions(record.Self, record.Other);
            }

            record.Ignored = ignore;
        }
    }

    // ---- What a component says, as the native layer wants it -----------------------------------------------------------------------

    private const float DegToRad = MathF.PI / 180;

    private static AjConstraintLimits LimitsOf(in Joint joint)
    {
        float pi = MathF.PI;
        var limits = new AjConstraintLimits
        {
            Min = -pi,
            Max = pi,
            SwingNormal = Math.Clamp(Convert.Limit(joint.SwingLimit), 0, 180) * DegToRad,
            SwingPlane = Math.Clamp(Convert.Limit(joint.SwingLimit2), 0, 180) * DegToRad,
            SpringFrequency = Math.Max(Convert.Limit(joint.LimitSpring), 0),
            SpringDamping = Math.Max(Convert.Limit(joint.LimitDamping), 0),
        };
        bool unlimited = joint.LowerLimit == 0 && joint.UpperLimit == 0;
        switch (joint.Kind)
        {
            case JointKind.Hinge:
            case JointKind.SwingTwist:
                if (!unlimited)
                {
                    limits.Min = Math.Clamp(Convert.Limit(joint.LowerLimit), -180, 180) * DegToRad;
                    limits.Max = Math.Clamp(Convert.Limit(joint.UpperLimit), -180, 180) * DegToRad;
                }

                break;

            case JointKind.Slider:
                limits.Min = -1e30f;
                limits.Max = 1e30f;
                if (!unlimited)
                {
                    limits.Min = Convert.Limit(joint.LowerLimit);
                    limits.Max = Convert.Limit(joint.UpperLimit);
                }

                break;

            case JointKind.Distance:
                limits.Min = unlimited ? 0 : Math.Max(Convert.Limit(joint.LowerLimit), 0);
                limits.Max = unlimited || joint.UpperLimit <= 0 ? -1 : Math.Max(Convert.Limit(joint.UpperLimit), limits.Min);
                break;

            case JointKind.SixDof:
                SetAxis(ref limits, 0, joint.MoveX, joint.LinearLower.X, joint.LinearUpper.X, 1);
                SetAxis(ref limits, 1, joint.MoveY, joint.LinearLower.Y, joint.LinearUpper.Y, 1);
                SetAxis(ref limits, 2, joint.MoveZ, joint.LinearLower.Z, joint.LinearUpper.Z, 1);
                SetAxis(ref limits, 3, joint.TurnX, joint.AngularLower.X, joint.AngularUpper.X, DegToRad);
                SetAxis(ref limits, 4, joint.TurnY, joint.AngularLower.Y, joint.AngularUpper.Y, DegToRad);
                SetAxis(ref limits, 5, joint.TurnZ, joint.AngularLower.Z, joint.AngularUpper.Z, DegToRad);
                break;

            default:
                break;
        }

        return limits;
    }

    private static void SetAxis(ref AjConstraintLimits limits, int axis, JointAxisMode mode, float lower, float upper, float unit)
    {
        limits.AxisMode[axis] = (byte)mode;
        limits.AxisMin[axis] = Convert.Limit(lower) * unit;
        limits.AxisMax[axis] = Convert.Limit(upper) * unit;
    }

    private static AjConstraintMotor MotorOf(in Joint joint)
    {
        // Turning (hinge, the twist of a swing-twist) is in degrees in the component and radians inside; a slider's is in metres.
        float unit = joint.Kind == JointKind.Slider ? 1 : DegToRad;
        return new AjConstraintMotor
        {
            Mode = joint.Kind is JointKind.Hinge or JointKind.Slider or JointKind.SwingTwist ? (int)joint.MotorMode : 0,
            Target = Convert.Limit(joint.MotorTarget) * unit,
            MaxForce = Math.Max(Convert.Limit(joint.MotorMaxForce), 0),
            SpringFrequency = Math.Max(Convert.Limit(joint.MotorFrequency), 0),
            SpringDamping = Math.Max(Convert.Limit(joint.MotorDamping), 0),
        };
    }

    // ---- Each step --------------------------------------------------------------------------------------------------------------

    /// <summary>After a step of <paramref name="deltaTime"/>: a joint that held more than it can (<see cref="Joint.BreakForce"/>, <see cref="Joint.BreakTorque"/>) breaks.</summary>
    public void AfterStep(float deltaTime)
    {
        if (_records.Count == 0 || !(deltaTime > 0))
        {
            return;
        }

        foreach (JointRecord record in _stepped ??= [.. _records.Values])
        {
            Joint joint = record.Applied;
            if (!record.Enabled || (joint.BreakForce <= 0 && joint.BreakTorque <= 0))
            {
                continue;
            }

            AjConstraintState state;
            if (!JoltApi.ConstraintGetState(record.Native, &state))
            {
                continue;
            }

            if ((joint.BreakForce > 0 && state.PositionImpulse / deltaTime > joint.BreakForce) || (joint.BreakTorque > 0 && state.RotationImpulse / deltaTime > joint.BreakTorque))
            {
                Break(record);
            }
        }
    }

    private void Break(JointRecord record)
    {
        JoltApi.ConstraintSetEnabled(record.Native, false);
        record.Enabled = false;
        record.Applied.Broken = true;
        if (_ecs.IsAlive(record.Entity) && _ecs.TryGet(record.Entity, out Joint joint))
        {
            joint.Broken = true;
            _ecs.Set(record.Entity, joint);
        }

        _broken.Add(record.Entity);
    }

    /// <summary>The joints that broke since the last call, in the order they did.</summary>
    public Entity[] TakeBroken()
    {
        if (_broken.Count == 0)
        {
            return [];
        }

        Entity[] result = [.. _broken];
        _broken.Clear();
        return result;
    }

    // ---- Reading ----------------------------------------------------------------------------------------------------------------

    /// <summary>The state of the constraint of the joint on <paramref name="entity"/>; false when it has none (no joint, or it waits for a body).</summary>
    public bool TryGetState(Entity entity, out JointState state)
    {
        state = default;
        AjConstraintState native;
        if (!_records.TryGetValue(entity.Id, out JointRecord? record) || !JoltApi.ConstraintGetState(record.Native, &native))
        {
            return false;
        }

        float step = _physics.StepSeconds;
        JointKind kind = record.Applied.Kind;
        bool turns = kind is JointKind.Hinge or JointKind.Cone or JointKind.SwingTwist;
        float unit = turns ? 180 / MathF.PI : 1;
        state = new JointState(kind, native.Value * unit, native.Velocity * unit, native.PositionImpulse / step, native.RotationImpulse / step, record.Applied.Broken);
        return true;
    }
}
