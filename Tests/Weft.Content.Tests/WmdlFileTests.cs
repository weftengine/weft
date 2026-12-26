using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Weft.Content.Animation;
using Weft.Content.Formats;
using Weft.Content.Import;
using Weft.Content.Models;
using Weft.Content.Textures;
using Weft.Core.Assets;
using Weft.Core.Graphics;
using Xunit;

namespace Weft.Content.Tests;

/// <summary>The model file on the common container: what it keeps, the bytes it makes, and what it does with files that lie.</summary>
public class WmdlFileTests
{
    private static readonly AssetUid s_modelUid = new(0x1234567890ABCDEFUL);
    private static readonly AssetUid s_textureUid = new(0x0F0F0F0F0F0F0F0FUL);
    private static readonly AssetUid s_materialUid = new(0x0A0B0C0D0E0F1011UL);

    /// <summary>A model with a mesh that has normals, uvs and tangents, a material with a texture, a light and two instances.</summary>
    private static ModelData SampleModel()
    {
        var builder = new GltfBuilder
        {
            Images = "[{\"uri\":\"" + GltfBuilder.PngUri(8, 4, (x, y) => ((byte)(x * 30), (byte)(y * 60), 128, 255)) + "\"}]",
            Textures = "[{\"source\":0}]",
            Materials = "[{\"name\":\"paint\",\"pbrMetallicRoughness\":{\"baseColorFactor\":[0.2,0.4,0.6,1],\"metallicFactor\":0.3,\"roughnessFactor\":0.7,\"baseColorTexture\":{\"index\":0}},\"doubleSided\":true,\"emissiveFactor\":[1,0,0]}]",
            Nodes = "[{\"mesh\":0},{\"mesh\":0,\"translation\":[2,0,0]}]",
            Scenes = "[{\"nodes\":[0,1]}]",
        };
        builder.AddMesh(GltfBuilder.Quad, indices: [0, 1, 2, 0, 2, 3], normals: [Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ], uvs: [Vector2.Zero, Vector2.UnitX, Vector2.One, Vector2.UnitY], material: 0);
        return GltfLoader.Load(builder.ToBytes(), "", new ContentOptions { TextureCaps = TextureCaps.None }, "sample");
    }

    private static WmdlWriteOptions SampleOptions() => new()
    {
        Uid = s_modelUid,
        ImportHash = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray(),
        TextureUids = [s_textureUid],
        MaterialSlots = [new WmdlMaterialSlot(s_materialUid, new AssetRef("res://materials/paint.wmat", new AssetUid(77)))],
        Sockets = [new ImportSocket("hand", "arm.R", new Vector3(0, 0.1f, 0), new Quaternion(0, 0, 0.7071068f, 0.7071068f))],
    };

    private static ModelData Model(params MeshData[] meshes) => new()
    {
        Name = "m",
        Meshes = meshes,
        Instances = [.. meshes.Select((_, i) => new MeshInstance(i, Matrix4x4.Identity))],
        Materials = [],
        Textures = [],
        Lights = [],
        BoundsMin = Vector3.Zero,
        BoundsMax = Vector3.One,
    };

    private static MeshData Triangle(string name = "t") => new(name, [new Vertex(), new Vertex { Position = Vector3.UnitX }, new Vertex { Position = Vector3.UnitY }], [0, 1, 2], -1, Vector3.Zero, Vector3.One);

    private static TextureData Placeholder() => new("t", PixelFormat.R8G8B8A8Unorm, 1, 1, [new byte[4]], false, SamplerData.Default);

    private static ModelData Load(byte[] file) => LoadWith(WmdlFile.Read(file, "x.wmdl"));

    private static ModelData LoadWith(WmdlFile file) => file.ToModelData([.. Enumerable.Repeat(Placeholder(), file.Textures.Count)]);

    private static void AssertSame(ModelData expected, ModelData actual)
    {
        Assert.Equal(expected.Name, actual.Name);
        Assert.Equal((expected.BoundsMin, expected.BoundsMax), (actual.BoundsMin, actual.BoundsMax));
        Assert.Equal(expected.Meshes.Count, actual.Meshes.Count);
        for (int i = 0; i < expected.Meshes.Count; i++)
        {
            Assert.Equal(expected.Meshes[i].Vertices, actual.Meshes[i].Vertices);
            Assert.Equal(expected.Meshes[i].Indices, actual.Meshes[i].Indices);
            Assert.Equal((expected.Meshes[i].Name, expected.Meshes[i].MaterialIndex, expected.Meshes[i].BoundsMin, expected.Meshes[i].BoundsMax), (actual.Meshes[i].Name, actual.Meshes[i].MaterialIndex, actual.Meshes[i].BoundsMin, actual.Meshes[i].BoundsMax));
        }

        Assert.Equal(expected.Instances, actual.Instances);
        Assert.Equal(expected.Lights, actual.Lights);
        Assert.Equal(expected.Materials.Count, actual.Materials.Count);
        for (int i = 0; i < expected.Materials.Count; i++)
        {
            MaterialData a = expected.Materials[i];
            MaterialData b = actual.Materials[i];
            Assert.Equal((a.Name, a.BaseColorFactor, a.BaseColorTexture, a.MetallicFactor, a.RoughnessFactor, a.EmissiveFactor, a.AlphaMode, a.AlphaCutoff, a.DoubleSided, a.Unlit, a.NormalScale, a.OcclusionStrength),
                (b.Name, b.BaseColorFactor, b.BaseColorTexture, b.MetallicFactor, b.RoughnessFactor, b.EmissiveFactor, b.AlphaMode, b.AlphaCutoff, b.DoubleSided, b.Unlit, b.NormalScale, b.OcclusionStrength));
            Assert.Equal((a.MetallicRoughnessTexture, a.NormalTexture, a.OcclusionTexture, a.EmissiveTexture), (b.MetallicRoughnessTexture, b.NormalTexture, b.OcclusionTexture, b.EmissiveTexture));
            Assert.Equal((a.ClearcoatFactor, a.ClearcoatTexture, a.ClearcoatRoughnessFactor, a.ClearcoatRoughnessTexture, a.ClearcoatNormalTexture, a.ClearcoatNormalScale), (b.ClearcoatFactor, b.ClearcoatTexture, b.ClearcoatRoughnessFactor, b.ClearcoatRoughnessTexture, b.ClearcoatNormalTexture, b.ClearcoatNormalScale));
            Assert.Equal((a.SheenColorFactor, a.SheenColorTexture, a.SheenRoughnessFactor, a.SheenRoughnessTexture), (b.SheenColorFactor, b.SheenColorTexture, b.SheenRoughnessFactor, b.SheenRoughnessTexture));
            Assert.Equal((a.SpecularFactor, a.SpecularTexture, a.SpecularColorFactor, a.SpecularColorTexture, a.Ior), (b.SpecularFactor, b.SpecularTexture, b.SpecularColorFactor, b.SpecularColorTexture, b.Ior));
            Assert.Equal((a.AnisotropyStrength, a.AnisotropyRotation, a.AnisotropyTexture), (b.AnisotropyStrength, b.AnisotropyRotation, b.AnisotropyTexture));
        }
    }

    // ---- What the file keeps ----------------------------------------------------------------------------------------------------------

    [Fact]
    public void AModelComesBackBitForBit()
    {
        ModelData model = SampleModel();

        byte[] file = WmdlFile.Write(model, SampleOptions());
        WmdlFile read = WmdlFile.Read(file, "sample.wmdl");
        ModelData back = read.ToModelData(model.Textures);

        Assert.True(WmdlFile.IsWmdl(file));
        AssertSame(model, back);
        Assert.Equal(2, back.Instances.Count);
        Assert.Same(model.Textures[0], back.Textures[0]); // the pixels are not in the file: the caller's own
        Assert.Equal((s_modelUid, WmdlFile.FormatVersion), (read.Uid, read.Container.FormatVersion));
        Assert.Equal(SampleOptions().ImportHash.Span[..16].ToArray(), read.ImportHash.ToArray());
    }

    [Fact]
    public void TheTexturesAreListedByNameAndUidAndThePixelsAreNotInTheFile()
    {
        ModelData model = SampleModel();

        WmdlFile read = WmdlFile.Read(WmdlFile.Write(model, SampleOptions()), "sample.wmdl");

        Assert.Equal([new WmdlTexture(model.Textures[0].Name, s_textureUid)], read.Textures);
        Assert.Equal(1, read.MeshCount);
        Assert.Equal(["META", "V000", "I000"], read.Container.Blocks.Select(b => b.KindName));
        Assert.DoesNotContain(read.Container.Blocks, b => b.KindName.StartsWith("MIP", StringComparison.Ordinal) || b.KindName == "TAIL");
    }

    [Fact]
    public void MaterialSlotsAndSocketsComeFromTheOptions()
    {
        WmdlFile read = WmdlFile.Read(WmdlFile.Write(SampleModel(), SampleOptions()), "sample.wmdl");

        WmdlMaterialSlot slot = Assert.Single(read.MaterialSlots);
        Assert.Equal(s_materialUid, slot.Uid);
        Assert.Equal(new AssetRef("res://materials/paint.wmat", new AssetUid(77)), slot.Remap);
        ImportSocket socket = Assert.Single(read.Sockets);
        Assert.Equal(new ImportSocket("hand", "arm.R", new Vector3(0, 0.1f, 0), new Quaternion(0, 0, 0.7071068f, 0.7071068f)), socket);

        WmdlFile plain = WmdlFile.Read(WmdlFile.Write(SampleModel()), "plain.wmdl");
        Assert.True(plain.MaterialSlots[0].Remap.IsEmpty);
        Assert.True(plain.MaterialSlots[0].Uid.IsNone);
        Assert.True(plain.Textures[0].Uid.IsNone);
        Assert.Empty(plain.Sockets);
    }

    [Fact]
    public void TheBytesAreTheSameEveryTime()
    {
        Assert.Equal(WmdlFile.Write(SampleModel(), SampleOptions()), WmdlFile.Write(SampleModel(), SampleOptions()));
        Assert.Equal(WmdlFile.Write(SampleModel()), WmdlFile.Write(SampleModel()));
        Assert.NotEqual(WmdlFile.Write(SampleModel()), WmdlFile.Write(SampleModel(), SampleOptions()));
    }

    [Fact]
    public void ABigMeshKeepsItsVerticesAndItsTriangles()
    {
        MeshData sphere = ProceduralMeshes.Sphere("sphere", 2f, 48, 24, -1);
        ModelData model = Model(sphere);

        ModelData back = Load(WmdlFile.Write(model));

        Assert.Equal(sphere.Vertices, back.Meshes[0].Vertices);
        Assert.Equal(sphere.Indices.Length, back.Meshes[0].Indices.Length);
        Assert.Equal(Triangles(sphere.Indices), Triangles(back.Meshes[0].Indices)); // the codec may start a triangle at another corner: the same triangles, the same winding
        Assert.True(WmdlFile.Write(model).Length < (sphere.Vertices.Length * 56) + (sphere.Indices.Length * 4), "compressed");
    }

    private static List<(uint, uint, uint)> Triangles(uint[] indices)
    {
        var triangles = new List<(uint, uint, uint)>();
        for (int i = 0; i < indices.Length; i += 3)
        {
            (uint a, uint b, uint c) = (indices[i], indices[i + 1], indices[i + 2]);
            triangles.Add(a <= b && a <= c ? (a, b, c) : b <= c ? (b, c, a) : (c, a, b));
        }

        return triangles;
    }

    [Fact]
    public void AMeshThatIsNotATriangleListKeepsItsIndices()
    {
        var mesh = new MeshData("strip", [new Vertex(), new Vertex(), new Vertex(), new Vertex()], [0, 1, 2, 3], 0, Vector3.Zero, Vector3.One);
        var model = new ModelData { Name = "m", Meshes = [mesh], Instances = [new MeshInstance(0, Matrix4x4.Identity)], Materials = [new MaterialData()], Textures = [], Lights = [], BoundsMin = Vector3.Zero, BoundsMax = Vector3.One };

        byte[] file = WmdlFile.Write(model);

        Assert.Equal(new uint[] { 0, 1, 2, 3 }, Load(file).Meshes[0].Indices);
        Assert.Equal(BlockCodec.None, WmdlFile.Read(file).Container.Blocks[2].Codec);
        Assert.Equal(BlockCodec.MeshoptIndex, WmdlFile.Read(WmdlFile.Write(Model(Triangle()))).Container.Blocks[2].Codec);
    }

    [Fact]
    public void AMeshWithNothingInItIsKept()
    {
        ModelData model = Model(new MeshData("empty", [], [], -1, Vector3.Zero, Vector3.Zero), Triangle());

        ModelData back = Load(WmdlFile.Write(model));

        Assert.Empty(back.Meshes[0].Vertices);
        Assert.Empty(back.Meshes[0].Indices);
        Assert.Equal(3, back.Meshes[1].Vertices.Length);
        Assert.Equal([BlockCodec.None, BlockCodec.None, BlockCodec.MeshoptVertex, BlockCodec.MeshoptIndex], WmdlFile.Read(WmdlFile.Write(model)).Container.Blocks.Skip(1).Select(b => b.Codec));
    }

    [Fact]
    public void EveryMeshHasAVertexBlockAndAnIndexBlockAlignedTo16Bytes()
    {
        ModelData model = Model(Triangle("a"), Triangle("b"), Triangle("c"));

        BinaryAsset container = WmdlFile.Read(WmdlFile.Write(model)).Container;

        Assert.Equal(["META", "V000", "I000", "V001", "I001", "V002", "I002"], container.Blocks.Select(b => b.KindName));
        Assert.All(container.Blocks.Skip(1), b => Assert.Equal(WmdlFile.GeometryAlignmentLog2, b.AlignmentLog2));
        Assert.Equal(56, container.Blocks[1].Stride);
        Assert.Equal(WmdlFile.VertexKind(2), container.Blocks[5].Kind);
        Assert.Equal("I0FF", BinaryAsset.FourccText(WmdlFile.IndexKind(255)));
    }

    [Fact]
    public void TheMostMeshesAFileHasIsKeptAndOneMoreIsRefused()
    {
        MeshData tiny = Triangle();
        ModelData most = Model([.. Enumerable.Repeat(tiny, WmdlFile.MaxMeshes)]);
        ModelData tooMany = Model([.. Enumerable.Repeat(tiny, WmdlFile.MaxMeshes + 1)]);

        Assert.Equal(WmdlFile.MaxMeshes, Load(WmdlFile.Write(most)).Meshes.Count);
        Assert.Contains("at most 2047 meshes", Assert.Throws<ArgumentException>(() => WmdlFile.Write(tooMany)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AModelThatCannotBeAFileIsRefusedWhenItIsWritten()
    {
        MeshData badIndex = new("bad", [new Vertex()], [0, 0, 3], -1, Vector3.Zero, Vector3.One);
        Assert.Contains("index (3) past its 1 vertices", Assert.Throws<ArgumentException>(() => WmdlFile.Write(Model(badIndex))).Message, StringComparison.Ordinal);

        MeshData badMaterial = new("bad", [new Vertex()], [], 4, Vector3.Zero, Vector3.One);
        Assert.Contains("the material 4", Assert.Throws<ArgumentException>(() => WmdlFile.Write(Model(badMaterial))).Message, StringComparison.Ordinal);

        Assert.Throws<ArgumentException>(() => WmdlFile.Write(SampleModel(), new WmdlWriteOptions { TextureUids = [s_textureUid, s_textureUid] }));
        Assert.Throws<ArgumentException>(() => WmdlFile.Write(Model(Triangle()), new WmdlWriteOptions { MaterialSlots = [default] }));
    }

    // ---- Files that are not what they say -----------------------------------------------------------------------------------------------

    [Fact]
    public void WhatIsNotAModelOfThisVersionIsRefusedWithWhatToDo()
    {
        byte[] file = WmdlFile.Write(Model(Triangle()));

        Assert.Contains("cut short", Assert.Throws<ContentException>(() => WmdlFile.Read("junk junk"u8.ToArray(), "x.wmdl")).Message, StringComparison.Ordinal);

        // A version 1 file started with its magic and a 32-bit version, 1: the container reads that as a format version of 0.
        byte[] v1 = new byte[256];
        "WMDL"u8.CopyTo(v1);
        v1[4] = 1;
        string old = Assert.Throws<ContentException>(() => WmdlFile.Read(v1, "old.wmdl")).Message;
        Assert.Contains("Import it again", old, StringComparison.Ordinal);

        foreach (int version in new[] { 1, 2, 9 })      // there is no reader for version 2 (before the materials' layers): it is imported again
        {
            var other = new BinaryAssetWriter(WmdlFile.Magic, version);
            other.AddMeta(new byte[8]);
            string message = Assert.Throws<ContentException>(() => WmdlFile.Read(other.ToArray(), "x.wmdl")).Message;
            Assert.Contains($"version {version}", message, StringComparison.Ordinal);
            Assert.Contains(version > WmdlFile.FormatVersion ? "Update the engine" : "Import it again", message, StringComparison.Ordinal);
        }

        byte[] texture = WtexFile.Write(new WtexInfo { Width = 1, Height = 1, MipCount = 1, Payload = WtexPayload.Rgba8, Flags = WtexTraits.Portable }, [new byte[4]]);
        Assert.Contains("'WTEX' file, not a 'WMDL' one", Assert.Throws<ContentException>(() => WmdlFile.Read(texture, "x.wmdl")).Message, StringComparison.Ordinal);

        Assert.Throws<ContentException>(() => WmdlFile.Read(file.AsSpan(0, file.Length / 2).ToArray(), "cut.wmdl"));
    }

    [Fact]
    public void ADamagedBlockIsFoundWhenTheGeometryIsRead()
    {
        byte[] file = WmdlFile.Write(Model(ProceduralMeshes.Sphere("s", 1, 8, 4, -1)));
        WmdlFile opened = WmdlFile.Read(file, "x.wmdl");
        BinaryBlock vertices = opened.Container.Blocks[1];
        byte[] damaged = [.. file];
        damaged[(int)vertices.Offset + (int)(vertices.StoredSize / 2)] ^= 0x55;

        WmdlFile damagedFile = WmdlFile.Read(damaged, "damaged.wmdl"); // the table is whole: what is wrong is in a block, which is checked when it is read

        Assert.Throws<ContentException>(() => LoadWith(damagedFile));
    }

    /// <summary>The same file with another META (and, where asked, other bytes in a block): the checksums are right, so the reader has to judge the content.</summary>
    private static byte[] Rewrap(byte[] file, Func<byte[], byte[]> meta, Func<int, byte[], byte[]>? block = null, Func<uint, uint>? kind = null)
    {
        BinaryAsset asset = BinaryAsset.Read(file, "x");
        var writer = new BinaryAssetWriter(WmdlFile.Magic, WmdlFile.FormatVersion);
        writer.AddMeta(meta(asset.Meta.ToArray()));
        for (int i = 1; i < asset.Blocks.Count; i++)
        {
            BinaryBlock b = asset.Blocks[i];
            byte[] raw = asset.ReadBlock(i).ToArray();
            writer.AddBlock(kind?.Invoke(b.Kind) ?? b.Kind, block is null ? raw : block(i, raw), b.Codec, b.AlignmentLog2, b.Stride, b.Flags);
        }

        return writer.ToArray();
    }

    private static byte[] SetU32(byte[] meta, int offset, uint value)
    {
        byte[] copy = [.. meta];
        BinaryPrimitives.WriteUInt32LittleEndian(copy.AsSpan(offset), value);
        return copy;
    }

    // The META of Model(Triangle()): flags (4), the name "m" (4 + 1), the bounds (24), then the counts of textures, materials and meshes; the mesh is a name "t", its material, its bounds, its two counts.
    private const int TextureCount = 4 + 5 + 24;
    private const int MaterialCount = TextureCount + 4;
    private const int MeshCount = MaterialCount + 4;
    private const int MeshMaterial = MeshCount + 4 + 5;
    private const int VertexCount = MeshMaterial + 4 + 24;
    private const int NodeCount = VertexCount + 8;

    private static void Refuses(byte[] file, string reason)
    {
        ContentException e = Assert.Throws<ContentException>(() => LoadWith(WmdlFile.Read(file, "hostile.wmdl")));
        Assert.Contains(reason, e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ThePositionsThisTestsUseAreTheOnesTheFormatHas()
    {
        byte[] meta = BinaryAsset.Read(WmdlFile.Write(Model(Triangle())), "x").Meta.ToArray();

        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(meta.AsSpan(TextureCount)));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(meta.AsSpan(MaterialCount)));
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(meta.AsSpan(MeshCount)));
        Assert.Equal(uint.MaxValue, BinaryPrimitives.ReadUInt32LittleEndian(meta.AsSpan(MeshMaterial)));
        Assert.Equal(3u, BinaryPrimitives.ReadUInt32LittleEndian(meta.AsSpan(VertexCount)));
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(meta.AsSpan(NodeCount)));
    }

    [Fact]
    public void CountsAndSizesThatTheFileCannotHoldAreRefusedBeforeAnythingIsMadeForThem()
    {
        byte[] file = WmdlFile.Write(Model(Triangle()));

        Refuses(Rewrap(file, m => SetU32(m, TextureCount, uint.MaxValue)), "claims 4294967295 textures");
        Refuses(Rewrap(file, m => SetU32(m, TextureCount, WmdlFile.MaxTextures + 1)), "textures");
        Refuses(Rewrap(file, m => SetU32(m, MaterialCount, 0x7FFFFFFF)), "materials");
        Refuses(Rewrap(file, m => SetU32(m, MeshCount, WmdlFile.MaxMeshes + 1)), "meshes");
        Refuses(Rewrap(file, m => SetU32(m, NodeCount, 0x7FFFFFFF)), "nodes");
        Refuses(Rewrap(file, m => SetU32(m, 4, uint.MaxValue)), "a string");
        Refuses(Rewrap(file, m => SetU32(m, VertexCount, 4)), "not 4 vertices"); // the block holds three
        Refuses(Rewrap(file, m => SetU32(m, VertexCount + 4, 0xFFFFFFF0)), "too large");
        Refuses(Rewrap(file, m => SetU32(m, VertexCount, 0x7FFFFFFF)), "vertices");
    }

    [Fact]
    public void ReferencesToThingsTheModelDoesNotHaveAreRefused()
    {
        byte[] file = WmdlFile.Write(Model(Triangle()));
        byte[] sample = WmdlFile.Write(SampleModel(), SampleOptions());

        Refuses(Rewrap(file, m => SetU32(m, MeshMaterial, 5)), "the material 5");
        Refuses(Rewrap(file, m => SetU32(m, NodeCount + 4, 9)), "the mesh 9");
        Refuses(Rewrap(file, m => SetU32(m, 0, 1)), "flags");

        var flagged = new BinaryAssetWriter(WmdlFile.Magic, WmdlFile.FormatVersion) { Flags = 1 };
        flagged.AddMeta(BinaryAsset.Read(file, "x").Meta.ToArray());
        flagged.AddBlock(WmdlFile.VertexKind(0), new byte[3 * 56], BlockCodec.MeshoptVertex, WmdlFile.GeometryAlignmentLog2, 56);
        flagged.AddBlock(WmdlFile.IndexKind(0), new byte[12], BlockCodec.None, WmdlFile.GeometryAlignmentLog2);
        Refuses(flagged.ToArray(), "flags in its header");

        // The sample's base colour texture is index 0 of 1: point it at 3.
        byte[] meta = BinaryAsset.Read(sample, "x").Meta.ToArray();
        int reference = FindTextureReference(meta);
        Refuses(Rewrap(sample, m => SetU32(m, reference, 3)), "uses the texture 3");
    }

    /// <summary>The offset of the texture index of the sample's base colour texture: the first flag of 1 that is followed by 0, 0 (the index and the UV set) in the first material.</summary>
    private static int FindTextureReference(byte[] meta)
    {
        // The material starts after: flags, name, bounds, texture count, one texture (name + uid), material count, the slot (uid, remap), and the material's name and base colour.
        int position = 4 + 4 + "sample".Length + 24 + 4;
        position += 4 + BinaryPrimitives.ReadInt32LittleEndian(meta.AsSpan(position)) + 8 + 4; // the texture: its name, its uid, and the count of materials
        position += 8 + 4 + BinaryPrimitives.ReadInt32LittleEndian(meta.AsSpan(position + 8)); // the slot: the uid and the remap text
        position += 4 + BinaryPrimitives.ReadInt32LittleEndian(meta.AsSpan(position)) + 16; // the name and the base colour factor
        Assert.Equal(1, meta[position]); // the base colour texture is there
        return position + 1;
    }

    [Fact]
    public void StringsThatAreNotTextAndBytesAfterTheEndAreRefused()
    {
        byte[] file = WmdlFile.Write(Model(Triangle()));

        Refuses(Rewrap(file, m => { byte[] copy = [.. m]; copy[8] = 0xFF; return copy; }), "not UTF-8");
        Refuses(Rewrap(file, m => [.. m, 0]), "after the last field");
        Refuses(Rewrap(file, m => m[..^3]), "ends in the middle");
        Refuses(Rewrap(file, m => m[..(MeshCount + 2)]), "ends in the middle");
    }

    [Fact]
    public void BlocksThatAreNotTheOnesTheMetaAsksForAreRefused()
    {
        byte[] file = WmdlFile.Write(Model(Triangle("a"), Triangle("b")));

        Refuses(Rewrap(file, m => m, kind: k => k == WmdlFile.VertexKind(0) ? WmdlFile.VertexKind(1) : k == WmdlFile.VertexKind(1) ? WmdlFile.VertexKind(0) : k), "where");
        byte[] whole = WmdlFile.Write(Model(Triangle("a")));
        Assert.Throws<ContentException>(() => WmdlFile.Read(whole.AsMemory(0, whole.Length - 1), "cut.wmdl"));

        var writer = new BinaryAssetWriter(WmdlFile.Magic, WmdlFile.FormatVersion);
        writer.AddMeta(BinaryAsset.Read(WmdlFile.Write(Model(Triangle())), "x").Meta.ToArray());
        writer.AddBlock(WmdlFile.VertexKind(0), new byte[3 * 56], BlockCodec.Zstd);
        writer.AddBlock(WmdlFile.IndexKind(0), new byte[12], BlockCodec.None);
        Refuses(writer.ToArray(), "vertex codec");
    }

    [Fact]
    public void AnIndexPastTheVerticesIsRefusedWhenTheGeometryIsRead()
    {
        byte[] file = WmdlFile.Write(Model(Triangle()));
        byte[] hostile = Rewrap(file, m => m, (i, raw) => i == 2 ? [.. BitConverter.GetBytes(0u), .. BitConverter.GetBytes(1u), .. BitConverter.GetBytes(99u)] : raw);

        WmdlFile opened = WmdlFile.Read(hostile, "hostile.wmdl"); // the file is whole: the index is only wrong for this mesh

        Assert.Contains("an index (99) past its 3 vertices", Assert.Throws<ContentException>(() => LoadWith(opened)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ARandomFileOrMetaIsReadOrRefusedButNothingElse()
    {
        byte[][] files = [WmdlFile.Write(SampleModel(), SampleOptions()), WmdlFile.Write(Model(ProceduralMeshes.Sphere("s", 1, 12, 6, -1))), WmdlFile.Write(LayeredModel()), WmdlFile.Write(RichModel().Model, RichModel().Options)];
        int refused = 0;
        int read = 0;
        for (int seed = 0; seed < 600; seed++)
        {
            var random = new Random(seed);
            byte[] file = files[seed % files.Length];
            byte[] bytes;
            if (seed % 3 == 0)
            {
                bytes = [.. file];
                for (int i = random.Next(1, 4); i > 0; i--)
                {
                    bytes[random.Next(bytes.Length)] ^= (byte)random.Next(1, 256);
                }

                if (seed % 6 == 0)
                {
                    bytes = bytes[..random.Next(bytes.Length)];
                }
            }
            else
            {
                // The META changes and the checksums are made right: the content is judged by the reader.
                bytes = Rewrap(file, m =>
                {
                    byte[] copy = [.. m];
                    for (int i = random.Next(1, 5); i > 0; i--)
                    {
                        copy[random.Next(copy.Length)] = (byte)random.Next(256);
                    }

                    return seed % 4 == 1 ? copy[..random.Next(copy.Length)] : copy;
                });
            }

            try
            {
                LoadWith(WmdlFile.Read(bytes, "fuzz.wmdl"));
                read++;
            }
            catch (ContentException)
            {
                refused++;
            }
        }

        Assert.True(refused > 100 && read > 0, $"{refused} refused, {read} read");
    }

    // ---- The materials' layers ----------------------------------------------------------------------------------------------------------

    private static TextureRef Ref(int texture, int texCoord = 0) => new(texture, texCoord, new Vector2(0.25f, 0.5f), new Vector2(2f, 3f), 0.5f);

    /// <summary>A model whose one material has every layer set, to values that are easy to find in the META (each float is used once).</summary>
    private static ModelData LayeredModel()
    {
        MaterialData material = new()
        {
            Name = "layers",
            ClearcoatFactor = 0.3125f, ClearcoatTexture = Ref(0), ClearcoatRoughnessFactor = 0.4375f, ClearcoatRoughnessTexture = Ref(1), ClearcoatNormalTexture = Ref(2), ClearcoatNormalScale = 1.625f,
            SheenColorFactor = new Vector3(0.1875f, 0.5625f, 0.6875f), SheenColorTexture = Ref(3), SheenRoughnessFactor = 0.8125f, SheenRoughnessTexture = Ref(0, 1),
            SpecularFactor = 0.9375f, SpecularTexture = Ref(1), SpecularColorFactor = new Vector3(1.1875f, 2.25f, 3.5f), SpecularColorTexture = Ref(2), Ior = 1.875f,
            AnisotropyStrength = 0.15625f, AnisotropyRotation = -2.4375f, AnisotropyTexture = Ref(3, 1),
        };
        return new ModelData
        {
            Name = "layered",
            Meshes = [Triangle()],
            Instances = [new MeshInstance(0, Matrix4x4.Identity)],
            Materials = [material],
            Textures = [.. Enumerable.Repeat(Placeholder(), 4)],
            Lights = [],
            BoundsMin = Vector3.Zero,
            BoundsMax = Vector3.One,
        };
    }

    [Fact]
    public void AMaterialsLayersComeBackExactlyAndTheDumpShowsThem()
    {
        ModelData model = LayeredModel();
        byte[] file = WmdlFile.Write(model);

        AssertSame(model, WmdlFile.Read(file, "layered.wmdl").ToModelData(model.Textures));

        using var output = new StringWriter();
        AssetDumpers.Dump(file, "layered.wmdl", output);
        string text = output.ToString();
        Assert.Contains("clearcoat = 0.3125", text, StringComparison.Ordinal);
        Assert.Contains("sheen = 0.1875 0.5625 0.6875, roughness 0.8125", text, StringComparison.Ordinal);
        Assert.Contains("ior 1.875", text, StringComparison.Ordinal);
        Assert.Contains("anisotropy = 0.15625", text, StringComparison.Ordinal);
        Assert.Contains("clearcoat_normal=2", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ALayersValueThatIsNotANumberOrIsOutOfItsRangeIsRefusedWhenReadAndWhenWritten()
    {
        byte[] file = WmdlFile.Write(LayeredModel());
        (float Original, float[] Bad, string Reason)[] cases =
        [
            (0.3125f, [float.NaN, float.PositiveInfinity, 2f, -0.1f], "clearcoat factor"),
            (0.4375f, [float.NaN, 1.5f, -1f], "clearcoat roughness"),
            (1.625f, [float.NaN, 100f, -100f], "clearcoat normal scale"),
            (0.1875f, [float.NaN, 2f, -0.5f], "sheen color"),
            (0.8125f, [float.NaN, 3f], "sheen roughness"),
            (0.9375f, [float.NaN, 2f, -1f], "specular factor"),
            (3.5f, [float.NaN, 5000f, -1f], "specular color"),
            (1.875f, [float.NaN, 0.5f, -1f, 5000f], "index of refraction"),
            (0.15625f, [float.NaN, 2f, -1f], "anisotropy strength"),
            (-2.4375f, [float.NaN, 100f, float.NegativeInfinity], "anisotropy rotation"),
        ];
        foreach ((float original, float[] bad, string reason) in cases)
        {
            foreach (float value in bad)
            {
                byte[] hostile = Rewrap(file, m => ReplaceFloat(m, original, value));
                Refuses(hostile, reason);
            }
        }

        // A layer's texture that the model does not have.
        Refuses(Rewrap(file, m => SetU32(m, TextureIndexAfter(m, 0.3125f), 9)), "uses the texture 9");

        // A set of texture coordinates the vertex does not have (it has two).
        Refuses(Rewrap(file, m => SetU32(m, TextureIndexAfter(m, 0.3125f) + 4, 2)), "texture coordinates 2");
        Refuses(Rewrap(file, m => SetU32(m, TextureIndexAfter(m, 0.3125f) + 4, 0xFFFFFFFF)), "texture coordinates -1");

        // And the same when writing: the writer will not make a file the reader refuses.
        ModelData layered = LayeredModel();
        ModelData WithMaterial(MaterialData material, int textures = 0) => new() { Name = "x", Meshes = layered.Meshes, Instances = layered.Instances, Materials = [material], Textures = [.. Enumerable.Repeat(Placeholder(), textures)], Lights = [], BoundsMin = Vector3.Zero, BoundsMax = Vector3.One };
        Assert.Contains("index of refraction", Assert.Throws<ArgumentException>(() => WmdlFile.Write(WithMaterial(new MaterialData { Name = "w", Ior = 0.5f }))).Message, StringComparison.Ordinal);
        Assert.Equal(0f, WmdlFile.Read(WmdlFile.Write(WithMaterial(new MaterialData { Name = "w", Ior = 0f })), "ior0.wmdl").ToModelData([]).Materials[0].Ior);      // KHR_materials_ior's special value is kept
        Assert.Contains("sheen color", Assert.Throws<ArgumentException>(() => WmdlFile.Write(WithMaterial(new MaterialData { Name = "w", SheenColorFactor = new Vector3(float.NaN, 0, 0) }))).Message, StringComparison.Ordinal);
        Assert.Contains("texture coordinates 2", Assert.Throws<ArgumentException>(() => WmdlFile.Write(WithMaterial(new MaterialData { Name = "w", ClearcoatFactor = 1f, ClearcoatTexture = new TextureRef(0, 2, Vector2.Zero, Vector2.One, 0f) }, textures: 1))).Message, StringComparison.Ordinal);
        Assert.Contains("uses the texture 4", Assert.Throws<ArgumentException>(() => WmdlFile.Write(WithMaterial(new MaterialData { Name = "w", ClearcoatFactor = 1f, ClearcoatNormalTexture = Ref(4) }))).Message, StringComparison.Ordinal);
    }

    /// <summary>The META with the first float that is <paramref name="find"/> (compared by its bits) replaced by <paramref name="replace"/>.</summary>
    private static byte[] ReplaceFloat(byte[] meta, float find, float replace)
    {
        byte[] copy = [.. meta];
        uint pattern = BitConverter.SingleToUInt32Bits(find);
        for (int i = 0; i + 4 <= copy.Length; i++)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(copy.AsSpan(i)) == pattern)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(copy.AsSpan(i), BitConverter.SingleToUInt32Bits(replace));
                return copy;
            }
        }

        throw new InvalidOperationException($"{find} is not in the META");
    }

    /// <summary>The offset of the texture index that follows the float <paramref name="factor"/> in the META (a flag of 1 and then the index).</summary>
    private static int TextureIndexAfter(byte[] meta, float factor)
    {
        uint pattern = BitConverter.SingleToUInt32Bits(factor);
        for (int i = 0; i + 4 <= meta.Length; i++)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(meta.AsSpan(i)) == pattern)
            {
                return i + 4 + 1;
            }
        }

        throw new InvalidOperationException("the factor is not in the META");
    }

    /// <summary>A model with a value in every part of the file that has numbers, each one easy to find: a light, a socket, a node's matrix, a material's colour and texture transform, bounds.</summary>
    private static (ModelData Model, WmdlWriteOptions Options) RichModel()
    {
        var material = new MaterialData { Name = "rich", BaseColorFactor = new Vector4(0.1171875f, 0.2f, 0.3f, 1f), BaseColorTexture = new TextureRef(0, 0, new Vector2(0.36328125f, 0f), new Vector2(2f, 2f), 0.5f) };
        MeshData triangle = new("t", [new Vertex(), new Vertex { Position = Vector3.UnitX }, new Vertex { Position = Vector3.UnitY }], [0, 1, 2], 0, new Vector3(-1.4375f, 0f, 0f), new Vector3(1.5625f, 1f, 0f));
        var model = new ModelData
        {
            Name = "rich",
            Meshes = [triangle],
            Instances = [new MeshInstance(0, Matrix4x4.CreateTranslation(3.375f, 0f, 0f))],
            Materials = [material],
            Textures = [Placeholder()],
            Lights = [new LightData("lamp", LightKind.Point, new Vector3(1f, 0.9f, 0.8f), 7.25f, 12f, 0f, 0f, new Vector3(0f, 2f, 0f), -Vector3.UnitY)],
            BoundsMin = new Vector3(-2.40625f, 0f, 0f),
            BoundsMax = new Vector3(2.59375f, 1f, 1f),
        };
        return (model, new WmdlWriteOptions { Sockets = [new ImportSocket("hand", "arm", new Vector3(0f, 0.4375f, 0f), Quaternion.Identity)] });
    }

    [Fact]
    public void NumbersThatAreNotFiniteAreRefusedWhereverTheyAreWhenReadAndWhenWritten()
    {
        (ModelData rich, WmdlWriteOptions options) = RichModel();
        byte[] file = WmdlFile.Write(rich, options);
        AssertSame(rich, WmdlFile.Read(file, "rich.wmdl").ToModelData(rich.Textures));

        (float Value, string Reason)[] places =
        [
            (-2.40625f, "bounds"), (-1.4375f, "bounds"), (3.375f, "matrix"), (7.25f, "light"), (0.4375f, "socket"), (0.1171875f, "not a number"), (0.36328125f, "texture transform"),
        ];
        foreach ((float value, string reason) in places)
        {
            foreach (float bad in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity })
            {
                Refuses(Rewrap(file, m => ReplaceFloat(m, value, bad)), reason);
            }
        }

        // Vertices: the geometry is decoded when it is asked for, and every number of it checked then (the block's checksum is right: it is the content that is judged).
        foreach (uint pattern in new[] { 0x7FC00000u, 0x7F800000u, 0xFF800000u })
        {
            foreach (int word in new[] { 0, 5, 9, 13, 14 })
            {
                byte[] hostile = Rewrap(file, m => m, block: (i, raw) =>
                {
                    byte[] copy = [.. raw];
                    if (i == 1)
                    {
                        BinaryPrimitives.WriteUInt32LittleEndian(copy.AsSpan(((WmdlFile.VertexSize / 4) + word) * 4), pattern);       // the second vertex
                    }

                    return copy;
                });
                Refuses(hostile, "is not a number");
            }
        }

        // And the writer will not make such a file.
        MeshData badMesh = new("bad", [new Vertex { Normal = new Vector3(float.NaN, 0f, 1f) }, new Vertex(), new Vertex()], [0, 1, 2], 0, Vector3.Zero, Vector3.One);
        Assert.Contains("not a number", Assert.Throws<ArgumentException>(() => WmdlFile.Write(new ModelData { Name = "x", Meshes = [badMesh], Instances = rich.Instances, Materials = rich.Materials, Textures = rich.Textures, Lights = [], BoundsMin = Vector3.Zero, BoundsMax = Vector3.One })).Message, StringComparison.Ordinal);
        Assert.Contains("matrix", Assert.Throws<ArgumentException>(() => WmdlFile.Write(new ModelData { Name = "x", Meshes = rich.Meshes, Instances = [new MeshInstance(0, new Matrix4x4(float.NaN, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1))], Materials = rich.Materials, Textures = rich.Textures, Lights = [], BoundsMin = Vector3.Zero, BoundsMax = Vector3.One })).Message, StringComparison.Ordinal);
        Assert.Contains("Light", Assert.Throws<ArgumentException>(() => WmdlFile.Write(new ModelData { Name = "x", Meshes = rich.Meshes, Instances = rich.Instances, Materials = rich.Materials, Textures = rich.Textures, Lights = [rich.Lights[0] with { Intensity = float.PositiveInfinity }], BoundsMin = Vector3.Zero, BoundsMax = Vector3.One })).Message, StringComparison.Ordinal);
        Assert.Contains("Socket", Assert.Throws<ArgumentException>(() => WmdlFile.Write(rich, new WmdlWriteOptions { Sockets = [new ImportSocket("s", "n", new Vector3(float.NaN, 0, 0), Quaternion.Identity)] })).Message, StringComparison.Ordinal);
        Assert.Contains("not a number", Assert.Throws<ArgumentException>(() => WmdlFile.Write(new ModelData { Name = "x", Meshes = rich.Meshes, Instances = rich.Instances, Materials = [new MaterialData { Name = "m", RoughnessFactor = float.NaN }], Textures = [], Lights = [], BoundsMin = Vector3.Zero, BoundsMax = Vector3.One })).Message, StringComparison.Ordinal);
    }

    // ---- Dump -------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void TheDumpListsTheMetaAndTheBlocks()
    {
        byte[] file = WmdlFile.Write(SampleModel(), SampleOptions());
        using var output = new StringWriter();

        AssetDumpers.Dump(file, "crate.wmdl", output);
        string text = output.ToString();

        Assert.Contains("WMDL", text, StringComparison.Ordinal);
        Assert.Contains($"version {WmdlFile.FormatVersion}", text, StringComparison.Ordinal);
        Assert.Contains("collision = none", text, StringComparison.Ordinal);
        Assert.Contains(s_modelUid.ToString(), text, StringComparison.Ordinal);
        Assert.Contains("V000", text, StringComparison.Ordinal);
        Assert.Contains("I000", text, StringComparison.Ordinal);
        Assert.Contains("name = sample", text, StringComparison.Ordinal);
        Assert.Contains("meshes = 1", text, StringComparison.Ordinal);
        Assert.Contains("nodes = 2", text, StringComparison.Ordinal);
        Assert.Contains($", {s_textureUid}", text, StringComparison.Ordinal);
        Assert.Contains($"material 0 = paint, {s_materialUid}", text, StringComparison.Ordinal);
        Assert.Contains("material 0 remap = res://materials/paint.wmat|" + new AssetUid(77), text, StringComparison.Ordinal);
        Assert.Contains("socket = hand, node 'arm.R'", text, StringComparison.Ordinal);
        Assert.Contains("4 vertices in V000, 6 indices in I000", text, StringComparison.Ordinal);
        Assert.DoesNotContain("BAD", text, StringComparison.Ordinal);
    }

    [Fact]
    public void TheDumpOfAMetaThatDoesNotReadSaysSoAndStillListsTheBlocks()
    {
        byte[] file = Rewrap(WmdlFile.Write(Model(Triangle())), m => SetU32(m, MeshCount, 99));
        using var output = new StringWriter();

        AssetDumpers.Dump(file, "bad.wmdl", output);

        Assert.Contains("invalid = ", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("V000", output.ToString(), StringComparison.Ordinal);
    }

    private static ModelData Skeleton(params int[] parents) => new()
    {
        Name = "skeleton",
        Meshes = SampleModel().Meshes,
        Instances = SampleModel().Instances,
        Materials = SampleModel().Materials,
        Textures = SampleModel().Textures,
        Lights = [],
        BoundsMin = SampleModel().BoundsMin,
        BoundsMax = SampleModel().BoundsMax,
        Skins = [new SkinData("skin", [.. parents.Select((p, i) => new SkeletonJoint("j" + i, p, Matrix4x4.Identity, Vector3.UnitY, Quaternion.Identity, Vector3.One))])],
    };

    [Fact]
    public void JointsAreInAnyOrderButNotInALoopNorDeeperThanTheLimit()
    {
        Assert.Equal([2, 0, -1], Load(WmdlFile.Write(Skeleton(2, 0, -1), SampleOptions())).Skins[0].Joints.Select(j => j.ParentIndex));

        // Listed from the tip.
        int[] deepest = [.. Enumerable.Range(1, ModelData.MaxDepth - 1), -1];
        WmdlFile.Write(Skeleton(deepest), SampleOptions());
        Assert.ThrowsAny<Exception>(() => WmdlFile.Write(Skeleton([1, .. deepest.Select(p => p < 0 ? p : p + 1)]), SampleOptions()));
        Assert.ThrowsAny<Exception>(() => WmdlFile.Write(Skeleton([.. Enumerable.Range(1, 65534), -1]), SampleOptions()));
        Assert.ThrowsAny<Exception>(() => WmdlFile.Write(Skeleton(1, 2, 0), SampleOptions()));
    }
}
