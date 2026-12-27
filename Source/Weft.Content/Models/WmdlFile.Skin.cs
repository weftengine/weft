using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Weft.Content.Animation;
using Weft.Content.Formats;

namespace Weft.Content.Models;

/// <summary>
/// The skeleton of a model and its ragdoll in a model file (from version 6 on): three numbers at the end of <c>META</c> (the bytes of the two blocks and the number of ragdoll parts), the <c>SKIN</c> block (the skins with their joints,
/// the weights of the vertices of each skinned mesh, the skin each node uses and the animation clips; morph targets are not stored) and the <c>RAGD</c> block (the parts of <see cref="ModelRagdoll"/>). Both are zstd.
/// </summary>
public sealed partial class WmdlFile
{
    /// <summary>The kind of the block that holds the skins, the vertex weights and the animation clips: <c>SKIN</c>.</summary>
    public static readonly uint SkinKindId = BinaryAsset.Fourcc("SKIN");

    /// <summary>The kind of the block that holds the parts of the ragdoll: <c>RAGD</c>.</summary>
    public static readonly uint RagdollKindId = BinaryAsset.Fourcc("RAGD");

    /// <summary>The most bytes the <c>SKIN</c> block decodes to: 256 MiB.</summary>
    public const int MaxSkinBytes = 256 * 1024 * 1024;

    /// <summary>The most skins a model has.</summary>
    public const int MaxSkins = 256;

    /// <summary>The most joints a skin has: what a vertex's 16-bit joint index reaches.</summary>
    public const int MaxJoints = 65535;

    /// <summary>The most animation clips a model has.</summary>
    public const int MaxClips = 4096;

    /// <summary>The most channels an animation clip has.</summary>
    public const int MaxChannels = 1 << 20;

    /// <summary>The size of the weights of one vertex in <c>SKIN</c>: four joint indices (<c>u16</c>) and four weights (<c>f32</c>).</summary>
    public const int SkinVertexRecordSize = 24;

    /// <summary>What <c>META</c> says of the two blocks at its end: the bytes of <c>SKIN</c> and of <c>RAGD</c> when decoded, and the parts of the ragdoll (0 for a block that is not there, and for every file before version 6).</summary>
    private readonly record struct Extras(long SkinBytes, int RagdollParts, long RagdollBytes)
    {
        public static readonly Extras None = new(0, 0, 0);
    }

    private readonly Extras _extras;

    /// <summary>Whether the file holds the skins of the model, the weights of its vertices and its animation clips (it does for a model imported with a skeleton from version 6 on).</summary>
    public bool HasSkin => _extras.SkinBytes > 0;

    /// <summary>The number of parts of the ragdoll the file holds (0 for none, and for every file before version 6).</summary>
    public int RagdollPartCount => _extras.RagdollParts;

    private static Extras ReadExtras(MetaReader meta)
    {
        uint skin = meta.U32();
        uint parts = meta.U32();
        uint bytes = meta.U32();
        if (skin > MaxSkinBytes)
        {
            throw Wrong(meta.Origin, $"has a skin of {skin} bytes: at most {MaxSkinBytes}");
        }

        if (parts > ModelRagdoll.MaxParts || bytes > (long)ModelRagdoll.MaxParts * RagdollPartMaxBytes || (parts == 0) != (bytes == 0))
        {
            throw Wrong(meta.Origin, $"has a ragdoll of {parts} parts in {bytes} bytes: it has 1 to {ModelRagdoll.MaxParts} parts, or none and no bytes");
        }

        return new Extras(skin, (int)parts, bytes);
    }

    /// <summary>The most bytes a part takes in <c>RAGD</c>: its numbers and a name of 256 UTF-8 characters at most, four bytes each.</summary>
    private const int RagdollPartMaxBytes = 4 + (256 * 4) + 4 + 4 + 1 + (4 * 3) + (4 * 3) + (4 * 4) + (4 * 3 * 3) + (4 * 4);

    private static void AddZstdBlock(BinaryAssetWriter writer, uint kind, byte[] bytes)
    {
        try
        {
            writer.AddBlock(kind, bytes, BlockCodec.Zstd, GeometryAlignmentLog2);
        }
        catch (ArgumentException)
        {
            writer.AddBlock(kind, bytes, BlockCodec.None, GeometryAlignmentLog2); // zstd made it larger than it was: keep it as it is
        }
    }

    private static long CheckExtraBlock(BinaryBlock block, uint kind, long bytes, string name, string what)
    {
        if (block.Kind != kind)
        {
            throw Wrong(name, $"has the block '{block.KindName}' where '{BinaryAsset.FourccText(kind)}' belongs");
        }

        if (block.RawSize != bytes || block.Codec is not (BlockCodec.None or BlockCodec.Zstd) || block.Stride != 0 || block.Flags != 0)
        {
            throw Wrong(name, $"has a block '{BinaryAsset.FourccText(kind)}' that is not the {bytes} bytes of its {what}, stored as they are or in zstd");
        }

        if (block.RawSize > ExpansionFloorBytes && block.RawSize / MaxExpansion > block.StoredSize)
        {
            throw Wrong(name, $"has block '{BinaryAsset.FourccText(kind)}' of {block.StoredSize} bytes that decodes to {block.RawSize}: more than {MaxExpansion} times its size, which no {what} does");
        }

        return block.RawSize;
    }

    // ---- Skin ------------------------------------------------------------------------------------------------------------------------

    /// <summary>The <c>SKIN</c> block of a model, empty when it has no skin, no weights and no clips.</summary>
    private static byte[] SkinBlock(ModelData model)
    {
        bool any = model.Skins.Count > 0 || model.Animations.Count > 0 || model.Meshes.Any(m => m.SkinVertices is not null) || model.Instances.Any(i => i.SkinIndex >= 0);
        if (!any)
        {
            return [];
        }

        var block = new MetaWriter();
        block.U32((uint)model.Skins.Count);
        foreach (SkinData skin in model.Skins)
        {
            block.String(skin.Name);
            block.Mat(skin.MeshToModel);
            block.U32((uint)skin.Joints.Length);
            foreach (SkeletonJoint joint in skin.Joints)
            {
                block.String(joint.Name);
                block.I32(joint.ParentIndex);
                block.Mat(joint.InverseBindMatrix);
                block.V3(joint.RestTranslation);
                block.V4(new Vector4(joint.RestRotation.X, joint.RestRotation.Y, joint.RestRotation.Z, joint.RestRotation.W));
                block.V3(joint.RestScale);
                block.Mat(joint.ParentTransform);
            }
        }

        foreach (MeshInstance instance in model.Instances)
        {
            block.I32(instance.SkinIndex);
        }

        foreach (MeshData mesh in model.Meshes)
        {
            block.Bool(mesh.SkinVertices is not null);
            if (mesh.SkinVertices is { } weights)
            {
                foreach (SkinVertex vertex in weights)
                {
                    block.U16(vertex.J0);
                    block.U16(vertex.J1);
                    block.U16(vertex.J2);
                    block.U16(vertex.J3);
                    block.V4(vertex.Weights);
                }
            }
        }

        block.U32((uint)model.Animations.Count);
        foreach (AnimationClipData clip in model.Animations)
        {
            block.String(clip.Name);
            block.F32(clip.Duration);
            block.U32((uint)clip.Channels.Count);
            foreach (AnimationChannelData channel in clip.Channels)
            {
                block.I32(channel.TargetIndex);
                block.String(channel.TargetName);
                block.U8((byte)channel.Path);
                block.U8((byte)channel.Interpolation);
                block.U32((uint)channel.ComponentsPerValue);
                block.U32((uint)channel.Times.Length);
                foreach (float time in channel.Times)
                {
                    block.F32(time);
                }

                block.U32((uint)channel.Values.Length);
                foreach (float value in channel.Values)
                {
                    block.F32(value);
                }
            }
        }

        return block.ToArray();
    }

    /// <summary>What the <c>SKIN</c> block holds, decoded and checked.</summary>
    private sealed record SkinContent(SkinData[] Skins, int[] InstanceSkins, SkinVertex[]?[] Weights, AnimationClipData[] Clips);

    private SkinContent? ReadSkin()
    {
        if (!HasSkin)
        {
            return null;
        }

        var block = new MetaReader(_asset.ReadBlock(SkinKindId), Name, "SKIN block");
        bool placed = _asset.FormatVersion >= 7; // the matrices that place the skeleton and the mesh in the model
        int skinCount = block.Count(MaxSkins, 8, "skins");
        var skins = new SkinData[skinCount];
        for (int i = 0; i < skins.Length; i++)
        {
            string skinName = block.String();
            Matrix4x4 meshToModel = placed ? block.Mat() : Matrix4x4.Identity;
            if (!IsFinite(meshToModel))
            {
                throw Wrong(Name, $"has skin {i} with a number that is not valid");
            }

            int jointCount = block.Count(MaxJoints, 4 + 4 + 64 + 12 + 16 + 12 + (placed ? 64 : 0), "joints");
            var joints = new SkeletonJoint[jointCount];
            for (int j = 0; j < joints.Length; j++)
            {
                string jointName = block.String();
                int parent = block.I32();
                Matrix4x4 inverse = block.Mat();
                Vector3 translation = block.V3();
                Vector4 rotation = block.V4();
                Vector3 scale = block.V3();
                Matrix4x4 between = placed ? block.Mat() : Matrix4x4.Identity;
                if (parent < -1 || parent >= jointCount || parent == j || !IsFinite(inverse) || !IsFinite(between) || !IsFinite(translation) || !IsFinite(rotation) || !IsFinite(scale))
                {
                    throw Wrong(Name, $"has joint '{Clean(jointName)}' of skin {i} with a parent or a number that is not valid");
                }

                joints[j] = new SkeletonJoint(jointName, parent, inverse, translation, new Quaternion(rotation.X, rotation.Y, rotation.Z, rotation.W), scale) { ParentTransform = between };
            }

            skins[i] = new SkinData(skinName, joints) { MeshToModel = meshToModel };
            if (skins[i].IsLoopedOrTooDeep())
            {
                throw Wrong(Name, $"has skin {i} with joints in a loop, or more than {ModelData.MaxDepth} of them inside each other");
            }
        }

        block.Need((long)_instances.Length * 4, "node skins");
        var instanceSkins = new int[_instances.Length];
        for (int i = 0; i < instanceSkins.Length; i++)
        {
            instanceSkins[i] = block.I32();
            if (instanceSkins[i] < -1 || instanceSkins[i] >= skinCount)
            {
                throw Wrong(Name, $"has node {i} with the skin {instanceSkins[i]}; the model has {skinCount}");
            }
        }

        var weights = new SkinVertex[_meshes.Length][];
        for (int i = 0; i < weights.Length; i++)
        {
            if (!block.Bool())
            {
                continue;
            }

            int vertexCount = _meshes[i].VertexCount;
            block.Need((long)vertexCount * SkinVertexRecordSize, $"the weights of {vertexCount} vertices");
            var mesh = new SkinVertex[vertexCount];
            int joints = 0;
            for (int n = 0; n < _instances.Length; n++)
            {
                if (_instances[n].Mesh == i && instanceSkins[n] >= 0)
                {
                    joints = Math.Max(joints, skins[instanceSkins[n]].Joints.Length);
                }
            }

            for (int v = 0; v < mesh.Length; v++)
            {
                mesh[v] = new SkinVertex(block.U16(), block.U16(), block.U16(), block.U16(), block.V4());
                SkinVertex vertex = mesh[v];
                if (!IsFinite(vertex.Weights) || Math.Max(Math.Max(vertex.J0, vertex.J1), Math.Max(vertex.J2, vertex.J3)) >= Math.Max(joints, 1))
                {
                    throw Wrong(Name, $"has mesh '{Clean(_meshes[i].Name)}' with a vertex ({v}) whose weights or joints are not valid");
                }
            }

            weights[i] = mesh;
        }

        int clipCount = block.Count(MaxClips, 12, "animation clips");
        var clips = new AnimationClipData[clipCount];
        for (int i = 0; i < clips.Length; i++)
        {
            string clipName = block.String();
            float duration = block.F32();
            int channelCount = block.Count(MaxChannels, 4 + 4 + 2 + 12, "channels");
            if (!float.IsFinite(duration) || duration < 0)
            {
                throw Wrong(Name, $"has animation '{Clean(clipName)}' with a duration that is not valid");
            }

            var channels = new AnimationChannelData[channelCount];
            for (int c = 0; c < channels.Length; c++)
            {
                int target = block.I32();
                string targetName = block.String();
                byte path = block.U8();
                byte interpolation = block.U8();
                int components = block.ToInt(block.U32());
                int timeCount = block.Count(int.MaxValue, 4, "keyframes");
                float[] times = new float[timeCount];
                for (int k = 0; k < times.Length; k++)
                {
                    times[k] = block.F32();
                }

                int valueCount = block.Count(int.MaxValue, 4, "keyframe values");
                float[] values = new float[valueCount];
                for (int k = 0; k < values.Length; k++)
                {
                    values[k] = block.F32();
                }

                if (!Enum.IsDefined((AnimationTargetPath)path) || !Enum.IsDefined((AnimationInterpolation)interpolation) || components < 1 || target < -1
                    || (long)timeCount * components * ((AnimationInterpolation)interpolation == AnimationInterpolation.CubicSpline ? 3 : 1) != valueCount
                    || ((AnimationTargetPath)path == AnimationTargetPath.Translation || (AnimationTargetPath)path == AnimationTargetPath.Scale ? components != 3 : (AnimationTargetPath)path == AnimationTargetPath.Rotation && components != 4)
                    || !AllFinite(times) || !AllFinite(values))
                {
                    throw Wrong(Name, $"has animation '{Clean(clipName)}' with channel {c} that is not valid");
                }

                channels[c] = new AnimationChannelData(target, targetName, (AnimationTargetPath)path, (AnimationInterpolation)interpolation, times, values, components);
            }

            clips[i] = new AnimationClipData(clipName, duration, channels);
        }

        block.End();
        return new SkinContent(skins, instanceSkins, weights, clips);
    }

    /// <summary>
    /// The animation clips of the model, its joints, its sockets and the skeleton it names; no clips and no joints for one that has none and for every file before version 6: what plays the clips on another model needs nothing else of the file. The block that holds them is decoded
    /// here, its checksum is verified and every clip is checked.
    /// </summary>
    /// <exception cref="ContentException">The block does not decode, its checksum fails, or what it holds is not valid.</exception>
    public ModelAnimations ReadAnimations()
    {
        SkinContent? skin = ReadSkin();
        return new ModelAnimations(skin?.Skins ?? [], skin?.Clips ?? [], skin?.Skins.Length > 0 && skin.Weights.Any(static mesh => mesh is { Length: > 0 })) { Sockets = Sockets, Skeleton = Skeleton };
    }

    private static bool AllFinite(float[] values)
    {
        foreach (float value in values)
        {
            if (!float.IsFinite(value))
            {
                return false;
            }
        }

        return true;
    }

    // ---- Ragdoll ---------------------------------------------------------------------------------------------------------------------

    /// <summary>The <c>RAGD</c> block of a ragdoll, empty when there is none.</summary>
    private static byte[] RagdollBlock(ModelRagdoll? ragdoll)
    {
        if (ragdoll is null || ragdoll.IsEmpty)
        {
            return [];
        }

        var block = new MetaWriter();
        foreach (RagdollPart part in ragdoll.Parts)
        {
            block.String(part.Name);
            block.I32(part.Joint);
            block.I32(part.Parent);
            block.U8((byte)part.Shape);
            block.F32(part.Radius);
            block.F32(part.Length);
            block.F32(part.Mass);
            block.V3(part.Position);
            block.V4(new Vector4(part.Rotation.X, part.Rotation.Y, part.Rotation.Z, part.Rotation.W));
            block.V3(part.Anchor);
            block.V3(part.TwistAxis);
            block.V3(part.PlaneAxis);
            block.F32(part.TwistMin);
            block.F32(part.TwistMax);
            block.F32(part.SwingNormal);
            block.F32(part.SwingPlane);
        }

        return block.ToArray();
    }

    /// <summary>
    /// The ragdoll of the model (<see cref="ModelRagdoll.None"/> for a model imported without one, and for every file before version 6): its parts in the model's space at the bind pose. The block is decoded here, its
    /// checksum is verified and every part is checked.
    /// </summary>
    /// <exception cref="ContentException">The block does not decode, its checksum fails, or a part is not valid.</exception>
    public ModelRagdoll ReadRagdoll()
    {
        if (_extras.RagdollParts == 0)
        {
            return ModelRagdoll.None;
        }

        var block = new MetaReader(_asset.ReadBlock(RagdollKindId), Name, "RAGD block");
        var parts = new RagdollPart[_extras.RagdollParts];
        for (int i = 0; i < parts.Length; i++)
        {
            string partName = block.String();
            int joint = block.I32();
            int parent = block.I32();
            byte shape = block.U8();
            float radius = block.F32();
            float length = block.F32();
            float mass = block.F32();
            Vector3 position = block.V3();
            Vector4 rotation = block.V4();
            Vector3 anchor = block.V3();
            Vector3 twist = block.V3();
            Vector3 plane = block.V3();
            parts[i] = new RagdollPart(partName, joint, parent, (RagdollShape)shape, radius, length, mass, position, new Quaternion(rotation.X, rotation.Y, rotation.Z, rotation.W), anchor, twist, plane, block.F32(), block.F32(), block.F32(), block.F32());
        }

        block.End();
        try
        {
            return ModelRagdoll.FromParts(parts);
        }
        catch (ArgumentException e)
        {
            throw Wrong(Name, "has a ragdoll that is not valid: " + e.Message);
        }
    }
}
