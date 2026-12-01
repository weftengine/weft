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
/// <c>bsdf.slang</c> on the GPU, compiled into small compute shaders of the tests: its functions against <see cref="BsdfMath"/> and against <see cref="BsdfReference"/> (which shares no formula
/// with either), and the white furnace: the BSDF integrated over the hemisphere of light directions, which is what a surface reflects of a uniform white environment, must not exceed 1, and
/// the energy compensation brings the metals up to it.
/// </summary>
public class BsdfShaderTests(GpuFixture gpu) : GpuTest(gpu)
{
    private static readonly string s_shaderCache = Path.Combine(Path.GetTempPath(), "weft-test-shader-cache");

    [StructLayout(LayoutKind.Sequential)]
    private struct Push
    {
        public ulong Cases;
        public ulong Output;
        public uint Count;
        public uint Mode;
        public uint DfgTexture;
        public uint DfgSampler;
    }

    private const string Shader = """
        #include "common.slang"
        #include "bsdf.slang"

        struct Push { float4* cases; float4* output; uint count; uint mode; uint dfgTexture; uint dfgSampler; };
        [[vk::push_constant]] ConstantBuffer<Push> push PUSH_SLOT;

        // Case i: (nov, nol, noh, voh), (base color, metallic), (roughness, A, B, multiple scattering), (occlusion, f90, 0, 0).
        [shader("compute")] [numthreads(64, 1, 1)]
        void functionsMain(uint3 id : SV_DispatchThreadID)
        {
            if (id.x >= push.count)
                return;

            float4 c0 = push.cases[id.x * 4];
            float4 c1 = push.cases[id.x * 4 + 1];
            float4 c2 = push.cases[id.x * 4 + 2];
            float4 c3 = push.cases[id.x * 4 + 3];
            BsdfSurface surface = makeBsdfSurface(c1.rgb, c1.w, c2.x);
            surface.f90 = c3.y;
            BsdfLookups lookups;
            lookups.dfg = c2.yz;
            BsdfEnergy energy = bsdfEnergy(surface, lookups, c2.w > 0.5);
            BsdfValue value = evaluateBsdf(surface, energy, bsdfIsotropicAngles(c0.x, c0.y, c0.z, c0.w));
            float4* o = push.output + id.x * 7;
            o[0] = float4(bsdfDistributionGgx(c0.z, surface.alpha), bsdfVisibilitySmithGgx(c0.x, c0.y, surface.alpha), bsdfGgxPdf(c0.z, c0.w, surface.alpha), bsdfSpecularOcclusion(c0.x, c3.x, surface.alpha));
            o[1] = float4(bsdfFresnelSchlick(surface.f0, surface.f90, c0.w), 0.0);
            o[2] = float4(value.diffuse, 0.0);
            o[3] = float4(value.specular, 0.0);
            o[4] = float4(energy.specularScale, 0.0);
            o[5] = float4(energy.specularAlbedo, 0.0);
            o[6] = float4(energy.diffuseWeight, 0.0);
        }

        // Case i: (base color, metallic), (roughness, nov, 0, 0). Two outputs: the albedo (the BSDF times the cosine integrated over the hemisphere of L), and the specular lobe's alone. The diffuse
        // lobe is smooth: a midpoint grid over L. The specular one is narrow for a smooth surface: it is integrated over the half vector (dL = 4 VoH dH) with tan(theta) = alpha tan(u), where it is not.
        [shader("compute")] [numthreads(64, 1, 1)]
        void furnaceMain(uint3 id : SV_DispatchThreadID)
        {
            if (id.x >= push.count)
                return;

            float4 c0 = push.cases[id.x * 2];
            float4 c1 = push.cases[id.x * 2 + 1];
            BsdfSurface surface = makeBsdfSurface(c0.rgb, c0.w, c1.x);
            float nov = c1.y;
            BsdfEnergy energy = bsdfEnergy(surface, sampleBsdfLookups(uint2(push.dfgTexture, push.dfgSampler), surface, nov), push.mode == 1);
            float3 N = float3(0.0, 0.0, 1.0);
            float3 V = float3(sqrt(1.0 - nov * nov), 0.0, nov);

            float3 diffuse = float3(0.0, 0.0, 0.0);
            const int thetas = 64;
            const int phis = 128;
            for (int i = 0; i < thetas; i++)
            {
                float theta = (float(i) + 0.5) / float(thetas) * (BSDF_PI * 0.5);
                float sinTheta = sin(theta);
                float cosTheta = cos(theta);
                for (int j = 0; j < phis; j++)
                {
                    float phi = (float(j) + 0.5) / float(phis) * (BSDF_PI * 2.0);
                    float3 L = float3(sinTheta * cos(phi), sinTheta * sin(phi), cosTheta);
                    diffuse += evaluateBsdf(surface, energy, N, V, L).diffuse * cosTheta * sinTheta;
                }
            }

            diffuse *= (BSDF_PI * 0.5 / float(thetas)) * (BSDF_PI * 2.0 / float(phis));

            float3 specular = float3(0.0, 0.0, 0.0);
            const int us = 192;
            const int hphis = 192;
            for (int i = 0; i < us; i++)
            {
                float u = (float(i) + 0.5) / float(us) * (BSDF_PI * 0.5);
                float t = surface.alpha * tan(u);
                float theta = atan(t);
                float cosTheta = cos(theta);
                float sinTheta = sin(theta);
                float cosU = cos(u);
                float dTheta = surface.alpha / (cosU * cosU) / (1.0 + t * t);
                for (int j = 0; j < hphis; j++)
                {
                    float phi = (float(j) + 0.5) / float(hphis) * (BSDF_PI * 2.0);
                    float3 H = float3(sinTheta * cos(phi), sinTheta * sin(phi), cosTheta);
                    float VoH = dot(V, H);
                    float3 L = 2.0 * VoH * H - V;
                    if (VoH > 0.0 && L.z > 0.0)
                        specular += evaluateBsdf(surface, energy, N, V, L).specular * (L.z * 4.0 * VoH * sinTheta * dTheta);
                }
            }

            specular *= (BSDF_PI * 0.5 / float(us)) * (BSDF_PI * 2.0 / float(hphis));
            push.output[id.x * 2] = float4(diffuse + specular, 0.0);
            push.output[id.x * 2 + 1] = float4(specular, 0.0);
        }

        // Case i: (base color, metallic), (roughness, nov, 0, 0). The lookups the renderer reads, and the energy they give.
        [shader("compute")] [numthreads(64, 1, 1)]
        void energyMain(uint3 id : SV_DispatchThreadID)
        {
            if (id.x >= push.count)
                return;

            float4 c0 = push.cases[id.x * 2];
            float4 c1 = push.cases[id.x * 2 + 1];
            BsdfSurface surface = makeBsdfSurface(c0.rgb, c0.w, c1.x);
            BsdfLookups lookups = sampleBsdfLookups(uint2(push.dfgTexture, push.dfgSampler), surface, c1.y);
            BsdfEnergy energy = bsdfEnergy(surface, lookups, true);
            float4* o = push.output + id.x * 4;
            o[0] = float4(lookups.dfg, 0.0, 0.0);
            o[1] = float4(energy.specularScale, 0.0);
            o[2] = float4(energy.specularAlbedo, 0.0);
            o[3] = float4(energy.diffuseWeight, 0.0);
        }
        """;

    private Vector4[] Run(string entry, Vector4[] cases, int casesPerItem, int outputsPerCase, uint mode = 1)
    {
        var compiler = new ShaderCompiler(new ShaderCompilerOptions { Backend = Device.ShaderBackend, SearchPaths = [ShaderFiles.Directory()] });
        CompiledShader shader = compiler.CompileSource("bsdf-test", Shader.ReplaceLineEndings("\n"));
        using Pipeline pipeline = Device.CreateComputePipeline(shader.Code(entry), entry);
        using DfgLut lut = DfgLut.Acquire(Device, ShaderLibrary.Standard(s_shaderCache));
        int count = cases.Length / casesPerItem;
        using GpuBuffer input = Device.CreateBuffer(MemoryMarshal.AsBytes(cases.AsSpan()), BufferUsage.Storage, "bsdf cases");
        using GpuBuffer output = Device.CreateBuffer((ulong)(count * outputsPerCase * 16), BufferUsage.Storage, MemoryKind.DeviceLocal, "bsdf output");
        var push = new Push { Cases = input.Address, Output = output.Address, Count = (uint)count, Mode = mode, DfgTexture = lut.TextureIndex, DfgSampler = lut.SamplerIndex };
        Device.Immediate.Submit(recorder =>
        {
            recorder.Barriers([], [new BufferBarrier(output, BufferState.Undefined, BufferState.ShaderWrite)]);
            recorder.BindPipeline(pipeline);
            recorder.PushConstants(push);
            recorder.Dispatch((uint)((count + 63) / 64));
        });

        byte[] bytes = Device.ReadBuffer(output, 0, count * outputsPerCase * 16);
        return [.. MemoryMarshal.Cast<byte, Vector4>(bytes)];
    }

    private static void AssertClose(Vector3 expected, Vector4 actual, float relative, float absolute, string what)
    {
        Assert.True(
            MathF.Abs(expected.X - actual.X) <= absolute + (relative * MathF.Abs(expected.X)) &&
            MathF.Abs(expected.Y - actual.Y) <= absolute + (relative * MathF.Abs(expected.Y)) &&
            MathF.Abs(expected.Z - actual.Z) <= absolute + (relative * MathF.Abs(expected.Z)),
            $"{what}: expected {expected}, got {actual}");
    }

    [Fact]
    public void TheShaderFunctionsMatchTheCpuTwinAndTheIndependentForms()
    {
        var random = new Random(7);
        var cases = new List<Vector4>();
        var inputs = new List<(BsdfSurface Surface, float A, float B, bool Multiple, float Nov, float Nol, float Noh, float Voh, float Occlusion)>();
        for (int i = 0; i < 200; i++)
        {
            // Directions from random angles, so the cosines are consistent: V and L above the surface, H between them.
            Vector3 v = Direction(random);
            Vector3 l = Direction(random);
            Vector3 h = Vector3.Normalize(v + l);
            float nov = MathF.Max(v.Z, 1e-3f);
            float nol = MathF.Max(l.Z, 1e-3f);
            float noh = h.Z;
            float voh = Vector3.Dot(v, h);
            var baseColor = new Vector3((float)random.NextDouble(), (float)random.NextDouble(), (float)random.NextDouble());
            float metallic = i % 3 == 0 ? 1f : i % 3 == 1 ? 0f : (float)random.NextDouble();
            float roughness = 0.045f + ((float)random.NextDouble() * 0.955f);
            (double a, double b) = (0.3 + (random.NextDouble() * 0.5), random.NextDouble() * 0.2);
            bool multiple = i % 4 != 0;
            float f90 = i % 5 == 0 ? 1f : 0.3f + ((float)random.NextDouble() * 0.7f);
            // Mostly an occlusion in range, and some outside it (a file with a strength above 1): the result must be the same as with the occlusion kept in range, and never NaN.
            float occlusion = i % 7 == 0 ? -0.5f + ((float)random.NextDouble() * 2f) : (float)random.NextDouble();
            BsdfSurface surface = BsdfMath.MakeSurface(baseColor, metallic, roughness) with { F90 = f90 };
            cases.Add(new Vector4(nov, nol, noh, voh));
            cases.Add(new Vector4(baseColor, metallic));
            cases.Add(new Vector4(roughness, (float)a, (float)b, multiple ? 1f : 0f));
            cases.Add(new Vector4(occlusion, f90, 0f, 0f));
            inputs.Add((surface, (float)a, (float)b, multiple, nov, nol, noh, voh, occlusion));
        }

        Vector4[] result = Run("functionsMain", [.. cases], 4, 7);

        for (int i = 0; i < inputs.Count; i++)
        {
            var c = inputs[i];
            BsdfEnergy energy = BsdfMath.Energy(c.Surface, new BsdfLookups(c.A, c.B), c.Multiple);
            BsdfValue value = BsdfMath.Evaluate(c.Surface, energy, new BsdfAngles(c.Nov, c.Nol, c.Noh, c.Voh));
            Vector4[] o = result[(i * 7)..((i * 7) + 7)];
            float alpha = c.Surface.Alpha;
            string at = $"case {i}";

            Assert.True(MathF.Abs(BsdfMath.DistributionGgx(c.Noh, alpha) - o[0].X) <= 1e-3f * BsdfMath.DistributionGgx(c.Noh, alpha) + 1e-4f, $"{at}: D {BsdfMath.DistributionGgx(c.Noh, alpha)} vs {o[0].X}");
            Assert.True(MathF.Abs(BsdfMath.VisibilitySmithGgx(c.Nov, c.Nol, alpha) - o[0].Y) <= 1e-3f * BsdfMath.VisibilitySmithGgx(c.Nov, c.Nol, alpha) + 1e-5f, $"{at}: V");
            Assert.True(MathF.Abs(BsdfMath.GgxPdf(c.Noh, c.Voh, alpha) - o[0].Z) <= 1e-3f * BsdfMath.GgxPdf(c.Noh, c.Voh, alpha) + 1e-4f, $"{at}: pdf");
            Assert.True(float.IsFinite(o[0].W), $"{at}: the specular occlusion is {o[0].W}");
            Assert.Equal(BsdfMath.SpecularOcclusion(c.Nov, c.Occlusion, alpha), o[0].W, 2e-3f);
            AssertClose(BsdfMath.FresnelSchlick(c.Surface.F0, c.Surface.F90, c.Voh), o[1], 1e-3f, 1e-5f, $"{at}: Fresnel");
            AssertClose(value.Diffuse, o[2], 1e-3f, 1e-6f, $"{at}: diffuse");
            AssertClose(value.Specular, o[3], 2e-3f, 1e-5f, $"{at}: specular");
            AssertClose(energy.SpecularScale, o[4], 1e-3f, 1e-5f, $"{at}: scale");
            AssertClose(energy.SpecularAlbedo, o[5], 1e-3f, 1e-5f, $"{at}: albedo");
            AssertClose(energy.DiffuseWeight, o[6], 1e-3f, 1e-5f, $"{at}: diffuse weight");

            // The same functions in their independent forms (tangent-form D, Lambda-form V; double precision). The shader's D loses a few percent at the very peak of a near-mirror lobe
            // (alpha^2 - 1 rounds in float): the peak is where NoH is within 1e-3 of 1 and alpha below 0.05, which random cosines hardly reach.
            double d = BsdfReference.D(c.Noh, alpha);
            Assert.True(Math.Abs(o[0].X - d) <= (0.02 * d) + 1e-3, $"{at}: D {o[0].X} vs the independent {d}");
            double vis = BsdfReference.V(c.Nov, c.Nol, alpha);
            Assert.True(Math.Abs(o[0].Y - vis) <= (2e-3 * vis) + 1e-5, $"{at}: V {o[0].Y} vs the independent {vis}");
        }
    }

    private static Vector3 Direction(Random random)
    {
        // Uniform over the upper hemisphere, kept off the horizon.
        float z = 0.05f + ((float)random.NextDouble() * 0.95f);
        float phi = (float)random.NextDouble() * 2f * MathF.PI;
        float r = MathF.Sqrt(1f - (z * z));
        return new Vector3(r * MathF.Cos(phi), r * MathF.Sin(phi), z);
    }

    private static readonly float[] s_furnaceRoughnesses = [0.05f, 0.1f, 0.3f, 0.5f, 0.75f, 1f];

    private static readonly float[] s_furnaceAngles = [0.05f, 0.1f, 0.2f, 0.5f, 0.8f, 1f];

    /// <summary>The cases of the furnace: four surfaces, six roughnesses (down to nearly smooth) and six view angles (down to grazing).</summary>
    private static (Vector4[] Cases, List<(string Surface, Vector3 Color, float Metallic, float Roughness, float Nov)> Labels) FurnaceCases()
    {
        (string Name, Vector3 Color, float Metallic)[] surfaces =
        [
            ("white dielectric", Vector3.One, 0f),
            ("black dielectric", Vector3.Zero, 0f),
            ("white metal", Vector3.One, 1f),
            ("gold", new Vector3(1.0f, 0.766f, 0.336f), 1f),
        ];
        var cases = new List<Vector4>();
        var labels = new List<(string, Vector3, float, float, float)>();
        foreach ((string name, Vector3 color, float metallic) in surfaces)
        {
            foreach (float roughness in s_furnaceRoughnesses)
            {
                foreach (float nov in s_furnaceAngles)
                {
                    cases.Add(new Vector4(color, metallic));
                    cases.Add(new Vector4(roughness, nov, 0, 0));
                    labels.Add((name, color, metallic, roughness, nov));
                }
            }
        }

        return ([.. cases], labels);
    }

    [Fact]
    public void AWhiteFurnaceNeverGainsEnergyAndTheCompensationBringsMetalsToOne()
    {
        (Vector4[] cases, var labels) = FurnaceCases();
        Vector4[] single = Run("furnaceMain", cases, 2, 2, mode: 0);
        Vector4[] compensated = Run("furnaceMain", cases, 2, 2, mode: 1);

        double singleError = 0;
        double compensatedError = 0;
        int whiteMetals = 0;
        float worstWhiteMetal = 0f;
        for (int i = 0; i < labels.Count; i++)
        {
            (string surface, _, _, float roughness, float nov) = labels[i];
            string at = $"{surface}, roughness {roughness}, NoV {nov}";
            Vector4 s = single[i * 2];
            Vector4 c = compensated[i * 2];

            // Neither version may reflect more than arrives. The tolerance is the quadrature's and the table's.
            foreach (float channel in new[] { s.X, s.Y, s.Z, c.X, c.Y, c.Z })
            {
                Assert.True(float.IsFinite(channel) && channel <= 1.015f, $"{at}: albedo {channel} is above 1 (single {s}, compensated {c})");
            }

            if (surface == "white dielectric")
            {
                // The diffuse lobe takes what the specular one leaves, so a white dielectric is at 1 with or without the compensation.
                Assert.InRange(s.X, 0.99f, 1.01f);
                Assert.InRange(c.X, 0.99f, 1.01f);
            }
            else if (surface == "black dielectric")
            {
                // Only the specular lobe: the compensation adds the little it loses to multiple scattering.
                Assert.True(c.X >= s.X - 1e-4f, $"{at}: {c.X} < {s.X}");
            }
            else if (surface == "white metal")
            {
                whiteMetals++;
                worstWhiteMetal = MathF.Max(worstWhiteMetal, MathF.Abs(1f - c.X));
                Assert.True(MathF.Abs(1f - c.X) <= 0.01f, $"{at}: compensated {c.X} (the worst of the set is 0.0067)");
                Assert.True(MathF.Abs(1f - c.X) <= MathF.Abs(1f - s.X) + 0.003f, $"{at}: compensated {c.X} is farther from 1 than single {s.X}");
                if (s.X < 0.95f)
                {
                    Assert.True(MathF.Abs(1f - c.X) < MathF.Abs(1f - s.X), $"{at}: compensated {c.X} is not closer to 1 than single {s.X}");
                }

                singleError += MathF.Abs(1f - s.X);
                compensatedError += MathF.Abs(1f - c.X);
            }
            else
            {
                // Gold reflects less in the blue: the compensation adds light in every channel, never takes it away.
                Assert.True(c.X >= s.X - 1e-4f && c.Y >= s.Y - 1e-4f && c.Z >= s.Z - 1e-4f, $"{at}: the compensation took light away ({s} -> {c})");
            }
        }

        Assert.Equal(s_furnaceRoughnesses.Length * s_furnaceAngles.Length, whiteMetals);
        // Over the whole set of white metals the compensation is several times closer to 1.
        Assert.True(compensatedError < singleError * 0.3, $"mean error: single {singleError / whiteMetals}, compensated {compensatedError / whiteMetals}");
        Assert.True(worstWhiteMetal <= 0.01f);
    }

    [Fact]
    public void TheSingleScatteringLobeReflectsWhatAnIndependentIntegrationOfGgxSays()
    {
        // The shader's specular lobe (D, V and Fresnel written in bsdf.slang), integrated on the GPU, against BsdfReference's own D, V and Fresnel integrated in double precision: an absolute
        // check of the maths that does not go through the CPU twin or the table. A black dielectric has f0 = 0.04 and a white metal f0 = 1.
        (Vector4[] cases, var labels) = FurnaceCases();
        Vector4[] single = Run("furnaceMain", cases, 2, 2, mode: 0);

        int checkedCases = 0;
        for (int i = 0; i < labels.Count; i++)
        {
            (string surface, _, _, float roughness, float nov) = labels[i];
            if (surface is not ("black dielectric" or "white metal"))
            {
                continue;
            }

            double f0 = surface == "white metal" ? 1.0 : 0.04;
            double alpha = Math.Max((double)roughness * roughness, BsdfMath.MinAlpha);
            double expected = BsdfReference.SpecularAlbedo(f0, 1.0, nov, alpha);
            float actual = single[(i * 2) + 1].X;
            Assert.True(Math.Abs(actual - expected) <= 0.003, $"{surface}, roughness {roughness}, NoV {nov}: the shader's lobe reflects {actual}, the independent integral {expected}");
            checkedCases++;
        }

        Assert.Equal(2 * s_furnaceRoughnesses.Length * s_furnaceAngles.Length, checkedCases);
    }

    [Fact]
    public void TheCompensationScaleMatchesAnIndependentlyIntegratedEss()
    {
        // The energy the renderer computes from the DFG table, against the compensation maths fed with an Ess integrated by BsdfReference (its own D and V): Ess = A + B must be the albedo of a
        // lobe with F = 1, and the scale 1 + Ems * Favg / (1 - Favg * Ems) follows from it. A white metal's scale is 1 / Ess.
        var cases = new List<Vector4>();
        var points = new List<(float Roughness, float Nov)>();
        foreach (float roughness in new[] { 0.05f, 0.1f, 0.3f, 0.6f, 1f })
        {
            foreach (float nov in new[] { 0.05f, 0.2f, 0.5f, 1f })
            {
                foreach ((Vector3 color, float metallic) in new[] { (Vector3.One, 1f), (new Vector3(1.0f, 0.766f, 0.336f), 1f), (Vector3.One, 0f) })
                {
                    cases.Add(new Vector4(color, metallic));
                    cases.Add(new Vector4(roughness, nov, 0f, 0f));
                    points.Add((roughness, nov));
                }
            }
        }

        Vector4[] result = Run("energyMain", [.. cases], 2, 4);

        for (int i = 0; i < points.Count; i++)
        {
            (float roughness, float nov) = points[i];
            double alpha = Math.Max((double)roughness * roughness, BsdfMath.MinAlpha);
            double ess = BsdfReference.Ess(nov, alpha);
            Vector4 lookups = result[i * 4];
            Vector4 scale = result[(i * 4) + 1];
            Vector4 albedo = result[(i * 4) + 2];
            string at = $"roughness {roughness}, NoV {nov}, case {i % 3}";

            // The table's A + B is the independent Ess (the table's bilinear lookup, steepest near grazing angles, and its half floats make it up to 0.007 off).
            Assert.True(Math.Abs(lookups.X + lookups.Y - ess) <= 0.01, $"{at}: A + B = {lookups.X + lookups.Y}, the independent Ess is {ess}");

            Vector3 f0 = new(cases[i * 2].X, cases[i * 2].Y, cases[i * 2].Z);
            f0 = Vector3.Lerp(new Vector3(BsdfMath.DielectricF0), f0, cases[i * 2].W);
            double ems = Math.Clamp(1.0 - ess, 0.0, 1.0);
            float[] expectedScale = new float[3];
            for (int channel = 0; channel < 3; channel++)
            {
                double f = channel == 0 ? f0.X : channel == 1 ? f0.Y : f0.Z;
                double favg = f + ((1.0 - f) / 21.0);
                expectedScale[channel] = (float)(1.0 + (ems * favg / (1.0 - (favg * ems))));
            }

            Assert.True(MathF.Abs(scale.X - expectedScale[0]) <= 0.02f * expectedScale[0] && MathF.Abs(scale.Y - expectedScale[1]) <= 0.02f * expectedScale[1] && MathF.Abs(scale.Z - expectedScale[2]) <= 0.02f * expectedScale[2],
                $"{at}: the scale is {scale}, from the independent Ess it should be {expectedScale[0]}, {expectedScale[1]}, {expectedScale[2]}");

            if (i % 3 == 0)
            {
                // A white metal: the scale is 1 / Ess and the lobes reflect everything.
                Assert.True(Math.Abs(scale.X - (1.0 / ess)) <= 0.02 / ess, $"{at}: the white metal's scale {scale.X} is not 1 / Ess = {1.0 / ess}");
                Assert.InRange(albedo.X, 0.99f, 1.01f);
            }
        }
    }

    [Fact]
    public void ARoughWhiteMetalLosesMostOfTheLightWithoutTheCompensationAndNoneWithIt()
    {
        Vector4[] cases = [new Vector4(1, 1, 1, 1), new Vector4(1f, 1f, 0, 0)];
        float single = Run("furnaceMain", cases, 2, 2, mode: 0)[0].X;
        float compensated = Run("furnaceMain", cases, 2, 2, mode: 1)[0].X;

        // The albedo of the roughest GGX head on is 1 - ln 2 (see BsdfMathTests).
        Assert.InRange(single, 0.29f, 0.32f);
        Assert.InRange(compensated, 0.985f, 1.015f);
    }
}
