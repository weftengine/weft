using System.Numerics;
using Weft.Content.Animation;
using Weft.Reflection;

namespace Weft.Rendering.Animation;

public sealed partial class AnimationSystem
{
    /// <summary>The gravity that what swings on the characters feels (<see cref="SkeletonAsset.Springs"/>), in metres per second squared: that of the physics, in a game.</summary>
    public Vector3 Gravity { get; set; } = new(0f, -9.81f, 0f);

    /// <summary>
    /// Has the hair, the tail and all else that swings on <paramref name="entity"/> hang still at once, where the animation has it: for a cut to another place that is near by. What is put more than a metre away does so by itself.
    /// </summary>
    [Method]
    public void ResetSprings(Entity entity)
    {
        if (IsValidEntity(entity) && _states.TryGetValue(entity.Id, out EntityAnimState? state))
        {
            state.Springs?.Reset();
        }
    }

    private void Swing(EntityAnimState state, JointSprings? springs, AnimationPose pose, float deltaSeconds)
    {
        if (springs is null)
        {
            state.Springs = null;
            return;
        }

        if (!ReferenceEquals(state.Springs?.Springs, springs))
        {
            state.Springs = new SpringMotion(springs);
        }

        state.Springs!.Update(pose, state.Skin, state.WorldScratch, _world.ComputeWorldTransform(state.Entity), Gravity, deltaSeconds);
    }
}
