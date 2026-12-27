using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Weft.Content.Animation;
using Weft.Content.Assets;
using Weft.Content.Formats;
using Weft.Content.Import;
using Weft.Content.Models;
using Weft.Core.Assets;
using Weft.Core.Graphics;
using Xunit;
using Project = Weft.Content.Tests.ModelSubAssetTests.Project;

namespace Weft.Content.Tests;

/// <summary>The ragdoll of a skinned model: made from its skeleton and weights, written into the model file next to the skin, read back, and what the file does with a ragdoll or a skin that lies.</summary>
public sealed class ModelRagdollTests
{
    private const float Degrees = MathF.PI / 180f;

    /// <summary>A joint of the test character: its name, its parent, where it is, and where the tube of vertices weighted to it ends (the position of its main child, or past its own for a leaf).</summary>
    private sealed record Bone(string Name, string? Parent, Vector3 Position, Vector3 End, float Radius);

    /// <summary>A person 1.9 m tall, standing on +Y and facing +Z, as a skinned model: 17 bones that each have a tube of vertices (every one weighted to its bone alone) of the radius the bone says.</summary>
    private static Bone[] Person(float forearmRadius = 0.04f) =>
    [
        new("Hips", null, new(0, 1.0f, 0), new(0, 1.1f, 0), 0.14f),
        new("Spine", "Hips", new(0, 1.1f, 0), new(0, 1.35f, 0), 0.13f),
        new("Chest", "Spine", new(0, 1.35f, 0), new(0, 1.6f, 0), 0.15f),
        new("Neck", "Chest", new(0, 1.6f, 0), new(0, 1.7f, 0), 0.05f),
        new("Head", "Neck", new(0, 1.7f, 0), new(0, 1.9f, 0), 0.1f),
        new("UpperArm.L", "Chest", new(0.2f, 1.55f, 0), new(0.5f, 1.55f, 0), 0.05f),
        new("Forearm.L", "UpperArm.L", new(0.5f, 1.55f, 0), new(0.75f, 1.55f, 0), forearmRadius),
        new("Hand.L", "Forearm.L", new(0.75f, 1.55f, 0), new(0.9f, 1.55f, 0), 0.035f),
        new("UpperArm.R", "Chest", new(-0.2f, 1.55f, 0), new(-0.5f, 1.55f, 0), 0.05f),
        new("Forearm.R", "UpperArm.R", new(-0.5f, 1.55f, 0), new(-0.75f, 1.55f, 0), forearmRadius),
        new("Hand.R", "Forearm.R", new(-0.75f, 1.55f, 0), new(-0.9f, 1.55f, 0), 0.035f),
        new("Thigh.L", "Hips", new(0.1f, 0.95f, 0), new(0.1f, 0.5f, 0), 0.08f),
        new("Shin.L", "Thigh.L", new(0.1f, 0.5f, 0), new(0.1f, 0.08f, 0), 0.06f),
        new("Foot.L", "Shin.L", new(0.1f, 0.08f, 0), new(0.1f, 0f, 0), 0.05f),
        new("Thigh.R", "Hips", new(-0.1f, 0.95f, 0), new(-0.1f, 0.5f, 0), 0.08f),
        new("Shin.R", "Thigh.R", new(-0.1f, 0.5f, 0), new(-0.1f, 0.08f, 0), 0.06f),
        new("Foot.R", "Shin.R", new(-0.1f, 0.08f, 0), new(-0.1f, 0f, 0), 0.05f),
    ];

    /// <summary>The model of <paramref name="bones"/>: a tube of 8 vertices at each of 4 stations along each bone, all weighted to that bone.</summary>
    private static ModelData Skinned(Bone[] bones, bool withClip = false)
    {
        var vertices = new List<Vertex>();
        var weights = new List<SkinVertex>();
        for (int b = 0; b < bones.Length; b++)
        {
            Vector3 axis = Vector3.Normalize(bones[b].End - bones[b].Position);
            Vector3 side = Math.Abs(axis.Y) > 0.9f ? Vector3.UnitX : Vector3.UnitY;
            Vector3 u = Vector3.Normalize(Vector3.Cross(axis, side));
            Vector3 v = Vector3.Cross(axis, u);
            for (int station = 0; station < 4; station++)
            {
                Vector3 centre = Vector3.Lerp(bones[b].Position, bones[b].End, station / 3f);
                for (int k = 0; k < 8; k++)
                {
                    // A regular octagon: the corners are on the circle, so every vertex is exactly the radius from the bone.
                    float c = k switch { 0 => 1f, 1 => 0.70710678f, 2 => 0f, 3 => -0.70710678f, 4 => -1f, 5 => -0.70710678f, 6 => 0f, _ => 0.70710678f };
                    float s = k switch { 0 => 0f, 1 => 0.70710678f, 2 => 1f, 3 => 0.70710678f, 4 => 0f, 5 => -0.70710678f, 6 => -1f, _ => -0.70710678f };
                    vertices.Add(new Vertex { Position = centre + (((u * c) + (v * s)) * bones[b].Radius), Normal = Vector3.UnitY });
                    weights.Add(new SkinVertex((ushort)b, 0, 0, 0, new Vector4(1, 0, 0, 0)));
                }
            }
        }

        uint[] indices = [.. Enumerable.Range(0, vertices.Count - 2).SelectMany(i => new uint[] { (uint)i, (uint)i + 1, (uint)i + 2 })];
        var joints = new SkeletonJoint[bones.Length];
        for (int b = 0; b < bones.Length; b++)
        {
            int parent = bones[b].Parent is null ? -1 : Array.FindIndex(bones, x => x.Name == bones[b].Parent);
            Vector3 local = bones[b].Position - (parent < 0 ? Vector3.Zero : bones[parent].Position);
            joints[b] = new SkeletonJoint(bones[b].Name, parent, Matrix4x4.CreateTranslation(-bones[b].Position), local, Quaternion.Identity, Vector3.One);
        }

        var mesh = new MeshData("body", [.. vertices], indices, -1, new Vector3(-1, 0, -1), new Vector3(1, 2, 1)) { SkinVertices = [.. weights] };
        AnimationClipData[] clips = withClip
            ? [new AnimationClipData("wave", 1.5f, [new AnimationChannelData(6, "Forearm.L", AnimationTargetPath.Rotation, AnimationInterpolation.Linear, [0f, 1.5f], [0, 0, 0, 1, 0, 0.70710677f, 0, 0.70710677f], 4)])]
            : [];
        return new ModelData
        {
            Name = "person",
            Meshes = [mesh],
            Instances = [new MeshInstance(0, Matrix4x4.Identity, 0)],
            Materials = [],
            Textures = [],
            Lights = [],
            BoundsMin = new Vector3(-1, 0, -1),
            BoundsMax = new Vector3(1, 2, 1),
            Skins = [new SkinData("armature", joints)],
            Animations = clips,
        };
    }

    private static ImportRagdoll Settings(float radiusScale = 1f, float mass = 70f, IReadOnlyList<string>? bones = null, params ImportRagdollBone[] overrides) =>
        new(bones ?? [], mass, radiusScale, overrides);

    private static RagdollPart Part(ModelRagdoll ragdoll, string joint) => ragdoll.Parts[ragdoll.FindPart(joint)];

    [Fact]
    public void APersonGetsAPartForEachBoneAndTheyHangFromEachOther()
    {
        ModelRagdoll ragdoll = ModelRagdoll.Generate(Skinned(Person()), Settings());

        Assert.Equal(17, ragdoll.Parts.Count);
        Assert.Equal("Hips", ragdoll.Parts[0].Name);
        Assert.Equal(-1, ragdoll.Parts[0].Parent);
        Assert.Equal("Hips", ragdoll.Parts[Part(ragdoll, "Spine").Parent].Name);
        Assert.Equal("UpperArm.L", ragdoll.Parts[Part(ragdoll, "Forearm.L").Parent].Name);
        Assert.Equal("Neck", ragdoll.Parts[Part(ragdoll, "Head").Parent].Name);
        Assert.Equal("Hips", ragdoll.Parts[Part(ragdoll, "Thigh.R").Parent].Name);
        for (int i = 1; i < ragdoll.Parts.Count; i++)
        {
            Assert.True(ragdoll.Parts[i].Parent < i);
        }

        Assert.Equal(70f, ragdoll.Parts.Sum(p => p.Mass), 0.01f);
        Assert.All(ragdoll.Parts, p => Assert.True(p.Mass > 0));
        Assert.True(Part(ragdoll, "Thigh.L").Mass > Part(ragdoll, "Hand.L").Mass * 4);
        Assert.Equal("ragdoll, 17 parts, 70 kg", ragdoll.ToString());
    }

    [Fact]
    public void ACapsuleIsAsWideAsTheVerticesAroundItsBoneAndGoesFromJointToJoint()
    {
        ModelRagdoll ragdoll = ModelRagdoll.Generate(Skinned(Person(forearmRadius: 0.04f)), Settings());
        RagdollPart forearm = Part(ragdoll, "Forearm.L");

        Assert.Equal(0.04f, forearm.Radius, 0.002f);
        Assert.Equal(0.25f, forearm.Length, 0.002f);
        Assert.Equal(new Vector3(0.625f, 1.55f, 0), forearm.Position, new Vector3Comparer(0.002f));
        Assert.Equal(new Vector3(0.5f, 1.55f, 0), forearm.Anchor, new Vector3Comparer(0.002f));
        Assert.Equal(RagdollShape.Capsule, forearm.Shape);
        // The part's long axis (Y) is turned along the bone, +X.
        Assert.Equal(Vector3.UnitX, Vector3.Transform(Vector3.UnitY, forearm.Rotation), new Vector3Comparer(0.001f));

        ModelRagdoll fat = ModelRagdoll.Generate(Skinned(Person(forearmRadius: 0.04f)), Settings(radiusScale: 2f));
        Assert.Equal(0.08f, Part(fat, "Forearm.L").Radius, 0.004f);
        ModelRagdoll thick = ModelRagdoll.Generate(Skinned(Person(forearmRadius: 0.07f)), Settings());
        Assert.Equal(0.07f, Part(thick, "Forearm.L").Radius, 0.003f);
    }

    [Fact]
    public void ALongBoneThatIsOnlyAFewStrayVerticesDoesNotMakeAFatPart()
    {
        // A tenth of the vertices of a forearm are a long way off its bone (a flare of cloth): the radius is what most of them say.
        Bone[] bones = Person();
        ModelData model = Skinned(bones);
        MeshData mesh = model.Meshes[0];
        int first = Array.FindIndex(bones, b => b.Name == "Forearm.L") * 32;
        for (int v = first; v < first + 3; v++)
        {
            mesh.Vertices[v].Position += new Vector3(0, 0, 0.4f);
        }

        Assert.Equal(0.04f, Part(ModelRagdoll.Generate(model, Settings()), "Forearm.L").Radius, 0.003f);
    }

    [Fact]
    public void TheLimitsOfEachJointAreWhatItsNameSays()
    {
        ModelRagdoll ragdoll = ModelRagdoll.Generate(Skinned(Person()), Settings());

        // An elbow and a knee bend one way about one axis, the twist axis: 0 to 145 and 0 to 140 degrees.
        RagdollPart elbow = Part(ragdoll, "Forearm.L");
        Assert.Equal((0f, 145f * Degrees), (elbow.TwistMin, elbow.TwistMax));
        Assert.Equal(-Vector3.UnitY, elbow.TwistAxis, new Vector3Comparer(0.001f)); // bone (+X) x forward (+Z)
        Assert.Equal(Vector3.UnitY, Part(ragdoll, "Forearm.R").TwistAxis, new Vector3Comparer(0.001f)); // the other side is mirrored
        RagdollPart knee = Part(ragdoll, "Shin.L");
        Assert.Equal((0f, 140f * Degrees), (knee.TwistMin, knee.TwistMax));
        Assert.Equal(Vector3.Cross(-Vector3.UnitY, -Vector3.UnitZ), knee.TwistAxis, new Vector3Comparer(0.001f)); // bends the other way: back

        // The others are ball joints about the bone.
        RagdollPart shoulder = Part(ragdoll, "UpperArm.L");
        Assert.Equal((-50f * Degrees, 50f * Degrees, 85f * Degrees, 80f * Degrees), (shoulder.TwistMin, shoulder.TwistMax, shoulder.SwingNormal, shoulder.SwingPlane));
        Assert.Equal(Vector3.UnitX, shoulder.TwistAxis, new Vector3Comparer(0.001f));
        Assert.Equal(Vector3.UnitY, shoulder.PlaneAxis, new Vector3Comparer(0.001f)); // arms swing about the up axis
        RagdollPart hip = Part(ragdoll, "Thigh.R");
        Assert.Equal((35f * Degrees, 80f * Degrees, 45f * Degrees), (hip.TwistMax, hip.SwingNormal, hip.SwingPlane));
        Assert.Equal(Vector3.UnitX, hip.PlaneAxis, new Vector3Comparer(0.001f)); // legs about the side-to-side axis
        Assert.Equal((35f * Degrees, 30f * Degrees, 25f * Degrees), (Part(ragdoll, "Neck").TwistMax, Part(ragdoll, "Neck").SwingNormal, Part(ragdoll, "Neck").SwingPlane));
        Assert.Equal(40f * Degrees, Part(ragdoll, "Head").TwistMax);

        foreach (RagdollPart part in ragdoll.Parts)
        {
            Assert.Equal(1f, part.TwistAxis.Length(), 0.001f);
            Assert.Equal(0f, Vector3.Dot(part.TwistAxis, part.PlaneAxis), 0.001f);
            Assert.True(part.TwistMin <= part.TwistMax);
        }
    }

    [Fact]
    public void AJointWhoseNameAloneSaysAnotherThingHasTheLimitsOfWhatItIsInThePerson()
    {
        // Motion capture skeletons: the arm begins at the "shoulder" and the leg at the "hip", which alone would be a collar bone and a pelvis.
        static string Renamed(string name) => name.Replace("UpperArm", "Shoulder", StringComparison.Ordinal).Replace("Forearm", "Elbow", StringComparison.Ordinal).Replace("Thigh", "Hip", StringComparison.Ordinal).Replace("Shin", "Knee", StringComparison.Ordinal);
        ModelRagdoll plain = ModelRagdoll.Generate(Skinned(Person()), Settings());
        ModelRagdoll captured = ModelRagdoll.Generate(Skinned([.. Person().Select(b => b with { Name = Renamed(b.Name), Parent = b.Parent is null ? null : Renamed(b.Parent) })]), Settings());
        Assert.Contains(captured.Parts, p => p.Name == "Hip.L");
        Assert.Equal(plain.Parts.Select(p => (p.TwistMin, p.TwistMax, p.SwingNormal, p.SwingPlane)), captured.Parts.Select(p => (p.TwistMin, p.TwistMax, p.SwingNormal, p.SwingPlane)));
    }

    [Theory]
    [InlineData("mixamorig:LeftUpLeg", "Thigh")]
    [InlineData("mixamorig:LeftForeArm", "Forearm")]
    [InlineData("upper_arm.L", "UpperArm")]
    [InlineData("lowerarm_r", "Forearm")]
    [InlineData("CC_Base_L_Calf", "Shin")]
    [InlineData("thigh_l", "Thigh")]
    [InlineData("pelvis", "Pelvis")]
    [InlineData("Spine2", "Spine")]
    [InlineData("mixamorig:Head", "Head")]
    [InlineData("tail_03", "Other")]
    public void JointNamesAreMatchedTheWayCommonRigsWriteThem(string name, string expected)
    {
        Assert.Equal(expected, ModelRagdoll.Categorize(name, ModelRagdoll.Category.Root).ToString());
    }

    [Fact]
    public void ALegUnderAnUpLegIsAShinAndAnArmUnderAnUpperArmAForearm()
    {
        Assert.Equal(ModelRagdoll.Category.Shin, ModelRagdoll.Categorize("mixamorig:LeftLeg", ModelRagdoll.Category.Thigh));
        Assert.Equal(ModelRagdoll.Category.Thigh, ModelRagdoll.Categorize("mixamorig:LeftLeg", ModelRagdoll.Category.Pelvis));
        Assert.Equal(ModelRagdoll.Category.Forearm, ModelRagdoll.Categorize("Arm.R", ModelRagdoll.Category.UpperArm));
    }

    [Fact]
    public void TheSameModelAndSettingsMakeTheSamePartsAndTheSameBytes()
    {
        ModelData model = Skinned(Person());
        ModelRagdoll first = ModelRagdoll.Generate(model, Settings());
        ModelRagdoll second = ModelRagdoll.Generate(Skinned(Person()), Settings());

        Assert.Equal(first.Parts, second.Parts); // records: every number is equal, to the bit
        Assert.Equal(WmdlFile.Write(model, new WmdlWriteOptions { Ragdoll = first }), WmdlFile.Write(Skinned(Person()), new WmdlWriteOptions { Ragdoll = second }));
    }

    [Fact]
    public void TheBonesAListsAreTheOnlyPartsAndAnUnknownOneIsAnError()
    {
        ModelData model = Skinned(Person());
        ModelRagdoll three = ModelRagdoll.Generate(model, Settings(bones: ["Head", "Hips", "Hand.L"]));

        Assert.Equal(["Hips", "Head", "Hand.L"], three.Parts.Select(p => p.Name)); // a part hangs from the nearest part above it
        Assert.Equal(0, Part(three, "Head").Parent);
        Assert.Equal(0, Part(three, "Hand.L").Parent);
        Assert.Equal(70f, three.Parts.Sum(p => p.Mass), 0.01f);

        ContentException e = Assert.Throws<ContentException>(() => ModelRagdoll.Generate(model, Settings(bones: ["Hips", "Tail"])));
        Assert.Contains("'Tail'", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void WhatABoneElementSaysReplacesWhatTheImportChose()
    {
        ModelData model = Skinned(Person());
        var bone = new ImportRagdollBone("Forearm.L", RagdollShape.Box, 0.1f, 0.4f, 5f, -10f, 90f, 12f, 34f);
        ModelRagdoll ragdoll = ModelRagdoll.Generate(model, Settings(mass: 80f, overrides: bone));
        RagdollPart forearm = Part(ragdoll, "Forearm.L");

        Assert.Equal(RagdollShape.Box, forearm.Shape);
        Assert.Equal((0.1f, 0.4f, 5f), (forearm.Radius, forearm.Length, forearm.Mass));
        Assert.Equal((-10f * Degrees, 90f * Degrees, 12f * Degrees, 34f * Degrees), (forearm.TwistMin, forearm.TwistMax, forearm.SwingNormal, forearm.SwingPlane));
        Assert.Equal(80f, ragdoll.Parts.Sum(p => p.Mass), 0.01f); // the rest of the mass is split between the other parts
        Assert.Equal(145f * Degrees, Part(ragdoll, "Forearm.R").TwistMax, 1e-5f); // the other side is untouched
    }

    [Fact]
    public void ALongChainHasAtMostThirtyTwoPartsAndAModelWithNoSkinNone()
    {
        Bone[] chain = [.. Enumerable.Range(0, 40).Select(i => new Bone($"Link{i}", i == 0 ? null : $"Link{i - 1}", new Vector3(i * 0.1f, 1f, 0), new Vector3((i + 1) * 0.1f, 1f, 0), 0.03f))];
        Assert.Equal(ModelRagdoll.MaxGeneratedParts, ModelRagdoll.Generate(Skinned(chain), Settings()).Parts.Count);

        ModelData noSkin = new() { Name = "rock", Meshes = [], Instances = [], Materials = [], Textures = [], Lights = [], BoundsMin = default, BoundsMax = default };
        Assert.Contains("has no skin", Assert.Throws<ContentException>(() => ModelRagdoll.Generate(noSkin, Settings())).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheRagdollAndTheSkinAreInTheFileAndComeBackExactly()
    {
        ModelData model = Skinned(Person(), withClip: true);
        ModelRagdoll ragdoll = ModelRagdoll.Generate(model, Settings());
        byte[] file = WmdlFile.Write(model, new WmdlWriteOptions { Ragdoll = ragdoll });

        WmdlFile read = WmdlFile.Read(file, "person.wmdl");
        Assert.Equal(WmdlFile.FormatVersion, read.Container.FormatVersion);
        Assert.True(read.HasSkin);
        Assert.Equal(17, read.RagdollPartCount);
        Assert.Equal(["META", "V000", "I000", "SKIN", "RAGD"], read.Container.Blocks.Select(b => b.KindName));
        Assert.Equal(ragdoll.Parts, read.ReadRagdoll().Parts);

        ModelData back = read.ToModelData([]);
        SkinData skin = Assert.Single(back.Skins);
        Assert.Equal("armature", skin.Name);
        Assert.Equal(model.Skins[0].Joints, skin.Joints);
        Assert.Equal(0, Assert.Single(back.Instances).SkinIndex);
        Assert.Equal(model.Meshes[0].SkinVertices, back.Meshes[0].SkinVertices);
        AnimationClipData clip = Assert.Single(back.Animations);
        Assert.Equal(("wave", 1.5f), (clip.Name, clip.Duration));
        AnimationChannelData channel = Assert.Single(clip.Channels);
        Assert.Equal((6, "Forearm.L", AnimationTargetPath.Rotation, AnimationInterpolation.Linear, 4), (channel.TargetIndex, channel.TargetName, channel.Path, channel.Interpolation, channel.ComponentsPerValue));
        Assert.Equal(model.Animations[0].Channels[0].Values, channel.Values);

        using var dump = new StringWriter();
        AssetDumpers.Dump(file, "person.wmdl", dump);
        Assert.Contains("ragdoll = 17 parts", dump.ToString(), StringComparison.Ordinal);
        Assert.Contains("in SKIN", dump.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void AModelWithoutASkeletonOrARagdollHasNeitherBlock()
    {
        byte[] file = WmdlFile.Write(new ModelData { Name = "m", Meshes = [], Instances = [], Materials = [], Textures = [], Lights = [], BoundsMin = default, BoundsMax = default });

        WmdlFile read = WmdlFile.Read(file, "m.wmdl");
        Assert.False(read.HasSkin);
        Assert.Equal(0, read.RagdollPartCount);
        Assert.Same(ModelRagdoll.None, read.ReadRagdoll());
        Assert.Equal(["META"], read.Container.Blocks.Select(b => b.KindName));
        Assert.Empty(read.ToModelData([]).Skins);
    }

    /// <summary>The same file with another META and other blocks: the checksums are right, so the reader has to judge the content.</summary>
    private static byte[] Rewrap(byte[] file, int version, Func<byte[], byte[]> meta, Func<uint, byte[], byte[]?>? block = null)
    {
        BinaryAsset asset = BinaryAsset.Read(file, "x");
        var writer = new BinaryAssetWriter(WmdlFile.Magic, version);
        writer.AddMeta(meta(asset.Meta.ToArray()));
        for (int i = 1; i < asset.Blocks.Count; i++)
        {
            BinaryBlock b = asset.Blocks[i];
            byte[]? raw = asset.ReadBlock(i).ToArray();
            raw = block is null ? raw : block(b.Kind, raw);
            if (raw is not null)
            {
                writer.AddBlock(b.Kind, raw, b.Codec, b.AlignmentLog2, b.Stride, b.Flags);
            }
        }

        return writer.ToArray();
    }

    [Fact]
    public void AVersion5FileIsReadAsAModelWithNoSkinAndNoRagdoll()
    {
        ModelData model = Skinned(Person());
        byte[] v6 = WmdlFile.Write(model, new WmdlWriteOptions { Ragdoll = ModelRagdoll.Generate(model, Settings()) });
        byte[] v5 = Rewrap(v6, 5, meta => meta[..^16], (kind, raw) => kind == WmdlFile.SkinKindId || kind == WmdlFile.RagdollKindId ? null : raw); // version 6 added three numbers to the end of META and the two blocks, version 8 a name

        WmdlFile read = WmdlFile.Read(v5, "old.wmdl");

        Assert.Equal(5, read.Container.FormatVersion);
        Assert.False(read.HasSkin);
        Assert.Same(ModelRagdoll.None, read.ReadRagdoll());
        ModelData back = read.ToModelData([]);
        Assert.Single(back.Meshes);
        Assert.Empty(back.Skins);
        Assert.Null(back.Meshes[0].SkinVertices);
    }

    [Fact]
    public void AVersion6FileIsReadWithNothingBetweenItsJoints()
    {
        ModelData model = Skinned(Person(), withClip: true);
        byte[] v7 = WmdlFile.Write(model, new WmdlWriteOptions { Ragdoll = ModelRagdoll.Generate(model, Settings()) });

        // Version 7 added a matrix after the skin's name and one at the end of each joint.
        byte[] skin = [];
        _ = Rewrap(v7, 7, m => m, (kind, raw) => kind == WmdlFile.SkinKindId ? skin = raw : raw);
        var old = new List<byte>(skin);
        int at = 4 + 4 + "armature".Length;
        old.RemoveRange(at, 64);
        at += 4;
        foreach (Bone bone in Person())
        {
            at += 4 + bone.Name.Length + 4 + 64 + 12 + 16 + 12;
            old.RemoveRange(at, 64);
        }

        byte[] v6 = Rewrap(v7, 6, meta => [.. meta[..^16], .. BitConverter.GetBytes(old.Count), .. meta[^12..^4]], (kind, raw) => kind == WmdlFile.SkinKindId ? [.. old] : raw);
        WmdlFile read = WmdlFile.Read(v6, "old.wmdl");
        ModelData back = read.ToModelData([]);

        Assert.Equal(6, read.Container.FormatVersion);
        Assert.Equal(model.Skins[0].Joints, back.Skins[0].Joints);
        Assert.Equal(Matrix4x4.Identity, back.Skins[0].MeshToModel);
        Assert.Equal(model.Meshes[0].SkinVertices, back.Meshes[0].SkinVertices);
        Assert.Single(back.Animations);
        Assert.Equal(17, read.ReadRagdoll().Parts.Count);
    }

    [Fact]
    public void AMeshInOtherUnitsAndAxesThanTheModelHasTheRagdollOfTheModel()
    {
        // The same person, in centimetres and lying on the back, as a converted FBX file has it: the skin says how it is put in the model.
        ModelData model = Skinned(Person());
        ModelRagdoll expected = ModelRagdoll.Generate(model, Settings());
        Matrix4x4 meshToModel = Matrix4x4.CreateScale(0.01f) * Matrix4x4.CreateRotationX(-MathF.PI / 2);
        Assert.True(Matrix4x4.Invert(meshToModel, out Matrix4x4 modelToMesh));
        MeshData mesh = model.Meshes[0];
        for (int v = 0; v < mesh.Vertices.Length; v++)
        {
            mesh.Vertices[v].Position = Vector3.Transform(mesh.Vertices[v].Position, modelToMesh);
        }

        SkinData skin = model.Skins[0];
        ModelRagdoll ragdoll = ModelRagdoll.Generate(new ModelData
        {
            Name = model.Name,
            Meshes = model.Meshes,
            Instances = model.Instances,
            Materials = [],
            Textures = [],
            Lights = [],
            BoundsMin = model.BoundsMin,
            BoundsMax = model.BoundsMax,
            Skins = [new SkinData(skin.Name, [.. skin.Joints.Select(j => j with { InverseBindMatrix = meshToModel * j.InverseBindMatrix })]) { MeshToModel = meshToModel }],
        }, Settings());

        Assert.Equal(expected.Parts.Count, ragdoll.Parts.Count);
        foreach ((RagdollPart want, RagdollPart got) in expected.Parts.Zip(ragdoll.Parts))
        {
            Assert.Equal((want.Name, want.Joint, want.Parent), (got.Name, got.Joint, got.Parent));
            Assert.Equal(want.Position, got.Position, new Vector3Comparer(0.001f));
            Assert.Equal(want.Anchor, got.Anchor, new Vector3Comparer(0.001f));
            Assert.Equal(want.Radius, got.Radius, 0.001f);
            Assert.Equal(want.Length, got.Length, 0.001f);
        }
    }

    [Fact]
    public void AFileThatLiesAboutItsSkinOrItsRagdollIsRefused()
    {
        ModelData model = Skinned(Person(), withClip: true);
        byte[] file = WmdlFile.Write(model, new WmdlWriteOptions { Ragdoll = ModelRagdoll.Generate(model, Settings()) });

        static void Refuses(Action read, string reason) => Assert.Contains(reason, Assert.Throws<ContentException>(read).Message, StringComparison.Ordinal);

        // A block that META does not ask for, or one it asks for and that is not there.
        Refuses(() => WmdlFile.Read(Rewrap(file, WmdlFile.FormatVersion, m => m, (kind, raw) => kind == WmdlFile.RagdollKindId ? null : raw), "x.wmdl"), "blocks");
        Refuses(() => WmdlFile.Read(Rewrap(file, WmdlFile.FormatVersion, m => m, (kind, raw) => kind == WmdlFile.SkinKindId ? null : raw), "x.wmdl"), "blocks");

        // META counts that cannot be true.
        Refuses(() => WmdlFile.Read(Rewrap(file, WmdlFile.FormatVersion, m => [.. m[..^12], 0, 0, 0, 0, .. m[^8..]]), "x.wmdl"), "0 parts"); // 0 parts, with bytes
        Refuses(() => WmdlFile.Read(Rewrap(file, WmdlFile.FormatVersion, m => [.. m[..^12], 65, 0, 0, 0, .. m[^8..]]), "x.wmdl"), "65 parts");
        Refuses(() => WmdlFile.Read(Rewrap(file, WmdlFile.FormatVersion, m => [.. m[..^16], 255, 255, 255, 255, .. m[^12..]]), "x.wmdl"), "skin");

        // A block that says what the file does not allow.
        byte[] Skin(Func<byte[], byte[]> change) => Rewrap(file, WmdlFile.FormatVersion, m => m, (kind, raw) => kind == WmdlFile.SkinKindId ? change(raw) : raw);
        Refuses(() => WmdlFile.Read(Skin(raw => raw[..^1]), "x.wmdl"), "bytes");
        Refuses(() => WmdlFile.Read(file.AsMemory(0, file.Length - 1), "x.wmdl"), "x.wmdl"); // a damaged container is the container's to refuse

        // The weights of a vertex name a joint the skin does not have: the vertex block comes after the skins (4 + the skin's name and joints) and the nodes' skins.
        byte[] raw = BinaryAsset.Read(file, "x").ReadBlock(BinaryAsset.Read(file, "x").Blocks.ToList().FindIndex(b => b.Kind == WmdlFile.SkinKindId)).ToArray();
        int joints = Person().Length;
        int offset = 4 + 4 + "armature".Length + 64 + 4 + Person().Sum(b => 4 + b.Name.Length + 4 + 64 + 12 + 16 + 12 + 64) + 4 + 1; // the skin count, the skin, the node's skin, the first mesh's flag
        Assert.Equal(1, raw[offset - 1]);
        Refuses(() => WmdlFile.Read(Skin(r => { byte[] c = [.. r]; c[offset] = (byte)joints; return c; }), "x.wmdl").ToModelData([]), "weights or joints");
        Refuses(() => WmdlFile.Read(Skin(r => { byte[] c = [.. r]; c[offset - 1 - 4] = 9; return c; }), "x.wmdl").ToModelData([]), "the skin 9");
    }

    [Fact]
    public void AGarbledRagdollBlockIsRefusedAndNeverCrashes()
    {
        ModelData model = Skinned(Person());
        byte[] file = WmdlFile.Write(model, new WmdlWriteOptions { Ragdoll = ModelRagdoll.Generate(model, Settings()) });
        var random = new Random(7);
        int refused = 0;
        for (int round = 0; round < 60; round++)
        {
            byte[] changed = Rewrap(file, WmdlFile.FormatVersion, m => m, (kind, raw) =>
            {
                if (kind != WmdlFile.RagdollKindId)
                {
                    return raw;
                }

                byte[] c = [.. raw];
                for (int k = 0; k < 3; k++)
                {
                    c[random.Next(c.Length)] = (byte)random.Next(256);
                }

                return c;
            });
            try
            {
                WmdlFile.Read(changed, "x.wmdl").ReadRagdoll();
            }
            catch (ContentException)
            {
                refused++;
            }
        }

        Assert.True(refused > 0);
    }

    [Fact]
    public void TheSidecarsRagdollElementIsReadAndEditedInPlace()
    {
        const string Element = "<Ragdoll bones=\"Hips, Head Hand.L\" mass=\"80\" radiusScale=\"1.5\"><Bone name=\"Forearm.L\" shape=\"box\" radius=\"0.05\" twistMax=\"90\"/><Bone name=\"Head\" mass=\"6\" swing1=\"20\"/></Ragdoll>";
        ImportSettings settings = ImportSettings.Parse($"<Import>{Element}</Import>", "x.wimp");

        ImportRagdoll ragdoll = Assert.IsType<ImportRagdoll>(settings.Ragdoll);
        Assert.Equal(["Hips", "Head", "Hand.L"], ragdoll.Bones);
        Assert.Equal((80f, 1.5f), (ragdoll.Mass, ragdoll.RadiusScale));
        Assert.Equal(new ImportRagdollBone("Forearm.L", RagdollShape.Box, 0.05f, null, null, null, 90f, null, null), ragdoll.Overrides[0]);
        Assert.Equal(new ImportRagdollBone("Head", null, null, null, 6f, null, null, 20f, null), ragdoll.Overrides[1]);

        ImportRagdoll automatic = Assert.IsType<ImportRagdoll>(ImportSettings.Parse("<Import><Ragdoll/></Import>", "x.wimp").Ragdoll);
        Assert.Empty(automatic.Bones);
        Assert.Empty(automatic.Overrides);
        Assert.Equal((70f, 1f), (automatic.Mass, automatic.RadiusScale));
        Assert.Null(ImportSettings.Parse("<Import/>", "x.wimp").Ragdoll);

        // The text of the element is edited without touching what is around it.
        const string Sidecar = "<Import version=\"2\">\n  <!-- keep -->\n  <Collision kind=\"box\"/>\n</Import>\n";
        Assert.Null(ImportSidecar.ReadRagdoll(Sidecar));
        string added = ImportSidecar.SetRagdoll(Sidecar, Element);
        Assert.Equal(Element, ImportSidecar.ReadRagdoll(added));
        Assert.Contains("<!-- keep -->", added, StringComparison.Ordinal);
        Assert.Equal("<Collision kind=\"box\"/>", ImportSidecar.ReadCollision(added));
        Assert.Equal("<Ragdoll mass=\"50\"/>", ImportSidecar.ReadRagdoll(ImportSidecar.SetRagdoll(added, "<Ragdoll mass=\"50\"/>")));
        Assert.Equal(Sidecar, ImportSidecar.SetRagdoll(added, null));
        Assert.Throws<ArgumentException>(() => ImportSidecar.SetRagdoll(Sidecar, "<Collision kind=\"box\"/>"));
        Assert.Throws<ArgumentException>(() => ImportSidecar.SetRagdoll(Sidecar, "<Ragdoll>\n</Ragdoll>"));
        string fresh = ImportSidecar.SetRagdoll("", "<Ragdoll/>");
        Assert.Contains("<Import", fresh, StringComparison.Ordinal);
        Assert.Equal("<Ragdoll/>", ImportSidecar.ReadRagdoll(fresh));
    }

    [Theory]
    [InlineData("<Ragdoll bones=\"Hips Hips\"/>", "used twice")]
    [InlineData("<Ragdoll><Bone name=\"A\"/><Bone name=\"A\"/></Ragdoll>", "used twice")]
    [InlineData("<Ragdoll mass=\"0\"/>", "mass")]
    [InlineData("<Ragdoll radiusScale=\"100\"/>", "radiusScale")]
    [InlineData("<Ragdoll><Bone name=\"A\" shape=\"cone\"/></Ragdoll>", "shape")]
    [InlineData("<Ragdoll><Bone name=\"A\" swing1=\"200\"/></Ragdoll>", "swing1")]
    public void ARagdollTheSchemaDoesNotAllowIsRefused(string element, string reason)
    {
        ContentException e = Assert.Throws<ContentException>(() => ImportSettings.Parse($"<Import>{element}</Import>", "x.wimp"));
        Assert.Contains(reason, e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ImportingASkinnedModelKeepsItsSkinAndMakesItsRagdoll()
    {
        using var project = new Project();
        project.Write("rig.glb", AnimationImportTests.BuildSkinnedMorphAnimatedGlb());
        project.Write("rig.glb.wimp", "<Import version=\"1\"><Ragdoll bones=\"RootJoint ChildJoint\" mass=\"10\"/></Import>");

        ImportReport report = project.Import();

        Assert.Empty(report.Failed);
        var loader = new ContentLoader(project.Files);
        ModelRagdoll ragdoll = loader.LoadModelRagdoll("res://rig.glb");
        Assert.Equal(["RootJoint", "ChildJoint"], ragdoll.Parts.Select(p => p.Name));
        Assert.Equal(10f, ragdoll.Parts.Sum(p => p.Mass), 0.01f);

        // The skin, the weights and the clip are in the imported file: they were not before version 6.
        ModelData model = loader.LoadModel("res://rig.glb");
        SkinData skin = Assert.Single(model.Skins);
        Assert.Equal(["RootJoint", "ChildJoint"], skin.Joints.Select(j => j.Name));
        Assert.Equal(0, model.Instances[0].SkinIndex);
        Assert.NotNull(model.Meshes[0].SkinVertices);
        Assert.Equal("Wave", Assert.Single(model.Animations).Name);
    }

    [Fact]
    public void AModelWithoutARagdollElementHasNoRagdollAndAnElementOnAModelWithoutASkinFailsItsImport()
    {
        using var project = new Project();
        project.Write("rig.glb", AnimationImportTests.BuildSkinnedMorphAnimatedGlb());
        project.Write("crate.glb", ModelSubAssetTests.Crate());
        project.Write("crate.glb.wimp", "<Import version=\"1\"><Ragdoll/></Import>");

        ImportReport report = project.Import();

        Assert.Same(ModelRagdoll.None, new ContentLoader(project.Files).LoadModelRagdoll("res://rig.glb"));
        Assert.Contains(report.Failed, f => f.Message.Contains("has no skin", StringComparison.Ordinal));
    }

    private sealed class Vector3Comparer(float tolerance) : IEqualityComparer<Vector3>
    {
        public bool Equals(Vector3 a, Vector3 b) => Vector3.Distance(a, b) <= tolerance;

        public int GetHashCode(Vector3 v) => 0;
    }
}
