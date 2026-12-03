using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Weft.Core.Graphics;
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

namespace Weft.Content.Tests;

/// <summary>
/// The glTF material extensions the loader reads (<c>KHR_materials_clearcoat</c>, <c>sheen</c>, <c>specular</c>, <c>ior</c>, <c>anisotropy</c>) and the ones it ignores: their values, defaults, ranges
/// and textures (in the colour space each extension says), the tangents they need, and the notes in the log. One class, because the log is shared by all tests (each file has its own name).
/// </summary>
public class GltfMaterialExtensionTests
{
    private sealed class Sink : ILogSink
    {
        public List<LogEntry> Entries { get; } = [];

        public void Write(in LogEntry entry)
        {
            lock (Entries)
            {
                Entries.Add(entry);
            }
        }

        public List<LogEntry> About(string file)
        {
            lock (Entries)
            {
                return [.. Entries.Where(e => e.Message.Contains($"'{file}'", StringComparison.Ordinal))];
            }
        }
    }

    public GltfMaterialExtensionTests()
    {
        NativeRequirements.Require(typeof(CgltfApi).Assembly, "cgltf");
        NativeRequirements.Require(typeof(Stbi).Assembly, "stb_image");
        NativeRequirements.Require(typeof(MeshoptApi).Assembly, "meshoptimizer");
        NativeRequirements.Require(typeof(KtxApi).Assembly, "ktx");
    }

    private static readonly string s_image = GltfBuilder.PngUri(4, 4, (x, y) => ((byte)(x * 60), (byte)(y * 60), 128, 255));

    private static GltfBuilder Builder(string materials, string used, string textures = "[]", string? required = null) => new()
    {
        ExtensionsUsed = used,
        ExtensionsRequired = required ?? "[]",
        Images = $"[{{\"uri\":\"{s_image}\"}}]",
        Textures = textures,
        Materials = materials,
    };

    /// <summary>Loads the document with one mesh for each of <paramref name="meshes"/> materials (mesh i uses material i).</summary>
    private static ModelData Load(GltfBuilder builder, string name, out List<LogEntry> log, int meshes = 1)
    {
        var sink = new Sink();
        Log.AddSink(sink);
        Log.MinimumLevel = LogLevel.Information;
        try
        {
            for (int i = 0; i < meshes; i++)
            {
                builder.AddMesh(GltfBuilder.Quad, indices: [0, 1, 2, 0, 2, 3], normals: [.. Enumerable.Repeat(Vector3.UnitZ, 4)], uvs: [new(0, 0), new(1, 0), new(1, 1), new(0, 1)], material: i, name: "mesh" + i);
            }

            builder.Nodes = "[" + string.Join(',', Enumerable.Range(0, meshes).Select(i => $"{{\"mesh\":{i}}}")) + "]";
            builder.Scenes = "[{\"nodes\":[" + string.Join(',', Enumerable.Range(0, meshes)) + "]}]";
            ModelData model = GltfLoader.Load(builder.ToBytes(), "", new ContentOptions { TextureCaps = TextureCaps.None }, name);
            log = sink.About(name);
            return model;
        }
        finally
        {
            Log.RemoveSink(sink);
        }
    }

    [Fact]
    public void EveryLayerOfTheExtensionsIsRead()
    {
        var builder = Builder("""
            [{"pbrMetallicRoughness":{"baseColorFactor":[0.5,0.5,0.5,1]},
              "extensions":{
                "KHR_materials_clearcoat":{"clearcoatFactor":0.8,"clearcoatTexture":{"index":0},"clearcoatRoughnessFactor":0.3,"clearcoatRoughnessTexture":{"index":0},"clearcoatNormalTexture":{"index":0,"scale":0.5}},
                "KHR_materials_sheen":{"sheenColorFactor":[0.9,0.5,0.1],"sheenColorTexture":{"index":0},"sheenRoughnessFactor":0.6,"sheenRoughnessTexture":{"index":0}},
                "KHR_materials_specular":{"specularFactor":0.4,"specularTexture":{"index":0},"specularColorFactor":[1.0,0.5,2.0],"specularColorTexture":{"index":0}},
                "KHR_materials_ior":{"ior":1.7},
                "KHR_materials_anisotropy":{"anisotropyStrength":0.6,"anisotropyRotation":1.25,"anisotropyTexture":{"index":0}}}}]
            """,
            """["KHR_materials_clearcoat","KHR_materials_sheen","KHR_materials_specular","KHR_materials_ior","KHR_materials_anisotropy"]""",
            """[{"source":0}]""");

        ModelData model = Load(builder, "all-layers", out List<LogEntry> log);

        MaterialData m = model.Materials[0];
        Assert.Equal(0.8f, m.ClearcoatFactor, 1e-6f);
        Assert.Equal(0.3f, m.ClearcoatRoughnessFactor, 1e-6f);
        Assert.Equal(0.5f, m.ClearcoatNormalScale, 1e-6f);
        Assert.Equal(new Vector3(0.9f, 0.5f, 0.1f), m.SheenColorFactor);
        Assert.Equal(0.6f, m.SheenRoughnessFactor, 1e-6f);
        Assert.Equal(0.4f, m.SpecularFactor, 1e-6f);
        Assert.Equal(new Vector3(1f, 0.5f, 2f), m.SpecularColorFactor);
        Assert.Equal(1.7f, m.Ior, 1e-6f);
        Assert.Equal(0.6f, m.AnisotropyStrength, 1e-6f);
        Assert.Equal(1.25f, m.AnisotropyRotation, 1e-6f);
        Assert.True(m.HasClearcoat && m.HasSheen && m.HasSpecularOverride && m.HasAnisotropy);

        // The same image is one texture for each way it is read: linear (the clearcoat, the roughnesses, the weights, the anisotropy) and sRGB (the sheen's and the specular's colours).
        TextureData Texture(TextureRef? reference) => model.Textures[reference!.Value.Texture];
        Assert.Equal(PixelFormat.R8G8B8A8Unorm, Texture(m.ClearcoatTexture).Format);
        Assert.Equal(PixelFormat.R8G8B8A8Unorm, Texture(m.ClearcoatRoughnessTexture).Format);
        Assert.Equal(PixelFormat.R8G8B8A8Unorm, Texture(m.ClearcoatNormalTexture).Format);
        Assert.Equal(PixelFormat.R8G8B8A8Srgb, Texture(m.SheenColorTexture).Format);
        Assert.Equal(PixelFormat.R8G8B8A8Unorm, Texture(m.SheenRoughnessTexture).Format);
        Assert.Equal(PixelFormat.R8G8B8A8Unorm, Texture(m.SpecularTexture).Format);
        Assert.Equal(PixelFormat.R8G8B8A8Srgb, Texture(m.SpecularColorTexture).Format);
        Assert.Equal(PixelFormat.R8G8B8A8Unorm, Texture(m.AnisotropyTexture).Format);
        Assert.Equal(2, model.Textures.Count);
        Assert.Equal(m.ClearcoatTexture!.Value.Texture, m.AnisotropyTexture!.Value.Texture);

        // Everything is used by the engine: no note about an extension that is ignored, nothing out of range.
        Assert.DoesNotContain(log, e => e.Level >= LogLevel.Information && e.Message.Contains("ignored", StringComparison.Ordinal));
        Assert.DoesNotContain(log, e => e.Level == LogLevel.Warning);
    }

    [Fact]
    public void ExtensionsThatSayNothingAreTheDefaultsAndAddNoLayer()
    {
        var builder = Builder("""
            [{"extensions":{"KHR_materials_clearcoat":{},"KHR_materials_sheen":{},"KHR_materials_specular":{},"KHR_materials_ior":{},"KHR_materials_anisotropy":{}}}]
            """,
            """["KHR_materials_clearcoat","KHR_materials_sheen","KHR_materials_specular","KHR_materials_ior","KHR_materials_anisotropy"]""");

        MaterialData m = Load(builder, "defaults", out _).Materials[0];

        Assert.False(m.HasClearcoat);
        Assert.False(m.HasSheen);
        Assert.False(m.HasAnisotropy);
        Assert.False(m.HasSpecularOverride);
        Assert.Equal((1f, Vector3.One, 1.5f), (m.SpecularFactor, m.SpecularColorFactor, m.Ior));
        Assert.False(m.NeedsTangents);
    }

    [Fact]
    public void ALayerThatIsOffKeepsNoTextures()
    {
        // A clearcoat of 0 and a sheen of black are no layer: their textures are not loaded (nor is the image).
        var builder = Builder("""
            [{"extensions":{"KHR_materials_clearcoat":{"clearcoatFactor":0,"clearcoatTexture":{"index":0}},"KHR_materials_sheen":{"sheenColorTexture":{"index":0}},"KHR_materials_anisotropy":{"anisotropyTexture":{"index":0}}}}]
            """,
            """["KHR_materials_clearcoat","KHR_materials_sheen","KHR_materials_anisotropy"]""",
            """[{"source":0}]""");

        ModelData model = Load(builder, "off", out _);

        Assert.Empty(model.Textures);
        Assert.Null(model.Materials[0].ClearcoatTexture);
        Assert.Null(model.Materials[0].AnisotropyTexture);
    }

    [Fact]
    public void ValuesOutOfTheirRangeAreKeptInItAndToldOnceForTheFile()
    {
        var builder = Builder("""
            [{"extensions":{
                "KHR_materials_clearcoat":{"clearcoatFactor":2.5,"clearcoatRoughnessFactor":-1},
                "KHR_materials_sheen":{"sheenColorFactor":[3,-1,0.5],"sheenRoughnessFactor":7},
                "KHR_materials_specular":{"specularFactor":5,"specularColorFactor":[-2,1,5000]},
                "KHR_materials_ior":{"ior":0.5},
                "KHR_materials_anisotropy":{"anisotropyStrength":4,"anisotropyRotation":13}}},
              {"extensions":{"KHR_materials_clearcoat":{"clearcoatFactor":9},"KHR_materials_ior":{"ior":0.25}}}]
            """,
            """["KHR_materials_clearcoat","KHR_materials_sheen","KHR_materials_specular","KHR_materials_ior","KHR_materials_anisotropy"]""");
        ModelData model = Load(builder, "ranges", out List<LogEntry> log, meshes: 2);

        MaterialData m = model.Materials[0];
        Assert.Equal((1f, 0f), (m.ClearcoatFactor, m.ClearcoatRoughnessFactor));
        Assert.Equal((new Vector3(1f, 0f, 0.5f), 1f), (m.SheenColorFactor, m.SheenRoughnessFactor));
        Assert.Equal((1f, new Vector3(0f, 1f, 1000f)), (m.SpecularFactor, m.SpecularColorFactor));
        Assert.Equal(1f, m.Ior);
        Assert.Equal(1f, m.AnisotropyStrength);
        Assert.InRange(m.AnisotropyRotation, -2 * MathF.PI, 2 * MathF.PI);
        Assert.Equal(13f % (2f * MathF.PI), m.AnisotropyRotation, 1e-5f);
        Assert.Equal((1f, 1f), (model.Materials[1].ClearcoatFactor, model.Materials[1].Ior));

        // Each kind of value is told once for the file, though the second material has two of them again.
        List<LogEntry> warnings = [.. log.Where(e => e.Level == LogLevel.Warning)];
        Assert.Equal(1, warnings.Count(w => w.Message.Contains("clearcoat factor", StringComparison.Ordinal)));
        Assert.Equal(1, warnings.Count(w => w.Message.Contains("index of refraction", StringComparison.Ordinal)));
        Assert.Contains(warnings, w => w.Message.Contains("sheen color", StringComparison.Ordinal));
        Assert.Contains(warnings, w => w.Message.Contains("anisotropy strength", StringComparison.Ordinal));
    }

    [Fact]
    public void ExtensionsTheEngineDoesNotReadAreIgnoredWithOneNoteForTheFile()
    {
        var builder = Builder("""
            [{"extensions":{"KHR_materials_transmission":{"transmissionFactor":1},"KHR_materials_volume":{"thicknessFactor":1}}},
              {"extensions":{"KHR_materials_transmission":{"transmissionFactor":0.5},"KHR_materials_clearcoat":{"clearcoatFactor":0.5}}}]
            """,
            """["KHR_materials_transmission","KHR_materials_volume","KHR_materials_clearcoat","VENDOR_unknown"]""");
        ModelData model = Load(builder, "ignored", out List<LogEntry> log, meshes: 2);

        // Loaded, with the layer that is read.
        Assert.Equal(0.5f, model.Materials[1].ClearcoatFactor);
        List<LogEntry> notes = [.. log.Where(e => e.Message.Contains("does not read", StringComparison.Ordinal))];
        LogEntry note = Assert.Single(notes);
        Assert.Equal(LogLevel.Information, note.Level);
        Assert.Contains("KHR_materials_transmission, KHR_materials_volume, VENDOR_unknown", note.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("KHR_materials_clearcoat", note.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ARequiredExtensionTheEngineDoesNotReadIsRefusedAndOneItDoesReadIsNot()
    {
        // glTF: a viewer that cannot read a required extension must not show the file.
        var unknown = Builder("""[{"pbrMetallicRoughness":{"baseColorFactor":[1,0,0,1]}}]""", """["VENDOR_needed","KHR_materials_ior"]""", required: """["VENDOR_needed","KHR_materials_ior"]""");
        ContentException e = Assert.Throws<ContentException>(() => Load(unknown, "required", out _));
        Assert.Contains("'required' requires VENDOR_needed", e.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("KHR_materials_ior", e.Message, StringComparison.Ordinal);

        // The ones that are not required stay a note, and a required one the engine reads loads.
        var optional = Builder("""[{"extensions":{"KHR_materials_ior":{"ior":1.7}}}]""", """["VENDOR_optional","KHR_materials_ior"]""", required: """["KHR_materials_ior"]""");
        ModelData model = Load(optional, "required-known", out List<LogEntry> log);
        Assert.Equal(1.7f, model.Materials[0].Ior, 1e-6f);
        Assert.DoesNotContain(log, entry => entry.Level >= LogLevel.Warning);
        Assert.Single(log, entry => entry.Level == LogLevel.Information && entry.Message.Contains("VENDOR_optional", StringComparison.Ordinal));

        // Two unknown required ones are both named.
        var two = Builder("""[{}]""", """["VENDOR_a","VENDOR_b"]""", required: """["VENDOR_a","VENDOR_b"]""");
        Assert.Contains("VENDOR_a, VENDOR_b", Assert.Throws<ContentException>(() => Load(two, "required-two", out _)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnIorOfZeroIsTheSpecialValueAndOneBetweenZeroAndOneIsKeptAtOne()
    {
        var builder = Builder("""
            [{"extensions":{"KHR_materials_ior":{"ior":0}}},
             {"extensions":{"KHR_materials_ior":{"ior":0.5}}},
             {"extensions":{"KHR_materials_ior":{"ior":-1}}}]
            """, """["KHR_materials_ior"]""");

        ModelData model = Load(builder, "ior-zero", out List<LogEntry> log, meshes: 3);

        Assert.Equal(0f, model.Materials[0].Ior);
        Assert.True(model.Materials[0].HasSpecularOverride);
        Assert.Equal(1f, model.Materials[1].Ior);
        Assert.Equal(1f, model.Materials[2].Ior);
        Assert.Single(log, e => e.Level == LogLevel.Warning && e.Message.Contains("index of refraction", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("""{"KHR_materials_anisotropy":{"anisotropyStrength":0.5}}""", """["KHR_materials_anisotropy"]""", true)]
    [InlineData("""{"KHR_materials_clearcoat":{"clearcoatFactor":1,"clearcoatNormalTexture":{"index":0}}}""", """["KHR_materials_clearcoat"]""", true)]
    [InlineData("""{"KHR_materials_clearcoat":{"clearcoatFactor":0,"clearcoatNormalTexture":{"index":0}}}""", """["KHR_materials_clearcoat"]""", false)]
    [InlineData("""{"KHR_materials_sheen":{"sheenColorFactor":[1,1,1]}}""", """["KHR_materials_sheen"]""", false)]
    public void MeshesGetTangentsOnlyWhenTheMaterialNeedsThem(string extensions, string used, bool tangents)
    {
        var builder = Builder($$"""[{"extensions":{{extensions}}}]""", used, """[{"source":0}]""");

        ModelData model = Load(builder, "tangents-" + (tangents ? "yes" : "no") + extensions.Length, out _);

        Vertex[] vertices = model.Meshes[0].Vertices;
        Assert.Equal(tangents, vertices.All(v => v.Tangent.W != 0f));
        if (tangents)
        {
            Assert.All(vertices, v => Assert.InRange(new Vector3(v.Tangent.X, v.Tangent.Y, v.Tangent.Z).Length(), 0.99f, 1.01f));
        }
    }
}
