using System;
using System.IO;
using Weft.Content.Graphs;
using Weft.Content.Materials;
using Weft.Graphics;
using Weft.Graphics.Shaders;
using Xunit;
using Weft.Content.Assets;

namespace Weft.Rendering.Tests;

public class MaterialGraphShaderTests
{
    private static string ShadersDirectory =>
        Path.Combine(AppContext.BaseDirectory, "Shaders");

    [Fact]
    public void GeneratedSlangCompilesToSpirvWithSlangCompiler()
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

        MaterialGraphCompileResult compiled = MaterialGraphCompiler.Compile(graph);
        Assert.True(compiled.Success);

        // Append a minimal fragment entry point that calls evaluateMaterialGraph so Slang compiles the full graph.
        string fullShader = compiled.SlangSource + """

            [shader("fragment")]
            float4 graphTestFs(float2 uv : TEXCOORD0) : SV_Target
            {
                Material mat;
                mat.textures0 = uint4(0, 0, 0, 0);
                mat.samplers0 = uint4(0, 0, 0, 0);
                mat.textures1 = uint4(0, 0, 0, 0);
                mat.samplers1 = uint4(0, 0, 0, 0);
                MaterialGraphOutput o = evaluateMaterialGraph(mat, float3(0, 0, 0), float3(0, 1, 0), float3(0, 0, 1), uv, uv);
                return float4(o.baseColor, o.alpha);
            }
            """;

        CompiledShader spirv = new ShaderCompiler(new ShaderCompilerOptions { SearchPaths = [ShadersDirectory] }).CompileSource("material_graph_test", fullShader);

        _ = spirv.Code("graphTestFs");
    }
}
