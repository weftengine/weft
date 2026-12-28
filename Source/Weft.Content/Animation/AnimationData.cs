using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using Weft.Core.Assets;

namespace Weft.Content.Animation;

/// <summary>Per-vertex skinning weights for up to 4 bone influences (24 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct SkinVertex(ushort J0, ushort J1, ushort J2, ushort J3, Vector4 Weights);

/// <summary>One joint in a <see cref="SkinData"/> hierarchy.</summary>
/// <param name="Name">Joint node name.</param>
/// <param name="ParentIndex">Index of the parent joint in <see cref="SkinData.Joints"/>, or <c>-1</c> for a root joint.</param>
/// <param name="InverseBindMatrix">Row-major inverse bind matrix transforming model space into joint space.</param>
/// <param name="RestTranslation">Rest-pose local translation.</param>
/// <param name="RestRotation">Rest-pose local rotation.</param>
/// <param name="RestScale">Rest-pose local scale.</param>
public sealed record SkeletonJoint(
    string Name,
    int ParentIndex,
    Matrix4x4 InverseBindMatrix,
    Vector3 RestTranslation,
    Quaternion RestRotation,
    Vector3 RestScale)
{
    /// <summary>
    /// The transform of the nodes between the joint and its parent joint (or the model's root, for a joint without one) that are not joints themselves, such as the scaled and turned <c>Armature</c> many exporters put
    /// above a skeleton. The joint's world matrix is <c>local * ParentTransform * parent's world</c>.
    /// </summary>
    public Matrix4x4 ParentTransform { get; init; } = Matrix4x4.Identity;
}

/// <summary>
/// Where a joint or a node is, read out of its matrix: a place, a turn and a size. What the units and the axes of the tool the model was made in left in a skeleton (a scale of 0.01 on the armature) is in <paramref name="Scale"/>
/// alone, so that the place and the turn can be used by themselves.
/// </summary>
/// <param name="Position">The origin of the joint.</param>
/// <param name="Rotation">Its axes, as a unit quaternion.</param>
/// <param name="Scale">The length of each axis; Z is negative in a matrix that mirrors.</param>
public readonly record struct JointPlace(Vector3 Position, Quaternion Rotation, Vector3 Scale)
{
    /// <summary>The place that <paramref name="matrix"/> puts its origin at. An axis that has no length has no direction: it gets one at a right angle to the others.</summary>
    public static JointPlace Of(in Matrix4x4 matrix)
    {
        var x = new Vector3(matrix.M11, matrix.M12, matrix.M13);
        var y = new Vector3(matrix.M21, matrix.M22, matrix.M23);
        var z = new Vector3(matrix.M31, matrix.M32, matrix.M33);
        var scale = new Vector3(x.Length(), y.Length(), z.Length());
        if (Vector3.Dot(Vector3.Cross(x, y), z) < 0)
        {
            scale.Z = -scale.Z;
        }

        // A right-angled frame from the axes that there are: X stays, Y is turned to be at a right angle to it.
        Vector3 right = scale.X > Tiny ? x / scale.X : scale.Y > Tiny && MathF.Abs(scale.Z) > Tiny ? Vector3.Normalize(Vector3.Cross(y / scale.Y, z / scale.Z)) : Vector3.UnitX;
        Vector3 up = scale.Y > Tiny ? y / scale.Y : MathF.Abs(scale.Z) > Tiny ? Vector3.Cross(z / scale.Z, right) : Vector3.UnitY;
        up -= right * Vector3.Dot(up, right);
        if (up.LengthSquared() < 1e-6f)
        {
            up = Vector3.Cross(right, MathF.Abs(right.X) < 0.9f ? Vector3.UnitX : Vector3.UnitZ);
        }

        up = Vector3.Normalize(up);
        Vector3 back = Vector3.Cross(right, up);
        var turn = new Matrix4x4(right.X, right.Y, right.Z, 0, up.X, up.Y, up.Z, 0, back.X, back.Y, back.Z, 0, 0, 0, 0, 1);
        return new JointPlace(matrix.Translation, Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(turn)), scale);
    }

    private const float Tiny = 1e-12f;
}

/// <summary>A skeletal skin imported from a model.</summary>
public sealed class SkinData(string name, SkeletonJoint[] joints)
{
    /// <summary>Skin name.</summary>
    public string Name { get; } = name;

    /// <summary>Ordered joints referenced by <see cref="SkinVertex"/> indices.</summary>
    public SkeletonJoint[] Joints { get; } = joints;

    /// <summary>Takes the space the mesh's vertices and the inverse bind matrices are in to the model's: the identity for most files, and a scale or a turn for those that leave the mesh in the units and axes of the tool it was made in.</summary>
    public Matrix4x4 MeshToModel { get; init; } = Matrix4x4.Identity;

    private Matrix4x4[]? _rest;

    /// <summary>The matrix of each joint in the model's space when nothing plays: the rest pose.</summary>
    public ReadOnlySpan<Matrix4x4> RestMatrices => _rest ??= ComputeRest();

    private Matrix4x4[] ComputeRest()
    {
        var world = new Matrix4x4[Joints.Length];
        var done = new bool[Joints.Length];
        var chain = new Stack<int>();
        for (int i = 0; i < world.Length; i++)
        {
            // From the joint up to one that is known (or the root), then down again: the joints are in any order.
            for (int up = i; (uint)up < (uint)world.Length && !done[up] && chain.Count < world.Length; up = Joints[up].ParentIndex)
            {
                chain.Push(up);
            }

            while (chain.TryPop(out int at))
            {
                SkeletonJoint joint = Joints[at];
                Quaternion turn = joint.RestRotation.LengthSquared() > 1e-12f ? Quaternion.Normalize(joint.RestRotation) : Quaternion.Identity;
                world[at] = Matrix4x4.CreateScale(joint.RestScale) * Matrix4x4.CreateFromQuaternion(turn) * Matrix4x4.CreateTranslation(joint.RestTranslation) * ParentWorld(at, world);
                done[at] = true;
            }
        }

        return world;
    }

    /// <summary>What the local transform of joint <paramref name="index"/> is relative to, when the joints' world matrices are <paramref name="world"/>.</summary>
    public Matrix4x4 ParentWorld(int index, ReadOnlySpan<Matrix4x4> world)
    {
        SkeletonJoint joint = Joints[index];
        return joint.ParentIndex >= 0 && joint.ParentIndex < Joints.Length ? joint.ParentTransform * world[joint.ParentIndex] : joint.ParentTransform;
    }

    /// <summary>Whether a joint is its own ancestor, or has <see cref="ModelData.MaxDepth"/> ancestors or more.</summary>
    internal bool IsLoopedOrTooDeep()
    {
        for (int i = 0; i < Joints.Length; i++)
        {
            int depth = 0;
            for (int up = Joints[i].ParentIndex; up >= 0; up = Joints[up].ParentIndex)
            {
                if (++depth >= ModelData.MaxDepth)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Whether joint <paramref name="joint"/> is <paramref name="ancestor"/> or below it.</summary>
    public bool IsInSubtree(int joint, int ancestor)
    {
        int guard = Joints.Length;
        while ((uint)joint < (uint)Joints.Length && guard-- > 0)
        {
            if (joint == ancestor)
            {
                return true;
            }

            joint = Joints[joint].ParentIndex;
        }

        return false;
    }

    /// <summary>Returns the index of the joint named <paramref name="name"/>, or <c>-1</c>.</summary>
    public int FindJoint(string name)
    {
        for (int i = 0; i < Joints.Length; i++)
        {
            if (Joints[i].Name == name)
            {
                return i;
            }
        }

        return -1;
    }
}

/// <summary>A morph target (blend shape) on a mesh primitive.</summary>
/// <param name="Name">Morph target name.</param>
/// <param name="PositionDeltas">Per-vertex position offsets (length matches mesh vertex count).</param>
/// <param name="NormalDeltas">Optional per-vertex normal offsets.</param>
public sealed class MorphTargetData(string name, Vector3[] positionDeltas, Vector3[]? normalDeltas = null)
{
    /// <summary>Target name.</summary>
    public string Name { get; } = name;

    /// <summary>Per-vertex position deltas.</summary>
    public Vector3[] PositionDeltas { get; } = positionDeltas;

    /// <summary>Optional per-vertex normal deltas.</summary>
    public Vector3[]? NormalDeltas { get; } = normalDeltas;
}

/// <summary>Interpolation mode for an animation sampler.</summary>
public enum AnimationInterpolation : byte
{
    /// <summary>Linear interpolation (spherical linear for rotations).</summary>
    Linear = 0,

    /// <summary>Constant step interpolation (holds previous keyframe value).</summary>
    Step = 1,

    /// <summary>Cubic Hermite spline interpolation with in/out tangents.</summary>
    CubicSpline = 2,
}

/// <summary>Property animated by an <see cref="AnimationChannelData"/>.</summary>
public enum AnimationTargetPath : byte
{
    /// <summary>Local translation (3 floats).</summary>
    Translation = 0,

    /// <summary>Local rotation quaternion (4 floats).</summary>
    Rotation = 1,

    /// <summary>Local scale (3 floats).</summary>
    Scale = 2,

    /// <summary>Morph target weights.</summary>
    Weights = 3,
}

/// <summary>A single keyframed channel within an <see cref="AnimationClipData"/>.</summary>
/// <param name="TargetIndex">Joint index in the model's primary skin, or <c>-1</c> if targeting a non-joint node.</param>
/// <param name="TargetName">Target node name.</param>
/// <param name="Path">Animated property (translation, rotation, scale, or morph weights).</param>
/// <param name="Interpolation">Sampler interpolation mode.</param>
/// <param name="Times">Monotonically non-decreasing keyframe timestamps in seconds.</param>
/// <param name="Values">Packed keyframe values (3 floats for T/S, 4 for R, <see cref="ComponentsPerValue"/> for Weights; 3× per keyframe for <see cref="AnimationInterpolation.CubicSpline"/>).</param>
/// <param name="ComponentsPerValue">Number of scalar floats per logical keyframe value.</param>
public sealed class AnimationChannelData(
    int targetIndex,
    string targetName,
    AnimationTargetPath path,
    AnimationInterpolation interpolation,
    float[] times,
    float[] values,
    int componentsPerValue)
{
    /// <summary>Joint index in the primary skin, or -1 for non-joint nodes.</summary>
    public int TargetIndex { get; } = targetIndex;

    /// <summary>Target node name.</summary>
    public string TargetName { get; } = targetName;

    /// <summary>Animated property.</summary>
    public AnimationTargetPath Path { get; } = path;

    /// <summary>Sampler interpolation mode.</summary>
    public AnimationInterpolation Interpolation { get; } = interpolation;

    /// <summary>Keyframe timestamps in seconds.</summary>
    public float[] Times { get; } = times;

    /// <summary>Packed keyframe values.</summary>
    public float[] Values { get; } = values;

    /// <summary>Number of scalar floats per logical keyframe value.</summary>
    public int ComponentsPerValue { get; } = componentsPerValue;

    /// <summary>Whether a key differs from the first one.</summary>
    internal bool Moves()
    {
        int key = ComponentsPerValue * (Interpolation == AnimationInterpolation.CubicSpline ? 3 : 1);
        for (int i = key; i < Values.Length; i++)
        {
            if (MathF.Abs(Values[i] - Values[i % key]) > 1e-4f)
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>What a model file has that moves, read without its meshes and textures (<see cref="Import.ContentLoader.LoadAnimations"/>).</summary>
/// <param name="Skins">The skeletons: one for a character, none for a file of clips alone.</param>
/// <param name="Clips">The clips, in the order of the file.</param>
/// <param name="HasSkinnedMesh">Whether the file has a mesh that the skeleton moves: a character, not only its animation.</param>
public sealed record ModelAnimations(IReadOnlyList<SkinData> Skins, IReadOnlyList<AnimationClipData> Clips, bool HasSkinnedMesh)
{
    /// <summary>The sockets that the model was imported with; none for one that was not imported.</summary>
    public IReadOnlyList<Import.ImportSocket> Sockets { get; init; } = [];

    /// <summary>The skeleton (<c>.wskl</c>) that the model was imported with, or the empty reference.</summary>
    public AssetRef Skeleton { get; init; }
}

/// <summary>What a clip moves of the character itself, and not only of its pose, when the character has root motion.</summary>
[Flags]
public enum RootMotionParts
{
    /// <summary>Nothing: all of it stays in the pose.</summary>
    None = 0,

    /// <summary>The way over the ground.</summary>
    Travel = 1,

    /// <summary>Up and down.</summary>
    Height = 2,

    /// <summary>The turns about the up axis.</summary>
    Turn = 4,

    /// <summary>All of it.</summary>
    All = Travel | Height | Turn,
}

/// <summary>An animation clip containing one or more keyframed channels.</summary>
public sealed class AnimationClipData(string name, float duration, IReadOnlyList<AnimationChannelData> channels, RootMotionParts rootMotion = RootMotionParts.All)
{
    /// <summary>Clip name.</summary>
    public string Name { get; } = name;

    /// <summary>Clip duration in seconds.</summary>
    public float Duration { get; } = duration;

    /// <summary>What it moves of a character that has root motion; the rest stays in the pose (the <c>travel</c>, <c>height</c> and <c>turn</c> of its <c>&lt;Clip&gt;</c> in the import settings).</summary>
    public RootMotionParts RootMotion { get; internal set; } = rootMotion;

    /// <summary>Channels in the clip.</summary>
    public IReadOnlyList<AnimationChannelData> Channels { get; } = channels;

    /// <summary>
    /// The clip for the joints of <paramref name="skin"/>, which may be the skeleton of another file: each channel finds its joint by name, and the ones whose joint the skeleton does not have are left out. The keys are shared with
    /// this clip, not copied. Nothing is adapted to a skeleton of other proportions.
    /// </summary>
    /// <param name="skin">The skeleton.</param>
    /// <param name="missing">Takes the names of the joints that the clip moves and the skeleton does not have, once each. A joint whose keys all say the same is not one: exporters write them for every joint there is.</param>
    public AnimationClipData BindTo(SkinData skin, ICollection<string>? missing = null)
    {
        ArgumentNullException.ThrowIfNull(skin);
        var joints = new Dictionary<string, int>(skin.Joints.Length, StringComparer.Ordinal);
        for (int i = 0; i < skin.Joints.Length; i++)
        {
            _ = joints.TryAdd(skin.Joints[i].Name, i);
        }

        var bound = new List<AnimationChannelData>(Channels.Count);
        foreach (AnimationChannelData channel in Channels)
        {
            if (channel.Path == AnimationTargetPath.Weights)
            {
                bound.Add(channel); // of the mesh, not of a joint
            }
            else if (joints.TryGetValue(channel.TargetName, out int joint))
            {
                bound.Add(joint == channel.TargetIndex ? channel : new AnimationChannelData(joint, channel.TargetName, channel.Path, channel.Interpolation, channel.Times, channel.Values, channel.ComponentsPerValue));
            }
            else if (missing is not null && channel.Moves() && !missing.Contains(channel.TargetName))
            {
                missing.Add(channel.TargetName);
            }
        }

        return new AnimationClipData(Name, Duration, bound, RootMotion);
    }
}
