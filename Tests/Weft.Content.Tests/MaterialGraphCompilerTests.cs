using System.Linq;
using Weft.Content.Graphs;
using Weft.Content.Materials;
using Weft.Core.Assets;
using Xunit;
using Weft.Content.Assets;

namespace Weft.Content.Tests;

public class MaterialGraphCompilerTests
{
    [Fact]
    public void DefaultGraphCompilesToDeterministicSlang()
    {
        GraphDocument graph = MaterialGraphRegistry.CreateDefaultGraph(AssetUid.New());
        MaterialGraphCompileResult a = MaterialGraphCompiler.Compile(graph);
        MaterialGraphCompileResult b = MaterialGraphCompiler.Compile(graph);

        Assert.True(a.Success);
        Assert.Empty(a.Diagnostics);
        Assert.Equal(a.SlangSource, b.SlangSource);
        Assert.DoesNotContain('\r', a.SlangSource); // the same on Windows: an exported game compares a hash of it with one made where it was exported
        Assert.Contains("evaluateMaterialGraph(", a.SlangSource);
        Assert.Contains("output.baseColor = n_color_rgb;", a.SlangSource);
    }

    [Fact]
    public void IdsThatDifferOnlyInWhatAVariableCannotHoldAreDifferentVariables()
    {
        string[] ids = ["mix.1", "mix-1", "mix_1", "mix_1_2"];
        var graph = new GraphDocument
        {
            Format = AssetFormats.VisualShader,
            Nodes = [.. ids.Select(id => MaterialGraphRegistry.CreateNode(id, "const.color")), MaterialGraphRegistry.CreateNode("a", "math.add"), MaterialGraphRegistry.CreateNode("b", "math.add"), MaterialGraphRegistry.CreateNode("c", "math.add"), MaterialGraphRegistry.CreateNode("out", "output.surface")],
            Links =
            [
                new GraphLink(ids[0], "rgb", "a", "a"),
                new GraphLink(ids[1], "rgb", "a", "b"),
                new GraphLink(ids[2], "rgb", "b", "a"),
                new GraphLink(ids[3], "rgb", "b", "b"),
                new GraphLink("a", "result", "c", "a"),
                new GraphLink("b", "result", "c", "b"),
                new GraphLink("c", "result", "out", "baseColor"),
            ],
        };

        MaterialGraphCompileResult result = MaterialGraphCompiler.Compile(graph);

        Assert.True(result.Success);
        string[] declared = [.. result.SlangSource.Split('\n').Where(l => l.StartsWith("    float", System.StringComparison.Ordinal)).Select(l => l.Split(' ', System.StringSplitOptions.RemoveEmptyEntries)[1])];
        Assert.Equal(declared.Length, declared.Distinct().Count());
        Assert.Contains("(n_mix_1_rgb) + (n_mix_1_2_rgb)", result.SlangSource); // each sum still has the two it had
        Assert.Contains("(n_mix_1_3_rgb) + (n_mix_1_2_2_rgb)", result.SlangSource);
    }

    [Fact]
    public void CompilesConstantsInputsTexturesAndMathNodes()
    {
        var graph = new GraphDocument
        {
            Format = AssetFormats.VisualShader,
            Nodes =
            [
                MaterialGraphRegistry.CreateNode("uv", "input.uv"),
                MaterialGraphRegistry.CreateNode("tex", "texture.sample"),
                MaterialGraphRegistry.CreateNode("fresnel", "math.fresnel"),
                MaterialGraphRegistry.CreateNode("c1", "const.color"),
                MaterialGraphRegistry.CreateNode("lerp", "math.lerp"),
                MaterialGraphRegistry.CreateNode("out", "output.surface"),
            ],
            Links =
            [
                new GraphLink("uv", "uv", "tex", "uv"),
                new GraphLink("tex", "rgb", "lerp", "a"),
                new GraphLink("c1", "rgb", "lerp", "b"),
                new GraphLink("fresnel", "result", "lerp", "t"),
                new GraphLink("lerp", "result", "out", "baseColor"),
                new GraphLink("tex", "a", "out", "alpha"),
            ],
        };

        MaterialGraphCompileResult result = MaterialGraphCompiler.Compile(graph);
        Assert.True(result.Success);
        Assert.Contains("gTextures[material.textures0.x].Sample(gSamplers[material.samplers0.x], n_uv_uv)", result.SlangSource);
        Assert.Contains("lerp(n_tex_rgb, n_c1_rgb, n_fresnel_result)", result.SlangSource);
        Assert.Contains("output.alpha = n_tex_a;", result.SlangSource);
    }

    [Fact]
    public void AnUnconnectedInputTakesTheValueTheAuthorGaveItAndAConnectedOneDoesNot()
    {
        GraphNode lerp = MaterialGraphRegistry.CreateNode("lerp", "math.lerp");
        GraphNode withValues = lerp with
        {
            Properties = [GraphProperty.Text("default.a", "0.25 0.5 -1"), GraphProperty.Text("default.t", "0.75"), GraphProperty.Text("default.b", "oops")],
        };
        var graph = new GraphDocument
        {
            Format = AssetFormats.VisualShader,
            Nodes = [withValues, MaterialGraphRegistry.CreateNode("c", "const.color"), MaterialGraphRegistry.CreateNode("out", "output.surface")],
            Links = [new GraphLink("lerp", "result", "out", "baseColor"), new GraphLink("c", "rgb", "lerp", "b")],
        };

        string slang = MaterialGraphCompiler.Compile(graph).SlangSource;

        Assert.Contains("lerp(float3(0.25, 0.5, -1.0), n_c_rgb, 0.75)", slang);   // a and t are the author's, b is linked
        var plain = new GraphDocument { Format = AssetFormats.VisualShader, Nodes = [lerp, .. graph.Nodes.Skip(1)], Links = graph.Links };
        string unlinked = MaterialGraphCompiler.Compile(plain).SlangSource;
        Assert.Contains("lerp(float3(0.0, 0.0, 0.0), n_c_rgb, 0.5)", unlinked);   // without the properties, the pin's own default
    }

    [Fact]
    public void AnInputsDefaultNumbersAreThoseOfItsExpressionAndOnlyAPlainValueHasThem()
    {
        MaterialNodeDef lerp = MaterialGraphRegistry.Find("math.lerp")!;
        Assert.Equal([0f, 0f, 0f], lerp.Pins.Single(p => p.Name == "a").DefaultNumbers!);
        Assert.Equal([1f, 1f, 1f], lerp.Pins.Single(p => p.Name == "b").DefaultNumbers!);
        Assert.Equal([0.5f], lerp.Pins.Single(p => p.Name == "t").DefaultNumbers!);
        Assert.Null(MaterialGraphRegistry.Find("texture.sample")!.Pins.Single(p => p.Name == "uv").DefaultNumbers);          // "uv0": the shader's own
        Assert.Null(MaterialGraphRegistry.Find("output.surface")!.Pins.Single(p => p.Name == "normal").DefaultNumbers);      // "worldNormal"
        Assert.Null(lerp.Pins.Single(p => p.Direction == GraphPinDirection.Out).DefaultNumbers);                             // an output has none
        Assert.Equal(4, MaterialGraphRegistry.Find("math.split")!.Pins.Single(p => p.Name == "v").DefaultNumbers!.Length);
    }

    [Fact]
    public void RejectsWrongFormatMissingOutputAndCycles()
    {
        var wrongFormat = new GraphDocument { Format = AssetFormats.AnimationGraph };
        Assert.False(MaterialGraphCompiler.Compile(wrongFormat).Success);

        var noOutput = new GraphDocument { Format = AssetFormats.VisualShader, Nodes = [MaterialGraphRegistry.CreateNode("c", "const.float")] };
        Assert.False(MaterialGraphCompiler.Compile(noOutput).Success);

        var cycle = new GraphDocument
        {
            Format = AssetFormats.VisualShader,
            Nodes =
            [
                MaterialGraphRegistry.CreateNode("a", "math.add"),
                MaterialGraphRegistry.CreateNode("b", "math.mul"),
                MaterialGraphRegistry.CreateNode("out", "output.surface"),
            ],
            Links =
            [
                new GraphLink("a", "result", "b", "a"),
                new GraphLink("b", "result", "a", "a"),
                new GraphLink("b", "result", "out", "baseColor"),
            ],
        };
        Assert.False(MaterialGraphCompiler.Compile(cycle).Success);
    }
}
