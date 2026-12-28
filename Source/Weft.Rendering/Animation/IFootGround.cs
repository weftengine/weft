using System.Numerics;
using Weft.Core.Numerics;
using Weft.Reflection;

namespace Weft.Rendering.Animation;

/// <summary>What a foot stands on (<see cref="IFootGround"/>).</summary>
/// <param name="On">The entity that is the ground there, which may move; none for ground that is no entity.</param>
/// <param name="Point">Where the ground is, in the world.</param>
/// <param name="Normal">Which way it faces.</param>
public readonly record struct FootGround(Entity On, Double3 Point, Vector3 Normal);

/// <summary>
/// Finds the ground for the feet of the characters with a <see cref="FootIk"/> (<see cref="AnimationSystem.FootGround"/>): the host's asks the physics. Without one, feet stay where the animation has them.
/// </summary>
public interface IFootGround
{
    /// <summary>Whether <paramref name="entity"/> stands or walks on something: the feet of one that jumps, swims or lies about are left to its animation.</summary>
    bool IsOnGround(Entity entity);

    /// <summary>The first ground from <paramref name="from"/> along <paramref name="down"/> (a unit vector) that is not a part of <paramref name="entity"/>, in the physics layers <paramref name="layers"/> (0 for all of them).</summary>
    bool TryFind(Entity entity, Double3 from, Vector3 down, float distance, uint layers, out FootGround ground);
}
