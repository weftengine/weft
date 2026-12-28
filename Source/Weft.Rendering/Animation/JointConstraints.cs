using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Weft.Content.Animation;
using Weft.Content.Import;

namespace Weft.Rendering.Animation;

/// <summary>
/// The constraints of a skeleton (<see cref="SkeletonAsset.Constraints"/>) for the joints of one skin, found by their names, with what they measure in its rest pose, and in the order in which each sees what the others have done. One
/// on a joint that the model does not have is left out. It holds nothing of a character: all that have the model share it.
/// </summary>
public sealed class JointConstraints
{
    private readonly record struct One(SkeletonConstraintKind Kind, int Joint, int Source, float Weight)
    {
        /// <summary>Twist: the bone, as what the source hangs from has it at rest, and how the source is turned there.</summary>
        public Vector3 SourceAxis { get; init; }
        public Quaternion SourceRest { get; init; }

        /// <summary>Twist: the same for the joint.</summary>
        public Vector3 JointAxis { get; init; }
        public Quaternion JointRest { get; init; }

        /// <summary>Follow: where the joint is and how it is turned in the space of the source at rest.</summary>
        public Vector3 Offset { get; init; }
        public Quaternion Turned { get; init; }

        /// <summary>Aim: the way to the source, as the joint has it at rest.</summary>
        public Vector3 Side { get; init; }
    }

    private readonly One[] _constraints;

    /// <summary>Finds the joints of <paramref name="constraints"/> in <paramref name="skin"/>.</summary>
    public JointConstraints(IReadOnlyList<SkeletonConstraint> constraints, SkinData skin)
    {
        ArgumentNullException.ThrowIfNull(constraints);
        ArgumentNullException.ThrowIfNull(skin);
        _constraints = Sorted([.. constraints.Select(constraint => Find(constraint, skin)).OfType<One>()], skin);
    }

    /// <summary>How many there are for the skin.</summary>
    public int Count => _constraints.Length;

    /// <summary>Moves the joints of <paramref name="pose"/>, once: a constraint that goes a part of the way goes farther each time. <paramref name="world"/> is room for a matrix for each joint: what is in it afterwards is not of use.</summary>
    public void Apply(AnimationPose pose, SkinData skin, Span<Matrix4x4> world)
    {
        ArgumentNullException.ThrowIfNull(pose);
        ArgumentNullException.ThrowIfNull(skin);
        foreach (ref readonly One one in _constraints.AsSpan())
        {
            int joint = one.Joint;
            pose.ComputeWorldMatrices(skin, world, one.Source);
            if (one.Kind == SkeletonConstraintKind.Twist)
            {
                Quaternion now = Quaternion.Conjugate(TurnOf(skin.ParentWorld(one.Source, world))) * TurnOf(world[one.Source]);
                Quaternion turn = now * Quaternion.Conjugate(one.SourceRest);
                float about = (turn.X * one.SourceAxis.X) + (turn.Y * one.SourceAxis.Y) + (turn.Z * one.SourceAxis.Z);
                float angle = 2f * MathF.Atan2(turn.W < 0f ? -about : about, MathF.Abs(turn.W)); // the short way: to half a turn on either side
                pose.Rotations[joint] = AnimationPose.NormalizeSafe(Quaternion.CreateFromAxisAngle(one.JointAxis, angle * one.Weight) * one.JointRest);
                continue;
            }

            Matrix4x4 source = world[one.Source];
            pose.ComputeWorldMatrices(skin, world, joint);
            Matrix4x4 parent = skin.ParentWorld(joint, world);
            if (one.Kind is SkeletonConstraintKind.Follow or SkeletonConstraintKind.FollowPosition && Matrix4x4.Invert(parent, out Matrix4x4 inParent))
            {
                Vector3 to = Vector3.Transform(Vector3.Transform(one.Offset, source), inParent);
                if (float.IsFinite(to.LengthSquared()))
                {
                    pose.Translations[joint] = Vector3.Lerp(pose.Translations[joint], to, one.Weight);
                }
            }

            if (one.Kind is SkeletonConstraintKind.Follow or SkeletonConstraintKind.FollowRotation)
            {
                Turn(pose, joint, Quaternion.Conjugate(TurnOf(parent)) * TurnOf(source) * one.Turned, one.Weight);
            }
            else if (one.Kind == SkeletonConstraintKind.Aim)
            {
                Quaternion turned = TurnOf(world[joint]);
                Quaternion turn = IkSolver.FromToRotation(Vector3.Transform(one.Side, turned), source.Translation - world[joint].Translation);
                Turn(pose, joint, Quaternion.Conjugate(TurnOf(parent)) * turn * turned, one.Weight);
            }
        }
    }

    private static void Turn(AnimationPose pose, int joint, Quaternion to, float weight)
    {
        Quaternion from = AnimationPose.NormalizeSafe(pose.Rotations[joint]);
        to = AnimationPose.NormalizeSafe(to);
        pose.Rotations[joint] = AnimationPose.NormalizeSafe(Quaternion.Slerp(from, Quaternion.Dot(from, to) < 0f ? -to : to, weight));
    }

    private static Quaternion TurnOf(in Matrix4x4 matrix) => JointPlace.Of(matrix).Rotation;

    private static One? Find(SkeletonConstraint constraint, SkinData skin)
    {
        int joint = skin.FindJoint(constraint.Joint);
        int source = skin.FindJoint(constraint.Source);
        if (joint < 0 || source < 0 || skin.IsInSubtree(source, joint)) // it can hang from it in this model alone
        {
            return null;
        }

        var one = new One(constraint.Kind, joint, source, constraint.Weight);
        ReadOnlySpan<Matrix4x4> rest = skin.RestMatrices;
        Vector3 way = rest[source].Translation - rest[joint].Translation;
        switch (constraint.Kind)
        {
            case SkeletonConstraintKind.Twist:
                // The bone is the line between the two, which lie on it: a hand and the twist joint before it, or an upper arm and the one after it. When they are at one place it is that of the source.
                if (!IsLong(way, rest[source].Translation))
                {
                    way = skin.IsInSubtree(joint, source) ? BoneOf(source, skin) : rest[source].Translation - skin.ParentWorld(source, rest).Translation;
                }

                if (!IsLong(way, rest[source].Translation))
                {
                    return null;
                }

                Quaternion aboveSource = TurnOf(skin.ParentWorld(source, rest));
                Quaternion aboveJoint = TurnOf(skin.ParentWorld(joint, rest));
                way = Vector3.Normalize(way);
                return one with
                {
                    SourceAxis = Vector3.Transform(way, Quaternion.Conjugate(aboveSource)),
                    SourceRest = AnimationPose.NormalizeSafe(Quaternion.Conjugate(aboveSource) * TurnOf(rest[source])),
                    JointAxis = Vector3.Transform(way, Quaternion.Conjugate(aboveJoint)),
                    JointRest = AnimationPose.NormalizeSafe(Quaternion.Conjugate(aboveJoint) * TurnOf(rest[joint])),
                };
            case SkeletonConstraintKind.Aim:
                return IsLong(way, rest[source].Translation) ? one with { Side = Vector3.Transform(Vector3.Normalize(way), Quaternion.Conjugate(TurnOf(rest[joint]))) } : null;
            default:
                return Matrix4x4.Invert(rest[source], out Matrix4x4 inSource)
                    ? one with { Offset = Vector3.Transform(rest[joint].Translation, inSource), Turned = Quaternion.Conjugate(TurnOf(rest[source])) * TurnOf(rest[joint]) }
                    : null;
        }
    }

    // Whether there is a way at all, more than what is left of a float so far from the middle.
    private static bool IsLong(Vector3 way, Vector3 at) => way.Length() > 1e-4f * MathF.Max(at.Length(), 1e-3f);

    // Along the bone that begins at a joint: to the farthest of those that hang from it, which for an arm is the elbow and not a helper.
    private static Vector3 BoneOf(int joint, SkinData skin)
    {
        ReadOnlySpan<Matrix4x4> rest = skin.RestMatrices;
        Vector3 longest = Vector3.Zero;
        for (int i = 0; i < skin.Joints.Length; i++)
        {
            if (skin.Joints[i].ParentIndex == joint && rest[i].Translation - rest[joint].Translation is var way && way.LengthSquared() > longest.LengthSquared())
            {
                longest = way;
            }
        }

        return longest;
    }

    // What moves the source of a constraint, or what its joint hangs from, comes before it, and those of one joint in the order they were written in. Those that go round in a circle do so in the order they were written in.
    private static One[] Sorted(One[] constraints, SkinData skin)
    {
        int count = constraints.Length;
        var waits = new int[count]; // for how many others
        for (int i = 0; i < count; i++)
        {
            for (int j = 0; j < count; j++)
            {
                waits[i] += IsBefore(j, i) ? 1 : 0;
            }
        }

        var sorted = new One[count];
        for (int at = 0; at < count; at++)
        {
            int next = Array.IndexOf(waits, 0);
            next = next >= 0 ? next : Array.FindIndex(waits, static left => left > 0);
            sorted[at] = constraints[next];
            waits[next] = int.MinValue / 2;
            for (int i = 0; i < count; i++)
            {
                waits[i] -= waits[i] > 0 && IsBefore(next, i) ? 1 : 0;
            }
        }

        return sorted;

        bool IsBefore(int first, int second) =>
            first != second && (constraints[first].Joint == constraints[second].Joint ? first < second : skin.IsInSubtree(constraints[second].Source, constraints[first].Joint) || skin.IsInSubtree(constraints[second].Joint, constraints[first].Joint));
    }
}
