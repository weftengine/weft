namespace Weft.Content.Animation;

/// <summary>What a joint does with another one, its source (<see cref="SkeletonConstraint"/>). All of it is measured from the pose that the model rests in, where it changes nothing.</summary>
public enum SkeletonConstraintKind
{
    /// <summary>The joint takes a share of the turn of the source about the bone they are on: the twist joint of a forearm that of the hand, so that the skin of the wrist does not wring.</summary>
    Twist,

    /// <summary>The joint moves and turns along with the source, as if it hung from it.</summary>
    Follow,

    /// <summary>The joint turns as far as the source does, and stays in its place.</summary>
    FollowRotation,

    /// <summary>The joint moves along with the source, and is turned as the animation has it.</summary>
    FollowPosition,

    /// <summary>The joint keeps the side pointed at the source that points at it in the rest pose: the two halves of a piston at each other.</summary>
    Aim,
}

/// <summary>
/// A joint that is moved by another one of its skeleton, on every character that has it, after all the animation of a frame. What the animation says about the joint counts only as far as <paramref name="Weight"/> leaves it.
/// </summary>
/// <param name="Joint">The joint that is moved.</param>
/// <param name="Kind">What it does.</param>
/// <param name="Source">The joint that it goes by. Not itself, nor one that hangs from it.</param>
/// <param name="Weight">
/// How much, 0 to 1. For <see cref="SkeletonConstraintKind.Twist"/> it is the share of the turn, which can be against it, down to -1: a twist joint at the shoulder, below the upper arm, takes back what the arm turns there.
/// </param>
public sealed record SkeletonConstraint(string Joint, SkeletonConstraintKind Kind, string Source, float Weight = 1f)
{
    /// <summary>The least that <see cref="Weight"/> can be for <paramref name="kind"/>.</summary>
    public static float LeastWeight(SkeletonConstraintKind kind) => kind == SkeletonConstraintKind.Twist ? -1f : 0f;
}
