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

    /// <summary>
    /// The entry points the renderer asks for, no warning, the modules that passes share (the path tracer and the ray-traced reflections shade a hit with the same functions, every surface has the one BSDF), and no buffer
    /// pointer in a variable (<see cref="PointerVariables"/>).
    /// </summary>
    [Theory]
    [InlineData("depth.slang", new[] { "depthVs", "depthMaskFs" })]
    [InlineData("shadow.slang", new[] { "shadowVs", "shadowMaskFs" })]
    [InlineData("cluster_build.slang", new[] { "buildClusters" })]
    [InlineData("light_cull.slang", new[] { "cullLights" })]
    [InlineData("cull.slang", new[] { "cullInstances", "cullOccluded" })]
    [InlineData("hiz.slang", new[] { "hizFromDepth", "hizDownsample" })]
    [InlineData("forward.slang", new[] { "forwardVs", "forwardFs" }, "gi.slang", "forward_common.slang", "bsdf.slang")]
    [InlineData("tonemap.slang", new[] { "fullscreenVs", "tonemapFs" })]
    [InlineData("exposure.slang", new[] { "buildHistogram", "resolveExposure" })]
    [InlineData("gtao.slang", new[] { "computeGtao", "denoiseGtao" }, "gtao_depth.slang")]
    [InlineData("taa.slang", new[] { "resolveTaa" })]
    [InlineData("bloom.slang", new[] { "bloomDownsample", "bloomUpsample" })]
    [InlineData("dfg.slang", new[] { "generateDfg" }, "bsdf.slang")]
    [InlineData("atmosphere.slang", new[] { "transmittanceTable", "multiScatteringTable", "skyViewTable", "captureSky" })]
    [InlineData("ibl.slang", new[] { "downsampleFace", "prefilterFace", "projectSh" })]
    [InlineData("sky.slang", new[] { "skyVs", "skyFs" })]
    [InlineData("fog_background.slang", new[] { "fogVs", "fogFs" })]
    [InlineData("debug_draw.slang", new[] { "lineVs", "triangleVs", "boundsVs", "debugFs" })]
    [InlineData("panels.slang", new[] { "panelVs", "panelFs" }, "fog.slang")]
    [InlineData("view_modes.slang", new[] { "wireVs", "overdrawVs", "viewFs" })]
    [InlineData("tlas_instances.slang", new[] { "buildTlasInstances" })]
    [InlineData("rt_trace.slang", new[] { "traceRays" })]
    [InlineData("pathtrace.slang", new[] { "pathTrace" }, "rt_material.slang")]
    [InlineData("rt_ao.slang", new[] { "computeRtAo" }, "gtao_depth.slang")]
    [InlineData("gi_trace.slang", new[] { "giTrace" }, "rt_lighting.slang", "gi.slang", "gi_rays.slang")]
    [InlineData("gi_blend.slang", new[] { "giBlendIrradiance", "giBlendDistance" }, "gi_rays.slang", "gi.slang")]
    [InlineData("gi_borders.slang", new[] { "giBordersIrradiance", "giBordersDistance" })]
    [InlineData("gi_relocate.slang", new[] { "giRelocate", "giCountProbes" }, "gi.slang")]
    [InlineData("gi_probes.slang", new[] { "giProbesGather", "giProbesActiveVs", "giProbesInactiveVs", "giProbesActiveFs", "giProbesInactiveFs" }, "gi.slang")]
    [InlineData("particles_sim.slang", new[] { "particlesReset", "particlesSimulate", "particlesEmit", "particlesArgs" }, "particles_common.slang", "particles_noise.slang")]
    [InlineData("particles_draw.slang", new[] { "particlesVs", "particlesFs" }, "particles_common.slang", "shadows.slang", "gi.slang", "environment.slang")]
    [InlineData("particles_sort.slang", new[] { "particlesSortLocal", "particlesSortStep", "particlesSortMerge" }, "particles_common.slang")]
    [InlineData("terrain.slang", new[] { "terrainDepthVs", "terrainShadowVs", "terrainHolesFs", "terrainForwardVs", "terrainForwardFs", "terrainViewVs", "terrainViewFs" }, "forward_common.slang", "shadows.slang", "gi.slang", "environment.slang", "bsdf.slang")]
    public void AShippedShaderCompilesWithItsEntryPointsAndTheModulesItShares(string file, string[] entryPoints, params string[] modules)
    {
        CompiledShader shader = new ShaderCompiler(new ShaderCompilerOptions { SearchPaths = [s_shaders] }).CompileFile(Path.Combine(s_shaders, file));

        Assert.Equal(entryPoints.Order(), shader.EntryPoints.Order());
        Assert.Empty(shader.Warnings);
        Assert.All(modules.Append("common.slang"), module => Assert.Contains(shader.Dependencies, d => Path.GetFileName(d) == module));
        Assert.All(shader.EntryPoints, entryPoint => Assert.Empty(PointerVariables(shader.Spirv(entryPoint))));
        Assert.All(shader.EntryPoints, entryPoint => Assert.Empty(CapabilitiesBeyondTheBaseline(shader.Spirv(entryPoint))));
    }

    /// <summary>
    /// The SPIR-V capabilities a shader declares that no GPU was asked for. A new one here needs its feature in the baseline (<c>VulkanDevice.MissingFeatures</c>) and enabled on the device, or an effect that is off
    /// without it; then it goes into the list.
    /// </summary>
    private static List<uint> CapabilitiesBeyondTheBaseline(byte[] spirv)
    {
        const uint RayQuery = 4472;
        uint[] baseline =
        [
            1,    // Shader
            11,   // Int64: shaderInt64
            49,   // StorageImageExtendedFormats: shaderStorageImageExtendedFormats
            50,   // ImageQuery
            4427, // DrawParameters: shaderDrawParameters
            5301, // ShaderNonUniform
            5307, // SampledImageArrayNonUniformIndexing: shaderSampledImageArrayNonUniformIndexing
            5347, // PhysicalStorageBufferAddresses: bufferDeviceAddress
            5379, // DemoteToHelperInvocation: shaderDemoteToHelperInvocation
        ];
        uint[] withRayQueries = [RayQuery, 55, 56]; // and StorageImageReadWithoutFormat, StorageImageWriteWithoutFormat: a device that has not all of them has no ray queries
        var declared = new List<uint>();
        for (int at = 5 * 4; at < spirv.Length;)
        {
            uint first = BitConverter.ToUInt32(spirv, at);
            if ((first & 0xFFFF) != 17) // OpCapability: they come first
            {
                break;
            }

            declared.Add(BitConverter.ToUInt32(spirv, at + 4));
            at += (int)(first >> 16) * 4;
        }

        Assert.NotEmpty(declared);
        return declared.FindAll(capability => !baseline.Contains(capability) && !(declared.Contains(RayQuery) && withRayQueries.Contains(capability)));
    }

    /// <summary>The variants the engine's import compiles ahead of time (<c>forward.slang.wimp</c>): forward.slang that traces rays, for the shadows, the reflections and the probes' hits of reflections.</summary>
    public static TheoryData<string, string> Variants => new() { { "forward.slang", "WEFT_RT" }, { "terrain.slang", "WEFT_RT" } };

    [Theory]
    [MemberData(nameof(Variants))]
    public void AVariantOfAShippedShaderCompilesWithTheSameEntryPointsAsItsDefault(string file, string define)
    {
        var plain = new ShaderCompiler(new ShaderCompilerOptions { SearchPaths = [s_shaders] }).CompileFile(Path.Combine(s_shaders, file));
        CompiledShader variant = new ShaderCompiler(new ShaderCompilerOptions { SearchPaths = [s_shaders], Defines = new Dictionary<string, string> { [define] = "1" } }).CompileFile(Path.Combine(s_shaders, file));

        Assert.Equal(plain.EntryPoints.Order(), variant.EntryPoints.Order());
        Assert.Empty(variant.Warnings);
        Assert.Contains(variant.Dependencies, d => d.EndsWith("rt_shadows.slang", StringComparison.Ordinal));
        Assert.Contains(variant.Dependencies, d => d.EndsWith("rt_reflections.slang", StringComparison.Ordinal));
        Assert.Contains(variant.Dependencies, d => d.EndsWith("rt_material.slang", StringComparison.Ordinal));
        Assert.Contains(variant.Dependencies, d => d.EndsWith("rt_lighting.slang", StringComparison.Ordinal));
        Assert.Contains(variant.Dependencies, d => d.EndsWith("gi.slang", StringComparison.Ordinal));
        Assert.Contains(variant.Dependencies, d => d.EndsWith("rt.slang", StringComparison.Ordinal));
        Assert.DoesNotContain(plain.Dependencies, d => d.EndsWith("rt.slang", StringComparison.Ordinal));
        Assert.DoesNotContain(plain.Dependencies, d => d.EndsWith("rt_reflections.slang", StringComparison.Ordinal));
        Assert.Contains(plain.Dependencies, d => d.EndsWith("gi.slang", StringComparison.Ordinal));   // the light probes are read by the plain forward pass too: they need no ray queries
        Assert.All(variant.EntryPoints, entryPoint => Assert.Empty(PointerVariables(variant.Spirv(entryPoint))));
        Assert.All(variant.EntryPoints, entryPoint => Assert.Empty(CapabilitiesBeyondTheBaseline(variant.Spirv(entryPoint))));
    }

    /// <summary>
    /// Neighbouring rays hit different materials, and neighbouring pixels of a terrain sample different layers: the index of the texture says so in the SPIR-V (the <c>NonUniform</c> decoration), or a GPU that reads a
    /// descriptor once for a whole wave gives all of it one lane's texture.
    /// </summary>
    [Theory]
    [InlineData("pathtrace.slang", "pathTrace", null)]
    [InlineData("gi_trace.slang", "giTrace", null)]
    [InlineData("rt_ao.slang", "computeRtAo", null)]
    [InlineData("forward.slang", "forwardFs", "WEFT_RT")]
    [InlineData("terrain.slang", "terrainForwardFs", null)]
    public void ATextureThatDiffersBetweenTheLanesOfAWaveIsMarkedSo(string file, string entryPoint, string? define)
    {
        var defines = new Dictionary<string, string>();
        if (define is not null)
        {
            defines[define] = "1";
        }

        CompiledShader shader = new ShaderCompiler(new ShaderCompilerOptions { SearchPaths = [s_shaders], Defines = defines }).CompileFile(Path.Combine(s_shaders, file));
        byte[] spirv = shader.Spirv(entryPoint);
        int marked = 0;
        for (int at = 5 * 4; at < spirv.Length; at += (int)(BitConverter.ToUInt32(spirv, at) >> 16) * 4)
        {
            const uint OpDecorate = 71;
            const uint NonUniform = 5300;
            marked += (BitConverter.ToUInt32(spirv, at) & 0xFFFF) == OpDecorate && BitConverter.ToUInt32(spirv, at + 8) == NonUniform ? 1 : 0;
        }

        Assert.True(marked > 0, $"{file} marks no index as non-uniform");
        Assert.Empty(shader.Warnings);
    }

    /// <summary>
    /// The check above must see a variable of a pointer to a struct, whose type the module declares ahead (<c>OpTypeForwardPointer</c>) and defines after the variable's: a copy of a struct read from a buffer, whose
    /// pointer member is kept across a branch, made one in <c>cull.slang</c>, which the validator of the CI's Vulkan SDK refused.
    /// </summary>
    [Fact]
    public void ThePointerCheckSeesAPointerToAStructDeclaredAhead()
    {
        const string Source = """
            struct Item { float4 value; uint count; };
            struct Chunk { Item* items; uint owner; uint count; };
            struct Params { Chunk* chunks; float* output; uint chunkCount; };
            [[vk::push_constant]] ConstantBuffer<Params> push;

            void work(uint chunkIndex, uint lane)
            {
                Chunk chunk = push.chunks[chunkIndex];
                if (lane >= chunk.count)
                    return;

                Item* item = chunk.items + lane;
                push.output[chunk.owner] = item->value.x;
            }

            [shader("compute")]
            [numthreads(64, 1, 1)]
            void main(uint3 group : SV_GroupID, uint3 lane : SV_GroupThreadID)
            {
                if (group.x >= push.chunkCount)
                    return;
                work(group.x, lane.x);
            }
            """;
        CompiledShader shader = new ShaderCompiler(new ShaderCompilerOptions()).CompileSource("pointer_declared_ahead", Source);

        Assert.NotEmpty(PointerVariables(shader.Spirv("main")));
    }

    /// <summary>The check above must see a pointer that is kept inside a struct too, not only a variable of a pointer type: a local array of structs with a pointer, indexed by a value the compiler cannot know, is one.</summary>
    [Fact]
    public void ThePointerCheckSeesAStructThatHoldsAPointer()
    {
        const string Source = """
            struct Holder { float* data; uint pad0; uint pad1; };
            struct Params { Holder* items; uint which; };
            [[vk::push_constant]] ConstantBuffer<Params> push;

            [shader("compute")]
            [numthreads(1, 1, 1)]
            void main(uint3 id : SV_DispatchThreadID)
            {
                Holder locals[4];
                for (uint i = 0; i < 4; i++)
                    locals[i] = push.items[i];

                locals[push.which].data[0] = 1.0;
            }
            """;
        CompiledShader shader = new ShaderCompiler(new ShaderCompilerOptions()).CompileSource("pointer_in_struct", Source);

        Assert.NotEmpty(PointerVariables(shader.Spirv("main")));
    }

    /// <summary>
    /// A pointer into a buffer by address (PhysicalStorageBuffer) must not be kept in a variable of its own: older SPIR-V validators (the Khronos validation layer on a CI runner) refuse an OpVariable
    /// of that type without an Aliased or Restrict decoration, and the newer one the developers run does not. A struct that holds a pointer and is passed around makes one; read the pointer where it is used.
    /// This gives the result ids of the Function-class OpVariables that hold a PhysicalStorageBuffer pointer: a variable of a pointer type, or of a struct or an array that contains one (a local copy of a struct that has a
    /// pointer among its members, like the engine's <c>Instance</c>, is such a variable until the compiler splits it, and the validator refuses it the same way).
    /// </summary>
    private static List<uint> PointerVariables(byte[] spirv)
    {
        const uint OpTypeArray = 28;
        const uint OpTypeRuntimeArray = 29;
        const uint OpTypeStruct = 30;
        const uint OpTypePointer = 32;
        const uint OpTypeForwardPointer = 39;
        const uint OpVariable = 59;
        const uint StoragePhysicalStorageBuffer = 5349;
        const uint StorageFunction = 7;
        uint[] words = new uint[spirv.Length / 4];
        Buffer.BlockCopy(spirv, 0, words, 0, words.Length * 4);
        var holders = new HashSet<uint>();          // the types that are, or contain, a pointer into a buffer
        var pointersToThem = new HashSet<uint>();   // Function-class pointers to those
        var found = new List<uint>();
        for (int i = 5; i < words.Length;)
        {
            uint opcode = words[i] & 0xFFFF;
            int length = (int)(words[i] >> 16);
            if (length == 0)
            {
                break;
            }

            // A pointer into a buffer to a struct is often declared ahead (its struct holds such pointers, or is declared later): the Function pointer to it can come before its OpTypePointer.
            if (opcode == OpTypeForwardPointer && words[i + 2] == StoragePhysicalStorageBuffer)
            {
                holders.Add(words[i + 1]);
            }
            else if (opcode == OpTypePointer)
            {
                if (words[i + 2] == StoragePhysicalStorageBuffer)
                {
                    holders.Add(words[i + 1]);
                }
                else if (words[i + 2] == StorageFunction && holders.Contains(words[i + 3]))
                {
                    pointersToThem.Add(words[i + 1]);
                }
            }
            else if (opcode == OpTypeStruct)
            {
                for (int member = i + 2; member < i + length; member++)
                {
                    if (holders.Contains(words[member]))
                    {
                        holders.Add(words[i + 1]);
                        break;
                    }
                }
            }
            else if ((opcode == OpTypeArray || opcode == OpTypeRuntimeArray) && holders.Contains(words[i + 2]))
            {
                holders.Add(words[i + 1]);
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
