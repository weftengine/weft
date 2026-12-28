using System;
using System.Numerics;
using Weft.Content.Animation;
using Weft.Ecs;
using Weft.Reflection;

namespace Weft.Rendering.Animation;

/// <summary>
/// Changes the pose of an animated entity after its clips, graph and IK made it and before its skinning matrices are made (<see cref="AnimationSystem.PoseModifier"/>). The physics ragdoll is one: it takes the
/// pose of the skeleton the animation made (to start from, to follow, to be driven towards) and puts the joints where its bodies are (<see cref="AnimationPose.ApplyWorldOverrides"/>). The constraints of the skeleton come after it: a twist joint goes by the hand that it has moved.
/// </summary>
public interface IPoseModifier
{
    /// <summary>Called at the start of each <see cref="AnimationSystem.Update"/>, before any entity is looked at: the place to add what an entity needs to be animated (an <c>Animator</c>).</summary>
    void BeginFrame() { }

    /// <summary>Whether <see cref="Modify"/> is to be called for <paramref name="entity"/> (asked each frame for each animated entity: answer cheaply).</summary>
    bool Wants(Entity entity);

    /// <summary>
    /// Called for an entity <see cref="Wants"/> said yes to. <paramref name="pose"/> is a copy of the pose the animation made, which may be changed; <paramref name="joints"/> are the model-space matrices of the pose
    /// the animation made (one for each joint of <paramref name="skin"/>), valid during the call; <paramref name="deltaSeconds"/> is the game time of the frame.
    /// </summary>
    void Modify(Entity entity, SkinData skin, AnimationPose pose, ReadOnlySpan<Matrix4x4> joints, float deltaSeconds);
}
