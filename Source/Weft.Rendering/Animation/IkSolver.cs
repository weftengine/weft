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
