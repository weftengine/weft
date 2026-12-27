using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Weft.Content.Animation;
using Weft.Content.Assets;
using Weft.Core.Assets;
using Weft.Core.Logging;
using Xunit;

namespace Weft.Content.Tests;

public class AnimationImportTests
{
    private const string PlainNodes = """
        { "name": "MeshNode", "mesh": 0, "skin": 0 },
        { "name": "RootJoint", "children": [2], "translation": [0, 1, 0] },
        { "name": "ChildJoint", "translation": [0, 1, 0] }
        """;

    internal static byte[] BuildSkinnedMorphAnimatedGlb(string nodes = PlainNodes, string roots = "0, 1", string joints = "1, 2", Matrix4x4[]? inverseBinds = null, Func<string, string>? edit = null)
    {
        // Build binary buffer:
        // 0: positions (3 * vec3 = 36 bytes)
        // 36: normals (3 * vec3 = 36 bytes)
        // 72: joints (3 * 4 ushort = 24 bytes)
        // 96: weights (3 * vec4 = 48 bytes)
        // 144: morph pos deltas (3 * vec3 = 36 bytes)
        // 180: indices (3 ushort = 6 bytes + 2 pad = 8 bytes)
        // 188: IBMs (2 * mat4 = 128 bytes)
        // 316: anim times (2 floats = 8 bytes)
        // 324: anim translations (2 * vec3 = 24 bytes)
        // 348: anim rotations (2 * vec4 = 32 bytes)
        // 380: anim morph weights (2 * float = 8 bytes)
        // Total = 388 bytes
        using var bin = new MemoryStream();
        using (var bw = new BinaryWriter(bin, Encoding.UTF8, leaveOpen: true))
        {
            // Positions
            WriteFloats(bw, [0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f]);
            // Normals
            WriteFloats(bw, [0f, 0f, 1f, 0f, 0f, 1f, 0f, 0f, 1f]);
            // Joints (ushort4)
            WriteUShorts(bw, [0, 1, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0]);
            // Weights (unnormalized 2,2,0,0 -> should normalize to 0.5, 0.5, 0, 0)
            WriteFloats(bw, [2f, 2f, 0f, 0f, 1f, 0f, 0f, 0f, 0.25f, 0.75f, 0f, 0f]);
            // Morph position deltas
            WriteFloats(bw, [0f, 0.5f, 0f, 0f, 0.5f, 0f, 0f, 0.5f, 0f]);
            // Indices (3 ushorts + 2 bytes padding)
            WriteUShorts(bw, [0, 1, 2, 0]);
            // IBMs (2 identity matrices)
            foreach (Matrix4x4 m in inverseBinds ?? [Matrix4x4.Identity, Matrix4x4.Identity])
            {
                WriteFloats(bw, [m.M11, m.M12, m.M13, m.M14, m.M21, m.M22, m.M23, m.M24, m.M31, m.M32, m.M33, m.M34, m.M41, m.M42, m.M43, m.M44]);
            }

            // Anim times
            WriteFloats(bw, [0f, 1.5f]);
            // Anim translations
            WriteFloats(bw, [0f, 0f, 0f, 0f, 2f, 0f]);
            // Anim rotations
            WriteFloats(bw, [0f, 0f, 0f, 1f, 0f, 0.70710677f, 0f, 0.70710677f]);
            // Anim morph weights
            WriteFloats(bw, [0f, 1f]);
        }

        byte[] binBytes = bin.ToArray();
        string json = """
            {
              "asset": { "version": "2.0" },
              "scene": 0,
              "scenes": [{ "nodes": [ROOT_LIST] }],
              "nodes": [NODE_LIST],
              "skins": [
                { "name": "Armature", "joints": [JOINT_LIST], "inverseBindMatrices": 6 }
              ],
              "meshes": [
                {
                  "name": "SkinnedTri",
                  "weights": [0.25],
                  "primitives": [{
                    "attributes": { "POSITION": 0, "NORMAL": 1, "JOINTS_0": 2, "WEIGHTS_0": 3 },
                    "indices": 5,
                    "targets": [{ "POSITION": 4 }]
                  }]
                }
              ],
              "animations": [
                {
                  "name": "Wave",
                  "samplers": [
                    { "input": 7, "output": 8, "interpolation": "LINEAR" },
                    { "input": 7, "output": 9, "interpolation": "LINEAR" },
                    { "input": 7, "output": 10, "interpolation": "STEP" }
                  ],
                  "channels": [
                    { "sampler": 0, "target": { "node": 1, "path": "translation" } },
                    { "sampler": 1, "target": { "node": 2, "path": "rotation" } },
                    { "sampler": 2, "target": { "node": 0, "path": "weights" } }
                  ]
                }
              ],
              "buffers": [{ "byteLength": 388 }],
              "bufferViews": [
                { "buffer": 0, "byteOffset": 0, "byteLength": 36 },
                { "buffer": 0, "byteOffset": 36, "byteLength": 36 },
                { "buffer": 0, "byteOffset": 72, "byteLength": 24 },
                { "buffer": 0, "byteOffset": 96, "byteLength": 48 },
                { "buffer": 0, "byteOffset": 144, "byteLength": 36 },
                { "buffer": 0, "byteOffset": 180, "byteLength": 6 },
                { "buffer": 0, "byteOffset": 188, "byteLength": 128 },
                { "buffer": 0, "byteOffset": 316, "byteLength": 8 },
                { "buffer": 0, "byteOffset": 324, "byteLength": 24 },
                { "buffer": 0, "byteOffset": 348, "byteLength": 32 },
                { "buffer": 0, "byteOffset": 380, "byteLength": 8 }
              ],
              "accessors": [
                { "bufferView": 0, "componentType": 5126, "count": 3, "type": "VEC3", "min": [0,0,0], "max": [1,1,0] },
                { "bufferView": 1, "componentType": 5126, "count": 3, "type": "VEC3" },
                { "bufferView": 2, "componentType": 5123, "count": 3, "type": "VEC4" },
                { "bufferView": 3, "componentType": 5126, "count": 3, "type": "VEC4" },
                { "bufferView": 4, "componentType": 5126, "count": 3, "type": "VEC3" },
                { "bufferView": 5, "componentType": 5123, "count": 3, "type": "SCALAR" },
                { "bufferView": 6, "componentType": 5126, "count": 2, "type": "MAT4" },
                { "bufferView": 7, "componentType": 5126, "count": 2, "type": "SCALAR", "min": [0], "max": [1.5] },
                { "bufferView": 8, "componentType": 5126, "count": 2, "type": "VEC3" },
                { "bufferView": 9, "componentType": 5126, "count": 2, "type": "VEC4" },
                { "bufferView": 10, "componentType": 5126, "count": 2, "type": "SCALAR" }
              ]
            }
            """.Replace("NODE_LIST", nodes, StringComparison.Ordinal).Replace("ROOT_LIST", roots, StringComparison.Ordinal).Replace("JOINT_LIST", joints, StringComparison.Ordinal);
        json = edit?.Invoke(json) ?? json;

        byte[] jsonBytes = Encoding.UTF8.GetBytes(json);
        int jsonPad = (4 - (jsonBytes.Length % 4)) % 4;
        int binPad = (4 - (binBytes.Length % 4)) % 4;
        int totalLen = 12 + 8 + jsonBytes.Length + jsonPad + 8 + binBytes.Length + binPad;

        using var glb = new MemoryStream(totalLen);
        using var gw = new BinaryWriter(glb, Encoding.UTF8, leaveOpen: true);
        gw.Write(0x46546C67u); // glTF
        gw.Write(2u);
        gw.Write((uint)totalLen);

        gw.Write((uint)(jsonBytes.Length + jsonPad));
        gw.Write(0x4E4F534Au); // JSON
        gw.Write(jsonBytes);
        for (int i = 0; i < jsonPad; i++)
        {
            gw.Write((byte)0x20);
        }

        gw.Write((uint)(binBytes.Length + binPad));
        gw.Write(0x004E4942u); // BIN
        gw.Write(binBytes);
        for (int i = 0; i < binPad; i++)
        {
            gw.Write((byte)0);
        }

        return glb.ToArray();
    }

    private static void WriteFloats(BinaryWriter bw, float[] values)
    {
        foreach (float v in values)
        {
            bw.Write(v);
        }
    }

    private static void WriteUShorts(BinaryWriter bw, ushort[] values)
    {
        foreach (ushort v in values)
        {
            bw.Write(v);
        }
    }

    [Fact]
    public void GltfLoaderImportsSkinsMorphTargetsAndAnimations()
    {
        byte[] glb = BuildSkinnedMorphAnimatedGlb();
        ModelData model = GltfLoader.Load(glb, "", new ContentOptions { OptimizeMeshes = true }, "rig");

        Assert.Single(model.Skins);
        SkinData skin = model.Skins[0];
        Assert.Equal("Armature", skin.Name);
        Assert.Equal(2, skin.Joints.Length);
        Assert.Equal("RootJoint", skin.Joints[0].Name);
        Assert.Equal(-1, skin.Joints[0].ParentIndex);
        Assert.Equal("ChildJoint", skin.Joints[1].Name);
        Assert.Equal(0, skin.Joints[1].ParentIndex);
        Assert.Equal(new Vector3(0f, 1f, 0f), skin.Joints[0].RestTranslation);

        Assert.Single(model.Instances);
        Assert.Equal(0, model.Instances[0].SkinIndex);

        MeshData mesh = Assert.Single(model.Meshes);
        Assert.NotNull(mesh.SkinVertices);
        Assert.Equal(mesh.Vertices.Length, mesh.SkinVertices!.Length);
        Assert.Equal(new Vector4(0.5f, 0.5f, 0f, 0f), mesh.SkinVertices[0].Weights);

        Assert.NotNull(mesh.MorphTargets);
        MorphTargetData morph = Assert.Single(mesh.MorphTargets!);
        Assert.Equal(new Vector3(0f, 0.5f, 0f), morph.PositionDeltas[0]);
        Assert.Equal([0.25f], mesh.DefaultMorphWeights!);

        AnimationClipData clip = Assert.Single(model.Animations);
        Assert.Equal("Wave", clip.Name);
        Assert.Equal(1.5f, clip.Duration);
        Assert.Equal(3, clip.Channels.Count);
        Assert.Equal(0, clip.Channels[0].TargetIndex);
        Assert.Equal(AnimationTargetPath.Translation, clip.Channels[0].Path);
        Assert.Equal(1, clip.Channels[1].TargetIndex);
        Assert.Equal(AnimationTargetPath.Rotation, clip.Channels[1].Path);
        Assert.Equal(AnimationTargetPath.Weights, clip.Channels[2].Path);
        Assert.Equal(AnimationInterpolation.Step, clip.Channels[2].Interpolation);
    }

    // What most converters write: the skeleton under a node that turns and scales it, and here a plain node between the two joints as well.
    private const string NestedNodes = """
        { "name": "MeshNode", "mesh": 0, "skin": 0 },
        { "name": "RootJoint", "children": [3], "translation": [0, 100, 0] },
        { "name": "ChildJoint", "translation": [0, 100, 0] },
        { "name": "Between", "children": [2], "translation": [50, 0, 0], "rotation": [0, 0, 0.70710678, 0.70710678] },
        { "name": "Armature", "children": [1], "translation": [1, 2, 3], "rotation": [-0.70710678, 0, 0, 0.70710678], "scale": [0.01, 0.01, 0.01] }
        """;

    private static Matrix4x4 RestWorld(SkinData skin, int joint)
    {
        SkeletonJoint j = skin.Joints[joint];
        Matrix4x4 local = Matrix4x4.CreateScale(j.RestScale) * Matrix4x4.CreateFromQuaternion(j.RestRotation) * Matrix4x4.CreateTranslation(j.RestTranslation);
        return local * j.ParentTransform * (j.ParentIndex >= 0 ? RestWorld(skin, j.ParentIndex) : Matrix4x4.Identity);
    }

    private static void Same(Matrix4x4 expected, Matrix4x4 actual)
    {
        for (int row = 0; row < 4; row++)
        {
            Assert.True(Vector4.Distance(expected.GetRow(row), actual.GetRow(row)) < 1e-4f, $"expected {expected}, got {actual}");
        }
    }

    [Fact]
    public void TheNodesAboveASkeletonAndBetweenItsJointsPlaceItsJoints()
    {
        Matrix4x4 armature = Matrix4x4.CreateScale(0.01f) * Matrix4x4.CreateFromAxisAngle(Vector3.UnitX, -MathF.PI / 2) * Matrix4x4.CreateTranslation(1, 2, 3);
        Matrix4x4 root = Matrix4x4.CreateTranslation(0, 100, 0) * armature;
        Matrix4x4 child = Matrix4x4.CreateTranslation(0, 100, 0) * Matrix4x4.CreateRotationZ(MathF.PI / 2) * Matrix4x4.CreateTranslation(50, 0, 0) * root;
        foreach (Matrix4x4 meshToModel in new[] { Matrix4x4.Identity, armature }) // a mesh that is in the model's space, and one that is in the armature's
        {
            Matrix4x4[] inverse = [.. new[] { root, child }.Select(world => Matrix4x4.Invert(world, out Matrix4x4 i) ? meshToModel * i : default)];
            byte[] glb = BuildSkinnedMorphAnimatedGlb(NestedNodes, "0, 4", "1, 2", inverse);
            ModelData model = GltfLoader.Load(glb, "", new ContentOptions(), "rig");
            ModelData back = Weft.Content.Models.WmdlFile.Read(Weft.Content.Models.WmdlFile.Write(model, new()), "rig.wmdl").ToModelData([]);
            foreach (SkinData skin in new[] { model.Skins[0], back.Skins[0] })
            {
                Assert.Equal(0, skin.Joints[1].ParentIndex); // the node between them is no joint, and the hierarchy goes past it
                Same(root, RestWorld(skin, 0));
                Same(child, RestWorld(skin, 1));
                Same(meshToModel, skin.MeshToModel);
                Same(skin.MeshToModel, skin.Joints[1].InverseBindMatrix * RestWorld(skin, 1)); // at rest the mesh is where it is without the skeleton
            }
        }
    }

    private sealed class Warnings(string file) : ILogSink
    {
        public List<string> About { get; } = [];

        public void Write(in LogEntry entry)
        {
            if (entry.Message.Contains($"'{file}'", StringComparison.Ordinal))
            {
                About.Add(entry.Message);
            }
        }
    }

    [Fact]
    public void AClipThatMovesANodeTheSkeletonIsOnSaysThatItIsLeftOut()
    {
        // Node 1, which the first channel moves, is above the joints here and not one of them.
        const string nodes = """
            { "name": "MeshNode", "mesh": 0, "skin": 0 },
            { "name": "Rig", "children": [3] },
            { "name": "ChildJoint", "translation": [0, 1, 0] },
            { "name": "RootJoint", "children": [2] }
            """;
        var log = new Warnings("moved-rig");
        Log.AddSink(log);
        try
        {
            _ = GltfLoader.Load(BuildSkinnedMorphAnimatedGlb(nodes, "0, 1", "3, 2"), "", new ContentOptions(), "moved-rig");
        }
        finally
        {
            Log.RemoveSink(log);
        }

        Assert.Contains("'Rig'", Assert.Single(log.About, m => m.Contains("animation", StringComparison.Ordinal)), StringComparison.Ordinal);
        Assert.Contains("morph targets", Assert.Single(log.About, m => m.Contains("'SkinnedTri'", StringComparison.Ordinal)), StringComparison.Ordinal); // and that its blend shape is not drawn
    }

    [Fact]
    public void NamesThatAreWrittenAsEscapesAreTheNamesTheyMean()
    {
        ModelData model = GltfLoader.Load(BuildSkinnedMorphAnimatedGlb(edit: json => json
            .Replace("RootJoint", "\\u00c9p\\u00e9e", StringComparison.Ordinal).Replace("Armature", "a\\/b \\\"c\\\" \\\\u0041", StringComparison.Ordinal)
            .Replace("SkinnedTri", "\\ud83d\\ude00", StringComparison.Ordinal).Replace("Wave", "march\\u00e9", StringComparison.Ordinal)), "", new ContentOptions(), "rig");

        Assert.Equal("Épée", model.Skins[0].Joints[0].Name);
        Assert.Equal("a/b \"c\" \\u0041", model.Skins[0].Name);       // once: what a backslash escapes is not an escape
        Assert.Equal("\U0001F600", model.Meshes[0].Name);           // two escapes for one letter
        Assert.Equal("marché", model.Animations[0].Name);
        Assert.Equal("Épée", model.Animations[0].Channels[0].TargetName);

        var files = new Dictionary<string, byte[]>();
        var builder = new GltfBuilder
        {
            Images = "[{\"uri\":\"textures\\/\\u00e9.png\"}]",
            Textures = "[{\"source\":0}]",
            Materials = "[{\"name\":\"m\\u00e9tal\",\"pbrMetallicRoughness\":{\"baseColorTexture\":{\"index\":0}}}]",
            Nodes = "[{\"mesh\":0,\"extensions\":{\"KHR_lights_punctual\":{\"light\":0}}}]",
            Extensions = ",\"extensions\":{\"KHR_lights_punctual\":{\"lights\":[{\"name\":\"l\\u00fcx\",\"type\":\"point\"}]}}",
        };
        builder.AddMesh([Vector3.Zero, Vector3.UnitX, Vector3.UnitY], material: 0);
        model = GltfLoader.Load(builder.ToBytes(), "res://models", new ContentOptions { DeferTextures = true, ReadFile = path => files.TryAdd(path, []) ? [1] : [1] }, "named");
        Assert.Equal("métal", model.Materials[0].Name);
        Assert.Equal("lüx", model.Lights[0].Name);
        _ = model.DeferredTextures[0].Read();
        Assert.Equal(["res://models/textures/é.png"], files.Keys);
    }

    // The mesh of the file with a second skin: node 3 draws it too.
    private static ModelData TwoSkins(string joints, bool inverseBinds, Matrix4x4[] binds)
    {
        string second = $$""", { "name": "Clothes", "joints": [{{joints}}]{{(inverseBinds ? ", \"inverseBindMatrices\": 6" : "")}} }""";
        byte[] glb = BuildSkinnedMorphAnimatedGlb(PlainNodes + """, { "name": "Clothes", "mesh": 0, "skin": 1 }, { "name": "More", "mesh": 0, "skin": 0 }""", "0, 1, 3, 4", inverseBinds: binds,
            edit: json => json.Replace("\"inverseBindMatrices\": 6 }", "\"inverseBindMatrices\": 6 }" + second, StringComparison.Ordinal));
        ModelData model = GltfLoader.Load(glb, "", new ContentOptions(), "rig");
        Assert.Equal(2, model.Meshes.Count);                                              // the two nodes with one skin share it
        Assert.Equal(new[] { (0, 0), (1, 0), (0, 0) }, model.Instances.Select(i => (i.Mesh, i.SkinIndex)));
        return Weft.Content.Models.WmdlFile.Read(Weft.Content.Models.WmdlFile.Write(model, new()), "rig.wmdl").ToModelData([]);
    }

    // Where the pose at 1.5 s of the clip puts the corners of a mesh.
    private static Vector3[] Posed(ModelData model, int mesh)
    {
        SkinData skin = Assert.Single(model.Skins);
        Matrix4x4 World(int joint)
        {
            SkeletonJoint j = skin.Joints[joint];
            float[]? Last(AnimationTargetPath path) => model.Animations[0].Channels.FirstOrDefault(c => c.TargetIndex == joint && c.Path == path)?.Values;
            Vector3 at = Last(AnimationTargetPath.Translation) is { } t ? new Vector3(t[^3], t[^2], t[^1]) : j.RestTranslation;
            Quaternion turn = Last(AnimationTargetPath.Rotation) is { } r ? new Quaternion(r[^4], r[^3], r[^2], r[^1]) : j.RestRotation;
            return Matrix4x4.CreateFromQuaternion(turn) * Matrix4x4.CreateTranslation(at) * j.ParentTransform * (j.ParentIndex >= 0 ? World(j.ParentIndex) : Matrix4x4.Identity);
        }

        Matrix4x4[] matrices = [.. skin.Joints.Select((j, i) => j.InverseBindMatrix * World(i))];
        MeshData data = model.Meshes[mesh];
        return [.. data.Vertices.Zip(data.SkinVertices!, (v, s) => (v.Position, At: (Vector3.Transform(v.Position, matrices[s.J0]) * s.Weights.X) + (Vector3.Transform(v.Position, matrices[s.J1]) * s.Weights.Y))).OrderBy(v => v.Position.X).ThenBy(v => v.Position.Y).Select(v => v.At)];
    }

    [Fact]
    public void TheSkinsOfTheMeshesOfOneCharacterAreOneSkeleton()
    {
        // More joints than a vertex can name is an error that says so.
        string many = string.Concat(Enumerable.Repeat(", {}", 65534));
        string names = "1, 2" + string.Concat(Enumerable.Range(3, 65534).Select(i => $", {i}"));
        var refused = Assert.Throws<ContentException>(() => GltfLoader.Load(BuildSkinnedMorphAnimatedGlb(PlainNodes + many, joints: names), "", new ContentOptions(), "rig"));
        Assert.Contains("65536 joints", refused.Message, StringComparison.Ordinal);

        Matrix4x4[] binds = [Matrix4x4.CreateTranslation(0, -1, 0), Matrix4x4.CreateTranslation(0, -2, 0)];

        // The same joints with the same matrices in the same order: nothing is added, and the meshes are posed alike.
        ModelData same = TwoSkins("1, 2", true, binds);
        Assert.Equal(["RootJoint", "ChildJoint"], same.Skins[0].Joints.Select(j => j.Name));
        Assert.Equal(Posed(same, 0), Posed(same, 1));

        // The other order: the matrices of the file go with the places, so each joint has a second one, bound as the second skin says.
        ModelData other = TwoSkins("2, 1", true, binds);
        Assert.Equal(["RootJoint", "ChildJoint", "ChildJoint", "RootJoint"], other.Skins[0].Joints.Select(j => j.Name));
        Assert.Equal([-1, 0, 1, 0], other.Skins[0].Joints.Select(j => j.ParentIndex));
        Assert.Equal(1, other.Skins[0].FindJoint("ChildJoint"));
        Assert.Equal(Posed(same, 0), Posed(other, 0));

        // The second mesh, worked out by hand: at 1.5 s the root is at (0, 2, 0), and the child 1 above it, turned a quarter round Y.
        Matrix4x4 root = Matrix4x4.CreateTranslation(0, 2, 0);
        Matrix4x4 child = Matrix4x4.CreateRotationY(MathF.PI / 2) * Matrix4x4.CreateTranslation(0, 1, 0) * root;
        (Vector3 P, float First, float Second)[] corners = [(new(0, 0, 0), 0.5f, 0.5f), (new(0, 1, 0), 0.25f, 0.75f), (new(1, 0, 0), 0f, 1f)]; // the weights of the skin's joints 0 and 1 (the second corner names joint 1 only)
        Vector3[] expected = [.. corners.Select(c => (Vector3.Transform(c.P, binds[0] * child) * c.First) + (Vector3.Transform(c.P, binds[1] * root) * c.Second))];
        Vector3[] given = Posed(other, 1);
        for (int i = 0; i < 3; i++)
        {
            Assert.True(Vector3.Distance(expected[i], given[i]) < 1e-4f, $"corner {i}: {expected[i]}, got {given[i]}");
        }
    }

    [Fact]
    public void WanimFileRoundTripsAndRejectsHostileInput()
    {
        Assert.Same(AssetFormats.Animation, AssetFormats.Find("res://anims/walk.wanim"));

        var ch = new AnimationChannelData(
            2,
            "Spine",
            AnimationTargetPath.Rotation,
            AnimationInterpolation.CubicSpline,
            [0f, 0.5f],
            new float[2 * 4 * 3],
            4);
        var clip = new AnimationClipData("Walk", 0.5f, [ch]);

        byte[] bytes = WanimFile.Write(clip, AssetUid.New());
        AnimationClipData back = WanimFile.Read(bytes, "res://anims/walk.wanim");

        Assert.Equal("Walk", back.Name);
        Assert.Equal(0.5f, back.Duration);
        AnimationChannelData backCh = Assert.Single(back.Channels);
        Assert.Equal(2, backCh.TargetIndex);
        Assert.Equal("Spine", backCh.TargetName);
        Assert.Equal(AnimationTargetPath.Rotation, backCh.Path);
        Assert.Equal(AnimationInterpolation.CubicSpline, backCh.Interpolation);
        Assert.Equal([0f, 0.5f], backCh.Times);
        Assert.Equal(24, backCh.Values.Length);

        Assert.Throws<ContentException>(() => WanimFile.Read(bytes.AsMemory(0, bytes.Length - 4), "bad.wanim"));
        Assert.Throws<ContentException>(() => WanimFile.Read(new byte[] { 1, 2, 3, 4 }, "bad.wanim"));
    }
}
