using System;
using System.Numerics;
using System.Runtime.Intrinsics;
using Weft.Content.Animation;

namespace Weft.Rendering.Animation;

/// <summary>Where something other than the animation (a physics ragdoll) puts a joint: its pose in the model's space.</summary>
/// <param name="Joint">The index of the joint in the skin.</param>
/// <param name="Position">Where the joint is.</param>
/// <param name="Rotation">How it is turned.</param>
public readonly record struct JointWorldOverride(int Joint, Vector3 Position, Quaternion Rotation);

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

    /// <summary>How far the root joint moved to get to this pose, in its parent's space, when the pose is of a graph with root motion (<see cref="AnimationGraphInstance.RootMotion"/>).</summary>
    internal Vector3 RootTravel { get; set; }

    /// <summary>How far it turned to the left meanwhile, about the up axis of the model, in radians.</summary>
    internal float RootTurn { get; set; }

    /// <summary>How far the goals are let go in this pose, by their place in the graph that made it (<see cref="AnimationGraphInstance.Goals"/>): 0 not at all, 1 wholly.</summary>
    internal Vector256<float> Releases { get; set; }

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
        RootTravel = Vector3.Zero;
        RootTurn = 0f;
        Releases = default;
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

    /// <summary>The same for joint <paramref name="joint"/> and those above it alone: the other matrices are left as they are.</summary>
    internal void ComputeWorldMatrices(SkinData skin, Span<Matrix4x4> worldMatrices, int joint)
    {
        int n = skin.Joints.Length;
        Span<byte> state = n <= 256 ? stackalloc byte[n] : new byte[n];
        state.Clear();
        ComputeWorldMatrix(joint, skin, worldMatrices, state);
    }

    /// <summary>Copies the joint transforms and the morph weights of <paramref name="other"/> (the same skin) into this pose.</summary>
    public void CopyFrom(AnimationPose other)
    {
        ArgumentNullException.ThrowIfNull(other);
        Array.Copy(other.Translations, Translations, Math.Min(Translations.Length, other.Translations.Length));
        Array.Copy(other.Rotations, Rotations, Math.Min(Rotations.Length, other.Rotations.Length));
        Array.Copy(other.Scales, Scales, Math.Min(Scales.Length, other.Scales.Length));
        Array.Copy(other.MorphWeights, MorphWeights, Math.Min(MorphWeights.Length, other.MorphWeights.Length));
        RootTravel = other.RootTravel;
        RootTurn = other.RootTurn;
        Releases = other.Releases;
    }

    /// <summary>
    /// Puts joints where something else wants them: each joint of <paramref name="overrides"/> goes from where this pose has it towards the override by <paramref name="weight"/> (0 stays, 1 is the override), and the joints
    /// below it follow. The local transforms of the overridden joints are changed (relative to their parents as they end up), the others' stay, so that the skinning matrices made from this pose afterwards have them.
    /// </summary>
    /// <param name="skin">The skin the pose is for.</param>
    /// <param name="overrides">The joints to move and where to, in the model's space.</param>
    /// <param name="weight">0 to 1.</param>
    /// <param name="animationWorld">The model-space matrices of this pose (<see cref="ComputeWorldMatrices"/>), one for each joint.</param>
    /// <param name="finalWorld">Room for one matrix for each joint: the model-space matrices the pose has afterwards.</param>
    public void ApplyWorldOverrides(SkinData skin, ReadOnlySpan<JointWorldOverride> overrides, float weight, ReadOnlySpan<Matrix4x4> animationWorld, Span<Matrix4x4> finalWorld)
    {
        ArgumentNullException.ThrowIfNull(skin);
        int n = skin.Joints.Length;
        if (overrides.IsEmpty || !(weight > 0f) || n == 0)
        {
            return;
        }

        if (animationWorld.Length < n || finalWorld.Length < n)
        {
            throw new ArgumentException("The matrices must be one for each joint.", nameof(finalWorld));
        }

        float w = Math.Min(weight, 1f);
        Span<int> slot = n <= 256 ? stackalloc int[n] : new int[n];
        slot.Fill(-1);
        for (int k = 0; k < overrides.Length; k++)
        {
            if ((uint)overrides[k].Joint < (uint)n)
            {
                slot[overrides[k].Joint] = k;
            }
        }

        Span<byte> state = n <= 256 ? stackalloc byte[n] : new byte[n];
        state.Clear();
        for (int i = 0; i < n; i++)
        {
            FinalWorld(i, skin, overrides, slot, w, animationWorld, finalWorld, state);
        }

        for (int i = 0; i < n && i < Translations.Length; i++)
        {
            if (slot[i] < 0)
            {
                continue;
            }

            if (!Matrix4x4.Invert(skin.ParentWorld(i, finalWorld), out Matrix4x4 inverse))
            {
                continue;
            }

            Matrix4x4 local = finalWorld[i] * inverse;
            if (Matrix4x4.Decompose(local, out Vector3 scale, out Quaternion rotation, out Vector3 translation))
            {
                Translations[i] = translation;
                Rotations[i] = NormalizeSafe(rotation);
                Scales[i] = scale;
            }
        }
    }

    private void FinalWorld(int index, SkinData skin, ReadOnlySpan<JointWorldOverride> overrides, ReadOnlySpan<int> slot, float weight, ReadOnlySpan<Matrix4x4> animationWorld, Span<Matrix4x4> finalWorld, Span<byte> state)
    {
        if (state[index] == 2)
        {
            return;
        }

        if (state[index] == 1)
        {
            finalWorld[index] = LocalMatrix(index) * skin.Joints[index].ParentTransform; // a cycle: as ComputeWorldMatrix breaks it
            state[index] = 2;
            return;
        }

        state[index] = 1;
        int parent = skin.Joints[index].ParentIndex;
        if (parent >= 0 && parent < skin.Joints.Length)
        {
            FinalWorld(parent, skin, overrides, slot, weight, animationWorld, finalWorld, state);
        }

        if (slot[index] >= 0 && Matrix4x4.Decompose(animationWorld[index], out Vector3 scale, out Quaternion rotation, out Vector3 translation))
        {
            JointWorldOverride target = overrides[slot[index]];
            Quaternion want = NormalizeSafe(target.Rotation);
            if (Quaternion.Dot(rotation, want) < 0f)
            {
                want = -want;
            }

            Quaternion turned = NormalizeSafe(Quaternion.Slerp(NormalizeSafe(rotation), want, weight));
            finalWorld[index] = Matrix4x4.CreateScale(scale) * Matrix4x4.CreateFromQuaternion(turned) * Matrix4x4.CreateTranslation(Vector3.Lerp(translation, target.Position, weight));
        }
        else
        {
            finalWorld[index] = LocalMatrix(index) * skin.ParentWorld(index, finalWorld);
        }

        state[index] = 2;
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
            worldScratch[index] = LocalMatrix(index) * skin.Joints[index].ParentTransform;
            state[index] = 2;
            return;
        }

        state[index] = 1;
        int parent = skin.Joints[index].ParentIndex;
        if (parent >= 0 && parent < skin.Joints.Length)
        {
            ComputeWorldMatrix(parent, skin, worldScratch, state);
        }

        worldScratch[index] = LocalMatrix(index) * skin.ParentWorld(index, worldScratch);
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
