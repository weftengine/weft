using System;
using System.Linq;
using System.Numerics;
using Weft.Native.Cgltf;
using Weft.Native.Ktx;
using Weft.Native.Meshopt;
using Weft.Native.Stb;
using Weft.Native.Tests;
using Xunit;
using CgltfApi = Weft.Native.Cgltf.Cgltf;
using KtxApi = Weft.Native.Ktx.Ktx;
using MeshoptApi = Weft.Native.Meshopt.Meshopt;

namespace Weft.Content.Tests;

/// <summary>What the loader does with the tangents (MikkTSpace, where the file has none and the material needs them) and with the second set of texture coordinates (<c>TEXCOORD_1</c>).</summary>
public class GltfImportFixTests
{
    public GltfImportFixTests()
    {
        NativeRequirements.Require(typeof(CgltfApi).Assembly, "cgltf");
        NativeRequirements.Require(typeof(Stbi).Assembly, "stb_image");
        NativeRequirements.Require(typeof(MeshoptApi).Assembly, "meshoptimizer");
        NativeRequirements.Require(typeof(KtxApi).Assembly, "ktx");
    }

    private static readonly Vector3[] s_normals = [Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ];

    private static GltfBuilder NormalMapped(string material = "{\"normalTexture\":{\"index\":0}}") => new()
    {
        Images = $"[{{\"uri\":\"{GltfBuilder.PngUri(2, 2, (_, _) => (128, 128, 255, 255))}\"}}]",
        Textures = "[{\"source\":0}]",
        Materials = $"[{material}]",
    };

    private static ModelData Load(GltfBuilder builder, ContentOptions? options = null) => GltfLoader.Load(builder.ToBytes(), "", options, "test");

    [Fact]
    public void ANormalMappedModelGetsMikkTSpaceTangentsAndAMirroredPieceSplitsItsVertices()
    {
        // Two triangles sharing a diagonal, the second one's mapping mirrored (the same coordinates at the shared corners): two tangent spaces on the diagonal.
        Vector3[] positions = [new(0, 0, 0), new(1, 0, 0), new(1, 1, 0), new(0, 1, 0)];
        GltfBuilder builder = NormalMapped();
        builder.AddMesh(positions, indices: [0, 1, 2, 0, 2, 3], normals: s_normals, uvs: [new(0, 1), new(1, 1), new(1, 0), new(1, 1)], material: 0);

        MeshData mesh = Load(builder).Meshes[0];

        // The shared corners (positions 0 and 2) are two vertices each: 4 + 2.
        Assert.Equal(6, mesh.Vertices.Length);
        Assert.Contains(mesh.Vertices, v => v.Tangent.W == 1f);
        Assert.Contains(mesh.Vertices, v => v.Tangent.W == -1f);
        Assert.All(mesh.Vertices, v =>
        {
            Assert.InRange(new Vector3(v.Tangent.X, v.Tangent.Y, v.Tangent.Z).Length(), 0.9999f, 1.0001f);
            Assert.InRange(MathF.Abs(Vector3.Dot(new Vector3(v.Tangent.X, v.Tangent.Y, v.Tangent.Z), v.Normal)), 0f, 1e-4f);
        });

        // Without the optimization the vertices are the same six.
        ModelData unoptimized = Load(NormalMapped().AddMeshReturning(positions, [0, 1, 2, 0, 2, 3], s_normals, [new(0, 1), new(1, 1), new(1, 0), new(1, 1)]), new ContentOptions { OptimizeMeshes = false });
        Assert.Equal(6, unoptimized.Meshes[0].Vertices.Length);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void ASkinnedMeshWithBlendShapesGetsTangentsAndEveryVertexKeepsItsJoints(bool normals, bool optimize)
    {
        // The same two triangles, each corner with a joint, weights and an offset of its own; and a fifth vertex that is the first one again, but for its joint.
        Vector3[] positions = [new(0, 0, 0), new(1, 0, 0), new(1, 1, 0), new(0, 1, 0), new(0, 0, 0)];
        GltfBuilder builder = NormalMapped();
        builder.Nodes = "[{\"mesh\":0,\"skin\":0},{\"name\":\"a\"}]";
        builder.Scenes = "[{\"nodes\":[0,1]}]";
        builder.Extensions = ",\"skins\":[{\"joints\":[" + string.Join(',', Enumerable.Repeat(1, 1)) + "]}]";
        builder.AddMesh(positions, indices: [0, 1, 2, 4, 2, 3], normals: normals ? [.. s_normals, Vector3.UnitZ] : null, uvs: [new(0, 1), new(1, 1), new(1, 0), new(1, 1), new(0, 1)], material: 0,
            joints: [.. Enumerable.Range(0, 5).SelectMany(_ => new ushort[] { 0, 0, 0, 0 })], weights: [.. Enumerable.Range(0, 5).Select(i => new Vector4(1f - (i * 0.1f), i * 0.1f, 0f, 0f))],
            morph: [.. Enumerable.Range(0, 5).Select(i => new Vector3(i, 0f, 0f))]);

        MeshData mesh = Load(builder, new ContentOptions { OptimizeMeshes = optimize }).Meshes[0];
        Assert.Equal(6, mesh.Vertices.Length);                // the corner both triangles share is split by the mirrored mapping; the first and the fifth vertex stay two
        Assert.Equal(6, mesh.SkinVertices!.Length);
        Assert.Equal(6, mesh.MorphTargets![0].PositionDeltas.Length);
        for (int i = 0; i < 6; i++)
        {
            Vertex v = mesh.Vertices[i];
            Assert.InRange(new Vector3(v.Tangent.X, v.Tangent.Y, v.Tangent.Z).Length(), 0.9999f, 1.0001f);
            Assert.Equal(1f, MathF.Abs(v.Tangent.W));
            int origin = (int)mesh.MorphTargets[0].PositionDeltas[i].X;
            Assert.Equal(positions[origin], v.Position);
            Assert.Equal(origin * 0.1f, mesh.SkinVertices[i].Weights.Y, 1e-5f);
        }

        Assert.Equal([0, 1, 2, 2, 3, 4], mesh.MorphTargets[0].PositionDeltas.Select(d => (int)d.X).Order());
    }

    [Fact]
    public void ATangentAttributeInTheFileIsKeptAndAMaterialWithoutNeedForTangentsGetsNone()
    {
        Vector4[] tangents = [.. Enumerable.Repeat(new Vector4(0, 1, 0, -1), 4)];
        ModelData fromFile = Load(NormalMapped().AddMeshReturning(GltfBuilder.Quad, [0, 1, 2, 0, 2, 3], s_normals, [new(0, 1), new(1, 1), new(1, 0), new(0, 0)], tangents));
        Assert.All(fromFile.Meshes[0].Vertices, v => Assert.Equal(new Vector4(0, 1, 0, -1), v.Tangent));

        GltfBuilder plain = new() { Materials = "[{}]" };
        ModelData none = Load(plain.AddMesh(GltfBuilder.Quad, indices: [0, 1, 2, 0, 2, 3], normals: s_normals, uvs: [new(0, 1), new(1, 1), new(1, 0), new(0, 0)], material: 0));
        Assert.All(none.Meshes[0].Vertices, v => Assert.Equal(Vector4.Zero, v.Tangent));
    }

    [Fact]
    public void TheTangentsAreTheSameEveryTimeAndWithOrWithoutOptimization()
    {
        Vector2[] uvs = [new(0, 1), new(1, 1), new(1, 0), new(0, 0)];
        ModelData a = Load(NormalMapped().AddMeshReturning(GltfBuilder.Quad, [0, 1, 2, 0, 2, 3], s_normals, uvs));
        ModelData b = Load(NormalMapped().AddMeshReturning(GltfBuilder.Quad, [0, 1, 2, 0, 2, 3], s_normals, uvs));
        ModelData unoptimized = Load(NormalMapped().AddMeshReturning(GltfBuilder.Quad, [0, 1, 2, 0, 2, 3], s_normals, uvs), new ContentOptions { OptimizeMeshes = false });

        Assert.Equal(a.Meshes[0].Vertices, b.Meshes[0].Vertices);
        Assert.Equal(a.Meshes[0].Indices, b.Meshes[0].Indices);
        Assert.All(unoptimized.Meshes[0].Vertices, v => Assert.Equal(1f, v.Tangent.W));
    }

    [Fact]
    public void AMeshWhoseUvsHaveNoAreaStillLoadsWithFiniteTangents()
    {
        ModelData model = Load(NormalMapped().AddMeshReturning(GltfBuilder.Quad, [0, 1, 2, 0, 2, 3], s_normals, [new(0.5f, 0.5f), new(0.5f, 0.5f), new(0.5f, 0.5f), new(0.5f, 0.5f)]));

        Assert.All(model.Meshes[0].Vertices, v =>
        {
            Assert.True(float.IsFinite(v.Tangent.X + v.Tangent.Y + v.Tangent.Z + v.Tangent.W));
            Assert.InRange(new Vector3(v.Tangent.X, v.Tangent.Y, v.Tangent.Z).Length(), 0.9999f, 1.0001f);
        });
    }

    [Fact]
    public void TheLoadedTangentsAndBitangentsPointTheWayTheMappingSaysWhateverTheMapping()
    {
        // The quad is (0,0) (1,0) (1,1) (0,1) with the normal +Z. glTF's shaders make the bitangent cross(normal, tangent.xyz) * w, which must be the way the green channel of the map points: the direction in which v decreases.
        (Vector2[] Uvs, Vector3 Tangent, Vector3 Bitangent, string Name)[] mappings =
        [
            ([new(0, 1), new(1, 1), new(1, 0), new(0, 0)], Vector3.UnitX, Vector3.UnitY, "the usual mapping"),
            ([new(0, 0), new(1, 0), new(1, 1), new(0, 1)], Vector3.UnitX, -Vector3.UnitY, "v flipped"),
            ([new(1, 1), new(0, 1), new(0, 0), new(1, 0)], -Vector3.UnitX, Vector3.UnitY, "u mirrored"),
            ([new(0, 0), new(0, 1), new(1, 1), new(1, 0)], Vector3.UnitY, -Vector3.UnitX, "u along +Y, v along +X"),
        ];
        foreach ((Vector2[] uvs, Vector3 tangent, Vector3 bitangent, string name) in mappings)
        {
            foreach (bool optimize in new[] { true, false })
            {
                ModelData model = Load(NormalMapped().AddMeshReturning(GltfBuilder.Quad, [0, 1, 2, 0, 2, 3], s_normals, uvs), new ContentOptions { OptimizeMeshes = optimize });

                Assert.All(model.Meshes[0].Vertices, v =>
                {
                    var t = new Vector3(v.Tangent.X, v.Tangent.Y, v.Tangent.Z);
                    Vector3 b = Vector3.Cross(v.Normal, t) * v.Tangent.W;
                    Assert.True(Vector3.Distance(tangent, t) < 1e-4f, $"{name}: tangent {t}, expected {tangent}");
                    Assert.True(Vector3.Distance(bitangent, b) < 1e-4f, $"{name}: bitangent {b}, expected {bitangent}");
                });
            }
        }
    }

    [Fact]
    public void TheSecondSetOfTextureCoordinatesIsReadAndIsTheFirstWhenTheFileHasNone()
    {
        Vector2[] uvs = [new(0, 0), new(1, 0), new(1, 1), new(0, 1)];
        Vector2[] uvs1 = [new(0.25f, 0.5f), new(0.75f, 0.5f), new(0.75f, 1f), new(0.25f, 1f)];
        var builder = new GltfBuilder();
        builder.AddMesh(GltfBuilder.Quad, indices: [0, 1, 2, 0, 2, 3], normals: s_normals, uvs: uvs, uvs1: uvs1, name: "with");
        builder.AddMesh(GltfBuilder.Quad, indices: [0, 1, 2, 0, 2, 3], normals: s_normals, uvs: uvs, name: "without");
        builder.Nodes = "[{\"mesh\":0},{\"mesh\":1,\"translation\":[2,0,0]}]";
        builder.Scenes = "[{\"nodes\":[0,1]}]";

        ModelData model = Load(builder);

        Assert.Equal(uvs1.OrderBy(u => u.X).ThenBy(u => u.Y), model.Meshes[0].Vertices.Select(v => v.Uv1).OrderBy(u => u.X).ThenBy(u => u.Y));
        Assert.All(model.Meshes[1].Vertices, v => Assert.Equal(v.Uv0, v.Uv1));
    }

    [Fact]
    public void ATextureReadsTheSetItsTexCoordNamesAndOnlyTheTwoSetsAreRead()
    {
        // The occlusion map reads TEXCOORD_1, the emissive map (through a texture transform) says 1 too, the base color one says 3.
        var builder = new GltfBuilder
        {
            ExtensionsUsed = "[\"KHR_texture_transform\"]",
            Images = $"[{{\"uri\":\"{GltfBuilder.PngUri(2, 2, (_, _) => (128, 128, 255, 255))}\"}}]",
            Textures = "[{\"source\":0}]",
            Materials = """
                [{"pbrMetallicRoughness":{"baseColorTexture":{"index":0,"texCoord":3}},
                  "occlusionTexture":{"index":0,"texCoord":1},
                  "emissiveTexture":{"index":0,"extensions":{"KHR_texture_transform":{"texCoord":1,"offset":[0.5,0]}}}}]
                """,
        };

        ModelData model = Load(builder.AddMesh(GltfBuilder.Quad, indices: [0, 1, 2, 0, 2, 3], normals: s_normals, uvs: [new(0, 0), new(1, 0), new(1, 1), new(0, 1)], material: 0));

        MaterialData m = model.Materials[0];
        Assert.Equal(1, m.OcclusionTexture!.Value.TexCoord);
        Assert.Equal(1, m.EmissiveTexture!.Value.TexCoord);
        Assert.Equal(new Vector2(0.5f, 0), m.EmissiveTexture!.Value.Offset);
        Assert.Equal(0, m.BaseColorTexture!.Value.TexCoord);        // there is no third set: the first is read
    }

    [Fact]
    public void TheSecondSetSurvivesTheModelFile()
    {
        var builder = new GltfBuilder();
        builder.AddMesh(GltfBuilder.Quad, indices: [0, 1, 2, 0, 2, 3], normals: s_normals, uvs: [new(0, 0), new(1, 0), new(1, 1), new(0, 1)], uvs1: [new(0.1f, 0.2f), new(0.3f, 0.4f), new(0.5f, 0.6f), new(0.7f, 0.8f)]);
        ModelData model = Load(builder);

        ModelData back = Models.WmdlFile.Read(Models.WmdlFile.Write(model), "uv1.wmdl").ToModelData([]);

        Assert.Equal(model.Meshes[0].Vertices, back.Meshes[0].Vertices);
        Assert.Contains(back.Meshes[0].Vertices, v => v.Uv1 == new Vector2(0.7f, 0.8f));
    }
}

internal static class GltfBuilderExtensions
{
    /// <summary>Adds a mesh with material 0 and gives the builder back, for tests that build and load in one expression.</summary>
    public static GltfBuilder AddMeshReturning(this GltfBuilder builder, Vector3[] positions, uint[] indices, Vector3[] normals, Vector2[] uvs, Vector4[]? tangents = null) =>
        builder.AddMesh(positions, indices: indices, normals: normals, uvs: uvs, tangents: tangents, material: 0);
}
