using System;
using System.IO;
using System.Linq;
using Weft.Graphics.Shaders;
using Weft.Native.Tests;
using Xunit;

namespace Weft.Rendering.Tests;

/// <summary>Every shipped shader compiles. Needs the Slang library but no GPU.</summary>
public class ShaderCompilationTests
{
    private static readonly string s_shaders = Path.Combine(AppContext.BaseDirectory, "Shaders");

    public ShaderCompilationTests()
    {
        NativeRequirements.Require(typeof(Weft.Native.Slang.Slang).Assembly, "slang_c");
    }

    [Theory]
    [InlineData("depth.slang", new[] { "depthVs", "depthMaskFs" })]
    [InlineData("shadow.slang", new[] { "shadowVs", "shadowMaskFs" })]
    [InlineData("cluster_build.slang", new[] { "buildClusters" })]
    [InlineData("light_cull.slang", new[] { "cullLights" })]
    [InlineData("cull.slang", new[] { "cullInstances", "cullOccluded" })]
    [InlineData("hiz.slang", new[] { "hizFromDepth", "hizDownsample" })]
    [InlineData("forward.slang", new[] { "forwardVs", "forwardFs" })]
    [InlineData("tonemap.slang", new[] { "fullscreenVs", "tonemapFs" })]
    [InlineData("exposure.slang", new[] { "buildHistogram", "resolveExposure" })]
    [InlineData("gtao.slang", new[] { "computeGtao", "denoiseGtao" })]
    [InlineData("taa.slang", new[] { "resolveTaa" })]
    [InlineData("bloom.slang", new[] { "bloomDownsample", "bloomUpsample" })]
    [InlineData("dfg.slang", new[] { "generateDfg" })]
    [InlineData("atmosphere.slang", new[] { "transmittanceTable", "multiScatteringTable", "skyViewTable", "captureSky" })]
    [InlineData("ibl.slang", new[] { "downsampleFace", "prefilterFace", "projectSh" })]
    [InlineData("sky.slang", new[] { "skyVs", "skyFs" })]
    [InlineData("debug_draw.slang", new[] { "lineVs", "triangleVs", "debugFs" })]
    public void AShippedShaderCompilesWithItsEntryPoints(string file, string[] entryPoints)
    {
        CompiledShader shader = new ShaderCompiler(new ShaderCompilerOptions { SearchPaths = [s_shaders] }).CompileFile(Path.Combine(s_shaders, file));

        Assert.Equal(entryPoints.Order(), shader.EntryPoints.Order());
        Assert.Empty(shader.Warnings);
        Assert.Contains(shader.Dependencies, d => d.EndsWith("common.slang", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("forward.slang")]
    [InlineData("dfg.slang")]
    public void TheShadersThatShadeASurfaceAreMadeFromTheOneBsdfModule(string file)
    {
        CompiledShader shader = new ShaderCompiler(new ShaderCompilerOptions { SearchPaths = [s_shaders] }).CompileFile(Path.Combine(s_shaders, file));

        Assert.Contains(shader.Dependencies, d => d.EndsWith("bsdf.slang", StringComparison.Ordinal));
    }
}
