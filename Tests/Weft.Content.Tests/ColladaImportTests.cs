using System;
using System.IO;
using System.Linq;
using System.Numerics;
using Weft.Content.Animation;
using Weft.Native.Cgltf;
using Weft.Native.Meshopt;
using Weft.Native.Stb;
using Weft.Native.Tests;
using Xunit;
using CgltfApi = Weft.Native.Cgltf.Cgltf;
using MeshoptApi = Weft.Native.Meshopt.Meshopt;

namespace Weft.Content.Tests;

/// <summary>Loading COLLADA (<c>.dae</c>) models through <see cref="ModelLoader"/>.</summary>
public sealed class ColladaImportTests
{
    public ColladaImportTests()
    {
        NativeRequirements.Require(typeof(CgltfApi).Assembly, "cgltf");
        NativeRequirements.Require(typeof(Stbi).Assembly, "stb_image");
        NativeRequirements.Require(typeof(MeshoptApi).Assembly, "meshoptimizer");
    }

    [Fact]
    public void UnitsUpAxisMaterialAndPictureAreApplied()
    {
        using var folder = new TempFolder();
        string path = Write(folder, "props.dae", ColladaFixtures.Triangle(picture: "textures/my%20paint.png"));
        Directory.CreateDirectory(Path.Combine(folder.Root, "textures"));
        File.WriteAllBytes(Path.Combine(folder.Root, "textures", "my paint.png"), SolidPng(4, 2));

        ModelData model = ModelLoader.Load(path, new ContentOptions { OptimizeMeshes = false });

        // The file is in centimetres with Z up: (100, 0, 0) is one metre along X, and (0, 0, 200) two metres up.
        AssertNear(new Vector3(0f, 0f, 0f), model.BoundsMin);
        AssertNear(new Vector3(1f, 2f, 0f), model.BoundsMax);
        MaterialData paint = Assert.Single(model.Materials, m => m.Name == "Paint");
        Assert.NotNull(paint.BaseColorTexture);
        Assert.Equal(4, Assert.Single(model.Textures).Width);
        Assert.Equal(0f, paint.MetallicFactor);
        Assert.Equal(1f - (MathF.Sqrt(50f) * 0.1f), paint.RoughnessFactor, 1e-3f);
    }

    [Theory]
    [InlineData("gone.png")]
    [InlineData("../outside.png")]
    [InlineData("notes.txt")]
    public void APictureThatCannotBeUsedIsLeftOut(string picture)
    {
        using var folder = new TempFolder();
        string path = Write(folder, "sub/props.dae", ColladaFixtures.Triangle(picture));
        File.WriteAllBytes(Path.Combine(folder.Root, "outside.png"), SolidPng(4, 2));
        Write(folder, "sub/notes.txt", "not a picture");

        ModelData model = ModelLoader.Load(path);

        Assert.Single(model.Meshes);
        Assert.Empty(model.Textures);
    }

    [Fact]
    public void APictureNamedByAnAbsolutePathIsLookedForBesideTheModel()
    {
        using var folder = new TempFolder();
        string path = Write(folder, "props.dae", ColladaFixtures.Triangle("file:///C:/work/art/paint.png"));
        File.WriteAllBytes(Path.Combine(folder.Root, "paint.png"), SolidPng(8, 8));

        Assert.Equal(8, Assert.Single(ModelLoader.Load(path).Textures).Width);
    }

    [Fact]
    public void EmissionOpacityUnlitAndDoubleSidedMaterialsAreRead()
    {
        using var folder = new TempFolder();
        string path = Write(folder, "props.dae", ColladaFixtures.TwoMaterials());

        ModelData model = ModelLoader.Load(path);

        MaterialData glass = Assert.Single(model.Materials, m => m.Name == "Glass");
        Assert.Equal(new Vector4(0.2f, 0.4f, 0.6f, 0.5f), glass.BaseColorFactor);
        Assert.Equal(AlphaMode.Blend, glass.AlphaMode);
        Assert.True(glass.DoubleSided);
        Assert.Equal(new Vector3(1f, 0.5f, 0f), glass.EmissiveFactor);
        MaterialData sign = Assert.Single(model.Materials, m => m.Name == "Sign");
        Assert.True(sign.Unlit);
        Assert.Equal(new Vector4(0f, 1f, 0f, 1f), sign.BaseColorFactor);
        Assert.Equal(AlphaMode.Opaque, sign.AlphaMode); // a transparency of 0, which some exporters write for a solid surface
    }

    [Fact]
    public void AConcavePolygonWithoutNormalsIsCutIntoItsOwnShapeAndFacesAsItWinds()
    {
        using var folder = new TempFolder();
        string path = Write(folder, "l.dae", ColladaFixtures.LShapedPolygon("X_UP"));

        ModelData model = ModelLoader.Load(path, new ContentOptions { OptimizeMeshes = false });

        // An L of three square units, drawn in the file's YZ plane (its X is up): in the engine it lies flat, facing up.
        MeshData mesh = Assert.Single(model.Meshes);
        float area = 0f;
        for (int i = 0; i < mesh.Indices.Length; i += 3)
        {
            Vector3 a = mesh.Vertices[mesh.Indices[i]].Position;
            Vector3 face = Vector3.Cross(mesh.Vertices[mesh.Indices[i + 1]].Position - a, mesh.Vertices[mesh.Indices[i + 2]].Position - a);
            Assert.True(face.Y > 0f, "a triangle faces the wrong way");
            area += face.Length() / 2f;
        }

        Assert.Equal(3f, area, 1e-4f);
        Assert.All(mesh.Vertices, v => AssertNear(Vector3.UnitY, v.Normal));
    }

    [Fact]
    public void NamedClipsInstancedNodesAndATurnOfMoreThanHalfACircleAreKept()
    {
        using var folder = new TempFolder();
        string path = Write(folder, "spin.dae", ColladaFixtures.SpinningInstances());

        ModelData model = ModelLoader.Load(path);

        Assert.Single(model.Meshes);
        Assert.Equal(2, model.Instances.Count);
        AnimationClipData clip = Assert.Single(model.Animations);
        Assert.Equal("Spin", clip.Name);
        AnimationChannelData turn = clip.Channels.First(c => c.Path == AnimationTargetPath.Rotation);
        Assert.Equal(2f, clip.Duration, 1e-3f);
        Assert.True(turn.Times.Length >= 5, "keys between the two of the file, so the turn goes the long way");
    }

    [Fact]
    public void TheNamesOfTheFilesPicturesAreListed() =>
        Assert.Equal(["textures/a b.png"], ColladaConverter.ReferencedTextures(System.Text.Encoding.UTF8.GetBytes(ColladaFixtures.Triangle("textures/a%20b.png")), "props.dae"));

    [Fact]
    public void SkinsAndAnimationsAreRead()
    {
        using var folder = new TempFolder();
        string path = Write(folder, "leg.dae", ColladaFixtures.SkinnedTwoJoints());

        ModelData model = ModelLoader.Load(path, new ContentOptions { OptimizeMeshes = false });

        SkinData skin = Assert.Single(model.Skins);
        Assert.Equal(["Hip", "Knee"], skin.Joints.Select(j => j.Name));
        Assert.Equal([-1, 0], skin.Joints.Select(j => j.ParentIndex));
        AssertNear(new Vector3(0f, 1f, 0f), skin.Joints[1].RestTranslation);
        AssertNear(new Vector3(0f, -1f, 0f), skin.Joints[1].InverseBindMatrix.Translation);
        MeshData mesh = Assert.Single(model.Meshes);
        Assert.NotNull(mesh.SkinVertices);
        AnimationClipData clip = Assert.Single(model.Animations);
        Assert.Equal(1f, clip.Duration, 1e-2f);
        Assert.Contains(clip.Channels, c => c.TargetName == "Knee" && c.Path == AnimationTargetPath.Rotation);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not xml at all")]
    [InlineData("<?xml version=\"1.0\"?><something/>")]
    [InlineData("<?xml version=\"1.0\"?><COLLADA version=\"1.4.1\"/>")]
    public void WhatIsNoModelIsRefused(string text)
    {
        using var folder = new TempFolder();
        string path = Write(folder, "junk.dae", text);

        Assert.Contains("junk.dae", Assert.Throws<ContentException>(() => ModelLoader.Load(path)).Message, StringComparison.Ordinal);
    }

    // Each of these would otherwise be read for ever, or make nodes without end.
    [Theory]
    [InlineData("nodes that instance each other", "instance each other")]
    [InlineData("nodes that double at every level", "more than 65536 nodes")]
    [InlineData("elements nested without end", "more than 600 deep")]
    [InlineData("a document type with entities", "DTD")]
    public void AFileMadeToHangTheReaderIsRefused(string kind, string why)
    {
        using var folder = new TempFolder();
        string path = Write(folder, "bad.dae", ColladaFixtures.Hostile(kind));

        Assert.Contains(why, Assert.Throws<ContentException>(() => ModelLoader.Load(path)).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("meshes in copied nodes")]
    [InlineData("transforms in copied nodes")]
    [InlineData("skins that share their positions")]
    [InlineData("clips that name one animation")]
    [InlineData("channels that share a sampler")]
    [InlineData("polygon sizes read for every list")]
    public void AFileThatUsesOnePartOverAndOverIsRefused(string kind)
    {
        using var folder = new TempFolder();
        string path = Write(folder, "bad.dae", ColladaFixtures.Multiplied(kind));

        Assert.Contains("so many times", Assert.Throws<ContentException>(() => ModelLoader.Load(path)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AMeshShownByThousandsOfNodesIsOneMesh()
    {
        using var folder = new TempFolder();
        string path = Write(folder, "forest.dae", ColladaFixtures.Instanced(5000));

        ModelData model = ModelLoader.Load(path);

        Assert.Single(model.Meshes);
        Assert.Equal(5000, model.Instances.Count);
    }

    [Fact]
    public void APolygonCutOpenToItsHoleLeavesTheHole()
    {
        using var folder = new TempFolder();
        string path = Write(folder, "keyhole.dae", ColladaFixtures.KeyholePolygon());

        MeshData mesh = Assert.Single(ModelLoader.Load(path, new ContentOptions { OptimizeMeshes = false }).Meshes);

        float area = 0f;
        for (int i = 0; i < mesh.Indices.Length; i += 3)
        {
            Vector3 a = mesh.Vertices[mesh.Indices[i]].Position;
            Vector3 face = Vector3.Cross(mesh.Vertices[mesh.Indices[i + 1]].Position - a, mesh.Vertices[mesh.Indices[i + 2]].Position - a);
            Assert.True(face.Z >= 0f, "a triangle faces the wrong way");
            area += face.Length() / 2f;
        }

        Assert.Equal(12f, area, 1e-4f);
    }

    [Theory]
    [InlineData("A_ONE", "0 0 0 0.2", 0.2f)]
    [InlineData("A_ZERO", "0 0 0 0.2", 0.8f)]
    [InlineData("RGB_ZERO", "0.25 0.25 0.25 1", 0.75f)]
    [InlineData("RGB_ONE", "0.25 0.25 0.25 1", 0.25f)]
    public void EveryWayOfSayingWhatIsSeenThroughIsRead(string mode, string color, float alpha)
    {
        using var folder = new TempFolder();
        string text = ColladaFixtures.TwoMaterials().Replace(
            "<transparent opaque=\"A_ONE\"><color>1 1 1 1</color></transparent><transparency><float>0.5</float></transparency>",
            $"<transparent opaque=\"{mode}\"><color>{color}</color></transparent>", StringComparison.Ordinal);

        ModelData model = ModelLoader.Load(Write(folder, "glass.dae", text));

        Assert.Equal(alpha, Assert.Single(model.Materials, m => m.Name == "Glass").BaseColorFactor.W, 1e-3f);
    }

    [Fact]
    public void APictureNamedByParametersOfTheEffectItselfIsFound()
    {
        using var folder = new TempFolder();
        string text = ColladaFixtures.Triangle("paint.png");
        int from = text.IndexOf("<newparam sid=\"surf\"", StringComparison.Ordinal), to = text.IndexOf("<technique sid", StringComparison.Ordinal);
        text = string.Concat(text.AsSpan(0, from), text.AsSpan(to)).Replace("<profile_COMMON>", text[from..to] + "<profile_COMMON>", StringComparison.Ordinal);
        File.WriteAllBytes(Path.Combine(folder.Root, "paint.png"), SolidPng(8, 8));

        Assert.Equal(8, Assert.Single(ModelLoader.Load(Write(folder, "props.dae", text)).Textures).Width);
    }

    [Theory]
    [InlineData("<translate sid=\"move.001\">0 0 0</translate>", "move.001", 3, "0 0 0 1 2 3", AnimationTargetPath.Translation)]
    [InlineData("<scale sid=\"grow\">0 0 0</scale>", "grow", 3, "0 0 0 1 1 1", AnimationTargetPath.Scale)]
    [InlineData("<matrix sid=\"m\">1 0.5 0 0 0 1 0 0 0 0 1 0 0 0 0 1</matrix>", "m", 16, "1 0.5 0 0 0 1 0 0 0 0 1 0 0 0 0 1 1 0.5 0 2 0 1 0 0 0 0 1 0 0 0 0 1", AnimationTargetPath.Translation)]
    public void AnimatedTransformsOfEveryShapeAreRead(string element, string sid, int stride, string keys, AnimationTargetPath moved)
    {
        using var folder = new TempFolder();
        string path = Write(folder, "part.dae", ColladaFixtures.AnimatedTransform(element, sid, stride, keys));

        AnimationClipData clip = Assert.Single(ModelLoader.Load(path).Animations);

        Assert.Contains(clip.Channels, c => c.Path == moved);
    }

    [Fact]
    public void AChannelReachesANodeThroughTheSidsThatLeadToIt()
    {
        using var folder = new TempFolder();
        string text = ColladaFixtures.SkinnedTwoJoints().Replace("target=\"Knee/transform\"", "target=\"Hip/Knee/transform\"", StringComparison.Ordinal);

        AnimationClipData clip = Assert.Single(ModelLoader.Load(Write(folder, "leg.dae", text)).Animations);

        Assert.Contains(clip.Channels, c => c.TargetName == "Knee" && c.Path == AnimationTargetPath.Rotation);
    }

    [Theory]
    [InlineData("controllers in a circle")]
    [InlineData("effect parameters in a circle")]
    public void ReferencesInACircleThatNothingNeedsAreNotFollowedForEver(string kind)
    {
        using var folder = new TempFolder();
        string path = Write(folder, "odd.dae", ColladaFixtures.Hostile(kind));

        Assert.Empty(ModelLoader.Load(path).Textures);
    }

    [Fact]
    public void MoreVerticesThanTheLimitAreRefused()
    {
        using var folder = new TempFolder();
        string path = Write(folder, "props.dae", ColladaFixtures.Triangle("gone.png"));

        Assert.Throws<ContentException>(() => ModelLoader.Load(path, new ContentOptions { MaxVertices = 2 }));
    }

    private static string Write(TempFolder folder, string name, string text)
    {
        string path = Path.Combine(folder.Root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private static byte[] SolidPng(int width, int height) =>
        Png.Encode(width, height, [.. Enumerable.Repeat<byte[]>([200, 100, 50, 255], width * height).SelectMany(p => p)]);

    private static void AssertNear(Vector3 expected, Vector3 actual) => Assert.True(Vector3.Distance(expected, actual) < 1e-4f, $"expected {expected}, got {actual}");
}
