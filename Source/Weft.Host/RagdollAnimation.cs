using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using Weft.Content.Animation;
using Weft.Ecs;
using Weft.Physics;
using Weft.Reflection;
using Weft.Rendering;
using Weft.Rendering.Animation;

namespace Weft.Host;

/// <summary>
/// Connects the physics ragdolls to the animation system: each frame the animation gives a ragdoll the pose it made (<see cref="PhysicsWorld.SetRagdollAnimationPose"/>) and takes the pose of the ragdoll's bodies back
/// (<see cref="PhysicsWorld.TryGetRagdollPose"/>) to put the joints they move where the bodies are, by the weight the ragdoll's blend has. It also gives an entity that has a <see cref="Ragdoll"/> and a model an
/// <see cref="Animator"/> when it has none, since only animated entities have their skin matrices made.
/// </summary>
internal sealed class RagdollAnimation : IPoseModifier
{
    private readonly PhysicsWorld _physics;
    private readonly World _world;
    private readonly HashSet<ulong> _pending = [];
    private readonly List<RagdollJointPose> _poses = [];
    private readonly List<JointWorldOverride> _overrides = [];
    private Matrix4x4[] _final = [];

    public RagdollAnimation(PhysicsWorld physics, World world)
    {
        _physics = physics;
        _world = world;
        foreach (ObserverEvent trigger in new[] { ObserverEvent.OnAdd, ObserverEvent.OnSet })
        {
            _ = world.AddObserver<Ragdoll>($"RagdollAnimator{trigger}", trigger, (Entity entity, ref Ragdoll _) => _pending.Add(entity.Id));
            _ = world.AddObserver<ModelRenderer>($"RagdollModel{trigger}", trigger, (Entity entity, ref ModelRenderer _) => _pending.Add(entity.Id));
        }

        using Query<Ragdoll> ragdolls = world.Query<Ragdoll>();
        ragdolls.Each((Entity entity, ref Ragdoll _) => _pending.Add(entity.Id));
    }

    public void BeginFrame()
    {
        if (_pending.Count == 0)
        {
            return;
        }

        ulong[] ids = [.. _pending];
        _pending.Clear();
        Array.Sort(ids);
        foreach (ulong id in ids)
        {
            var entity = new Entity(id);
            if (_world.IsAlive(entity) && _world.Has<Ragdoll>(entity) && _world.Has<ModelRenderer>(entity) && !_world.Has<Animator>(entity))
            {
                _world.Set(entity, new Animator { Clip = -1, Speed = 1, Loop = true, Playing = true });
            }
        }
    }

    public bool Wants(Entity entity) => _physics.HasRagdoll(entity);

    public void Modify(Entity entity, SkinData skin, AnimationPose pose, ReadOnlySpan<Matrix4x4> joints, float deltaSeconds)
    {
        _physics.SetRagdollAnimationPose(entity, joints, deltaSeconds);
        if (!_physics.TryGetRagdollPose(entity, _poses, out float weight))
        {
            return;
        }

        _overrides.Clear();
        foreach (RagdollJointPose joint in _poses)
        {
            _overrides.Add(new JointWorldOverride(joint.Joint, joint.Position, joint.Rotation));
        }

        if (_final.Length < joints.Length)
        {
            _final = new Matrix4x4[joints.Length];
        }

        pose.ApplyWorldOverrides(skin, CollectionsMarshal.AsSpan(_overrides), weight, joints, _final);
    }
}
