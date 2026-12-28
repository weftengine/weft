using System;
using System.Numerics;
using Weft.Content.Animation;

namespace Weft.Rendering.Animation;

/// <summary>
/// Analytical inverse kinematics solvers operating on <see cref="AnimationPose"/> in model space.
/// </summary>
public static class IkSolver
{
    /// <summary>Returns the shortest-arc unit quaternion rotating <paramref name="from"/> onto <paramref name="to"/>.</summary>
    public static Quaternion FromToRotation(Vector3 from, Vector3 to)
    {
        float fromLenSq = from.LengthSquared();
        float toLenSq = to.LengthSquared();
        if (fromLenSq < 1e-12f || toLenSq < 1e-12f)
        {
            return Quaternion.Identity;
        }

        Vector3 f = from / MathF.Sqrt(fromLenSq);
        Vector3 t = to / MathF.Sqrt(toLenSq);
        float dot = Vector3.Dot(f, t);

        if (dot >= 0.999999f)
        {
            return Quaternion.Identity;
        }

        if (dot <= -0.999999f)
        {
            Vector3 ortho = MathF.Abs(f.X) < 0.9f ? Vector3.UnitX : Vector3.UnitY;
            Vector3 axis = Vector3.Normalize(Vector3.Cross(f, ortho));
            return Quaternion.CreateFromAxisAngle(axis, MathF.PI);
        }

        Vector3 c = Vector3.Cross(f, t);
        var q = new Quaternion(c.X, c.Y, c.Z, 1f + dot);
        return AnimationPose.NormalizeSafe(q);
    }

    /// <summary>
    /// Solves two-bone analytical IK for <paramref name="rootIndex"/> -> <paramref name="midIndex"/> -> <paramref name="tipIndex"/>
    /// toward <paramref name="targetPosition"/> with pole hint <paramref name="polePosition"/>. The middle joint is below the root and the tip below the middle; joints between them (the twist bones of a rig) keep their local
    /// transforms and go with the bone they are in. False, and the pose as it was, when the joints are not such a chain or the bones have no length.
    /// </summary>
    public static bool SolveTwoBone(
        AnimationPose pose,
        SkinData skin,
        int rootIndex,
        int midIndex,
        int tipIndex,
        Vector3 targetPosition,
        Vector3 polePosition,
        float weight = 1f)
    {
        ArgumentNullException.ThrowIfNull(pose);
        ArgumentNullException.ThrowIfNull(skin);

        int n = skin.Joints.Length;
        if (rootIndex < 0 || rootIndex >= n || midIndex < 0 || midIndex >= n || tipIndex < 0 || tipIndex >= n)
        {
            return false;
        }

        if (!IsChain(skin, rootIndex, midIndex, tipIndex))
        {
            return false;
        }

        if (!IsFinite(targetPosition) || !IsFinite(polePosition))
        {
            return false;
        }

        float w = float.IsFinite(weight) ? Math.Clamp(weight, 0f, 1f) : 0f;
        if (w <= 0f)
        {
            return false;
        }

        Span<Matrix4x4> world = n <= 256 ? stackalloc Matrix4x4[n] : new Matrix4x4[n];
        pose.ComputeWorldMatrices(skin, world, tipIndex);

        Vector3 a = world[rootIndex].Translation;
        Vector3 b = world[midIndex].Translation;
        Vector3 c = world[tipIndex].Translation;

        float l1 = (b - a).Length();
        float l2 = (c - b).Length();
        if (l1 < 1e-5f || l2 < 1e-5f)
        {
            return false;
        }

        Vector3 toTarget = targetPosition - a;
        float dist = toTarget.Length();
        Vector3 dir = dist > 1e-5f ? toTarget / dist : Vector3.UnitZ;

        float minD = MathF.Abs(l1 - l2) + 1e-4f;
        float maxD = (l1 + l2) - 1e-4f;
        float d = maxD > minD ? Math.Clamp(dist, minD, maxD) : minD;

        float cosAlpha = Math.Clamp(((l1 * l1) + (d * d) - (l2 * l2)) / (2f * l1 * d), -1f, 1f);
        float alpha = MathF.Acos(cosAlpha);

        Vector3 bendDir = ProjectOrthogonal(polePosition - a, dir);
        if (bendDir.LengthSquared() < 1e-8f)
        {
            bendDir = ProjectOrthogonal(b - a, dir);
        }

        if (bendDir.LengthSquared() < 1e-8f)
        {
            Vector3 fallback = MathF.Abs(dir.X) < 0.9f ? Vector3.UnitX : Vector3.UnitY;
            bendDir = Vector3.Cross(dir, fallback);
        }

        bendDir = Vector3.Normalize(bendDir);

        Vector3 desiredB = a + (dir * (l1 * MathF.Cos(alpha))) + (bendDir * (l1 * MathF.Sin(alpha)));
        Vector3 desiredC = a + (dir * d);

        Quaternion qRootParent = ExtractRotation(skin.ParentWorld(rootIndex, world));
        Quaternion qRootWorld = ExtractRotation(world[rootIndex]);
        Quaternion qMidWorld = ExtractRotation(world[midIndex]);

        Quaternion qRootDelta = FromToRotation(b - a, desiredB - a);
        Quaternion qRootWorldNew = AnimationPose.NormalizeSafe(qRootDelta * qRootWorld);
        Quaternion qRootLocalNew = AnimationPose.NormalizeSafe(Quaternion.Inverse(qRootParent) * qRootWorldNew);

        Vector3 curMidToTip = Vector3.Transform(c - b, qRootDelta);
        Quaternion qMidDelta = FromToRotation(curMidToTip, desiredC - desiredB);
        Quaternion qMidWorldAfterRoot = AnimationPose.NormalizeSafe(qRootDelta * qMidWorld);
        Quaternion qMidWorldNew = AnimationPose.NormalizeSafe(qMidDelta * qMidWorldAfterRoot);
        Quaternion qMidParentNew = qRootDelta * ExtractRotation(skin.ParentWorld(midIndex, world));
        Quaternion qMidLocalNew = AnimationPose.NormalizeSafe(Quaternion.Inverse(qMidParentNew) * qMidWorldNew);

        pose.Rotations[rootIndex] = SlerpShortest(pose.Rotations[rootIndex], qRootLocalNew, w);
        pose.Rotations[midIndex] = SlerpShortest(pose.Rotations[midIndex], qMidLocalNew, w);
        return true;
    }

    /// <summary>
    /// Bends a chain of any number of joints so that its last one is at <paramref name="target"/>, or as near as it gets: a tail, a trunk, a spine. The bones keep their lengths, and turn as little as they have to.
    /// </summary>
    /// <param name="pose">The pose.</param>
    /// <param name="skin">The skeleton.</param>
    /// <param name="chain">The joints from the first that turns to the one that reaches: each is below the one before it, with others between them or not.</param>
    /// <param name="target">Where to, in the space of the model.</param>
    /// <param name="weight">How much of it: 0 to 1.</param>
    /// <param name="pole">Which way a chain that is straight bends: towards this point.</param>
    /// <returns>False, and the pose as it was, for joints that are no such chain or have no length.</returns>
    public static bool SolveChain(AnimationPose pose, SkinData skin, ReadOnlySpan<int> chain, Vector3 target, float weight = 1f, Vector3? pole = null)
    {
        ArgumentNullException.ThrowIfNull(pose);
        ArgumentNullException.ThrowIfNull(skin);
        const int MostRounds = 32;
        int n = skin.Joints.Length;
        int count = chain.Length;
        float w = float.IsFinite(weight) ? Math.Clamp(weight, 0f, 1f) : 0f;
        if (count < 2 || count > n || w <= 0f || !IsFinite(target))
        {
            return false;
        }

        for (int i = 0; i < count; i++)
        {
            if ((uint)chain[i] >= (uint)n || (i > 0 && (chain[i] == chain[i - 1] || !skin.IsInSubtree(chain[i], chain[i - 1]))))
            {
                return false;
            }
        }

        Span<Matrix4x4> world = n <= 256 ? stackalloc Matrix4x4[n] : new Matrix4x4[n];
        pose.ComputeWorldMatrices(skin, world, chain[count - 1]);
        Span<Vector3> now = count <= 64 ? stackalloc Vector3[count] : new Vector3[count];
        Span<float> lengths = count <= 64 ? stackalloc float[count] : new float[count];
        float reach = 0f;
        for (int i = 0; i < count; i++)
        {
            now[i] = world[chain[i]].Translation;
            lengths[i] = i > 0 ? Vector3.Distance(now[i], now[i - 1]) : 0f;
            reach += lengths[i];
        }

        if (!(reach > 1e-5f) || !float.IsFinite(reach))
        {
            return false;
        }

        Vector3 root = now[0];
        Vector3 way = target - root;
        float distance = way.Length();
        Vector3 along = distance > 1e-5f * reach ? way / distance : Vector3.UnitY;
        if (distance >= reach)
        {
            for (int i = 1; i < count; i++)
            {
                now[i] = now[i - 1] + (along * lengths[i]); // it cannot get there: straight towards it
            }
        }
        else
        {
            Begin(now, along, distance, reach, pole);
            for (int round = 0; round < MostRounds; round++)
            {
                // From the end to the start, and back: each joint is put at the length of its bone from the one before.
                now[count - 1] = target;
                for (int i = count - 2; i >= 0; i--)
                {
                    now[i] = now[i + 1] + (Direction(now[i] - now[i + 1], -along) * lengths[i + 1]);
                }

                now[0] = root;
                for (int i = 1; i < count; i++)
                {
                    now[i] = now[i - 1] + (Direction(now[i] - now[i - 1], along) * lengths[i]);
                }

                if (Vector3.DistanceSquared(now[count - 1], target) < 1e-8f * reach * reach)
                {
                    break;
                }
            }
        }

        Quaternion above = Quaternion.Identity; // how the bone before has turned
        for (int i = 0; i < count - 1; i++)
        {
            int joint = chain[i];
            Quaternion turned = FromToRotation(world[chain[i + 1]].Translation - world[joint].Translation, now[i + 1] - now[i]);
            Quaternion parent = above * ExtractRotation(skin.ParentWorld(joint, world));
            Quaternion local = AnimationPose.NormalizeSafe(Quaternion.Inverse(parent) * turned * ExtractRotation(world[joint]));
            pose.Rotations[joint] = SlerpShortest(pose.Rotations[joint], local, w);
            above = turned;
        }

        return true;
    }

    // Where the search begins: the chain turned to the target, and pressed together or drawn out until it ends there, so that no bone folds back over another. One that is straight becomes an arc, to the side of the pole.
    private static void Begin(Span<Vector3> joints, Vector3 along, float distance, float reach, Vector3? pole)
    {
        Vector3 root = joints[0];
        Vector3 before = joints[^1] - root;
        float length = before.Length();
        if (length < 1e-3f * reach)
        {
            return; // it ends where it begins, and has no direction
        }

        Quaternion turn = FromToRotation(before, along);
        float off = 0f;
        for (int i = 1; i < joints.Length; i++)
        {
            Vector3 at = Vector3.Transform(joints[i] - root, turn);
            float on = Vector3.Dot(at, along);
            Vector3 beside = at - (along * on);
            off = MathF.Max(off, beside.Length());
            joints[i] = root + (along * (on * distance / length)) + beside;
        }

        if (off > 0.02f * reach)
        {
            return;
        }

        Vector3 side = pole is { } point && IsFinite(point) ? ProjectOrthogonal(point - root, along) : Vector3.Zero;
        side = Direction(side, Direction(Vector3.Cross(along, MathF.Abs(along.X) < 0.9f ? Vector3.UnitX : Vector3.UnitZ), Vector3.UnitY));
        float height = 0.4f * MathF.Sqrt(MathF.Max(0f, (reach * reach) - (distance * distance))); // about that of the arc of this length
        for (int i = 1; i < joints.Length - 1; i++)
        {
            joints[i] += side * (height * MathF.Sin(MathF.PI * i / (joints.Length - 1)));
        }
    }

    private static Vector3 Direction(Vector3 v, Vector3 otherwise) => v.LengthSquared() is > 1e-14f and var square ? v / MathF.Sqrt(square) : otherwise;

    /// <summary>Turns a joint, in the space of the model: <paramref name="weight"/> of the way to <paramref name="rotation"/>.</summary>
    internal static void Turn(AnimationPose pose, SkinData skin, int joint, Quaternion rotation, float weight)
    {
        int n = skin.Joints.Length;
        Span<Matrix4x4> world = n <= 256 ? stackalloc Matrix4x4[n] : new Matrix4x4[n];
        pose.ComputeWorldMatrices(skin, world, joint);
        Quaternion local = AnimationPose.NormalizeSafe(Quaternion.Inverse(ExtractRotation(skin.ParentWorld(joint, world))) * rotation);
        pose.Rotations[joint] = SlerpShortest(pose.Rotations[joint], local, weight);
    }

    /// <summary>
    /// Rotates <paramref name="jointIndex"/> so its <paramref name="localForward"/> axis aims toward <paramref name="targetPosition"/>,
    /// clamped by <paramref name="maxAngleRadians"/>.
    /// </summary>
    public static bool SolveLookAt(
        AnimationPose pose,
        SkinData skin,
        int jointIndex,
        Vector3 targetPosition,
        Vector3 localForward,
        float maxAngleRadians = MathF.PI,
        float weight = 1f)
    {
        ArgumentNullException.ThrowIfNull(pose);
        ArgumentNullException.ThrowIfNull(skin);

        int n = skin.Joints.Length;
        if (jointIndex < 0 || jointIndex >= n || localForward.LengthSquared() < 1e-8f)
        {
            return false;
        }

        if (!IsFinite(targetPosition) || !IsFinite(localForward))
        {
            return false;
        }

        float w = float.IsFinite(weight) ? Math.Clamp(weight, 0f, 1f) : 0f;
        if (w <= 0f)
        {
            return false;
        }

        Span<Matrix4x4> world = n <= 256 ? stackalloc Matrix4x4[n] : new Matrix4x4[n];
        pose.ComputeWorldMatrices(skin, world, jointIndex);

        Vector3 pos = world[jointIndex].Translation;
        Vector3 toTarget = targetPosition - pos;
        if (toTarget.LengthSquared() < 1e-8f)
        {
            return false;
        }

        Quaternion qParent = ExtractRotation(skin.ParentWorld(jointIndex, world));
        Quaternion qWorld = ExtractRotation(world[jointIndex]);

        Vector3 curFwd = Vector3.Transform(Vector3.Normalize(localForward), qWorld);
        Quaternion qDelta = FromToRotation(curFwd, toTarget);

        if (float.IsFinite(maxAngleRadians) && maxAngleRadians > 0f && maxAngleRadians < MathF.PI)
        {
            float dot = Math.Clamp(Vector3.Dot(Vector3.Normalize(curFwd), Vector3.Normalize(toTarget)), -1f, 1f);
            float angle = MathF.Acos(dot);
            if (angle > maxAngleRadians)
            {
                qDelta = Quaternion.Slerp(Quaternion.Identity, qDelta, maxAngleRadians / angle);
            }
        }

        Quaternion qWorldNew = AnimationPose.NormalizeSafe(qDelta * qWorld);
        Quaternion qLocalNew = AnimationPose.NormalizeSafe(Quaternion.Inverse(qParent) * qWorldNew);
        pose.Rotations[jointIndex] = SlerpShortest(pose.Rotations[jointIndex], qLocalNew, w);
        return true;
    }

    /// <summary>Whether <see cref="SolveTwoBone"/> can bend these joints: each is below the one before it.</summary>
    internal static bool IsChain(SkinData skin, int root, int mid, int tip) => root != mid && mid != tip && skin.IsInSubtree(mid, root) && skin.IsInSubtree(tip, mid);

    private static Vector3 ProjectOrthogonal(Vector3 v, Vector3 unitNormal) => v - (unitNormal * Vector3.Dot(v, unitNormal));

    private static Quaternion ExtractRotation(in Matrix4x4 m) =>
        Matrix4x4.Decompose(m, out _, out Quaternion q, out _) ? AnimationPose.NormalizeSafe(q) : Quaternion.Identity;

    private static Quaternion SlerpShortest(Quaternion a, Quaternion b, float w)
    {
        Quaternion qa = AnimationPose.NormalizeSafe(a);
        Quaternion qb = AnimationPose.NormalizeSafe(b);
        if (Quaternion.Dot(qa, qb) < 0f)
        {
            qb = -qb;
        }

        return AnimationPose.NormalizeSafe(Quaternion.Slerp(qa, qb, w));
    }

    private static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}
