using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using Weft.Graphics;
using Weft.Graphics.Shaders;
using Weft.Graphics.Tests;
using Weft.Rendering.Shaders;
using Xunit;

namespace Weft.Rendering.Tests;

/// <summary>
/// The layers of <c>bsdf.slang</c> (clearcoat, sheen, specular and ior, anisotropy) on the GPU against the CPU twin on random cases, the sheen channel of the DFG table against the twin's integration, and
/// the layout of the material the shader reads against the CPU's struct.
/// </summary>
public class BsdfLayerShaderTests(GpuFixture gpu) : GpuTest(gpu)
{
    private static readonly string s_shaderCache = Path.Combine(Path.GetTempPath(), "weft-test-shader-cache");

    [StructLayout(LayoutKind.Sequential)]
    private struct Push
    {
        public ulong Cases;
        public ulong Output;
        public uint Count;
        public uint Unused0;
        public uint Unused1;
        public uint Unused2;
    }

    private const int CaseRows = 10;
    private const int OutputRows = 10;

    private const string Shader = """
        #include "common.slang"
        #include "bsdf.slang"

        struct Push { float4* cases; float4* output; uint count; uint a; uint b; uint c; };
        [[vk::push_constant]] ConstantBuffer<Push> push PUSH_SLOT;

        // Case i, ten rows: V; L; the clearcoat's normal (the surface's is +Z); (base color, metallic); (roughness, ior, specular weight, anisotropy); (specular color, angle of the tangent);
        // (clearcoat, its roughness, A, B); (sheen color, its roughness); (coat A, coat B, sheen albedo at V, at L); (multiple scattering, 0, 0, 0).
        [shader("compute")] [numthreads(64, 1, 1)]
        void layersMain(uint3 id : SV_DispatchThreadID)
        {
            if (id.x >= push.count)
                return;

            float4 c[10];
            for (int i = 0; i < 10; i++)
                c[i] = push.cases[id.x * 10 + i];

            BsdfSurface surface = makeBsdfSurface(c[3].rgb, c[3].w, c[4].x, c[4].y, c[5].rgb, c[4].z);
            if (c[4].w > 0.0)
                bsdfSetAnisotropy(surface, c[4].w, float3(cos(c[5].w), sin(c[5].w), 0.0), float3(-sin(c[5].w), cos(c[5].w), 0.0));

            if (c[6].x > 0.0)
                bsdfSetClearcoat(surface, c[6].x, c[6].y);

            if (bsdfMax3(c[7].rgb) > 0.0)
                bsdfSetSheen(surface, c[7].rgb, c[7].w);

            BsdfLookups lookups = bsdfNoLookups();
            lookups.dfg = c[6].zw;
            lookups.coatDfg = c[8].xy;
            lookups.sheenAlbedo = c[8].z;
            BsdfEnergy energy = bsdfEnergy(surface, lookups, c[9].x > 0.5);
            BsdfAngles angles = bsdfAngles(surface, float3(0.0, 0.0, 1.0), c[2].xyz, c[0].xyz, c[1].xyz);
            angles.sheenAlbedoL = c[8].w;
            BsdfValue value = evaluateBsdf(surface, energy, angles);

            float4* o = push.output + id.x * 10;
            o[0] = float4(value.diffuse, 0.0);
            o[1] = float4(value.specular, 0.0);
            o[2] = float4(value.sheen, 0.0);
            o[3] = float4(value.coat, 0.0);
            o[4] = float4(energy.specularScale, 0.0);
            o[5] = float4(energy.specularAlbedo, 0.0);
            o[6] = float4(energy.diffuseWeight, 0.0);
            o[7] = float4(energy.coatScale, energy.coatAlbedo, energy.sheenScale, energy.sheenAlbedoView);
            o[8] = float4(energy.sheenAlbedo, energy.sheenLobeScale);
            o[9] = float4(surface.f0, surface.f90);
        }

        // Case i: one row, (ambient inputs) -> the ambient light of the surface in a furnace. Row layout as layersMain's first ten rows is too much: this reuses the surface rows 3..9.
        [shader("compute")] [numthreads(64, 1, 1)]
        void ambientMain(uint3 id : SV_DispatchThreadID)
        {
            if (id.x >= push.count)
                return;

            float4 c[10];
            for (int i = 0; i < 10; i++)
                c[i] = push.cases[id.x * 10 + i];

            BsdfSurface surface = makeBsdfSurface(c[3].rgb, c[3].w, c[4].x, c[4].y, c[5].rgb, c[4].z);
            if (c[6].x > 0.0)
                bsdfSetClearcoat(surface, c[6].x, c[6].y);

            if (bsdfMax3(c[7].rgb) > 0.0)
                bsdfSetSheen(surface, c[7].rgb, c[7].w);

            BsdfLookups lookups = bsdfNoLookups();
            lookups.dfg = c[6].zw;
            lookups.coatDfg = c[8].xy;
            lookups.sheenAlbedo = c[8].z;
            BsdfEnergy energy = bsdfEnergy(surface, lookups, true);
            float3 one = float3(1.0, 1.0, 1.0);
            push.output[id.x * 10] = float4(bsdfAmbient(surface, energy, one, one * 0.5, one * 0.25, 0.9, 0.8, 0.7), 0.0);
        }

        // Reads the materials through the pointer and writes the fields that moved: the layout test.
        [shader("compute")] [numthreads(1, 1, 1)]
        void materialMain(uint3 id : SV_DispatchThreadID)
        {
            Material m = ((Material*)push.cases)[id.x];
            float4* o = push.output + id.x * 6;
            o[0] = m.clearcoat;
            o[1] = m.sheen;
            o[2] = m.specular;
            o[3] = m.layers;
            o[4] = float4(float(m.textures1.y), float(m.textures2.z), float(m.textures3.w), float(m.samplers3.y));
            o[5] = float4(m.transforms[0].x, m.transforms[2 * SLOT_CLEARCOAT_NORMAL].y, m.transforms[2 * SLOT_SPECULAR_COLOR + 1].z, m.transforms[25].w);
        }
        """;

    private Vector4[] Run(string entry, Vector4[] cases, int count, int outputRows)
    {
        var compiler = new ShaderCompiler(new ShaderCompilerOptions { Backend = Device.ShaderBackend, SearchPaths = [ShaderFiles.Directory()] });
        CompiledShader shader = compiler.CompileSource("bsdf-layer-test", Shader.ReplaceLineEndings("\n"));
        using Pipeline pipeline = Device.CreateComputePipeline(shader.Code(entry), entry);
        using GpuBuffer input = Device.CreateBuffer(MemoryMarshal.AsBytes(cases.AsSpan()), BufferUsage.Storage, "layer cases");
        using GpuBuffer output = Device.CreateBuffer((ulong)(count * outputRows * 16), BufferUsage.Storage, MemoryKind.DeviceLocal, "layer output");
        var push = new Push { Cases = input.Address, Output = output.Address, Count = (uint)count };
        Device.Immediate.Submit(recorder =>
        {
            recorder.Barriers([], [new BufferBarrier(output, BufferState.Undefined, BufferState.ShaderWrite)]);
            recorder.BindPipeline(pipeline);
            recorder.PushConstants(push);
            recorder.Dispatch((uint)((count + 63) / 64));
        });

        return [.. MemoryMarshal.Cast<byte, Vector4>(Device.ReadBuffer(output, 0, count * outputRows * 16))];
    }

    private static Vector3 RandomDirection(Random random, float minZ = 0.05f)
    {
        float z = minZ + ((float)random.NextDouble() * (1f - minZ));
        float phi = (float)random.NextDouble() * 2f * MathF.PI;
        float r = MathF.Sqrt(1f - (z * z));
        return new Vector3(r * MathF.Cos(phi), r * MathF.Sin(phi), z);
    }

    private static Vector3 RandomColor(Random random) => new((float)random.NextDouble(), (float)random.NextDouble(), (float)random.NextDouble());

    private static void AssertClose(Vector3 expected, Vector4 actual, float relative, float absolute, string what)
    {
        Assert.True(
            MathF.Abs(expected.X - actual.X) <= absolute + (relative * MathF.Abs(expected.X)) &&
            MathF.Abs(expected.Y - actual.Y) <= absolute + (relative * MathF.Abs(expected.Y)) &&
            MathF.Abs(expected.Z - actual.Z) <= absolute + (relative * MathF.Abs(expected.Z)),
            $"{what}: expected {expected}, got {actual}");
    }

    /// <summary>Random surfaces with every layer on in turn, and the case rows for them.</summary>
    private static (List<Vector4> Cases, List<(BsdfSurface Surface, BsdfLookups Lookups, bool Multiple, Vector3 V, Vector3 L, Vector3 Nc, float SheenEL)> Inputs) RandomCases(int count)
    {
        var random = new Random(11);
        var cases = new List<Vector4>();
        var inputs = new List<(BsdfSurface, BsdfLookups, bool, Vector3, Vector3, Vector3, float)>();
        for (int i = 0; i < count; i++)
        {
            Vector3 v = RandomDirection(random);
            Vector3 l = RandomDirection(random);
            Vector3 nc = i % 3 == 0 ? Vector3.UnitZ : Vector3.Normalize(Vector3.UnitZ + (0.4f * (RandomDirection(random, 0f) - new Vector3(0, 0, 0.5f))));
            Vector3 baseColor = RandomColor(random);
            float metallic = i % 3 == 0 ? 1f : i % 3 == 1 ? 0f : (float)random.NextDouble();
            float roughness = 0.045f + ((float)random.NextDouble() * 0.955f);
            bool specular = i % 2 == 0;
            float ior = specular ? 1f + ((float)random.NextDouble() * 1.5f) : 1.5f;
            Vector3 specularColor = specular ? RandomColor(random) * 1.5f : Vector3.One;
            float weight = specular ? (float)random.NextDouble() : 1f;
            float anisotropy = i % 4 == 1 ? (float)random.NextDouble() : 0f;
            float angle = (float)random.NextDouble() * 2f * MathF.PI;
            float clearcoat = i % 5 < 2 ? 0.2f + ((float)random.NextDouble() * 0.8f) : 0f;
            float coatRoughness = 0.045f + ((float)random.NextDouble() * 0.955f);
            Vector3 sheenColor = i % 3 != 2 ? RandomColor(random) : Vector3.Zero;
            float sheenRoughness = (float)random.NextDouble();
            bool multiple = i % 7 != 0;
            (double a, double b) = (0.3 + (random.NextDouble() * 0.5), random.NextDouble() * 0.2);
            (double ca, double cb) = (0.3 + (random.NextDouble() * 0.5), random.NextDouble() * 0.2);
            float sheenEV = (float)random.NextDouble() * 1.05f;
            float sheenEL = (float)random.NextDouble() * 1.05f;

            BsdfSurface surface = BsdfMath.MakeSurface(baseColor, metallic, roughness, ior, specularColor, weight) with
            {
                Anisotropy = anisotropy,
                Tangent = anisotropy > 0f ? new Vector3(MathF.Cos(angle), MathF.Sin(angle), 0f) : default,
                Bitangent = anisotropy > 0f ? new Vector3(-MathF.Sin(angle), MathF.Cos(angle), 0f) : default,
                Clearcoat = clearcoat,
                ClearcoatRoughness = coatRoughness,
                SheenColor = sheenColor,
                SheenRoughness = sheenRoughness,
            };

            cases.Add(new Vector4(v, 0f));
            cases.Add(new Vector4(l, 0f));
            cases.Add(new Vector4(nc, 0f));
            cases.Add(new Vector4(baseColor, metallic));
            cases.Add(new Vector4(roughness, ior, weight, anisotropy));
            cases.Add(new Vector4(specularColor, angle));
            cases.Add(new Vector4(clearcoat, coatRoughness, (float)a, (float)b));
            cases.Add(new Vector4(sheenColor, sheenRoughness));
            cases.Add(new Vector4((float)ca, (float)cb, sheenEV, sheenEL));
            cases.Add(new Vector4(multiple ? 1f : 0f, 0f, 0f, 0f));
            inputs.Add((surface, new BsdfLookups((float)a, (float)b, (float)ca, (float)cb, sheenEV), multiple, v, l, nc, sheenEL));
        }

        return (cases, inputs);
    }

    [Fact]
    public void TheShadersLayersMatchTheCpuTwinOnRandomSurfacesAndLights()
    {
        (List<Vector4> cases, var inputs) = RandomCases(300);
        Vector4[] result = Run("layersMain", [.. cases], inputs.Count, OutputRows);

        int withCoat = 0;
        int withSheen = 0;
        int withAnisotropy = 0;
        for (int i = 0; i < inputs.Count; i++)
        {
            (BsdfSurface surface, BsdfLookups lookups, bool multiple, Vector3 v, Vector3 l, Vector3 nc, float sheenEL) = inputs[i];
            BsdfEnergy energy = BsdfMath.Energy(surface, lookups, multiple);
            BsdfAngles angles = BsdfMath.Angles(surface, Vector3.UnitZ, nc, v, l) with { SheenAlbedoL = sheenEL };
            BsdfValue value = BsdfMath.Evaluate(surface, energy, angles);
            Vector4[] o = result[(i * OutputRows)..((i * OutputRows) + OutputRows)];
            string at = $"case {i}";
            withCoat += surface.Clearcoat > 0f ? 1 : 0;
            withSheen += surface.SheenMax > 0f ? 1 : 0;
            withAnisotropy += surface.IsAnisotropic ? 1 : 0;

            AssertClose(surface.F0, new Vector4(o[9].X, o[9].Y, o[9].Z, 0f), 1e-4f, 1e-6f, $"{at}: f0");
            Assert.Equal(surface.F90, o[9].W, 1e-5f);
            AssertClose(value.Diffuse, o[0], 3e-3f, 1e-5f, $"{at}: diffuse");
            AssertClose(value.Specular, o[1], 5e-3f, 1e-4f, $"{at}: specular{(surface.IsAnisotropic ? " (anisotropic)" : "")}");
            AssertClose(value.Sheen, o[2], 5e-3f, 1e-4f, $"{at}: sheen");
            AssertClose(value.Coat, o[3], 5e-3f, 1e-4f, $"{at}: coat");
            AssertClose(energy.SpecularScale, o[4], 1e-3f, 1e-5f, $"{at}: scale");
            AssertClose(energy.SpecularAlbedo, o[5], 1e-3f, 1e-5f, $"{at}: albedo");
            AssertClose(energy.DiffuseWeight, o[6], 1e-3f, 1e-5f, $"{at}: diffuse weight");
            Assert.Equal(energy.CoatScale, o[7].X, 1e-4f);
            Assert.Equal(energy.CoatAlbedo, o[7].Y, 1e-4f);
            Assert.Equal(energy.SheenScale, o[7].Z, 1e-4f);
            Assert.Equal(energy.SheenAlbedoView, o[7].W, 1e-4f);
            AssertClose(energy.SheenAlbedo, o[8], 1e-3f, 1e-5f, $"{at}: sheen albedo");
            Assert.Equal(energy.SheenLobeScale, o[8].W, 1e-4f);
        }

        // The random set covers every layer.
        Assert.True(withCoat > 50 && withSheen > 100 && withAnisotropy > 40, $"coat {withCoat}, sheen {withSheen}, anisotropy {withAnisotropy}");
    }

    [Fact]
    public void TheShadersAmbientLightOfTheLayersMatchesTheCpuTwin()
    {
        (List<Vector4> cases, var inputs) = RandomCases(120);
        Vector4[] result = Run("ambientMain", [.. cases], inputs.Count, OutputRows);
        for (int i = 0; i < inputs.Count; i++)
        {
            (BsdfSurface surface, BsdfLookups lookups, _, _, _, _, _) = inputs[i];
            surface = surface with { Anisotropy = 0f };
            BsdfEnergy energy = BsdfMath.Energy(surface, lookups, true);
            Vector3 expected = BsdfMath.Ambient(surface, energy, Vector3.One, Vector3.One * 0.5f, Vector3.One * 0.25f, 0.9f, 0.8f, 0.7f);
            AssertClose(expected, result[i * OutputRows], 2e-3f, 1e-5f, $"case {i}: ambient");
        }
    }

    [Fact]
    public void TheGpusSheenAlbedoChannelMatchesTheCpuIntegrationTexelByTexel()
    {
        using DfgLut lut = DfgLut.Acquire(Device, ShaderLibrary.Standard(s_shaderCache));
        byte[] bytes = Device.ReadImage(lut.Image, ImageState.ShaderRead);
        ReadOnlySpan<Half> halves = MemoryMarshal.Cast<byte, Half>(bytes);
        float[] cpu = BsdfMath.BuildSheenTable(DfgLut.Size, DfgLut.SampleCount);

        float worst = 0f;
        double sum = 0;
        for (int i = 0; i < cpu.Length; i++)
        {
            float gpuValue = (float)halves[(i * 4) + 2];
            float difference = MathF.Abs(gpuValue - cpu[i]);
            worst = MathF.Max(worst, difference);
            sum += difference;
            Assert.InRange(gpuValue, 0f, 2.5f);      // above 1 only at the very edge of grazing views (the lobe is scaled down there, see BsdfEnergy)
        }

        // Half floats and the GPU's trigonometry and power, against doubles: the same tolerance as the DFG's channels, a little more for the sharp peak of the smoothest sheen.
        Assert.True(worst <= 0.004f, $"the worst texel differs by {worst}");
        Assert.True(sum / cpu.Length <= 0.0005, $"the mean difference is {sum / cpu.Length}");
    }

    [Fact]
    public void TheMaterialTheShaderReadsHasTheLayoutOfTheCpusStruct()
    {
        var material = new GpuMaterial
        {
            Clearcoat = new Vector4(1, 2, 3, 4),
            Sheen = new Vector4(5, 6, 7, 8),
            Specular = new Vector4(9, 10, 11, 12),
            Layers = new Vector4(13, 14, 15, 16),
            Textures1 = new UInt4(0, 77, 0, 0),
            Textures2 = new UInt4(0, 0, 88, 0),
            Textures3 = new UInt4(0, 0, 0, 99),
            Samplers3 = new UInt4(0, 111, 0, 0),
        };
        material.Transforms[0] = new Vector4(21, 0, 0, 0);
        material.Transforms[2 * 7] = new Vector4(0, 22, 0, 0);
        material.Transforms[(2 * 11) + 1] = new Vector4(0, 0, 23, 0);
        material.Transforms[25] = new Vector4(0, 0, 0, 24);
        GpuMaterial[] materials = [material, material];

        var compiler = new ShaderCompiler(new ShaderCompilerOptions { Backend = Device.ShaderBackend, SearchPaths = [ShaderFiles.Directory()] });
        CompiledShader shader = compiler.CompileSource("bsdf-layer-test", Shader.ReplaceLineEndings("\n"));
        using Pipeline pipeline = Device.CreateComputePipeline(shader.Code("materialMain"), "materialMain");
        using GpuBuffer input = Device.CreateBuffer(MemoryMarshal.AsBytes(materials.AsSpan()), BufferUsage.Storage, "materials");
        using GpuBuffer output = Device.CreateBuffer(2 * 6 * 16, BufferUsage.Storage, MemoryKind.DeviceLocal, "material output");
        var push = new Push { Cases = input.Address, Output = output.Address, Count = 2 };
        Device.Immediate.Submit(recorder =>
        {
            recorder.Barriers([], [new BufferBarrier(output, BufferState.Undefined, BufferState.ShaderWrite)]);
            recorder.BindPipeline(pipeline);
            recorder.PushConstants(push);
            recorder.Dispatch(2);
        });

        Vector4[] o = [.. MemoryMarshal.Cast<byte, Vector4>(Device.ReadBuffer(output, 0, 2 * 6 * 16))];
        foreach (int offset in new[] { 0, 6 })
        {
            Assert.Equal(new Vector4(1, 2, 3, 4), o[offset]);
            Assert.Equal(new Vector4(5, 6, 7, 8), o[offset + 1]);
            Assert.Equal(new Vector4(9, 10, 11, 12), o[offset + 2]);
            Assert.Equal(new Vector4(13, 14, 15, 16), o[offset + 3]);
            Assert.Equal(new Vector4(77, 88, 99, 111), o[offset + 4]);
            Assert.Equal(new Vector4(21, 22, 23, 24), o[offset + 5]);
        }
    }
}
