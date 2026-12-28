using System.Numerics;

namespace Weft.Content.Animation;

/// <summary>
/// A joint that swings with all that hangs from it, on every character that has the skeleton: a ponytail, a tail, a cape, an antenna. It swings about the pose that the animation gives it, and comes to rest there.
/// </summary>
/// <param name="Joint">The first joint that swings. A spring on one farther down says how it goes on from there.</param>
/// <param name="Frequency">How fast it swings, in times per second: a small number is long, heavy hair, a large one a stiff antenna.</param>
/// <param name="Damping">How soon it comes to rest: 0 swings on and on, 1 goes back without swinging.</param>
/// <param name="Gravity">How much of its weight it feels when the body leans: 0 is nothing. Standing as in the rest pose, it hangs as it was made, whatever this is.</param>
/// <param name="Radius">How thick it is for the colliders of the skeleton, in metres.</param>
/// <param name="LimitDegrees">How far each joint turns from the animation at most; 0 is no limit.</param>
/// <param name="Tip">Where the last joint ends, in metres along its own axes. Zero has it go on as the bone before it does.</param>
public sealed record SkeletonSpring(string Joint, float Frequency = 3f, float Damping = 0.3f, float Gravity = 1f, float Radius = 0.02f, float LimitDegrees = 0f, Vector3 Tip = default)
{
    /// <summary>The least and the most that <see cref="Frequency"/> can be.</summary>
    public const float LeastFrequency = 0.1f;

    /// <inheritdoc cref="LeastFrequency"/>
    public const float MostFrequency = 30f;
}

/// <summary>What the springs of a skeleton (<see cref="SkeletonSpring"/>) do not go through: a sphere on a joint, or a capsule.</summary>
/// <param name="Joint">The joint it is on. One that swings itself stops nothing.</param>
/// <param name="Radius">How thick it is, in metres.</param>
/// <param name="Position">Where the middle of the sphere is, or the middle of one end of the capsule, in metres along the axes of the joint.</param>
/// <param name="End">The middle of the other end of the capsule; null for a sphere.</param>
public sealed record SkeletonCollider(string Joint, float Radius, Vector3 Position = default, Vector3? End = null);
