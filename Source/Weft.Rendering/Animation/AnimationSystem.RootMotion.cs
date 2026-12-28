using System.Collections.Generic;
using System.Numerics;
using Weft.Content.Animation;
using Weft.Core.Logging;
using Weft.Ecs;
using Weft.Reflection;

namespace Weft.Rendering.Animation;

public sealed partial class AnimationSystem
{
    private readonly List<(Entity Entity, RootStep Step)> _steps = [];

    // What the entity's component asks for, which goes before what a script asked for (SetRootMotion).
    private void FollowRootMotion(Entity entity, EntityAnimState state, uint model)
    {
        bool asked = _world.TryGet(entity, out RootMotion motion);
        if (state.Moves is { } before ? asked && (motion.Joint, motion.HeightInPose, motion.TurnsInPose) == (before.Joint, before.HeightInPose, before.TurnsInPose) : !asked)
        {
            return;
        }

        state.Moves = asked ? motion : null;
        state.MovesJoint = motion.Joint != 0 ? _models.Joints.NameOf(motion.Joint) ?? "" : "";
        state.ApplyRootMotion();
        if (asked && state.Path is null)
        {
            Log.Warn("Animation", $"{_models.PathOf(model) ?? "A model"} has no joint named '{state.MovesJoint}': its animation does not move {_world.GetName(entity) ?? entity.ToString()}");
        }
    }

    // Moves the entities whose clips move them, in the frame of the pose that the movement was taken out of. True when one has moved: the transforms below it are to be composed again.
    private bool MoveEntities()
    {
        bool moved = false;
        foreach ((Entity entity, RootStep step) in _steps)
        {
            if (!_world.IsAlive(entity) || !_world.TryGet(entity, out Transform at))
            {
                continue;
            }

            at = at.Rotation == default ? Transform.Identity : at; // as the transform system takes one that was never set
            at.Position += Vector3.Transform(step.Travel * at.Scale, at.Rotation);
            at.Rotation = AnimationPose.NormalizeSafe(at.Rotation * Quaternion.CreateFromAxisAngle(Vector3.UnitY, step.Turn));
            _world.Set(entity, at);
            moved = true;
        }

        _steps.Clear();
        return moved;
    }
}
