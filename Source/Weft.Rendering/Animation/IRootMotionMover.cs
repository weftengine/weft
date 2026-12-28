using System.Numerics;
using Weft.Content.Animation;
using Weft.Core.Numerics;
using Weft.Reflection;

namespace Weft.Rendering.Animation;

/// <summary>
/// Moves the entities with a <see cref="RootMotion"/> that something else than their transform moves (<see cref="AnimationSystem.RootMotionMover"/>): the host's gives the movement to the character controller or the navigation agent of
/// the entity, so that walls stop it. Without one, the animation moves the transform of every entity.
/// </summary>
public interface IRootMotionMover
{
    /// <summary>What the clips may move of <paramref name="entity"/>; the rest stays in the pose (asked each frame for each entity with a <see cref="RootMotion"/>: answer cheaply).</summary>
    RootMotionParts PartsOf(Entity entity);

    /// <summary>Where <paramref name="entity"/> is once it has done all that <see cref="Move"/> was called for; <paramref name="position"/> is where its transform has it.</summary>
    Double3 PlaceOf(Entity entity, Double3 position) => position;

    /// <summary>
    /// Moves <paramref name="entity"/> by <paramref name="travel"/>, in world space. False leaves it to the animation, which then moves the transform. The transform is turned by the animation in both cases; what keeps a rotation of its
    /// own is to be turned here by <paramref name="turn"/>, which goes on the right of the entity's rotation.
    /// </summary>
    bool Move(Entity entity, Vector3 travel, Quaternion turn, float deltaSeconds);
}
