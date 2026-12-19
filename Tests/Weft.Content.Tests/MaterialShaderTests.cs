using System;
using System.Collections.Generic;
using System.Linq;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Graphs;
using Weft.Content.Materials;
using Weft.Core.Assets;
using Xunit;

namespace Weft.Content.Tests;

/// <summary>The resolver of a material's custom shader (<see cref="MaterialShader.Resolve"/>) and the texture bindings the graph compiler hands it.</summary>
public sealed class MaterialShaderTests : IDisposable
{
    private readonly TempFolder _folder = new();
    private readonly VirtualFileSystem _files = new();
    private readonly AssetDatabase _assets;

    public MaterialShaderTests()
    {
        _files.Mount("res://", new DirectorySource(_folder.Root, writable: true));
        _assets = new AssetDatabase(_files);
    }

    public void Dispose() => _folder.Dispose();

    private static GraphNode WithTexture(GraphNode node, string texture, string? slot)
    {
        List<GraphProperty> properties = [.. node.Properties.Where(p => p.Name != "texture" && p.Name != "slot"), GraphProperty.Asset("texture", AssetRef.FromPath(texture))];
        if (slot is not null)
        {
            properties.Add(GraphProperty.Text("slot", slot));
        }

        return node with { Properties = properties };
    }

    /// <summary>A graph whose base color is the first sample node, plus one more node on another slot, and one that is not connected to the output.</summary>
    private static GraphDocument TexturedGraph(string roughSlot = "metallicRoughness") => new()
    {
        Format = AssetFormats.VisualShader,
        Nodes =
        [
            MaterialGraphRegistry.CreateNode("uv", "input.uv"),
            WithTexture(MaterialGraphRegistry.CreateNode("albedo", "texture.sample"), "res://tex/albedo.png", "baseColor"),
            WithTexture(MaterialGraphRegistry.CreateNode("rough", "texture.sample"), "res://tex/rough.png", roughSlot),
            WithTexture(MaterialGraphRegistry.CreateNode("second", "texture.sample"), "res://tex/second.png", "baseColor"),
            WithTexture(MaterialGraphRegistry.CreateNode("unused", "texture.sample"), "res://tex/unused.png", "emissive"),
            MaterialGraphRegistry.CreateNode("out", "output.surface"),
        ],
        Links =
        [
            new GraphLink("uv", "uv", "albedo", "uv"),
            new GraphLink("uv", "uv", "rough", "uv"),
            new GraphLink("uv", "uv", "second", "uv"),
            new GraphLink("albedo", "rgb", "out", "baseColor"),
            new GraphLink("rough", "g", "out", "roughness"),
            new GraphLink("second", "r", "out", "metallic"),
        ],
    };

    private ResolvedMaterial Material(string shader, string extra = "")
    {
        _folder.Write("m.wmat", $"<Material version=\"1\" shader=\"{shader}\">{extra}</Material>");
        return MaterialAsset.Load(_files, "res://m.wmat").Resolve(_assets, "res://m.wmat");
    }

    [Fact]
    public void CompilerReturnsTheTexturesOfTheNodesThatLeadToTheOutput()
    {
        MaterialGraphCompileResult result = MaterialGraphCompiler.Compile(TexturedGraph());

        Assert.True(result.Success);
        Assert.Equal(
            [("albedo", "baseColor", "res://tex/albedo.png"), ("rough", "metallicRoughness", "res://tex/rough.png"), ("second", "baseColor", "res://tex/second.png")],
            result.Textures.Select(t => (t.NodeId, t.Slot, t.Texture.Path)));
    }

    [Fact]
    public void CompilerBindsAnUnknownSlotToBaseColorAndLeavesTexturesOutOfAFailure()
    {
        MaterialGraphCompileResult result = MaterialGraphCompiler.Compile(TexturedGraph("nonsense"));

        Assert.Equal("baseColor", result.Textures.Single(t => t.NodeId == "rough").Slot);
        Assert.Contains("gTextures[material.textures0.x]", result.SlangSource);

        MaterialGraphCompileResult failed = MaterialGraphCompiler.Compile(new GraphDocument { Format = AssetFormats.VisualShader });
        Assert.False(failed.Success);
        Assert.Empty(failed.Textures);
    }

    [Fact]
    public void ASlangShaderIsReadAsItIsAndIsItsOwnDependency()
    {
        _folder.Write("s/shine.slang", "// shader");

        MaterialShader? shader = MaterialShader.Resolve(_files, _assets, Material("res://s/shine.slang"));

        Assert.NotNull(shader);
        Assert.Equal("res://s/shine.slang", shader.Path);
        Assert.Equal("// shader", shader.Source);
        Assert.Empty(shader.Textures);
        Assert.Equal(["res://s/shine.slang"], shader.Files);
        Assert.Empty(shader.Problems);
    }

    [Theory]
    [InlineData("MaterialGraphOutput evaluateMaterialGraph(Material material) { }", true)]
    [InlineData("static MaterialGraphOutput evaluateMaterialGraph (Material m,\n float3 p)\n{ }", true)]
    [InlineData("// MaterialGraphOutput evaluateMaterialGraph(Material material) { }", false)]
    [InlineData("/* MaterialGraphOutput evaluateMaterialGraph(Material material) { } */", false)]
    [InlineData("float3 a = evaluateMaterialGraph(material).baseColor; // a call is not a definition", false)]
    [InlineData("MaterialGraphOutput evaluateMaterialGraph(Material material);", false)]
    [InlineData("string s = \"MaterialGraphOutput evaluateMaterialGraph(Material material) {\";", false)]
    [InlineData("[shader(\"fragment\")] float4 fs() { return 0; }\nMaterialGraphOutput evaluateMaterialGraph(Material material) { }", false)]
    [InlineData("// no evaluateMaterialGraph( in here\n", false)]
    public void OnlyCodeThatDefinesTheFunctionAndHasNoEntryPointIsAMaterialShader(string slang, bool expected)
    {
        Assert.Equal(expected, MaterialShaderSyntax.IsMaterialShader(slang));
    }

    [Theory]
    [InlineData("[shader(\"vertex\")] float4 vs() { return 0; }", true, true)]
    [InlineData("// [shader(\"vertex\")]\nfloat helper() { return 1; }", false, false)]
    [InlineData("float helper() { return 1; }", false, false)]
    public void AnEntryPointInCodeMakesAnOrdinaryShaderAndOneInACommentDoesNot(string slang, bool entryPoint, bool importable)
    {
        Assert.Equal(entryPoint, MaterialShaderSyntax.HasEntryPoint(slang));
        Assert.Equal(importable, MaterialShaderSyntax.IsImportable(slang));
    }

    [Fact]
    public void ASlangFileWithEntryPointsIsNotAMaterialShaderAndSaysSo()
    {
        _folder.Write("s/pass.slang", "[shader(\"fragment\")] float4 fs() { return 0; }\nMaterialGraphOutput evaluateMaterialGraph(Material material) { }");

        MaterialShader? shader = MaterialShader.Resolve(_files, _assets, Material("res://s/pass.slang"));

        Assert.NotNull(shader);
        Assert.Null(shader.Source);
        Assert.Contains("not a material shader", Assert.Single(shader.Problems), StringComparison.Ordinal);
    }

    [Fact]
    public void AGraphIsCompiledAndItsTexturesAreResolvedFirstNodeOfASlotWinning()
    {
        _folder.Write("g.vshd", TexturedGraph().ToXml());
        foreach (string texture in new[] { "albedo", "rough", "second", "unused" })
        {
            _folder.Write($"tex/{texture}.png", "x");
        }

        MaterialShader? shader = MaterialShader.Resolve(_files, _assets, Material("res://g.vshd"));

        Assert.NotNull(shader);
        Assert.Contains("evaluateMaterialGraph(", shader.Source);
        Assert.Equal([("baseColor", "res://tex/albedo.png", true), ("metallicRoughness", "res://tex/rough.png", false)], shader.Textures.Select(t => (t.Slot, t.Path, t.Srgb)));
        Assert.Equal(["res://g.vshd", "res://tex/albedo.png", "res://tex/rough.png"], shader.Files);
        Assert.Empty(shader.Problems);
    }

    [Fact]
    public void ATextureTheMaterialNamesItselfWinsOverTheGraphs()
    {
        _folder.Write("g.vshd", TexturedGraph().ToXml());
        foreach (string texture in new[] { "albedo", "rough", "own" })
        {
            _folder.Write($"tex/{texture}.png", "x");
        }

        MaterialShader? shader = MaterialShader.Resolve(_files, _assets, Material("res://g.vshd", "<Texture name=\"baseColor\" ref=\"res://tex/own.png\"/>"));

        Assert.Equal(["metallicRoughness"], shader!.Textures.Select(t => t.Slot));
    }

    [Fact]
    public void ATextureThatCannotBeFoundIsAProblemAndNotAFailure()
    {
        _folder.Write("g.vshd", TexturedGraph().ToXml());
        _folder.Write("tex/albedo.png", "x");

        MaterialShader? shader = MaterialShader.Resolve(_files, _assets, Material("res://g.vshd"));

        Assert.NotNull(shader!.Source);
        Assert.Equal(["baseColor"], shader.Textures.Select(t => t.Slot));
        string problem = Assert.Single(shader.Problems);
        Assert.Contains("rough", problem, StringComparison.Ordinal);
    }

    [Fact]
    public void AShaderThatDoesNotWorkNeverThrowsAndSaysWhy()
    {
        _folder.Write("empty.vshd", new GraphDocument { Format = AssetFormats.VisualShader }.ToXml());
        _folder.Write("damaged.vshd", "this is not XML");

        MaterialShader? noOutput = MaterialShader.Resolve(_files, _assets, Material("res://empty.vshd"));
        MaterialShader? damaged = MaterialShader.Resolve(_files, _assets, Material("res://damaged.vshd"));
        MaterialShader? missing = MaterialShader.Resolve(_files, _assets, Material("res://nowhere.slang"));

        foreach (MaterialShader? broken in new[] { noOutput, damaged, missing })
        {
            Assert.NotNull(broken);
            Assert.Null(broken.Source);
            Assert.Empty(broken.Textures);
            Assert.Single(broken.Problems);
        }

        Assert.Contains("output.surface", noOutput!.Problems[0], StringComparison.Ordinal);
        Assert.Equal("res://empty.vshd", noOutput.Path);
        Assert.Equal(["res://empty.vshd"], noOutput.Files);
    }

    [Fact]
    public void AFileThatIsNeitherAGraphNorASlangFileIsAProblem()
    {
        _folder.Write("other.txt", "text");
        var resolved = new ResolvedMaterial(AssetRef.FromPath("res://other.txt"), AlphaMode.Opaque, 0.5f, false, [], [], ["res://m.wmat"]);

        MaterialShader? shader = MaterialShader.Resolve(_files, _assets, resolved);

        Assert.Null(shader!.Source);
        Assert.Single(shader.Problems);
    }

    [Fact]
    public void AMaterialWithoutAShaderHasNone()
    {
        _folder.Write("m.wmat", "<Material version=\"1\"/>");
        ResolvedMaterial resolved = MaterialAsset.Load(_files, "res://m.wmat").Resolve(_assets, "res://m.wmat");

        Assert.Null(MaterialShader.Resolve(_files, _assets, resolved));
    }

    [Fact]
    public void TheSrgbRuleIsTheSlotTablesAndAnUnknownSlotIsLinear()
    {
        foreach (MaterialTextureSlot slot in MaterialMapper.TextureSlots)
        {
            Assert.Equal(slot.Srgb, MaterialMapper.IsSrgb(slot.Name));
        }

        Assert.True(MaterialMapper.IsSrgb("baseColor"));
        Assert.True(MaterialMapper.IsSrgb("emissive"));
        Assert.False(MaterialMapper.IsSrgb("normal"));
        Assert.False(MaterialMapper.IsSrgb("nonsense"));
        Assert.All(MaterialGraphCompiler.SampledSlots, slot => Assert.Contains(MaterialMapper.TextureSlots, known => known.Name == slot));
    }
}
