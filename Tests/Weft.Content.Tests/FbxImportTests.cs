using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using Weft.Content.Animation;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Core.Logging;
using Weft.Native.Cgltf;
using Weft.Native.Ktx;
using Weft.Native.Meshopt;
using Weft.Native.Stb;
using Weft.Native.Tests;
using Xunit;
using CgltfApi = Weft.Native.Cgltf.Cgltf;
using KtxApi = Weft.Native.Ktx.Ktx;
using MeshoptApi = Weft.Native.Meshopt.Meshopt;
using UfbxApi = Weft.Native.Ufbx.Ufbx;

namespace Weft.Content.Tests;

/// <summary>Loading and importing ASCII FBX 7400 models through <see cref="ModelLoader"/> and <see cref="AssetImporter"/>.</summary>
public sealed class FbxImportTests
{
    public FbxImportTests()
    {
        NativeRequirements.Require(typeof(UfbxApi).Assembly, "ufbx");
        NativeRequirements.Require(typeof(CgltfApi).Assembly, "cgltf");
        NativeRequirements.Require(typeof(Stbi).Assembly, "stb_image");
        NativeRequirements.Require(typeof(MeshoptApi).Assembly, "meshoptimizer");
        NativeRequirements.Require(typeof(KtxApi).Assembly, "ktx");
    }

    private static byte[] SolidPng(int width, int height, byte r, byte g, byte b)
    {
        byte[] rgba = new byte[width * height * 4];
        for (int i = 0; i < rgba.Length; i += 4)
        {
            rgba[i] = r;
            rgba[i + 1] = g;
            rgba[i + 2] = b;
            rgba[i + 3] = 255;
        }

        return Png.Encode(width, height, rgba);
    }

    private static void AssertVec3Near(Vector3 expected, Vector3 actual, float tolerance = 1e-3f)
    {
        Assert.True(Vector3.Distance(expected, actual) <= tolerance, $"Expected {expected}, got {actual}");
    }

    private static Vector3 SampleVec3(AnimationChannelData channel, float time)
    {
        float[] t = channel.Times;
        float[] v = channel.Values;
        if (time <= t[0])
        {
            return new Vector3(v[0], v[1], v[2]);
        }

        if (time >= t[^1])
        {
            return new Vector3(v[^3], v[^2], v[^1]);
        }

        for (int i = 0; i < t.Length - 1; i++)
        {
            if (time >= t[i] && time <= t[i + 1])
            {
                float alpha = t[i + 1] > t[i] ? (time - t[i]) / (t[i + 1] - t[i]) : 0f;
                int a = i * 3;
                int b = (i + 1) * 3;
                return Vector3.Lerp(new Vector3(v[a], v[a + 1], v[a + 2]), new Vector3(v[b], v[b + 1], v[b + 2]), alpha);
            }
        }

        return new Vector3(v[^3], v[^2], v[^1]);
    }

    private static Quaternion SampleQuat(AnimationChannelData channel, float time)
    {
        float[] t = channel.Times;
        float[] v = channel.Values;
        if (time <= t[0])
        {
            return Quaternion.Normalize(new Quaternion(v[0], v[1], v[2], v[3]));
        }

        if (time >= t[^1])
        {
            return Quaternion.Normalize(new Quaternion(v[^4], v[^3], v[^2], v[^1]));
        }

        for (int i = 0; i < t.Length - 1; i++)
        {
            if (time >= t[i] && time <= t[i + 1])
            {
                float alpha = t[i + 1] > t[i] ? (time - t[i]) / (t[i + 1] - t[i]) : 0f;
                int a = i * 4;
                int b = (i + 1) * 4;
                var qa = new Quaternion(v[a], v[a + 1], v[a + 2], v[a + 3]);
                var qb = new Quaternion(v[b], v[b + 1], v[b + 2], v[b + 3]);
                return Quaternion.Slerp(qa, qb, alpha);
            }
        }

        return Quaternion.Normalize(new Quaternion(v[^4], v[^3], v[^2], v[^1]));
    }

    [Fact]
    public void ABoxInCentimetresWithZUpAndLambertMaterialConvertsToMetresYUp()
    {
        using var folder = new TempFolder();
        string fbxPath = Path.Combine(folder.Root, "box.fbx");
        File.WriteAllText(fbxPath, FbxFixtures.BoxCmZUpLambert());

        ModelData model = ModelLoader.Load(fbxPath);

        MeshData mesh = Assert.Single(model.Meshes);
        Assert.Equal(36, mesh.Indices.Length);

        // Source box is X=[0..100], Y=[0..200], Z=[0..300] cm with Z up, -Y front, +X right.
        // Right-handed Y-up in metres puts X=[0..1], Y=[0..3] (was Z), Z=[-2..0] (was -Y).
        AssertVec3Near(new Vector3(0f, 0f, -2f), model.BoundsMin);
        AssertVec3Near(new Vector3(1f, 3f, 0f), model.BoundsMax);

        // Where the vertices are in the model (the turn from Z up is in the node's place): the top has normals that go up, the front ones that go to +Z.
        Matrix4x4 world = Assert.Single(model.Instances).World;
        (Vector3 Position, Vector3 Normal)[] placed = [.. mesh.Vertices.Select(v => (Vector3.Transform(v.Position, world), Vector3.TransformNormal(v.Normal, world)))];
        Assert.Contains(placed, v => v.Position.Y > 2.9f && v.Normal.Y > 0.99f);
        Assert.Contains(placed, v => v.Position.Z > -0.1f && v.Normal.Z > 0.99f);

        // FBX UVs use v in {0.2, 0.9}; glTF flips v to 1 - v = {0.8, 0.1}.
        Assert.All(mesh.Vertices, v => Assert.True(MathF.Abs(v.Uv0.Y - 0.1f) < 1e-3f || MathF.Abs(v.Uv0.Y - 0.8f) < 1e-3f, $"Unexpected Uv0.Y: {v.Uv0.Y}"));

        MaterialData material = model.Materials[mesh.MaterialIndex];
        Assert.Equal("Clay", material.Name);
        Assert.Equal(0.8f, material.BaseColorFactor.X, 1e-3f);
        Assert.Equal(0.4f, material.BaseColorFactor.Y, 1e-3f);
        Assert.Equal(0.2f, material.BaseColorFactor.Z, 1e-3f);
        Assert.Equal(1f, material.BaseColorFactor.W, 1e-3f);
        Assert.Equal(0f, material.MetallicFactor, 1e-3f);
        Assert.Equal(1f, material.RoughnessFactor, 1e-3f);
    }

    [Fact]
    public void TwoBonesWithSkinAndClipKeepJointsWeightsAndPose()
    {
        using var folder = new TempFolder();
        string fbxPath = Path.Combine(folder.Root, "rig.fbx");
        File.WriteAllText(fbxPath, FbxFixtures.SkinnedTwoBonesWithClip());

        ModelData model = ModelLoader.Load(fbxPath, new ContentOptions { OptimizeMeshes = false });

        MeshData mesh = Assert.Single(model.Meshes);
        MeshInstance instance = Assert.Single(model.Instances);
        Assert.Equal(0, instance.SkinIndex);
        Assert.NotNull(mesh.SkinVertices);
        Assert.Equal(mesh.Vertices.Length, mesh.SkinVertices.Length);

        SkinData skin = Assert.Single(model.Skins);
        Assert.Equal(["RootBone", "ChildBone"], skin.Joints.Select(j => j.Name));
        Assert.Equal([-1, 0], skin.Joints.Select(j => j.ParentIndex));
        AssertVec3Near(new Vector3(0f, 1f, 0f), skin.Joints[1].RestTranslation);
        AssertVec3Near(new Vector3(0f, -1f, 0f), skin.Joints[1].InverseBindMatrix.Translation);

        // Verify normalized skin weights match each corner's bone assignment.
        for (int i = 0; i < mesh.Vertices.Length; i++)
        {
            SkinVertex sv = mesh.SkinVertices[i];
            float sum = sv.Weights.X + sv.Weights.Y + sv.Weights.Z + sv.Weights.W;
            Assert.Equal(1f, sum, 1e-4f);
            float WeightOf(int joint) =>
                (sv.J0 == joint ? sv.Weights.X : 0f)
                + (sv.J1 == joint ? sv.Weights.Y : 0f)
                + (sv.J2 == joint ? sv.Weights.Z : 0f)
                + (sv.J3 == joint ? sv.Weights.W : 0f);

            Vector3 p = mesh.Vertices[i].Position;
            if (Vector3.Distance(p, Vector3.Zero) < 1e-3f)
            {
                Assert.Equal(1f, WeightOf(0), 1e-3f);
            }
            else if (Vector3.Distance(p, Vector3.UnitX) < 1e-3f)
            {
                Assert.Equal(0.5f, WeightOf(0), 1e-3f);
                Assert.Equal(0.5f, WeightOf(1), 1e-3f);
            }
            else if (Vector3.Distance(p, Vector3.UnitY) < 1e-3f)
            {
                Assert.Equal(0.25f, WeightOf(0), 1e-3f);
                Assert.Equal(0.75f, WeightOf(1), 1e-3f);
            }
        }

        AnimationClipData clip = Assert.Single(model.Animations);
        Assert.Equal("Wave", clip.Name);
        Assert.Equal(1f, clip.Duration, 1e-2f);

        AnimationChannelData rootTranslation = Assert.Single(clip.Channels, c => c.TargetName == "RootBone" && c.Path == AnimationTargetPath.Translation);
        AnimationChannelData childRotation = Assert.Single(clip.Channels, c => c.TargetName == "ChildBone" && c.Path == AnimationTargetPath.Rotation);
        Assert.Equal(0, rootTranslation.TargetIndex);
        Assert.Equal(1, childRotation.TargetIndex);

        // Pose halfway through the 1 s clip: RootBone at (0, 1, 0), ChildBone turned 45 degrees about Y.
        AssertVec3Near(new Vector3(0f, 1f, 0f), SampleVec3(rootTranslation, 0.5f), 1e-2f);
        Quaternion expectedHalf = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 4f);
        Quaternion actualHalf = SampleQuat(childRotation, 0.5f);
        Assert.True(MathF.Abs(Quaternion.Dot(expectedHalf, actualHalf)) > 0.999f, $"Expected {expectedHalf}, got {actualHalf}");

        // End pose at t = 1 s: RootBone at (0, 2, 0), ChildBone turned 90 degrees about Y.
        AssertVec3Near(new Vector3(0f, 2f, 0f), SampleVec3(rootTranslation, 1f), 1e-2f);
        Quaternion expectedEnd = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2f);
        Quaternion actualEnd = SampleQuat(childRotation, 1f);
        Assert.True(MathF.Abs(Quaternion.Dot(expectedEnd, actualEnd)) > 0.999f, $"Expected {expectedEnd}, got {actualEnd}");
    }

    [Fact]
    public void BlendShapeTargetsDefaultWeightsAndMorphCurveAreRead()
    {
        using var folder = new TempFolder();
        string fbxPath = Path.Combine(folder.Root, "face.fbx");
        File.WriteAllText(fbxPath, FbxFixtures.BlendShapeMesh());

        ModelData model = ModelLoader.Load(fbxPath, new ContentOptions { OptimizeMeshes = false });

        MeshData mesh = Assert.Single(model.Meshes);
        Assert.NotNull(mesh.MorphTargets);
        MorphTargetData target = Assert.Single(mesh.MorphTargets);
        Assert.Equal(mesh.Vertices.Length, target.PositionDeltas.Length);
        Assert.All(target.PositionDeltas, d => AssertVec3Near(new Vector3(0f, 0.5f, 0f), d));
        Assert.NotNull(mesh.DefaultMorphWeights);
        Assert.Equal(0.25f, Assert.Single(mesh.DefaultMorphWeights), 1e-3f);

        AnimationClipData clip = Assert.Single(model.Animations);
        Assert.Equal("Expression", clip.Name);
        AnimationChannelData weights = Assert.Single(clip.Channels, c => c.Path == AnimationTargetPath.Weights);
        Assert.Equal(1, weights.ComponentsPerValue);
        Assert.Equal(0f, weights.Values[0], 1e-3f);
        Assert.Equal(1f, weights.Values[^1], 1e-3f);
    }

    [Fact]
    public void ATextureNamedByAnAbsoluteWindowsPathBesideTheFileLoads()
    {
        using var folder = new TempFolder();
        string fbxPath = Path.Combine(folder.Root, "prop.fbx");
        byte[] png = SolidPng(8, 8, 220, 60, 40);
        File.WriteAllText(fbxPath, FbxFixtures.TexturedTriangle(@"C:\Users\artist\project\albedo.png"));
        File.WriteAllBytes(Path.Combine(folder.Root, "albedo.png"), png);

        ModelData model = ModelLoader.Load(fbxPath);

        TextureData texture = Assert.Single(model.Textures);
        Assert.Equal(8, texture.Width);
        Assert.Equal(8, texture.Height);
        Assert.True(texture.Srgb);
        Assert.NotNull(model.Materials[0].BaseColorTexture);

        ModelData deferred = ModelLoader.Load(fbxPath, new ContentOptions { DeferTextures = true });
        DeferredTexture entry = Assert.Single(deferred.DeferredTextures);
        Assert.Equal(png, entry.Read());
    }

    [Theory]
    [InlineData("P: \"Scaling\", \"Vector\", \"\", \"A\",0.5,0.5,1\nP: \"Translation\", \"Vector\", \"\", \"A\",0.25,0,0", 2f, 0f, -0.5f, 0f, 2f, 0f)] // a picture of half the size: it repeats twice
    [InlineData("P: \"Rotation\", \"Vector\", \"\", \"A\",0,0,90", 0f, 1f, 0f, -1f, 0f, 0f)]
    public void TheTexturesPlacementIsKept(string properties, float a, float b, float c, float d, float e, float f)
    {
        using var folder = new TempFolder();
        string fbxPath = Path.Combine(folder.Root, "prop.fbx");
        File.WriteAllText(fbxPath, FbxFixtures.TexturedTriangle("albedo.png", properties));
        File.WriteAllBytes(Path.Combine(folder.Root, "albedo.png"), SolidPng(4, 4, 10, 20, 30));

        TextureRef? texture = Assert.Single(ModelLoader.Load(fbxPath).Materials, m => m.BaseColorTexture is not null).BaseColorTexture;

        // In the file, with v up, the place read for a UV is (a u + b v + c, d u + e v + f). Here v goes down in both.
        Assert.NotNull(texture);
        (float sin, float cos) = MathF.SinCos(texture.Value.Rotation);
        foreach (Vector2 uv in new Vector2[] { new(0f, 0f), new(1f, 0f), new(0.25f, 0.75f) })
        {
            Vector2 scaled = new Vector2(uv.X, 1f - uv.Y) * texture.Value.Scale;
            Vector2 read = new Vector2((cos * scaled.X) + (sin * scaled.Y), (-sin * scaled.X) + (cos * scaled.Y)) + texture.Value.Offset;
            Assert.Equal((a * uv.X) + (b * uv.Y) + c, read.X, 1e-4f);
            Assert.Equal(1f - ((d * uv.X) + (e * uv.Y) + f), read.Y, 1e-4f);
        }
    }

    [Fact]
    public void APathThatLeavesTheModelsFolderIsLookedForByItsNameOnly()
    {
        using var folder = new TempFolder();
        string sub = Path.Combine(folder.Root, "sub");
        Directory.CreateDirectory(sub);
        string fbxPath = Path.Combine(sub, "prop.fbx");
        File.WriteAllText(fbxPath, FbxFixtures.TexturedTriangle(@"..\..\Textures\albedo.png"));
        File.WriteAllBytes(Path.Combine(folder.Root, "albedo.png"), SolidPng(4, 4, 10, 20, 30));
        Assert.Empty(ModelLoader.Load(fbxPath).Textures); // the one outside is never read

        // A folder of textures beside the model's own, then one in it.
        Directory.CreateDirectory(Path.Combine(folder.Root, "Textures"));
        File.WriteAllBytes(Path.Combine(folder.Root, "Textures", "albedo.png"), SolidPng(8, 8, 10, 20, 30));
        Assert.Equal(8, Assert.Single(ModelLoader.Load(fbxPath).Textures).Width);
        Directory.CreateDirectory(Path.Combine(sub, "textures"));
        File.WriteAllBytes(Path.Combine(sub, "textures", "albedo.png"), SolidPng(16, 16, 10, 20, 30));
        Assert.Equal(16, Assert.Single(ModelLoader.Load(fbxPath).Textures).Width);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnAnimationOnlyFbxLoadsClipsWithBoneNames(bool import)
    {
        using var folder = new TempFolder();
        File.WriteAllText(Path.Combine(folder.Root, "walk.fbx"), FbxFixtures.AnimationOnlyClip());
        var files = new VirtualFileSystem();
        files.Mount("res://", new DirectorySource(folder.Root, writable: true));
        if (import)
        {
            ImportReport report = new AssetImporter(files).Run();
            Assert.Empty(report.Failed);
            Assert.Equal(["walk.fbx"], report.Imported);
        }

        ModelData model = new ContentLoader(files).LoadModel("res://walk.fbx");

        Assert.Empty(model.Meshes);
        Assert.Empty(model.Instances);
        Assert.Empty(model.Skins);
        Assert.Equal((Vector3.Zero, Vector3.Zero), (model.BoundsMin, model.BoundsMax));
        AnimationClipData clip = Assert.Single(model.Animations);
        Assert.Equal("Walk", clip.Name);
        Assert.Equal(1f, clip.Duration, 1e-2f);
        AnimationChannelData hipsMove = Assert.Single(clip.Channels, c => c.TargetName == "RootBone" && c.Path == AnimationTargetPath.Translation);
        AssertVec3Near(new Vector3(0f, 1f, 0f), SampleVec3(hipsMove, 0.5f), 1e-2f);
        Assert.Contains(clip.Channels, c => c.TargetName == "ChildBone" && c.Path == AnimationTargetPath.Rotation);
    }

    [Fact]
    public void TheScaleOfAJointThatItsChildrenDoNotTakeOverHasANameForTheClip()
    {
        using var folder = new TempFolder();
        string path = Path.Combine(folder.Root, "stretch.fbx");
        string fbx = FbxFixtures.AnimationOnlyClip()
            .ReplaceLineEndings("\n") // a checkout on Windows has the other line ends
            .Replace("""P: "Lcl Translation", "Lcl Translation", "", "A",0,0,0""", """P: "Lcl Scaling", "Lcl Scaling", "", "A",2,1,1""", StringComparison.Ordinal)
            .Replace("""P: "Lcl Translation", "Lcl Translation", "", "A",0,100,0""", """P: "InheritType", "enum", "", "",2""", StringComparison.Ordinal)
            .Replace("\"Lcl Translation\"\n", "\"Lcl Scaling\"\n", StringComparison.Ordinal);
        File.WriteAllText(path, fbx);

        AnimationClipData clip = Assert.Single(ModelLoader.Load(path).Animations);
        Assert.Contains(clip.Channels, c => c.TargetName == "RootBone_scale" && c.Path == AnimationTargetPath.Scale);
        Assert.DoesNotContain(clip.Channels, c => c.TargetName.Length == 0);
    }

    [Fact]
    public void JunkTruncatedFilesAndHugeVertexCountsAreRefused()
    {
        using var folder = new TempFolder();

        string junk = Path.Combine(folder.Root, "junk.fbx");
        File.WriteAllText(junk, "this is definitely not an FBX file");
        Assert.Throws<ContentException>(() => ModelLoader.Load(junk));

        string empty = Path.Combine(folder.Root, "empty.fbx");
        File.WriteAllBytes(empty, []);
        Assert.Throws<ContentException>(() => ModelLoader.Load(empty));

        string truncated = Path.Combine(folder.Root, "truncated.fbx");
        string fullBox = FbxFixtures.BoxCmZUpLambert();
        File.WriteAllText(truncated, fullBox[..(fullBox.Length / 2)]);
        Assert.Throws<ContentException>(() => ModelLoader.Load(truncated));

        string truncatedBinary = Path.Combine(folder.Root, "truncbin.fbx");
        File.WriteAllBytes(truncatedBinary, "Kaydara FBX Binary  \0\x1a\0"u8.ToArray());
        Assert.Throws<ContentException>(() => ModelLoader.Load(truncatedBinary));

        // Vertex count above options.MaxVertices is refused before converting.
        string box = Path.Combine(folder.Root, "limit.fbx");
        File.WriteAllText(box, fullBox);
        Assert.Throws<ContentException>(() => ModelLoader.Load(box, new ContentOptions { MaxVertices = 4 }));
    }

    [Fact]
    public void AssetImporterImportsFbxWithTextureSubAssetAndReimportsWhenTextureChanges()
    {
        using var folder = new TempFolder();
        var files = new VirtualFileSystem();
        files.Mount("res://", new DirectorySource(folder.Root, writable: true));

        Directory.CreateDirectory(Path.Combine(folder.Root, "models"));
        File.WriteAllText(Path.Combine(folder.Root, "models", "prop.fbx"), FbxFixtures.TexturedTriangle(@"C:\Users\artist\albedo.png"));
        File.WriteAllBytes(Path.Combine(folder.Root, "models", "albedo.png"), SolidPng(8, 8, 200, 50, 50));

        var importer = new AssetImporter(files);
        ImportReport first = importer.Run();
        Assert.True(first.Success);
        Assert.Equal(["models/prop.fbx"], first.Imported);
        Assert.True(files.FileExists("res://imported/models/prop.fbx.wmdl"));
        Assert.True(files.FileExists("res://imported/models/prop.fbx/0.wtex"));
        Assert.False(files.FileExists("res://imported/models/albedo.png.wtex"));
        Assert.Contains("<Dependency path=\"models/albedo.png\"/>", files.ReadAllText("res://imported/index.xml"), StringComparison.Ordinal);

        ImportReport second = importer.Run();
        Assert.True(second.Success);
        Assert.Empty(second.Imported);
        Assert.Equal(["models/prop.fbx"], second.UpToDate);

        // Changing the external texture triggers a re-import of the FBX model.
        File.WriteAllBytes(Path.Combine(folder.Root, "models", "albedo.png"), SolidPng(8, 8, 40, 200, 60));
        ImportReport third = importer.Run();
        Assert.True(third.Success);
        Assert.Equal(["models/prop.fbx"], third.Imported);
    }

    [Fact]
    public void OnlyTheKeysOfFbxAndObjFilesHaveTheReadersVersion()
    {
        var modelImporter = new ModelImporter();
        Assert.Equal(modelImporter.Fingerprint, modelImporter.FingerprintFor("models/car.glb"));
        Assert.Equal(modelImporter.Fingerprint, modelImporter.FingerprintFor("models/car.gltf"));
        Assert.NotEqual(modelImporter.Fingerprint, modelImporter.FingerprintFor("models/car.fbx"));
        Assert.NotEqual(modelImporter.Fingerprint, modelImporter.FingerprintFor("models/car.obj"));
        Assert.Contains("ufbx", modelImporter.FingerprintFor("models/car.fbx"), StringComparison.Ordinal);
        Assert.Contains("ufbx", modelImporter.FingerprintFor("models/car.obj"), StringComparison.Ordinal);
    }

    [Fact]
    public void LightsInAnFbxAreNotImportedAndLoggedOnce()
    {
        using var folder = new TempFolder();
        string fbxPath = Path.Combine(folder.Root, "lit.fbx");
        File.WriteAllText(fbxPath, FbxFixtures.TriangleWithLight());

        var sink = new CapturingSink();
        Log.AddSink(sink);
        try
        {
            ModelData model = ModelLoader.Load(fbxPath);
            Assert.Empty(model.Lights);
            Assert.Contains(sink.Entries, e => e.Message.Contains("lit.fbx", StringComparison.Ordinal) && e.Message.Contains("light", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Log.RemoveSink(sink);
        }
    }

    private sealed class CapturingSink : ILogSink
    {
        public ConcurrentQueue<LogEntry> Entries { get; } = new();

        public void Write(in LogEntry entry) => Entries.Enqueue(entry);
    }

    /// <summary>Small ASCII FBX 7400 test files written as text so every value is known.</summary>
    private static class FbxFixtures
    {
        private const string Header = """
            ; FBX 7.4.0 project file
            FBXHeaderExtension:  {
                FBXHeaderVersion: 1003
                FBXVersion: 7400
            }
            """;

        private const string GlobalYUpCm = """
            GlobalSettings:  {
                Version: 1000
                Properties70:  {
                    P: "UpAxis", "int", "Integer", "",1
                    P: "UpAxisSign", "int", "Integer", "",1
                    P: "FrontAxis", "int", "Integer", "",2
                    P: "FrontAxisSign", "int", "Integer", "",1
                    P: "CoordAxis", "int", "Integer", "",0
                    P: "CoordAxisSign", "int", "Integer", "",1
                    P: "UnitScaleFactor", "double", "Number", "",1.0
                }
            }
            """;

        private const string GlobalZUpCm = """
            GlobalSettings:  {
                Version: 1000
                Properties70:  {
                    P: "UpAxis", "int", "Integer", "",2
                    P: "UpAxisSign", "int", "Integer", "",1
                    P: "FrontAxis", "int", "Integer", "",1
                    P: "FrontAxisSign", "int", "Integer", "",-1
                    P: "CoordAxis", "int", "Integer", "",0
                    P: "CoordAxisSign", "int", "Integer", "",1
                    P: "UnitScaleFactor", "double", "Number", "",1.0
                }
            }
            """;

        /// <summary>A 100x200x300 cm box with Z up, per-face normals, UVs with v in {0.2, 0.9}, and a Lambert material.</summary>
        public static string BoxCmZUpLambert() => $$"""
            {{Header}}
            {{GlobalZUpCm}}
            Objects:  {
                Model: 100, "Model::Box", "Mesh" {
                    Version: 232
                    Properties70:  {
                    }
                    Shading: T
                    Culling: "CullingOff"
                }
                Geometry: 101, "Geometry::BoxGeo", "Mesh" {
                    Vertices: *24 {
                        a: 0,0,0, 100,0,0, 100,200,0, 0,200,0, 0,0,300, 100,0,300, 100,200,300, 0,200,300
                    }
                    PolygonVertexIndex: *24 {
                        a: 4,5,6,-8, 0,3,2,-2, 0,1,5,-5, 3,7,6,-3, 1,2,6,-6, 0,4,7,-4
                    }
                    GeometryVersion: 124
                    LayerElementNormal: 0 {
                        Version: 101
                        Name: ""
                        MappingInformationType: "ByPolygonVertex"
                        ReferenceInformationType: "Direct"
                        Normals: *72 {
                            a: 0,0,1, 0,0,1, 0,0,1, 0,0,1,
                               0,0,-1, 0,0,-1, 0,0,-1, 0,0,-1,
                               0,-1,0, 0,-1,0, 0,-1,0, 0,-1,0,
                               0,1,0, 0,1,0, 0,1,0, 0,1,0,
                               1,0,0, 1,0,0, 1,0,0, 1,0,0,
                               -1,0,0, -1,0,0, -1,0,0, -1,0,0
                        }
                    }
                    LayerElementUV: 0 {
                        Version: 101
                        Name: "UVMap"
                        MappingInformationType: "ByPolygonVertex"
                        ReferenceInformationType: "Direct"
                        UV: *48 {
                            a: 0,0.2, 1,0.2, 1,0.9, 0,0.9,
                               0,0.2, 1,0.2, 1,0.9, 0,0.9,
                               0,0.2, 1,0.2, 1,0.9, 0,0.9,
                               0,0.2, 1,0.2, 1,0.9, 0,0.9,
                               0,0.2, 1,0.2, 1,0.9, 0,0.9,
                               0,0.2, 1,0.2, 1,0.9, 0,0.9
                        }
                    }
                    LayerElementMaterial: 0 {
                        Version: 101
                        Name: ""
                        MappingInformationType: "AllSame"
                        ReferenceInformationType: "IndexToDirect"
                        Materials: *1 {
                            a: 0
                        }
                    }
                    Layer: 0 {
                        Version: 100
                        LayerElement:  {
                            Type: "LayerElementNormal"
                            TypedIndex: 0
                        }
                        LayerElement:  {
                            Type: "LayerElementUV"
                            TypedIndex: 0
                        }
                        LayerElement:  {
                            Type: "LayerElementMaterial"
                            TypedIndex: 0
                        }
                    }
                }
                Material: 300, "Material::Clay", "" {
                    Version: 102
                    ShadingModel: "lambert"
                    MultiLayer: 0
                    Properties70:  {
                        P: "DiffuseColor", "Color", "", "A",0.8,0.4,0.2
                        P: "DiffuseFactor", "Number", "", "A",1.0
                    }
                }
            }
            Connections:  {
                C: "OO",100,0
                C: "OO",101,100
                C: "OO",300,100
            }
            """;

        /// <summary>A skinned triangle driven by two bones (RootBone, ChildBone) and a 1-second clip ("Wave").</summary>
        public static string SkinnedTwoBonesWithClip() => $$"""
            {{Header}}
            {{GlobalYUpCm}}
            Objects:  {
                Model: 100, "Model::MeshNode", "Mesh" {
                    Version: 232
                    Properties70:  {
                    }
                    Shading: T
                    Culling: "CullingOff"
                }
                Geometry: 101, "Geometry::MeshGeo", "Mesh" {
                    Vertices: *9 {
                        a: 0,0,0, 100,0,0, 0,100,0
                    }
                    PolygonVertexIndex: *3 {
                        a: 0,1,-3
                    }
                    GeometryVersion: 124
                    LayerElementNormal: 0 {
                        Version: 101
                        Name: ""
                        MappingInformationType: "ByPolygonVertex"
                        ReferenceInformationType: "Direct"
                        Normals: *9 {
                            a: 0,0,1, 0,0,1, 0,0,1
                        }
                    }
                    Layer: 0 {
                        Version: 100
                        LayerElement:  {
                            Type: "LayerElementNormal"
                            TypedIndex: 0
                        }
                    }
                }
                Model: 200, "Model::RootBone", "LimbNode" {
                    Version: 232
                    Properties70:  {
                        P: "Lcl Translation", "Lcl Translation", "", "A",0,0,0
                    }
                }
                NodeAttribute: 201, "NodeAttribute::RootBone", "LimbNode" {
                    TypeFlags: "Skeleton"
                }
                Model: 210, "Model::ChildBone", "LimbNode" {
                    Version: 232
                    Properties70:  {
                        P: "Lcl Translation", "Lcl Translation", "", "A",0,100,0
                    }
                }
                NodeAttribute: 211, "NodeAttribute::ChildBone", "LimbNode" {
                    TypeFlags: "Skeleton"
                }
                Deformer: 300, "Deformer::Skin", "Skin" {
                    Version: 101
                    Link_DeformAcuracy: 50
                }
                Deformer: 301, "SubDeformer::ClusterRoot", "Cluster" {
                    Version: 100
                    UserData: "", ""
                    Indexes: *3 {
                        a: 0,1,2
                    }
                    Weights: *3 {
                        a: 1.0,0.5,0.25
                    }
                    Transform: *16 {
                        a: 1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,0,1
                    }
                    TransformLink: *16 {
                        a: 1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,0,1
                    }
                }
                Deformer: 302, "SubDeformer::ClusterChild", "Cluster" {
                    Version: 100
                    UserData: "", ""
                    Indexes: *2 {
                        a: 1,2
                    }
                    Weights: *2 {
                        a: 0.5,0.75
                    }
                    Transform: *16 {
                        a: 1,0,0,0, 0,1,0,0, 0,0,1,0, 0,-100,0,1
                    }
                    TransformLink: *16 {
                        a: 1,0,0,0, 0,1,0,0, 0,0,1,0, 0,100,0,1
                    }
                }
                AnimationStack: 400, "AnimStack::Wave", "" {
                    Properties70:  {
                        P: "LocalStart", "KTime", "Time", "",0
                        P: "LocalStop", "KTime", "Time", "",46186158000
                        P: "ReferenceStart", "KTime", "Time", "",0
                        P: "ReferenceStop", "KTime", "Time", "",46186158000
                    }
                }
                AnimationLayer: 401, "AnimLayer::BaseLayer", "" {
                }
                AnimationCurveNode: 410, "AnimCurveNode::T", "" {
                    Properties70:  {
                        P: "d|X", "Number", "", "A",0
                        P: "d|Y", "Number", "", "A",0
                        P: "d|Z", "Number", "", "A",0
                    }
                }
                AnimationCurve: 411, "AnimCurve::", "" {
                    Default: 0
                    KeyVer: 4008
                    KeyTime: *2 {
                        a: 0,46186158000
                    }
                    KeyValueFloat: *2 {
                        a: 0,200
                    }
                    KeyAttrFlags: *1 {
                        a: 4
                    }
                    KeyAttrDataFloat: *4 {
                        a: 0,0,0,0
                    }
                    KeyAttrRefCount: *1 {
                        a: 2
                    }
                }
                AnimationCurveNode: 420, "AnimCurveNode::R", "" {
                    Properties70:  {
                        P: "d|X", "Number", "", "A",0
                        P: "d|Y", "Number", "", "A",0
                        P: "d|Z", "Number", "", "A",0
                    }
                }
                AnimationCurve: 421, "AnimCurve::", "" {
                    Default: 0
                    KeyVer: 4008
                    KeyTime: *2 {
                        a: 0,46186158000
                    }
                    KeyValueFloat: *2 {
                        a: 0,90
                    }
                    KeyAttrFlags: *1 {
                        a: 4
                    }
                    KeyAttrDataFloat: *4 {
                        a: 0,0,0,0
                    }
                    KeyAttrRefCount: *1 {
                        a: 2
                    }
                }
            }
            Connections:  {
                C: "OO",100,0
                C: "OO",101,100
                C: "OO",200,0
                C: "OO",201,200
                C: "OO",210,200
                C: "OO",211,210
                C: "OO",300,101
                C: "OO",301,300
                C: "OO",200,301
                C: "OO",302,300
                C: "OO",210,302
                C: "OO",401,400
                C: "OO",410,401
                C: "OP",410,200,"Lcl Translation"
                C: "OP",411,410,"d|Y"
                C: "OO",420,401
                C: "OP",420,210,"Lcl Rotation"
                C: "OP",421,420,"d|Y"
            }
            """;

        /// <summary>A triangle with a "Smile" blend shape (delta +50 cm on Y, rest weight 25%) animated 0% -> 100%.</summary>
        public static string BlendShapeMesh() => $$"""
            {{Header}}
            {{GlobalYUpCm}}
            Objects:  {
                Model: 100, "Model::FaceMesh", "Mesh" {
                    Version: 232
                    Properties70:  {
                    }
                    Shading: T
                    Culling: "CullingOff"
                }
                Geometry: 101, "Geometry::FaceGeo", "Mesh" {
                    Vertices: *9 {
                        a: 0,0,0, 100,0,0, 0,100,0
                    }
                    PolygonVertexIndex: *3 {
                        a: 0,1,-3
                    }
                    GeometryVersion: 124
                    LayerElementNormal: 0 {
                        Version: 101
                        Name: ""
                        MappingInformationType: "ByPolygonVertex"
                        ReferenceInformationType: "Direct"
                        Normals: *9 {
                            a: 0,0,1, 0,0,1, 0,0,1
                        }
                    }
                    Layer: 0 {
                        Version: 100
                        LayerElement:  {
                            Type: "LayerElementNormal"
                            TypedIndex: 0
                        }
                    }
                }
                Deformer: 500, "Deformer::BlendShape", "BlendShape" {
                    Version: 100
                }
                Deformer: 501, "SubDeformer::Smile", "BlendShapeChannel" {
                    Version: 100
                    DeformPercent: 25
                    Properties70:  {
                        P: "DeformPercent", "Number", "", "A",25
                    }
                    FullWeights: *1 {
                        a: 100
                    }
                }
                Geometry: 502, "Geometry::SmileShape", "Shape" {
                    Version: 100
                    Indexes: *3 {
                        a: 0,1,2
                    }
                    Vertices: *9 {
                        a: 0,50,0, 0,50,0, 0,50,0
                    }
                    Normals: *9 {
                        a: 0,0,0, 0,0,0, 0,0,0
                    }
                }
                AnimationStack: 600, "AnimStack::Expression", "" {
                    Properties70:  {
                        P: "LocalStart", "KTime", "Time", "",0
                        P: "LocalStop", "KTime", "Time", "",46186158000
                        P: "ReferenceStart", "KTime", "Time", "",0
                        P: "ReferenceStop", "KTime", "Time", "",46186158000
                    }
                }
                AnimationLayer: 601, "AnimLayer::BaseLayer", "" {
                }
                AnimationCurveNode: 610, "AnimCurveNode::DeformPercent", "" {
                    Properties70:  {
                        P: "d|DeformPercent", "Number", "", "A",25
                    }
                }
                AnimationCurve: 611, "AnimCurve::", "" {
                    Default: 0
                    KeyVer: 4008
                    KeyTime: *2 {
                        a: 0,46186158000
                    }
                    KeyValueFloat: *2 {
                        a: 0,100
                    }
                    KeyAttrFlags: *1 {
                        a: 4
                    }
                    KeyAttrDataFloat: *4 {
                        a: 0,0,0,0
                    }
                    KeyAttrRefCount: *1 {
                        a: 2
                    }
                }
            }
            Connections:  {
                C: "OO",100,0
                C: "OO",101,100
                C: "OO",500,101
                C: "OO",501,500
                C: "OO",502,501
                C: "OO",601,600
                C: "OO",610,601
                C: "OP",610,501,"DeformPercent"
                C: "OP",611,610,"d|DeformPercent"
            }
            """;

        /// <summary>A textured triangle whose texture references <paramref name="texturePath"/>.</summary>
        public static string TexturedTriangle(string texturePath, string textureProperties = "") => $$"""
            {{Header}}
            {{GlobalYUpCm}}
            Objects:  {
                Model: 100, "Model::Prop", "Mesh" {
                    Version: 232
                    Properties70:  {
                    }
                    Shading: T
                    Culling: "CullingOff"
                }
                Geometry: 101, "Geometry::PropGeo", "Mesh" {
                    Vertices: *9 {
                        a: 0,0,0, 100,0,0, 0,100,0
                    }
                    PolygonVertexIndex: *3 {
                        a: 0,1,-3
                    }
                    GeometryVersion: 124
                    LayerElementNormal: 0 {
                        Version: 101
                        Name: ""
                        MappingInformationType: "ByPolygonVertex"
                        ReferenceInformationType: "Direct"
                        Normals: *9 {
                            a: 0,0,1, 0,0,1, 0,0,1
                        }
                    }
                    LayerElementUV: 0 {
                        Version: 101
                        Name: "UVMap"
                        MappingInformationType: "ByPolygonVertex"
                        ReferenceInformationType: "Direct"
                        UV: *6 {
                            a: 0,0, 1,0, 0,1
                        }
                    }
                    LayerElementMaterial: 0 {
                        Version: 101
                        Name: ""
                        MappingInformationType: "AllSame"
                        ReferenceInformationType: "IndexToDirect"
                        Materials: *1 {
                            a: 0
                        }
                    }
                    Layer: 0 {
                        Version: 100
                        LayerElement:  {
                            Type: "LayerElementNormal"
                            TypedIndex: 0
                        }
                        LayerElement:  {
                            Type: "LayerElementUV"
                            TypedIndex: 0
                        }
                        LayerElement:  {
                            Type: "LayerElementMaterial"
                            TypedIndex: 0
                        }
                    }
                }
                Material: 300, "Material::Painted", "" {
                    Version: 102
                    ShadingModel: "lambert"
                    MultiLayer: 0
                    Properties70:  {
                        P: "DiffuseColor", "Color", "", "A",1,1,1
                        P: "DiffuseFactor", "Number", "", "A",1.0
                    }
                }
                Texture: 700, "Texture::AlbedoTex", "" {
                    Type: "TextureVideoClip"
                    Version: 202
                    TextureName: "Texture::AlbedoTex"
                    Media: "Video::AlbedoVid"
                    Properties70:  {
                        {{textureProperties}}
                    }
                    FileName: "{{texturePath}}"
                    RelativeFilename: ""
                    ModelUVTranslation: 0,0
                    ModelUVScaling: 1,1
                    Texture_Alpha_Source: "None"
                    Cropping: 0,0,0,0
                }
                Video: 701, "Video::AlbedoVid", "Clip" {
                    Type: "Clip"
                    Properties70:  {
                        P: "Path", "KString", "XRefUrl", "", "{{texturePath}}"
                    }
                    UseMipMap: 0
                    Filename: "{{texturePath}}"
                    RelativeFilename: ""
                }
            }
            Connections:  {
                C: "OO",100,0
                C: "OO",101,100
                C: "OO",300,100
                C: "OO",701,700
                C: "OP",700,300,"DiffuseColor"
            }
            """;

        /// <summary>An animation-only file with two bones and a clip ("Walk"), and no mesh.</summary>
        public static string AnimationOnlyClip() => $$"""
            {{Header}}
            {{GlobalYUpCm}}
            Objects:  {
                Model: 200, "Model::RootBone", "LimbNode" {
                    Version: 232
                    Properties70:  {
                        P: "Lcl Translation", "Lcl Translation", "", "A",0,0,0
                    }
                }
                NodeAttribute: 201, "NodeAttribute::RootBone", "LimbNode" {
                    TypeFlags: "Skeleton"
                }
                Model: 210, "Model::ChildBone", "LimbNode" {
                    Version: 232
                    Properties70:  {
                        P: "Lcl Translation", "Lcl Translation", "", "A",0,100,0
                    }
                }
                NodeAttribute: 211, "NodeAttribute::ChildBone", "LimbNode" {
                    TypeFlags: "Skeleton"
                }
                AnimationStack: 400, "AnimStack::Walk", "" {
                    Properties70:  {
                        P: "LocalStart", "KTime", "Time", "",0
                        P: "LocalStop", "KTime", "Time", "",46186158000
                        P: "ReferenceStart", "KTime", "Time", "",0
                        P: "ReferenceStop", "KTime", "Time", "",46186158000
                    }
                }
                AnimationLayer: 401, "AnimLayer::BaseLayer", "" {
                }
                AnimationCurveNode: 410, "AnimCurveNode::T", "" {
                    Properties70:  {
                        P: "d|X", "Number", "", "A",0
                        P: "d|Y", "Number", "", "A",0
                        P: "d|Z", "Number", "", "A",0
                    }
                }
                AnimationCurve: 411, "AnimCurve::", "" {
                    Default: 0
                    KeyVer: 4008
                    KeyTime: *2 {
                        a: 0,46186158000
                    }
                    KeyValueFloat: *2 {
                        a: 0,200
                    }
                    KeyAttrFlags: *1 {
                        a: 4
                    }
                    KeyAttrDataFloat: *4 {
                        a: 0,0,0,0
                    }
                    KeyAttrRefCount: *1 {
                        a: 2
                    }
                }
                AnimationCurveNode: 420, "AnimCurveNode::R", "" {
                    Properties70:  {
                        P: "d|X", "Number", "", "A",0
                        P: "d|Y", "Number", "", "A",0
                        P: "d|Z", "Number", "", "A",0
                    }
                }
                AnimationCurve: 421, "AnimCurve::", "" {
                    Default: 0
                    KeyVer: 4008
                    KeyTime: *2 {
                        a: 0,46186158000
                    }
                    KeyValueFloat: *2 {
                        a: 0,90
                    }
                    KeyAttrFlags: *1 {
                        a: 4
                    }
                    KeyAttrDataFloat: *4 {
                        a: 0,0,0,0
                    }
                    KeyAttrRefCount: *1 {
                        a: 2
                    }
                }
            }
            Connections:  {
                C: "OO",200,0
                C: "OO",201,200
                C: "OO",210,200
                C: "OO",211,210
                C: "OO",401,400
                C: "OO",410,401
                C: "OP",410,200,"Lcl Translation"
                C: "OP",411,410,"d|Y"
                C: "OO",420,401
                C: "OP",420,210,"Lcl Rotation"
                C: "OP",421,420,"d|Y"
            }
            """;

        /// <summary>A triangle with a point light to check that lights are skipped and logged.</summary>
        public static string TriangleWithLight() => $$"""
            {{Header}}
            {{GlobalYUpCm}}
            Objects:  {
                Model: 100, "Model::Tri", "Mesh" {
                    Version: 232
                    Shading: T
                    Culling: "CullingOff"
                }
                Geometry: 101, "Geometry::TriGeo", "Mesh" {
                    Vertices: *9 {
                        a: 0,0,0, 100,0,0, 0,100,0
                    }
                    PolygonVertexIndex: *3 {
                        a: 0,1,-3
                    }
                    GeometryVersion: 124
                }
                Model: 800, "Model::Lamp", "Light" {
                    Version: 232
                }
                NodeAttribute: 801, "NodeAttribute::Lamp", "Light" {
                    TypeFlags: "Light"
                }
            }
            Connections:  {
                C: "OO",100,0
                C: "OO",101,100
                C: "OO",800,0
                C: "OO",801,800
            }
            """;
    }
}
