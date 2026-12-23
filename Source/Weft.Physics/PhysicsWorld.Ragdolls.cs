using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Native.Jolt;
using Weft.Reflection;
using JoltApi = Weft.Native.Jolt.Jolt;

namespace Weft.Physics;

// Ragdolls: the bodies of the Ragdoll components (RagdollSync) as the world and the scripts see them.
public sealed unsafe partial class PhysicsWorld
{
    /// <summary>How many ragdolls (entities with a <see cref="Ragdoll"/> whose model has one) the world has made.</summary>
    public int RagdollCount => _ragdolls.Count;

    /// <summary>How many bodies the ragdolls have in the world now (the parts of the ones that are simulated or have hitboxes).</summary>
    public int RagdollBodyCount => _ragdolls.BodyCount;

    // A part's body: found by queries and events (its record names the ragdoll's entity), and by nothing that goes by entity (a ragdoll's entity may have a body of its own).
    internal void RegisterPart(BodyRecord record) => _byBodyId[record.BodyId] = record;

    internal void UnregisterPart(BodyRecord record)
    {
        _byBodyId.Remove(record.BodyId);
        _lastActive.Remove(record.BodyId);
    }

    // The bodies of an entity's ragdoll went: the contacts of it that were told of end, unless the entity has a body that still touches.
    internal void PartsGone(Entity entity)
    {
        if (!_byEntity.ContainsKey(entity.Id))
        {
            EndContactsOf(entity);
        }
    }

    // Whether an entity has something in the world that touches things: a body, or the parts of a ragdoll.
    private bool HasPresence(Entity entity) => _byEntity.ContainsKey(entity.Id) || _ragdolls.HasBodies(entity);

    /// <summary>Whether the entity has a <see cref="Ragdoll"/> whose model's ragdoll was found.</summary>
    public bool HasRagdoll(Entity entity) => _ragdolls.Has(entity);

    /// <summary>
    /// Gives the ragdoll of <paramref name="entity"/> the pose the animation put the skeleton in: every joint's matrix in the model's space, in the order of the skin, and the seconds since the last time. The animation system
    /// calls it each frame for an entity that has a ragdoll (the host connects them). Does nothing when the entity has none.
    /// </summary>
    public void SetRagdollAnimationPose(Entity entity, ReadOnlySpan<Matrix4x4> joints, float deltaSeconds)
    {
        ThrowIfDisposed();
        _ragdolls.SetAnimationPose(entity, joints, deltaSeconds);
    }

    /// <summary>
    /// Where the ragdoll of <paramref name="entity"/> puts the joints of the skeleton, in the model's space (<paramref name="into"/> is cleared and filled, a parent before its children), and how much of it the skin takes:
    /// <paramref name="weight"/> goes from 0 (the animation) to 1 (the bodies) over <see cref="Ragdoll.BlendTime"/> when the mode changes, and back. False when the entity has no ragdoll or none of it is simulated.
    /// </summary>
    public bool TryGetRagdollPose(Entity entity, List<RagdollJointPose> into, out float weight)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(into);
        return _ragdolls.TryGetPose(entity, into, out weight);
    }

    /// <summary>The names of the joints that have a part in the ragdoll of <paramref name="entity"/>, parents first (empty when it has none).</summary>
    public IReadOnlyList<string> RagdollParts(Entity entity) => _ragdolls.PartNames(entity);

    /// <summary>How far the skin of <paramref name="entity"/> has gone from the animation to the bodies: 0 to 1.</summary>
    public float RagdollWeight(Entity entity) => _ragdolls.WeightOf(entity);

    /// <summary>
    /// Sets the mode of the ragdoll of <paramref name="entity"/> (<c>"off"</c>, <c>"simulated"</c> or <c>"powered"</c>), adding the <see cref="Ragdoll"/> component when there is none. The skin blends over
    /// the component's <see cref="Ragdoll.BlendTime"/>.
    /// </summary>
    [Method(Name = "ragdoll")]
    public void SetRagdoll(Entity entity, string mode)
    {
        ThrowIfDisposed();
        if (!_ecs.IsAlive(entity))
        {
            throw new ValueException($"entity {entity.Id} does not exist");
        }

        RagdollMode parsed = mode switch
        {
            "off" => RagdollMode.Off,
            "simulated" => RagdollMode.Simulated,
            "powered" => RagdollMode.Powered,
            _ => throw new ValueException($"a ragdoll mode is \"off\", \"simulated\" or \"powered\", not \"{mode}\""),
        };
        Ragdoll component = _ecs.TryGet(entity, out Ragdoll existing) ? existing : default;
        component.Mode = parsed;
        _ecs.Set(entity, component);
    }

    /// <summary>
    /// Pushes the part of the ragdoll of <paramref name="entity"/> that moves with the skeleton joint <paramref name="joint"/> with an impulse (newton seconds): through its centre of mass, or at the world point
    /// <paramref name="point"/> when one is given, which also turns it. False when the entity has no such part or its ragdoll has no bodies (a kinematic one is not pushed).
    /// </summary>
    [Method(Name = "apply_ragdoll_impulse")]
    public bool ApplyRagdollImpulse(Entity entity, string joint, Vector3 impulse, Double3? point = null)
    {
        ThrowIfDisposed();
        if (_ragdolls.PartOf(entity, joint) is not { } part || part.Motion != MotionKind.Dynamic)
        {
            return false;
        }

        JoltApi.BodyActivate(_native, part.BodyId);
        JoltApi.BodyAddImpulse(_native, part.BodyId, Convert.ToJolt(impulse));
        if (point is { } at)
        {
            AjRVec3 position;
            AjQuat rotation;
            JoltApi.BodyGetPose(_native, part.BodyId, &position, &rotation);
            Vector3 arm = (Vector3)(at - Convert.FromJolt(position));
            JoltApi.BodyAddTorque(_native, part.BodyId, Convert.ToJolt(Vector3.Cross(arm, impulse) / _step)); // a torque lasts one step: its impulse is the torque times the step
        }

        return true;
    }

    /// <summary>
    /// Where the part of the ragdoll of <paramref name="entity"/> that moves with the skeleton joint <paramref name="joint"/> is now, in the world, as a table <c>{ joint, position, rotation, linear_velocity,
    /// angular_velocity, simulated }</c>, or nil when the entity has no such part or its ragdoll has no bodies.
    /// </summary>
    [Method(Name = "get_ragdoll_part")]
    public ScriptTable? GetRagdollPart(Entity entity, string joint)
    {
        ThrowIfDisposed();
        if (_ragdolls.PartOf(entity, joint) is not { } part)
        {
            return null;
        }

        AjRVec3 position;
        AjQuat rotation;
        JoltApi.BodyGetPose(_native, part.BodyId, &position, &rotation);
        return new ScriptRecord()
            .With("joint", Value.String(joint))
            .With("position", Value.Vector((Vector3)Convert.FromJolt(position)))
            .With("rotation", Value.Quat(Convert.FromJolt(rotation)))
            .With("linear_velocity", Value.Vector(Convert.FromJolt(JoltApi.BodyGetLinearVelocity(_native, part.BodyId))))
            .With("angular_velocity", Value.Vector(Convert.FromJolt(JoltApi.BodyGetAngularVelocity(_native, part.BodyId))))
            .With("simulated", Value.Bool(part.Motion == MotionKind.Dynamic));
    }

    /// <summary>The world pose and the linear velocity of the part of <paramref name="entity"/>'s ragdoll that moves with <paramref name="joint"/>; false when there is none.</summary>
    public bool TryGetRagdollPart(Entity entity, string joint, out Double3 position, out Quaternion rotation, out Vector3 velocity)
    {
        ThrowIfDisposed();
        position = default;
        rotation = Quaternion.Identity;
        velocity = default;
        if (_ragdolls.PartOf(entity, joint) is not { } part)
        {
            return false;
        }

        AjRVec3 p;
        AjQuat q;
        JoltApi.BodyGetPose(_native, part.BodyId, &p, &q);
        position = Convert.FromJolt(p);
        rotation = Convert.FromJolt(q);
        velocity = Convert.FromJolt(JoltApi.BodyGetLinearVelocity(_native, part.BodyId));
        return true;
    }
}
