using System;
using System.IO;
using System.Linq;
using System.Numerics;
using Weft.Content.FileSystem;
using Weft.Content.Import;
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

/// <summary>Loading and importing OBJ models, with their material libraries, through <see cref="ModelLoader"/> and <see cref="AssetImporter"/>.</summary>
public sealed class ObjImportTests
{
    /// <summary>A quad of two metres in the XY plane, facing +Z, as one face of four corners; the second object is a triangle, written with indices that count back from the end.</summary>
    private const string TwoMaterials = """
        # two materials
        mtllib props.mtl
        o Board
        v 0 0 0
        v 2 0 0
        v 2 2 0
        v 0 2 0
        vt 0 0
        vt 1 0
        vt 1 1
        vt 0 1
        vn 0 0 1
        usemtl Wood
        f 1/1/1 2/2/1 3/3/1 4/4/1
        usemtl Metal
        v 5 0 0
        v 6 0 0
        v 5 1 0
        f -3/1/1 -2/2/1 -1/4/1
        """;

    private const string Library = """
        newmtl Wood
        Kd 0.5 0.25 1.0
        map_Kd wood.png
        newmtl Metal
        Kd 0.1 0.2 0.3
        d 0.5
        """;

    public ObjImportTests()
    {
        NativeRequirements.Require(typeof(UfbxApi).Assembly, "ufbx");
        NativeRequirements.Require(typeof(CgltfApi).Assembly, "cgltf");
        NativeRequirements.Require(typeof(Stbi).Assembly, "stb_image");
        NativeRequirements.Require(typeof(MeshoptApi).Assembly, "meshoptimizer");
        NativeRequirements.Require(typeof(KtxApi).Assembly, "ktx");
    }

    private static string Write(TempFolder folder, string name, string text)
    {
        string path = Path.Combine(folder.Root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private static byte[] SolidPng(int width, int height, byte red) =>
        Png.Encode(width, height, [.. Enumerable.Repeat<byte[]>([red, 100, 50, 255], width * height).SelectMany(p => p)]);

    [Fact]
    public void QuadsMaterialsAndIndicesFromTheEndAreRead()
    {
        using var folder = new TempFolder();
        string path = Write(folder, "props.obj", TwoMaterials);
        Write(folder, "props.mtl", Library);
        File.WriteAllBytes(Path.Combine(folder.Root, "wood.png"), SolidPng(4, 2, 200));

        ModelData model = ModelLoader.Load(path, new ContentOptions { OptimizeMeshes = false });

        MaterialData wood = Assert.Single(model.Materials, m => m.Name == "Wood");
        MaterialData metal = Assert.Single(model.Materials, m => m.Name == "Metal");
        Assert.Equal(4, Assert.Single(model.Textures).Width);
        Assert.NotNull(wood.BaseColorTexture);
        Assert.Null(metal.BaseColorTexture);
        Assert.Equal(new Vector4(0.1f, 0.2f, 0.3f, 0.5f), metal.BaseColorFactor);
        Assert.Equal(AlphaMode.Blend, metal.AlphaMode);
        Assert.Equal(AlphaMode.Opaque, wood.AlphaMode);

        MeshData board = Assert.Single(model.Meshes, m => model.Materials[m.MaterialIndex].Name == "Wood");
        Assert.Equal(6, board.Indices.Length);
        Assert.Equal(4, board.Vertices.Length);
        Assert.Equal([new Vector3(0, 0, 0), new Vector3(0, 2, 0), new Vector3(2, 0, 0), new Vector3(2, 2, 0)], board.Vertices.Select(v => v.Position).OrderBy(p => p.X).ThenBy(p => p.Y));
        Assert.All(board.Vertices, v => Assert.Equal(Vector3.UnitZ, v.Normal));
        Assert.All(board.Vertices, v => Assert.Equal(new Vector2(v.Position.X / 2f, 1f - (v.Position.Y / 2f)), v.Uv0)); // v goes up in the file and down here

        MeshData triangle = Assert.Single(model.Meshes, m => model.Materials[m.MaterialIndex].Name == "Metal");
        Assert.Equal([new Vector3(5, 0, 0), new Vector3(5, 1, 0), new Vector3(6, 0, 0)], triangle.Vertices.Select(v => v.Position).OrderBy(p => p.X).ThenBy(p => p.Y));
    }

    [Fact]
    public void OpacityComesFromTheAlphaOfTheColoursPictureOnly()
    {
        using var folder = new TempFolder();
        string path = Write(folder, "props.obj", TwoMaterials);
        Write(folder, "props.mtl", "newmtl Wood\nmap_Kd leaf.png\nmap_d leaf.png\nnewmtl Metal\nKd 1 1 1\nmap_d leaf.png\n");
        File.WriteAllBytes(Path.Combine(folder.Root, "leaf.png"), SolidPng(4, 4, 200));

        ModelData model = ModelLoader.Load(path);

        Assert.Equal(AlphaMode.Blend, Assert.Single(model.Materials, m => m.Name == "Wood").AlphaMode);
        Assert.Equal(AlphaMode.Opaque, Assert.Single(model.Materials, m => m.Name == "Metal").AlphaMode); // a picture of its own is not used
    }

    [Fact]
    public void WithoutItsLibraryTheModelStillLoads()
    {
        using var folder = new TempFolder();
        string path = Write(folder, "props.obj", TwoMaterials);

        ModelData model = ModelLoader.Load(path);

        Assert.Equal(2, model.Meshes.Count);
        Assert.Empty(model.Textures);
    }

    [Theory]
    [InlineData("..\\props.mtl")]
    [InlineData("C:\\work\\props.mtl")]
    public void ALibraryOutsideTheFolderIsLookedForByItsNameOnly(string library)
    {
        using var folder = new TempFolder();
        string path = Write(folder, "sub/props.obj", TwoMaterials.Replace("props.mtl", library, StringComparison.Ordinal));
        Write(folder, "props.mtl", "newmtl Metal\nKd 1 0 0\n");
        Assert.DoesNotContain(ModelLoader.Load(path).Materials, m => m.BaseColorFactor == new Vector4(1f, 0f, 0f, 1f)); // the one outside is never read

        Write(folder, "sub/props.mtl", "newmtl Metal\nKd 0 1 0\n");
        Assert.Contains(ModelLoader.Load(path).Materials, m => m.BaseColorFactor == new Vector4(0f, 1f, 0f, 1f));
    }

    [Theory]
    [InlineData("")]
    [InlineData("this is no model")]
    [InlineData("v nan 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\n")]
    public void WhatIsNoModelIsRefused(string text)
    {
        using var folder = new TempFolder();
        Assert.Throws<ContentException>(() => ModelLoader.Load(Write(folder, "bad.obj", text)));
    }

    [Fact]
    public void AFaceThatNamesAVertexThereIsNotDoesNotBreakTheModel()
    {
        using var folder = new TempFolder();
        ModelData model = ModelLoader.Load(Write(folder, "holes.obj", "v 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\nf 1 2 99999\n"));
        Assert.All(Assert.Single(model.Meshes).Vertices, v => Assert.InRange(v.Position.X + v.Position.Y, 0f, 1f));
    }

    [Fact]
    public void AChangeToTheLibraryOrTheTextureImportsTheModelAgain()
    {
        using var folder = new TempFolder();
        var files = new VirtualFileSystem();
        files.Mount("res://", new DirectorySource(folder.Root, writable: true));
        Write(folder, "props.obj", TwoMaterials);
        Write(folder, "props.mtl", Library);
        File.WriteAllBytes(Path.Combine(folder.Root, "wood.png"), SolidPng(4, 4, 200));
        var importer = new AssetImporter(files);

        Assert.Equal(["props.obj"], importer.Run().Imported);
        Assert.True(files.FileExists("res://imported/props.obj.wmdl"));
        Assert.True(files.FileExists("res://imported/props.obj/0.wtex"));
        Assert.Empty(importer.Run().Imported);

        Write(folder, "props.mtl", Library.Replace("Kd 0.1", "Kd 0.9", StringComparison.Ordinal));
        Assert.Equal(["props.obj"], importer.Run().Imported);

        File.WriteAllBytes(Path.Combine(folder.Root, "wood.png"), SolidPng(4, 4, 20));
        Assert.Equal(["props.obj"], importer.Run().Imported);
        Assert.Empty(importer.Run().Imported);
    }
}
