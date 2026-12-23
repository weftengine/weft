using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Weft.Content.Formats;
using Weft.Content.Import;
using Weft.Content.Models;
using Weft.Native.Tests;
using Xunit;
using VhacdApi = Weft.Native.Vhacd.Vhacd;
using Project = Weft.Content.Tests.ModelSubAssetTests.Project;

namespace Weft.Content.Tests;

/// <summary>The collision shape of a model: made from its geometry when it is imported, stored in the <c>.wmdl</c>, read back, and what the file does with a shape that lies.</summary>
public sealed unsafe class ModelCollisionTests
{
    /// <summary>An L, 2 by 2 by 1 with a 1 by 1 corner cut away (a volume of 3): a concave solid of 12 vertices and 20 triangles.</summary>
    internal static (Vector3[] Positions, uint[] Indices) LShape()
    {
        (float X, float Y)[] profile = [(0, 0), (2, 0), (2, 1), (1, 1), (1, 2), (0, 2)];
        int n = profile.Length;
        Vector3[] positions = [.. Enumerable.Range(0, 2).SelectMany(layer => profile.Select(p => new Vector3(p.X, p.Y, layer)))];
        var indices = new List<uint>();
        for (uint i = 2; i < n; i++)
        {
            indices.AddRange([0, i, i - 1]);
            indices.AddRange([(uint)n, (uint)n + i - 1, (uint)n + i]);
        }

        for (int i = 0; i < n; i++)
        {
            uint a = (uint)i;
            uint b = (uint)((i + 1) % n);
            indices.AddRange([a, b, (uint)n + b, a, (uint)n + b, (uint)n + a]);
        }

        return (positions, [.. indices]);
    }

    internal static byte[] LGlb()
    {
        (Vector3[] positions, uint[] indices) = LShape();
        return new GltfBuilder { Materials = "[{\"name\":\"flat\"}]" }.AddMesh(positions, indices: indices, material: 0).ToBytes();
    }

    private static ModelData LModel(Matrix4x4? world = null)
    {
        (Vector3[] positions, uint[] indices) = LShape();
        Vertex[] vertices = [.. positions.Select(p => new Vertex { Position = p, Normal = Vector3.UnitZ })];
        return new ModelData
        {
            Name = "l",
            Meshes = [new MeshData("l", vertices, indices, -1, Vector3.Zero, new Vector3(2, 2, 1))],
            Instances = [new MeshInstance(0, world ?? Matrix4x4.Identity)],
            Materials = [],
            Textures = [],
            Lights = [],
            BoundsMin = Vector3.Zero,
            BoundsMax = new Vector3(2, 2, 1),
        };
    }

    private static void RequireVhacd() => NativeRequirements.Require(typeof(VhacdApi).Assembly, "vhacd");

    /// <summary>The volume of the convex hull of some points (what a hull of a decomposition holds).</summary>
    private static double HullVolume(Vector3[] points)
    {
        float[] flat = [.. points.SelectMany(p => new[] { p.X, p.Y, p.Z })];
        fixed (float* data = flat)
        {
            Weft.Native.Vhacd.VhResult* result = VhacdApi.ConvexHull(data, (uint)points.Length, 1024);
            Assert.True(result != null, "the hull has no volume");
            double volume = VhacdApi.HullVolume(result, 0);
            VhacdApi.ResultFree(result);
            return volume;
        }
    }

    private static void AssertSame(ModelCollision expected, ModelCollision actual)
    {
        Assert.Equal(expected.Kind, actual.Kind);
        Assert.Equal((expected.BoxCenter, expected.BoxHalfExtents), (actual.BoxCenter, actual.BoxHalfExtents));
        Assert.Equal(expected.Hulls.Count, actual.Hulls.Count);
        for (int i = 0; i < expected.Hulls.Count; i++)
        {
            Assert.Equal(expected.Hulls[i], actual.Hulls[i]);
        }

        Assert.Equal(expected.MeshVertices, actual.MeshVertices);
        Assert.Equal(expected.MeshIndices, actual.MeshIndices);
    }

    // ---- Making the shape ----------------------------------------------------------------------------------------------------------

    [Fact]
    public void ANoneSettingMakesNoShape()
    {
        Assert.Same(ModelCollision.None, ModelCollision.Bake(LModel(), new ImportCollision(CollisionKind.None)));
    }

    [Fact]
    public void ABoxIsTheBoundsOfTheGeometryWhereTheNodesPlaceIt()
    {
        ModelCollision box = ModelCollision.Bake(LModel(Matrix4x4.CreateTranslation(10, 0, 0)), new ImportCollision(CollisionKind.Box));

        Assert.Equal(CollisionKind.Box, box.Kind);
        Assert.Equal(new Vector3(11, 1, 0.5f), box.BoxCenter);
        Assert.Equal(new Vector3(1, 1, 0.5f), box.BoxHalfExtents);
    }

    [Fact]
    public void AVertexNoTriangleUsesDoesNotStretchTheShape()
    {
        ModelData model = LModel();
        MeshData mesh = model.Meshes[0];
        Vertex[] vertices = [.. mesh.Vertices, new Vertex { Position = new Vector3(100, 100, 100) }];
        ModelData stray = new()
        {
            Name = "stray",
            Meshes = [new MeshData("l", vertices, mesh.Indices, -1, mesh.BoundsMin, mesh.BoundsMax)],
            Instances = model.Instances,
            Materials = [],
            Textures = [],
            Lights = [],
            BoundsMin = model.BoundsMin,
            BoundsMax = model.BoundsMax,
        };

        ModelCollision box = ModelCollision.Bake(stray, new ImportCollision(CollisionKind.Box));

        Assert.Equal(new Vector3(1, 1, 0.5f), box.BoxHalfExtents);
        Assert.Equal(12, ModelCollision.Bake(stray, new ImportCollision(CollisionKind.Mesh)).MeshVertices.Length);
    }

    [Fact]
    public void AMeshIsTheTrianglesWithIdenticalPositionsMerged()
    {
        ModelCollision mesh = ModelCollision.Bake(LModel(), new ImportCollision(CollisionKind.Mesh));

        Assert.Equal(CollisionKind.Mesh, mesh.Kind);
        Assert.Equal(12, mesh.MeshVertices.Length);
        Assert.Equal(20 * 3, mesh.MeshIndices.Length);
    }

    [Fact]
    public void ANodeThatMirrorsHasItsTrianglesTurnedRoundSoTheyStillFaceOut()
    {
        ModelCollision plain = ModelCollision.Bake(LModel(), new ImportCollision(CollisionKind.Mesh));
        ModelCollision mirrored = ModelCollision.Bake(LModel(Matrix4x4.CreateScale(-1, 1, 1)), new ImportCollision(CollisionKind.Mesh));

        Vector3 Normal(ModelCollision shape, int triangle)
        {
            Vector3 a = shape.MeshVertices[shape.MeshIndices[triangle * 3]];
            Vector3 b = shape.MeshVertices[shape.MeshIndices[(triangle * 3) + 1]];
            Vector3 c = shape.MeshVertices[shape.MeshIndices[(triangle * 3) + 2]];
            return Vector3.Normalize(Vector3.Cross(b - a, c - a));
        }

        // The first triangle is on the bottom, facing -z: mirroring x does not change that.
        Assert.Equal(-1f, Normal(plain, 0).Z, 3);
        Assert.Equal(-1f, Normal(mirrored, 0).Z, 3);
    }

    [Fact]
    public void AModelWithNoTrianglesHasNoShape()
    {
        ModelData empty = new()
        {
            Name = "e",
            Meshes = [],
            Instances = [],
            Materials = [],
            Textures = [],
            Lights = [],
            BoundsMin = Vector3.Zero,
            BoundsMax = Vector3.Zero,
        };

        Assert.Contains("no triangles", Assert.Throws<ContentException>(() => ModelCollision.Bake(empty, new ImportCollision(CollisionKind.Box))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheConvexHullOfTheLIsOneHullThatHoldsItsExtremePoints()
    {
        RequireVhacd();

        ModelCollision hull = ModelCollision.Bake(LModel(), new ImportCollision(CollisionKind.ConvexHull));

        Assert.Equal(CollisionKind.ConvexHull, hull.Kind);
        Vector3[] points = Assert.Single(hull.Hulls);
        Assert.InRange(points.Length, 4, 64);
        foreach (Vector3 corner in new[] { new Vector3(0, 0, 0), new Vector3(2, 0, 1), new Vector3(2, 1, 0), new Vector3(0, 2, 1), new Vector3(1, 2, 0) })
        {
            Assert.Contains(points, p => Vector3.Distance(p, corner) < 1e-4f);
        }

        Assert.InRange(HullVolume(points), 3.45, 3.55); // the L is 3, its hull has the cut corner filled in
    }

    [Fact]
    public void TheMostPointsOfAHullIsKept()
    {
        RequireVhacd();
        ModelData sphere = new()
        {
            Name = "s",
            Meshes = [ProceduralMeshes.Sphere("s", 1, 24, 12, -1)],
            Instances = [new MeshInstance(0, Matrix4x4.Identity)],
            Materials = [],
            Textures = [],
            Lights = [],
            BoundsMin = new Vector3(-1),
            BoundsMax = Vector3.One,
        };

        ModelCollision hull = ModelCollision.Bake(sphere, new ImportCollision(CollisionKind.ConvexHull, MaxVerticesPerHull: 16));

        Assert.InRange(Assert.Single(hull.Hulls).Length, 4, 16);
    }

    [Fact]
    public void TheConcaveLIsDecomposedIntoSeveralHullsThatTogetherFollowItBetterThanItsBox()
    {
        RequireVhacd();

        ModelCollision decomposed = ModelCollision.Bake(LModel(), new ImportCollision(CollisionKind.Decomposed, MaxHulls: 8, Resolution: 100000, MaxVerticesPerHull: 32));

        Assert.Equal(CollisionKind.Decomposed, decomposed.Kind);
        Assert.InRange(decomposed.Hulls.Count, 2, 8);
        double volume = 0;
        foreach (Vector3[] hull in decomposed.Hulls)
        {
            Assert.InRange(hull.Length, 4, 32);
            foreach (Vector3 point in hull)
            {
                Assert.InRange(point.X, -0.1f, 2.1f);
                Assert.InRange(point.Y, -0.1f, 2.1f);
                Assert.InRange(point.Z, -0.1f, 1.1f);
            }

            volume += HullVolume(hull);
        }

        // The L is 3 cubic units, its box 4 and its one hull 3.5: the pieces are within a small tolerance of the L itself (they cover it, with a little overlap at the joints).
        Assert.InRange(volume, 2.85, 3.45);
    }

    [Fact]
    public void ASingleHullBoundIsHonoured()
    {
        RequireVhacd();

        ModelCollision decomposed = ModelCollision.Bake(LModel(), new ImportCollision(CollisionKind.Decomposed, MaxHulls: 1));

        Assert.Single(decomposed.Hulls);
    }

    // ---- In the model file ---------------------------------------------------------------------------------------------------------

    private static byte[] WriteWith(ModelCollision? collision) => WmdlFile.Write(LModel(), new WmdlWriteOptions { Collision = collision });

    private static ModelCollision RoundTrip(ModelCollision collision) => WmdlFile.Read(WriteWith(collision), "l.wmdl").ReadCollision();

    private static ModelCollision Sample(CollisionKind kind) => kind switch
    {
        CollisionKind.Box => ModelCollision.FromBox(new Vector3(1, 2, 3), new Vector3(0.5f, 1, 1.5f)),
        CollisionKind.ConvexHull => ModelCollision.FromHulls(kind, [[Vector3.Zero, Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ]]),
        CollisionKind.Decomposed => ModelCollision.FromHulls(kind, [[Vector3.Zero, Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ], [Vector3.One, new Vector3(2, 1, 1), new Vector3(1, 2, 1), new Vector3(1, 1, 2), new Vector3(3, 3, 3)]]),
        CollisionKind.Mesh => ModelCollision.FromMesh([Vector3.Zero, Vector3.UnitX, Vector3.UnitY, Vector3.One], [0, 1, 2, 2, 1, 3]),
        _ => ModelCollision.None,
    };

    [Theory]
    [InlineData(CollisionKind.None)]
    [InlineData(CollisionKind.Box)]
    [InlineData(CollisionKind.ConvexHull)]
    [InlineData(CollisionKind.Decomposed)]
    [InlineData(CollisionKind.Mesh)]
    public void EveryKindComesBackFromTheFileExactly(CollisionKind kind)
    {
        ModelCollision collision = Sample(kind);

        byte[] file = WriteWith(collision);
        WmdlFile read = WmdlFile.Read(file, "l.wmdl");

        Assert.Equal(WmdlFile.FormatVersion, read.Container.FormatVersion);
        Assert.Equal(kind, read.CollisionKind);
        AssertSame(collision, read.ReadCollision());
        Assert.Equal(file, WriteWith(collision)); // the same bytes every time
        Assert.Equal(kind is CollisionKind.ConvexHull or CollisionKind.Decomposed or CollisionKind.Mesh, read.Container.Has(WmdlFile.CollisionKindId));
    }

    [Fact]
    public void AModelWithoutAShapeHasNoBlockForOneAndTheGeometryIsUnchanged()
    {
        byte[] with = WriteWith(Sample(CollisionKind.Mesh));
        byte[] without = WriteWith(null);

        Assert.Equal(WmdlFile.Read(without, "a.wmdl").Container.Blocks.Count + 1, WmdlFile.Read(with, "b.wmdl").Container.Blocks.Count);
        Assert.Equal(LModel().Meshes[0].Vertices, WmdlFile.Read(with, "b.wmdl").ToModelData([]).Meshes[0].Vertices);
    }

    [Fact]
    public void ABigMeshIsStoredCompressedAndComesBackWhole()
    {
        var vertices = new List<Vector3>();
        var indices = new List<uint>();
        const int size = 120;
        for (int y = 0; y <= size; y++)
        {
            for (int x = 0; x <= size; x++)
            {
                vertices.Add(new Vector3(x, MathF.Sin(x * 0.3f) * MathF.Cos(y * 0.2f), y));
            }
        }

        for (uint y = 0; y < size; y++)
        {
            for (uint x = 0; x < size; x++)
            {
                uint a = (y * (size + 1)) + x;
                indices.AddRange([a, a + size + 1, a + 1, a + 1, a + size + 1, a + size + 2]);
            }
        }

        ModelCollision terrain = ModelCollision.FromMesh([.. vertices], [.. indices]);
        WmdlFile read = WmdlFile.Read(WriteWith(terrain), "t.wmdl");
        BinaryBlock block = read.Container.Blocks[^1];

        Assert.Equal(WmdlFile.CollisionKindId, block.Kind);
        Assert.Equal(BlockCodec.Zstd, block.Codec);
        Assert.True(block.StoredSize < block.RawSize);
        AssertSame(terrain, read.ReadCollision());
    }

    [Fact]
    public void AVersion3FileIsReadAsAModelWithNoShape()
    {
        byte[] v5 = WriteWith(null);
        BinaryAsset asset = BinaryAsset.Read(v5, "x");
        var v3 = new BinaryAssetWriter(WmdlFile.Magic, 3);
        v3.AddMeta(asset.Meta[..^(1 + 8 + 12)]); // a version 3 META ends with the sockets: the shape's kind byte is version 4's, the mesh's two cluster counts version 5's, the skin and ragdoll sizes version 6's
        for (int i = 1; i < asset.Blocks.Count; i++)
        {
            BinaryBlock b = asset.Blocks[i];
            v3.AddBlock(b.Kind, asset.ReadBlock(i).ToArray(), b.Codec, b.AlignmentLog2, b.Stride, b.Flags);
        }

        WmdlFile read = WmdlFile.Read(v3.ToArray(), "old.wmdl");

        Assert.Equal(3, read.Container.FormatVersion);
        Assert.Equal(CollisionKind.None, read.CollisionKind);
        Assert.Same(ModelCollision.None, read.ReadCollision());
        Assert.Single(read.ToModelData([]).Meshes);
    }

    /// <summary>The same file with another META, and other bytes in the <c>COLL</c> block where asked: the checksums are right, so the reader has to judge the content.</summary>
    private static byte[] Rewrap(byte[] file, Func<byte[], byte[]> meta, Func<byte[], byte[]>? collisionBlock = null, bool dropCollision = false, bool addBlock = false)
    {
        BinaryAsset asset = BinaryAsset.Read(file, "x");
        var writer = new BinaryAssetWriter(WmdlFile.Magic, WmdlFile.FormatVersion);
        writer.AddMeta(meta(asset.Meta.ToArray()));
        for (int i = 1; i < asset.Blocks.Count; i++)
        {
            BinaryBlock b = asset.Blocks[i];
            if (b.Kind == WmdlFile.CollisionKindId && dropCollision)
            {
                continue;
            }

            byte[] raw = asset.ReadBlock(i).ToArray();
            writer.AddBlock(b.Kind, b.Kind == WmdlFile.CollisionKindId && collisionBlock is not null ? collisionBlock(raw) : raw, b.Codec, b.AlignmentLog2, b.Stride, b.Flags);
        }

        if (addBlock)
        {
            writer.AddBlock(BinaryAsset.Fourcc("XTRA"), new byte[12]);
        }

        return writer.ToArray();
    }

    /// <summary>Where the collision shape's last <paramref name="tail"/> bytes of META begin: before the one mesh's two cluster counts (version 5) and the three numbers of version 6, which end it.</summary>
    private static int CollisionOffset(byte[] meta, int tail) => meta.Length - 8 - 12 - tail;

    [Fact]
    public void AShapeThatLiesIsRefused()
    {
        byte[] hulls = WriteWith(Sample(CollisionKind.Decomposed)); // META ends: kind (1), hull count (4), 4 and 5 (the points of each hull, 4 + 4)
        byte[] box = WriteWith(Sample(CollisionKind.Box)); // kind (1), center (12), half extents (12)
        byte[] mesh = WriteWith(Sample(CollisionKind.Mesh)); // kind (1), vertices (4), indices (4)

        static byte[] Set(byte[] meta, int offset, uint value)
        {
            byte[] copy = [.. meta];
            BinaryPrimitives.WriteUInt32LittleEndian(copy.AsSpan(offset), value);
            return copy;
        }

        static void Refuses(byte[] file, string reason)
        {
            ContentException e = Assert.Throws<ContentException>(() => WmdlFile.Read(file, "hostile.wmdl").ReadCollision());
            Assert.Contains(reason, e.Message, StringComparison.Ordinal);
        }

        Refuses(Rewrap(hulls, m => { byte[] c = [.. m]; c[CollisionOffset(m, 13)] = 9; return c; }), "kind 9");
        Refuses(Rewrap(hulls, m => Set(m, CollisionOffset(m, 12), 0)), "no hulls");
        Refuses(Rewrap(hulls, m => Set(m, CollisionOffset(m, 8), 3)), "3 points");
        Refuses(Rewrap(hulls, m => Set(m, CollisionOffset(m, 8), 5000)), "5000 points");
        Refuses(Rewrap(hulls, m => Set(m, CollisionOffset(m, 12), 100000)), "collision hulls");
        Refuses(Rewrap(hulls, m => m, dropCollision: true), "blocks");
        Refuses(Rewrap(hulls, m => m, addBlock: true), "blocks");
        Refuses(Rewrap(hulls, m => m, b => b.AsSpan(0, b.Length - 12).ToArray()), "COLL");
        Refuses(Rewrap(hulls, m => m, b => [.. b, .. new byte[12]]), "COLL");
        Refuses(Rewrap(hulls, m => m, b => { byte[] c = [.. b]; BinaryPrimitives.WriteSingleLittleEndian(c.AsSpan(4), float.NaN); return c; }), "not a number");
        Refuses(Rewrap(box, m => { byte[] c = [.. m]; BinaryPrimitives.WriteSingleLittleEndian(c.AsSpan(CollisionOffset(m, 12), 4), -1f); return c; }), "negative");
        Refuses(Rewrap(box, m => { byte[] c = [.. m]; BinaryPrimitives.WriteSingleLittleEndian(c.AsSpan(CollisionOffset(m, 24), 4), float.PositiveInfinity); return c; }), "not made of numbers");
        Refuses(Rewrap(mesh, m => Set(m, CollisionOffset(m, 8), 0)), "collision mesh");
        Refuses(Rewrap(mesh, m => Set(m, CollisionOffset(m, 4), 5)), "collision mesh"); // not a multiple of 3
        Refuses(Rewrap(mesh, m => m, b => { byte[] c = [.. b]; BinaryPrimitives.WriteUInt32LittleEndian(c.AsSpan(c.Length - 4), 99); return c; }), "past its 4 vertices");
    }

    [Fact]
    public void TheDumpSaysWhatShapeTheModelHas()
    {
        foreach ((CollisionKind kind, string expected) in new[] { (CollisionKind.None, "collision = none"), (CollisionKind.Box, "collision = box"), (CollisionKind.Decomposed, "collision hulls = 2, points 4 5 in COLL"), (CollisionKind.Mesh, "collision mesh = 4 vertices, 2 triangles in COLL") })
        {
            using var output = new StringWriter();

            AssetDumpers.Dump(WriteWith(Sample(kind)), "l.wmdl", output);

            Assert.Contains(expected, output.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void AShapeThatIsNotValidCannotBeMade()
    {
        Assert.Throws<ArgumentException>(() => ModelCollision.FromHulls(CollisionKind.Decomposed, []));
        Assert.Throws<ArgumentException>(() => ModelCollision.FromHulls(CollisionKind.Decomposed, [[Vector3.Zero, Vector3.UnitX]]));
        Assert.Throws<ArgumentException>(() => ModelCollision.FromHulls(CollisionKind.ConvexHull, [Sample(CollisionKind.ConvexHull).Hulls[0], Sample(CollisionKind.ConvexHull).Hulls[0]]));
        Assert.Throws<ArgumentException>(() => ModelCollision.FromHulls(CollisionKind.Box, [Sample(CollisionKind.ConvexHull).Hulls[0]]));
        Assert.Throws<ArgumentException>(() => ModelCollision.FromMesh([Vector3.Zero], [0, 0, 1]));
        Assert.Throws<ArgumentException>(() => ModelCollision.FromMesh([Vector3.Zero, Vector3.One, Vector3.UnitX], [0, 1]));
        Assert.Throws<ArgumentException>(() => ModelCollision.FromBox(Vector3.Zero, new Vector3(-1, 1, 1)));
        Assert.Throws<ArgumentException>(() => ModelCollision.FromBox(new Vector3(float.NaN, 0, 0), Vector3.One));
    }

    // ---- At import ------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void ASidecarsCollisionIsBakedWhenTheModelIsImportedAndImportedAgainWhenItChanges()
    {
        RequireVhacd();
        using var project = new Project();
        project.Write("models/l.glb", LGlb());
        project.Write("models/l.glb.wimp", "<Import><Collision kind=\"decomposed\" maxHulls=\"8\" resolution=\"50000\"/></Import>");

        Assert.Equal(["models/l.glb"], project.Import().Imported);
        var loader = new ContentLoader(project.Files);
        ModelCollision decomposed = loader.LoadModelCollision("res://models/l.glb");
        Assert.Equal(CollisionKind.Decomposed, decomposed.Kind);
        Assert.InRange(decomposed.Hulls.Count, 2, 8);
        Assert.Empty(project.Import().Imported); // nothing changed

        string sidecar = File.ReadAllText(project.Full("models/l.glb.wimp"));
        project.Write("models/l.glb.wimp", sidecar.Replace("decomposed", "box", StringComparison.Ordinal));
        Assert.Equal(["models/l.glb"], project.Import().Imported); // the setting is part of the import key
        Assert.Equal(CollisionKind.Box, new ContentLoader(project.Files).LoadModelCollision("res://models/l.glb").Kind);
        Assert.Equal(new Vector3(1, 1, 0.5f), new ContentLoader(project.Files).LoadModelCollision("res://models/l.glb").BoxHalfExtents);
    }

    [Fact]
    public void AModelImportedWithoutASettingHasNoShapeAndOneNotImportedIsAnError()
    {
        using var project = new Project();
        project.Write("models/l.glb", LGlb());
        project.Import();

        Assert.Same(ModelCollision.None, new ContentLoader(project.Files).LoadModelCollision("res://models/l.glb"));
        Assert.Throws<ContentException>(() => new ContentLoader(project.Files).LoadModelCollision("res://models/missing.glb"));
    }

    [Fact]
    public void AMeshShapeIsImportedWithoutTheNativeLibrary()
    {
        using var project = new Project();
        project.Write("models/l.glb", LGlb());
        project.Write("models/l.glb.wimp", "<Import><Collision kind=\"mesh\"/></Import>");

        Assert.True(project.Import().Success);

        ModelCollision mesh = new ContentLoader(project.Files).LoadModelCollision("res://models/l.glb");
        Assert.Equal(20, mesh.MeshIndices.Length / 3);
    }

    [Fact]
    public void AShapeThatCannotBeMadeFailsThatModelsImportWithTheReason()
    {
        using var project = new Project();
        project.Write("models/flat.glb", new GltfBuilder().AddMesh(GltfBuilder.Triangle, indices: [0, 1, 2]).ToBytes());
        project.Write("models/flat.glb.wimp", "<Import><Collision kind=\"convex_hull\"/></Import>");

        ImportReport report = project.Import();

        Assert.False(report.Success);
        Assert.Contains("no volume", report.Failed.Single().Message, StringComparison.Ordinal);
    }
}
