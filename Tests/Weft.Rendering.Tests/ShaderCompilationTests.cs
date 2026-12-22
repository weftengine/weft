using System;
using System.Collections.Generic;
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
    [InlineData("tlas_instances.slang", new[] { "buildTlasInstances" })]
    [InlineData("rt_trace.slang", new[] { "traceRays" })]
    public void AShippedShaderCompilesWithItsEntryPoints(string file, string[] entryPoints)
    {
        CompiledShader shader = new ShaderCompiler(new ShaderCompilerOptions { SearchPaths = [s_shaders] }).CompileFile(Path.Combine(s_shaders, file));

        Assert.Equal(entryPoints.Order(), shader.EntryPoints.Order());
        Assert.Empty(shader.Warnings);
        Assert.Contains(shader.Dependencies, d => d.EndsWith("common.slang", StringComparison.Ordinal));
    }

    /// <summary>The variants the engine's import compiles ahead of time (<c>forward.slang.wimp</c>): forward.slang that traces rays for the shadows.</summary>
    public static TheoryData<string, string> Variants => new() { { "forward.slang", "WEFT_RT_SHADOWS" } };

    [Theory]
    [MemberData(nameof(Variants))]
    public void AVariantOfAShippedShaderCompilesWithTheSameEntryPointsAsItsDefault(string file, string define)
    {
        var plain = new ShaderCompiler(new ShaderCompilerOptions { SearchPaths = [s_shaders] }).CompileFile(Path.Combine(s_shaders, file));
        CompiledShader variant = new ShaderCompiler(new ShaderCompilerOptions { SearchPaths = [s_shaders], Defines = new Dictionary<string, string> { [define] = "1" } }).CompileFile(Path.Combine(s_shaders, file));

        Assert.Equal(plain.EntryPoints.Order(), variant.EntryPoints.Order());
        Assert.Empty(variant.Warnings);
        Assert.Contains(variant.Dependencies, d => d.EndsWith("rt_shadows.slang", StringComparison.Ordinal));
        Assert.Contains(variant.Dependencies, d => d.EndsWith("rt.slang", StringComparison.Ordinal));
        Assert.DoesNotContain(plain.Dependencies, d => d.EndsWith("rt.slang", StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Variants))]
    public void NoVariantKeepsABufferPointerInAVariable(string file, string define)
    {
        CompiledShader shader = new ShaderCompiler(new ShaderCompilerOptions { SearchPaths = [s_shaders], Defines = new Dictionary<string, string> { [define] = "1" } }).CompileFile(Path.Combine(s_shaders, file));

        foreach (string entryPoint in shader.EntryPoints)
        {
            Assert.Empty(PointerVariables(shader.Spirv(entryPoint)));
        }
    }

    [Theory]
    [InlineData("forward.slang")]
    [InlineData("dfg.slang")]
    public void TheShadersThatShadeASurfaceAreMadeFromTheOneBsdfModule(string file)
    {
        CompiledShader shader = new ShaderCompiler(new ShaderCompilerOptions { SearchPaths = [s_shaders] }).CompileFile(Path.Combine(s_shaders, file));

        Assert.Contains(shader.Dependencies, d => d.EndsWith("bsdf.slang", StringComparison.Ordinal));
    }

    /// <summary>
    /// A pointer into a buffer by address (PhysicalStorageBuffer) must not be kept in a variable of its own: older SPIR-V validators (the Khronos validation layer on a CI runner) refuse an OpVariable
    /// of that type without an Aliased or Restrict decoration, and the newer one the developers run does not. A struct that holds a pointer and is passed around makes one; read the pointer where it is used.
    /// </summary>
    [Theory]
    [InlineData("depth.slang")]
    [InlineData("shadow.slang")]
    [InlineData("cull.slang")]
    [InlineData("hiz.slang")]
    [InlineData("forward.slang")]
    [InlineData("exposure.slang")]
    [InlineData("gtao.slang")]
    [InlineData("taa.slang")]
    [InlineData("sky.slang")]
    [InlineData("debug_draw.slang")]
    [InlineData("tlas_instances.slang")]
    [InlineData("rt_trace.slang")]
    public void NoShaderKeepsABufferPointerInAVariable(string file)
    {
        CompiledShader shader = new ShaderCompiler(new ShaderCompilerOptions { SearchPaths = [s_shaders] }).CompileFile(Path.Combine(s_shaders, file));

        foreach (string entryPoint in shader.EntryPoints)
        {
            Assert.Empty(PointerVariables(shader.Spirv(entryPoint)));
        }
    }

    /// <summary>The result ids of the Function-class OpVariables whose type is a pointer to a PhysicalStorageBuffer pointer.</summary>
    private static List<uint> PointerVariables(byte[] spirv)
    {
        const uint OpTypePointer = 32;
        const uint OpVariable = 59;
        const uint StoragePhysicalStorageBuffer = 5349;
        const uint StorageFunction = 7;
        uint[] words = new uint[spirv.Length / 4];
        Buffer.BlockCopy(spirv, 0, words, 0, words.Length * 4);
        var physicalPointers = new HashSet<uint>();
        var pointersToThem = new HashSet<uint>();
        var found = new List<uint>();
        for (int i = 5; i < words.Length;)
        {
            uint opcode = words[i] & 0xFFFF;
            int length = (int)(words[i] >> 16);
            if (length == 0)
            {
                break;
            }

            if (opcode == OpTypePointer)
            {
                if (words[i + 2] == StoragePhysicalStorageBuffer)
                {
                    physicalPointers.Add(words[i + 1]);
                }
                else if (words[i + 2] == StorageFunction && physicalPointers.Contains(words[i + 3]))
                {
                    pointersToThem.Add(words[i + 1]);
                }
            }
            else if (opcode == OpVariable && words[i + 3] == StorageFunction && pointersToThem.Contains(words[i + 1]))
            {
                found.Add(words[i + 2]);
            }

            i += length;
        }

        return found;
    }
}
