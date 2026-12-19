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
        Assert.Contains("evaluateMaterialGraph(", a.SlangSource);
        Assert.Contains("output.baseColor = n_color_rgb;", a.SlangSource);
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
