using System;
using System.Numerics;
using Weft.Content.Animation;

namespace Weft.Rendering.Animation;

/// <summary>
/// Evaluated local joint transforms (translation, rotation, scale) and morph target weights for one skeletal pose.
/// </summary>
public sealed class AnimationPose
{
    /// <summary>Creates a pose sized for <paramref name="jointCount"/> joints and <paramref name="morphWeightCount"/> morph targets.</summary>
    public AnimationPose(int jointCount, int morphWeightCount = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(jointCount);
        ArgumentOutOfRangeException.ThrowIfNegative(morphWeightCount);
        Translations = new Vector3[jointCount];
        Rotations = new Quaternion[jointCount];
        Scales = new Vector3[jointCount];
        MorphWeights = morphWeightCount > 0 ? new float[morphWeightCount] : [];
        for (int i = 0; i < jointCount; i++)
        {
            Rotations[i] = Quaternion.Identity;
            Scales[i] = Vector3.One;
        }
    }

    /// <summary>Per-joint local translations.</summary>
    public Vector3[] Translations { get; }

    /// <summary>Per-joint local rotations.</summary>
    public Quaternion[] Rotations { get; }

    /// <summary>Per-joint local scales.</summary>
    public Vector3[] Scales { get; }

    /// <summary>Morph target weights.</summary>
    public float[] MorphWeights { get; }

    /// <summary>Number of joints in this pose.</summary>
    public int JointCount => Translations.Length;

    /// <summary>Number of morph weights in this pose.</summary>
    public int MorphWeightCount => MorphWeights.Length;

    /// <summary>Creates a pose initialized to <paramref name="skin"/>'s rest pose.</summary>
    public static AnimationPose FromRestPose(SkinData skin, int morphWeightCount = 0)
    {
        ArgumentNullException.ThrowIfNull(skin);
        var pose = new AnimationPose(skin.Joints.Length, morphWeightCount);
        pose.ResetToRestPose(skin);
        return pose;
    }

    /// <summary>Resets all joints to <paramref name="skin"/>'s rest pose and clears morph weights to zero.</summary>
    public void ResetToRestPose(SkinData skin)
    {
        ArgumentNullException.ThrowIfNull(skin);
        int count = Math.Min(Translations.Length, skin.Joints.Length);
        for (int i = 0; i < count; i++)
        {
            SkeletonJoint joint = skin.Joints[i];
            Translations[i] = joint.RestTranslation;
            Rotations[i] = NormalizeSafe(joint.RestRotation);
            Scales[i] = joint.RestScale;
        }

        Array.Clear(MorphWeights);
    }

    /// <summary>
    /// Computes world-space joint matrices into <paramref name="worldMatrices"/>.
    /// Handles arbitrary joint parent ordering and guards against cyclic parent references.
    /// </summary>
    public void ComputeWorldMatrices(SkinData skin, Span<Matrix4x4> worldMatrices)
    {
        ArgumentNullException.ThrowIfNull(skin);
        int n = skin.Joints.Length;
        if (worldMatrices.Length < n)
        {
            throw new ArgumentException($"World span length ({worldMatrices.Length}) is smaller than joint count ({n}).", nameof(worldMatrices));
        }

        if (n == 0)
        {
            return;
        }

        // 0 = unvisited, 1 = visiting (cycle guard), 2 = done
        Span<byte> state = n <= 256 ? stackalloc byte[n] : new byte[n];
        state.Clear();

        for (int i = 0; i < n; i++)
        {
            ComputeWorldMatrix(i, skin, worldMatrices, state);
        }
    }

    /// <summary>
    /// Computes final skinning matrices (<c>InverseBindMatrix * WorldMatrix</c> in row-vector convention) into <paramref name="output"/>.
    /// Handles arbitrary joint parent ordering and guards against cyclic parent references.
    /// </summary>
    public void ComputeSkinningMatrices(SkinData skin, Span<Matrix4x4> output, Span<Matrix4x4> worldScratch)
    {
        ArgumentNullException.ThrowIfNull(skin);
        int n = skin.Joints.Length;
        if (output.Length < n)
        {
            throw new ArgumentException($"Output span length ({output.Length}) is smaller than joint count ({n}).", nameof(output));
        }

        ComputeWorldMatrices(skin, worldScratch);
        for (int i = 0; i < n; i++)
        {
            output[i] = skin.Joints[i].InverseBindMatrix * worldScratch[i];
        }
    }

    private void ComputeWorldMatrix(int index, SkinData skin, Span<Matrix4x4> worldScratch, Span<byte> state)
    {
        if (state[index] == 2)
        {
            return;
        }

        if (state[index] == 1)
        {
            // Cycle detected: break by treating this joint as root-local.
            worldScratch[index] = LocalMatrix(index);
            state[index] = 2;
            return;
        }

        state[index] = 1;
        Matrix4x4 local = LocalMatrix(index);
        int parent = skin.Joints[index].ParentIndex;
        if (parent >= 0 && parent < skin.Joints.Length)
        {
            ComputeWorldMatrix(parent, skin, worldScratch, state);
            worldScratch[index] = local * worldScratch[parent];
        }
        else
        {
            worldScratch[index] = local;
        }

        state[index] = 2;
    }

    private Matrix4x4 LocalMatrix(int index)
    {
        if (index >= Translations.Length)
        {
            return Matrix4x4.Identity;
        }

        return Matrix4x4.CreateScale(Scales[index])
            * Matrix4x4.CreateFromQuaternion(NormalizeSafe(Rotations[index]))
            * Matrix4x4.CreateTranslation(Translations[index]);
    }

    internal static Quaternion NormalizeSafe(Quaternion q)
    {
        float lenSq = q.LengthSquared();
        return lenSq > 1e-12f ? Quaternion.Multiply(q, 1f / MathF.Sqrt(lenSq)) : Quaternion.Identity;
    }
}
