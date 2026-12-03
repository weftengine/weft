using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using Weft.Core.Graphics;
using Weft.Graphics;
using Weft.Graphics.Shaders;
using Weft.Graphics.Tests;
using Weft.Native.Tests;
using Weft.Rendering.Shaders;
using Xunit;

namespace Weft.Rendering.Tests;

/// <summary>The BSDF's maths on the CPU (<see cref="BsdfMath"/>): the properties the shader's functions are written to have, and the energy compensation's twin.</summary>
public class BsdfMathTests
{
    /// <summary>A and B by brute force: midpoint quadrature over the hemisphere of light directions of the GGX lobe with the Fresnel split. Independent of the importance sampling, and of the twin's D and V (<see cref="BsdfReference"/>).</summary>
    private static (double A, double B) QuadratureDfg(double nov, double roughness)
    {
        double alpha = Math.Max(roughness * roughness, BsdfMath.MinAlpha);
        double vx = Math.Sqrt(1.0 - (nov * nov));
        const int thetas = 600;
        const int phis = 1200;
        double a = 0;
        double b = 0;
        for (int i = 0; i < thetas; i++)
        {
            double theta = (i + 0.5) / thetas * (Math.PI / 2);
            double nol = Math.Cos(theta);
            double sinTheta = Math.Sin(theta);
            for (int j = 0; j < phis; j++)
            {
                double phi = (j + 0.5) / phis * (2 * Math.PI);
                double lx = sinTheta * Math.Cos(phi);
                double ly = sinTheta * Math.Sin(phi);
                // H = normalize(L + V), V = (vx, 0, nov).
                double hx = lx + vx;
                double hy = ly;
                double hz = nol + nov;
                double length = Math.Sqrt((hx * hx) + (hy * hy) + (hz * hz));
                hx /= length;
                hz /= length;
                double voh = (vx * hx) + (nov * hz);
                double fc = Math.Pow(1.0 - voh, 5.0);
                double d = BsdfReference.D(hz, alpha);
                double visibility = BsdfReference.V(nov, nol, alpha);
                double weight = d * visibility * nol * sinTheta * (Math.PI / 2 / thetas) * (2 * Math.PI / phis);
                a += (1.0 - fc) * weight;
                b += fc * weight;
            }
        }

        return (a, b);
    }

    [Theory]
    [InlineData(1.0, 0.3)]
    [InlineData(0.6, 0.3)]
    [InlineData(0.2, 0.5)]
    [InlineData(0.9, 0.7)]
    [InlineData(0.4, 0.8)]
    [InlineData(0.1, 1.0)]
    [InlineData(0.7, 1.0)]
    public void TheImportanceSampledDfgMatchesABruteForceIntegration(double nov, double roughness)
    {
        (double a, double b) = BsdfMath.IntegrateDfg(nov, roughness, DfgLut.SampleCount);
        (double expectedA, double expectedB) = QuadratureDfg(nov, roughness);

        // 2048 Hammersley points of an importance-sampled integrand, against a quadrature of 720 000 points: the worst of these is 0.004 (grazing and rough).
        Assert.InRange(Math.Abs(a - expectedA), 0, 0.005);
        Assert.InRange(Math.Abs(b - expectedB), 0, 0.005);
    }

    [Fact]
    public void MoreSamplesConvergeOnTheSameTable()
    {
        foreach ((double nov, double roughness) in new[] { (0.8, 0.2), (0.3, 0.6), (0.05, 0.9), (1.0, 1.0) })
        {
            (double a, double b) = BsdfMath.IntegrateDfg(nov, roughness, DfgLut.SampleCount);
            (double ra, double rb) = BsdfMath.IntegrateDfg(nov, roughness, 65536);
            Assert.InRange(Math.Abs(a - ra), 0, 0.006);
            Assert.InRange(Math.Abs(b - rb), 0, 0.006);
        }
    }

    [Fact]
    public void ASmoothSurfaceReflectsAllTheLightAndARoughOneLosesSome()
    {
        (double smoothA, double smoothB) = BsdfMath.IntegrateDfg(1.0, 0.05, DfgLut.SampleCount);
        Assert.InRange(smoothA + smoothB, 0.98, 1.01);

        double previous = 2;
        foreach (double roughness in new[] { 0.1, 0.3, 0.5, 0.7, 1.0 })
        {
            (double a, double b) = BsdfMath.IntegrateDfg(0.8, roughness, DfgLut.SampleCount);
            Assert.InRange(a + b, 0.0, 1.01);
            Assert.True(a + b < previous, $"the single-scattering albedo falls with the roughness ({roughness}: {a + b})");
            previous = a + b;
        }

    }

    [Fact]
    public void TheRoughestSurfaceSeenHeadOnReflectsOneMinusLnTwoOfTheLight()
    {
        // At alpha = 1 the distribution is the constant 1 / pi, and with the height-correlated Smith term and the view along the normal the albedo is the integral of
        // 2 cos / (1 + cos) / (4 pi) over the hemisphere: 1 - ln 2 = 0.3069. A rough metal loses more than two thirds of the light to the bounces the single-scattering model leaves out.
        (double a, double b) = BsdfMath.IntegrateDfg(1.0, 1.0, DfgLut.SampleCount);
        Assert.Equal(1.0 - Math.Log(2.0), a + b, 0.002);
    }

    [Fact]
    public void GgxDistributionIsNormalizedOverTheProjectedHemisphere()
    {
        // The integral of D(H) * NoH over the hemisphere of H is 1, for every roughness.
        foreach (float alpha in new[] { 0.1f, 0.3f, 0.6f, 1f })
        {
            const int n = 4000;
            double sum = 0;
            for (int i = 0; i < n; i++)
            {
                double theta = (i + 0.5) / n * (Math.PI / 2);
                sum += BsdfMath.DistributionGgx((float)Math.Cos(theta), alpha) * Math.Cos(theta) * Math.Sin(theta) * (Math.PI / 2 / n) * 2 * Math.PI;
            }

            Assert.Equal(1.0, sum, 0.01);
        }
    }

    [Theory]
    [InlineData(1.0f, 0.1f)]
    [InlineData(0.5f, 0.4f)]
    [InlineData(0.2f, 0.8f)]
    [InlineData(0.9f, 1.0f)]
    public void AWhiteMetalWithTheCompensationReflectsExactlyWhatArrives(float nov, float roughness)
    {
        (double a, double b) = BsdfMath.IntegrateDfg(nov, roughness, DfgLut.SampleCount);
        BsdfSurface metal = BsdfMath.MakeSurface(Vector3.One, 1f, roughness);

        BsdfEnergy single = BsdfMath.Energy(metal, new BsdfLookups((float)a, (float)b), multipleScattering: false);
        BsdfEnergy compensated = BsdfMath.Energy(metal, new BsdfLookups((float)a, (float)b), multipleScattering: true);

        // Favg is 1 for f0 = 1, so FssEss + FmsEms = Ess + Ems = 1 whatever the table says.
        Assert.Equal(1f, compensated.SpecularAlbedo.X, 1e-4f);
        Assert.Equal(1f, compensated.SpecularAlbedo.Z, 1e-4f);
        Assert.Equal(1f, compensated.SpecularScale.X * (float)(a + b), 1e-4f);
        Assert.InRange(compensated.DiffuseWeight.X, 0f, 1e-4f);
        Assert.Equal(Vector3.One, single.SpecularScale);
        Assert.Equal((float)(a + b), single.SpecularAlbedo.X, 1e-5f);
    }

    [Fact]
    public void TheCompensationScaleIsFdezAgueraOneForAnyReflectance()
    {
        // Ems = 0.25 (Ess = 0.75): scale = 1 + Ems * Favg / (1 - Favg * Ems), Favg = f0 + (1 - f0) / 21.
        foreach (float f0 in new[] { 0f, 0.04f, 0.5f, 0.95f, 1f })
        {
            var surface = new BsdfSurface(Vector3.Zero, new Vector3(f0), 0.5f);
            BsdfEnergy energy = BsdfMath.Energy(surface, new BsdfLookups(0.5f, 0.25f), multipleScattering: true);

            float favg = f0 + ((1f - f0) / 21f);
            float expected = 1f + (0.25f * favg / (1f - (favg * 0.25f)));
            Assert.Equal(expected, energy.SpecularScale.X, 1e-5f);
            Assert.InRange(energy.SpecularScale.X, 1f, 1f / 0.75f + 1e-4f);

            // Never more than arrives; and never less than the single-scattering lobe.
            float single = (f0 * 0.5f) + 0.25f;
            Assert.InRange(energy.SpecularAlbedo.X, single - 1e-6f, 1f + 1e-5f);
        }
    }

    [Fact]
    public void TheDiffuseLobeGetsWhatTheSpecularLobesLeaveSoNothingGainsEnergy()
    {
        var surface = BsdfMath.MakeSurface(new Vector3(1f, 0.9f, 0.8f), 0f, 0.6f);
        foreach (bool multiple in new[] { false, true })
        {
            BsdfEnergy energy = BsdfMath.Energy(surface, new BsdfLookups(0.55f, 0.1f), multiple);
            Vector3 total = energy.SpecularAlbedo + energy.DiffuseWeight;
            Assert.Equal(1f, total.X, 1e-5f);
            Assert.Equal(1f, total.Y, 1e-5f);
            Assert.Equal(1f, total.Z, 1e-5f);

            // Uniform white light on a diffuse surface: the diffuse lobe returns its albedo times its weight.
            Vector3 ambient = BsdfMath.Ambient(surface, energy, Vector3.One, Vector3.One, 1f, 1f);
            Assert.Equal(total.X * 1f - energy.DiffuseWeight.X + (energy.DiffuseWeight.X * surface.DiffuseColor.X), ambient.X, 1e-5f);
        }
    }

    [Fact]
    public void ASingleScatteringLobeIsTheSpecularTermTheEngineAlwaysHad()
    {
        // The single-scattering GGX with Smith visibility and Schlick Fresnel, written out as the forward pass did before the BSDF module.
        var surface = BsdfMath.MakeSurface(new Vector3(0.95f, 0.8f, 0.45f), 1f, 0.25f);
        BsdfEnergy energy = BsdfMath.Energy(surface, new BsdfLookups(0.6f, 0.1f), multipleScattering: false);
        var n = new Vector3(0, 1, 0);
        var v = Vector3.Normalize(new Vector3(0.3f, 0.8f, 0.5f));
        var l = Vector3.Normalize(new Vector3(-0.5f, 0.7f, 0.2f));

        BsdfValue value = BsdfMath.Evaluate(surface, energy, n, v, l);

        var h = Vector3.Normalize(l + v);
        float nov = Vector3.Dot(n, v);
        float nol = Vector3.Dot(n, l);
        float noh = Vector3.Dot(n, h);
        float voh = Vector3.Dot(v, h);
        float a = MathF.Max(0.25f * 0.25f, 0.002f);
        float a2 = a * a;
        float d = a2 / (MathF.PI * MathF.Pow((noh * noh * (a2 - 1f)) + 1f, 2f));
        float vis = 0.5f / ((nol * MathF.Sqrt((nov * nov * (1f - a2)) + a2)) + (nov * MathF.Sqrt((nol * nol * (1f - a2)) + a2)));
        Vector3 f = surface.F0 + ((Vector3.One - surface.F0) * MathF.Pow(1f - voh, 5f));
        Vector3 expected = f * (d * vis);
        Assert.Equal(expected.X, value.Specular.X, expected.X * 1e-4f);
        Assert.Equal(expected.Y, value.Specular.Y, expected.Y * 1e-4f);
        Assert.Equal(expected.Z, value.Specular.Z, expected.Z * 1e-4f);
        Assert.Equal(Vector3.Zero, value.Diffuse); // a metal has no diffuse lobe
        Assert.Equal(default, BsdfMath.Evaluate(surface, energy, n, v, new Vector3(0, -1, 0)));
    }

    [Fact]
    public void ADielectricIsLambertWithTheDiffuseWeightPlusTheGgxLobe()
    {
        BsdfSurface surface = BsdfMath.MakeSurface(new Vector3(0.8f, 0.4f, 0.2f), 0f, 0.7f);
        BsdfEnergy energy = BsdfMath.Energy(surface, new BsdfLookups(0.7f, 0.05f), multipleScattering: true);
        var n = Vector3.UnitY;
        var v = Vector3.Normalize(new Vector3(0.3f, 0.8f, 0.5f));
        var l = Vector3.Normalize(new Vector3(-0.5f, 0.7f, 0.2f));

        BsdfValue value = BsdfMath.Evaluate(surface, energy, n, v, l);

        Vector3 lambert = surface.DiffuseColor * energy.DiffuseWeight / MathF.PI;
        Assert.Equal(lambert.X, value.Diffuse.X, 1e-6f);
        Assert.Equal(lambert.Z, value.Diffuse.Z, 1e-6f);
        Assert.True(value.Specular.X > 0f && value.Total.X > value.Diffuse.X);
    }

    [Fact]
    public void SpecularOcclusionIsOneWithoutOcclusionAndFallsWithIt()
    {
        foreach (float alpha in new[] { 0.01f, 0.25f, 1f })
        {
            Assert.Equal(1f, BsdfMath.SpecularOcclusion(0.5f, 1f, alpha), 1e-5f);
            float some = BsdfMath.SpecularOcclusion(0.5f, 0.5f, alpha);
            float more = BsdfMath.SpecularOcclusion(0.5f, 0.1f, alpha);
            Assert.InRange(some, more, 1f);
            Assert.InRange(more, 0f, some);
        }
    }

    [Theory]
    [InlineData(0.045f, 0.719f)]
    [InlineData(0.2f, 0.639f)]
    [InlineData(0.5f, 0.513f)]
    public void SpecularOcclusionTakesTheAlphaAsLagardeAndDeRousiersWriteIt(float perceptualRoughness, float expected)
    {
        // The paper's formula, saturate(pow(NoV + ao, exp2(-16 alpha - 1)) - 1 + ao), worked by hand for NoV = 1, ao = 0.5 and alpha = roughness^2: for r = 0.045 (alpha 0.002025) the
        // exponent is 2^-1.0324 = 0.4887, 1.5^0.4887 = 1.2191 and so the result is 0.719; for r = 0.2 (alpha 0.04) 1.5^0.3211 - 0.5 = 0.639. (With the perceptual roughness in place of alpha it
        // would be 0.631 and 0.522: the surface would be over-occluded.)
        float alpha = perceptualRoughness * perceptualRoughness;
        Assert.Equal(expected, BsdfMath.SpecularOcclusion(1f, 0.5f, alpha), 1e-3f);
    }

    [Theory]
    [InlineData(-0.5f)]
    [InlineData(1.7f)]
    public void SpecularOcclusionStaysFiniteForAnOcclusionOutsideZeroToOne(float occlusion)
    {
        // An occlusion strength above 1 (which glTF does not allow, but a file can hold) makes the occlusion negative: the power of a negative number is NaN. It is kept in range instead.
        float result = BsdfMath.SpecularOcclusion(0.05f, occlusion, 0.1f);
        Assert.True(float.IsFinite(result));
        Assert.Equal(BsdfMath.SpecularOcclusion(0.05f, Math.Clamp(occlusion, 0f, 1f), 0.1f), result);
    }

    [Fact]
    public void TheTwinsDistributionAndVisibilityMatchTheirIndependentForms()
    {
        // D in its tangent form and V from Smith's Lambda function (BsdfReference) against the closed forms of the twin (and so of the shader).
        foreach (float alpha in new[] { 0.002025f, 0.01f, 0.09f, 0.25f, 0.64f, 1f })
        {
            foreach (float noh in new[] { 1f, 0.999f, 0.95f, 0.7f, 0.3f, 0.05f })
            {
                double expected = BsdfReference.D(noh, alpha);
                // The closed form in float loses up to a percent at the peak of a smooth lobe (alpha^2 - 1 rounds); the sine form (what evaluateBsdf uses) does not.
                Assert.True(Math.Abs(BsdfMath.DistributionGgx(noh, alpha) - expected) <= (1e-2 * expected) + 1e-6, $"D(noh {noh}, alpha {alpha}): {BsdfMath.DistributionGgx(noh, alpha)} vs {expected}");
                float sin2 = (float)(1.0 - ((double)noh * noh));
                Assert.True(Math.Abs(BsdfMath.DistributionGgxSin(noh, sin2, alpha) - expected) <= (1e-3 * expected) + 1e-6, $"D by the sine form (noh {noh}, alpha {alpha}): {BsdfMath.DistributionGgxSin(noh, sin2, alpha)} vs {expected}");
            }

            foreach (float nov in new[] { 1f, 0.7f, 0.3f, 0.05f })
            {
                foreach (float nol in new[] { 1f, 0.6f, 0.2f, 0.02f })
                {
                    double expected = BsdfReference.V(nov, nol, alpha);
                    Assert.True(Math.Abs(BsdfMath.VisibilitySmithGgx(nov, nol, alpha) - expected) <= 1e-4 * expected, $"V(nov {nov}, nol {nol}, alpha {alpha}): {BsdfMath.VisibilitySmithGgx(nov, nol, alpha)} vs {expected}");
                }
            }
        }
    }

    [Theory]
    [InlineData(0.05f, 0.05f)]
    [InlineData(0.5f, 0.1f)]
    [InlineData(0.9f, 0.3f)]
    [InlineData(0.15f, 0.6f)]
    [InlineData(0.6f, 1f)]
    [InlineData(1f, 0.75f)]
    public void TheDfgTableAgreesWithAnIndependentIntegrationOfTheLobe(float nov, float roughness)
    {
        // A and B from the importance-sampled twin, and the albedo f0 * A + f90 * B they give for a few Fresnel values, against the half-vector quadrature of BsdfReference (its own D, V and Fresnel).
        float alpha = MathF.Max(roughness * roughness, BsdfMath.MinAlpha);
        (double a, double b) = BsdfMath.IntegrateDfg(nov, roughness, DfgLut.SampleCount);
        foreach ((double f0, double f90) in new[] { (1.0, 1.0), (0.04, 1.0), (0.5, 1.0), (0.3, 0.6) })
        {
            double expected = BsdfReference.SpecularAlbedo(f0, f90, nov, alpha);
            Assert.True(Math.Abs((f0 * a) + (f90 * b) - expected) <= 0.006, $"nov {nov}, roughness {roughness}, f0 {f0}, f90 {f90}: {(f0 * a) + (f90 * b)} vs {expected}");
        }
    }

    [Fact]
    public void AnF90BelowOneLowersTheFresnelTheSplitSumAndTheAverageAndOneIsTheOldBehavior()
    {
        var f0 = new Vector3(0.04f);
        Assert.Equal(0.04f, BsdfMath.FresnelSchlick(f0, 0.5f, 1f).X, 1e-6f);
        Assert.Equal(0.5f, BsdfMath.FresnelSchlick(f0, 0.5f, 0f).X, 1e-6f);
        Assert.Equal(1f, BsdfMath.FresnelSchlick(f0, 1f, 0f).X, 1e-6f);

        // f0 * A + f90 * B and Favg = f0 + (f90 - f0) / 21.
        var one = new BsdfSurface(Vector3.Zero, f0, 0.5f);
        var half = new BsdfSurface(Vector3.Zero, f0, 0.5f, F90: 0.5f);
        BsdfEnergy a = BsdfMath.Energy(one, new BsdfLookups(0.6f, 0.2f), multipleScattering: false);
        BsdfEnergy b = BsdfMath.Energy(half, new BsdfLookups(0.6f, 0.2f), multipleScattering: false);
        Assert.Equal((0.04f * 0.6f) + 0.2f, a.SpecularAlbedo.X, 1e-6f);
        Assert.Equal((0.04f * 0.6f) + (0.5f * 0.2f), b.SpecularAlbedo.X, 1e-6f);

        BsdfEnergy compensated = BsdfMath.Energy(half, new BsdfLookups(0.6f, 0.2f), multipleScattering: true);
        float favg = 0.04f + ((0.5f - 0.04f) / 21f);
        float ems = 0.2f;
        Assert.Equal(1f + (ems * favg / (1f - (favg * ems))), compensated.SpecularScale.X, 1e-6f);

        // A material that does not say anything about f90 has it at 1: the surface of a metallic-roughness material.
        Assert.Equal(1f, BsdfMath.MakeSurface(Vector3.One, 0.5f, 0.5f).F90);
    }

    [Fact]
    public void ATangentFrameIsCarriedByTheAnglesAndDoesNotChangeTheIsotropicValue()
    {
        BsdfSurface plain = BsdfMath.MakeSurface(new Vector3(0.7f, 0.5f, 0.3f), 0.5f, 0.4f);
        BsdfSurface framed = plain with { Tangent = Vector3.UnitX, Bitangent = Vector3.UnitZ };
        BsdfEnergy energy = BsdfMath.Energy(plain, new BsdfLookups(0.7f, 0.1f), multipleScattering: true);
        Vector3 n = Vector3.UnitY;
        var v = Vector3.Normalize(new Vector3(0.3f, 0.8f, 0.5f));
        var l = Vector3.Normalize(new Vector3(-0.5f, 0.7f, 0.2f));

        BsdfAngles angles = BsdfMath.Angles(framed, n, v, l);
        var h = Vector3.Normalize(l + v);

        Assert.Equal(v.X, angles.ToV, 1e-6f);
        Assert.Equal(v.Z, angles.BoV, 1e-6f);
        Assert.Equal(l.X, angles.ToL, 1e-6f);
        Assert.Equal(h.Z, angles.BoH, 1e-6f);
        Assert.Equal(0f, BsdfMath.Angles(plain, n, v, l).ToH);
        Assert.Equal(BsdfMath.Evaluate(plain, energy, n, v, l), BsdfMath.Evaluate(framed, energy, n, v, l));
    }

    [Fact]
    public void TheDominantDirectionIsTheMirrorDirectionForASmoothSurfaceAndTheNormalForARoughOne()
    {
        Vector3 n = Vector3.UnitY;
        var r = Vector3.Normalize(new Vector3(1, 0.2f, 0));
        Assert.True(Vector3.Distance(r, BsdfMath.DominantDirection(n, r, 0.01f)) < 0.01f);
        Assert.True(Vector3.Distance(n, BsdfMath.DominantDirection(n, r, 1f)) < 0.01f);
    }

    [Fact]
    public void TheCpuTableLookupInterpolatesBetweenTexelCenters()
    {
        int size = 8;
        float[] table = new float[size * size * 2];
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                table[(((y * size) + x) * 2)] = x / (float)(size - 1);
                table[(((y * size) + x) * 2) + 1] = y / (float)(size - 1);
            }
        }

        // The table holds its own coordinates, so a lookup returns the coordinates asked for (the texel x holds the value x / (size - 1)).
        (float a, float b) = BsdfMath.LookupDfg(table, size, 0.37f, 0.81f);
        Assert.Equal(0.37f, a, 1e-5f);
        Assert.Equal(0.81f, b, 1e-5f);
        (a, b) = BsdfMath.LookupDfg(table, size, 1f, 0f);
        Assert.Equal(1f, a, 1e-6f);
        Assert.Equal(0f, b, 1e-6f);
    }
}

/// <summary>The DFG table the renderer generates on the GPU (<c>dfg.slang</c>) against its CPU twin, and how the renderers of a device share it.</summary>
public class DfgTableGpuTests(GpuFixture gpu) : GpuTest(gpu)
{
    private static readonly string s_shaderCache = Path.Combine(Path.GetTempPath(), "weft-test-shader-cache");

    /// <summary>The table's texels as floats, A and B per texel (the red and green of the RGBA16F image).</summary>
    internal static float[] ReadTable(GraphicsDevice device, GpuImage image)
    {
        byte[] bytes = device.ReadImage(image, ImageState.ShaderRead);
        var halves = MemoryMarshal.Cast<byte, Half>(bytes);
        float[] result = new float[halves.Length / 2];
        for (int i = 0; i < result.Length / 2; i++)
        {
            result[i * 2] = (float)halves[i * 4];
            result[(i * 2) + 1] = (float)halves[(i * 4) + 1];
        }

        return result;
    }

    [Fact]
    public void TheGpuTableMatchesTheCpuIntegrationTexelByTexel()
    {
        using DfgLut lut = DfgLut.Acquire(Device, ShaderLibrary.Standard(s_shaderCache));
        float[] gpuTable = ReadTable(Device, lut.Image);
        float[] cpuTable = BsdfMath.BuildDfgTable(DfgLut.Size, DfgLut.SampleCount);

        Assert.Equal(PixelFormat.R16G16B16A16Sfloat, lut.Image.Format);
        Assert.Equal(DfgLut.Size * DfgLut.Size * 2, gpuTable.Length);
        float worst = 0f;
        double sum = 0;
        for (int i = 0; i < gpuTable.Length; i++)
        {
            float difference = MathF.Abs(gpuTable[i] - cpuTable[i]);
            worst = MathF.Max(worst, difference);
            sum += difference;
        }

        // The GPU adds 2048 float terms per texel and stores half floats (a half has 11 bits: 0.0005 near 1, less below); the CPU adds doubles. They agree to the half's rounding and the GPU's trigonometry (the worst texel is 0.0006 on Mesa's software rasterizer and 0.0011 on a discrete GPU).
        Assert.True(worst <= 0.002f, $"the worst texel differs by {worst}");
        Assert.True(sum / gpuTable.Length <= 0.0003, $"the mean difference is {sum / gpuTable.Length}");

        // It is a table of albedos: none above 1, and the corner NoV = 1, roughness ~ 0 reflects everything.
        Assert.All(gpuTable, v => Assert.InRange(v, 0f, 1.002f));
        float a = gpuTable[0 + ((0 * DfgLut.Size) + (DfgLut.Size - 1)) * 2];
        float b = gpuTable[1 + ((0 * DfgLut.Size) + (DfgLut.Size - 1)) * 2];
        Assert.InRange(a + b, 0.97f, 1.003f);
    }

    [Fact]
    public void TheRenderersOfADeviceShareOneTableAndTheLastOneFreesIt()
    {
        ShaderLibrary shaders = ShaderLibrary.Standard(s_shaderCache);
        int before = Device.Bindless.SampledImageCount;

        DfgLut first = DfgLut.Acquire(Device, shaders);
        DfgLut second = DfgLut.Acquire(Device, shaders);
        Assert.Same(first.Image, second.Image);
        Assert.Equal(first.TextureIndex, second.TextureIndex);
        Assert.Equal(first.SamplerIndex, second.SamplerIndex);
        Assert.Equal(before + 1, Device.Bindless.SampledImageCount);

        first.Dispose();
        first.Dispose(); // twice is harmless
        Assert.Equal(before + 1, Device.Bindless.SampledImageCount);
        Assert.NotEqual(0u, second.TextureIndex);

        second.Dispose();
        Assert.Equal(before, Device.Bindless.SampledImageCount);

        // A new renderer generates it again.
        using DfgLut again = DfgLut.Acquire(Device, shaders);
        Assert.Equal(before + 1, Device.Bindless.SampledImageCount);
        Assert.InRange(ReadTable(Device, again.Image)[0], 0f, 1f);
    }

    [Fact]
    public void TheTableIsMadeWithItsStorageFormatDeclaredSoNoOptionalDeviceFeatureIsNeeded()
    {
        NativeRequirements.Require(typeof(Weft.Native.Slang.Slang).Assembly, "slang_c");
        var spirv = new ShaderCompiler(new ShaderCompilerOptions { Backend = ShaderBackend.Spirv, SearchPaths = [ShaderFiles.Directory()] }).CompileFile(Path.Combine(ShaderFiles.Directory(), "dfg.slang")).Spirv("generateDfg");
        uint[] words = [.. MemoryMarshal.Cast<byte, uint>(spirv)];

        // The capabilities are the OpCapability instructions (opcode 17) at the start; the formats are in OpTypeImage (opcode 25), whose last-but-one operand is the image format (Rgba16f is 2).
        var capabilities = new List<uint>();
        var formats = new List<uint>();
        for (int i = 5; i < words.Length; i += (int)(words[i] >> 16))
        {
            uint opcode = words[i] & 0xFFFF;
            if (opcode == 17)
            {
                capabilities.Add(words[i + 1]);
            }
            else if (opcode == 25)
            {
                formats.Add(words[i + 8]);
            }
        }

        Assert.DoesNotContain(56u, capabilities); // StorageImageWriteWithoutFormat
        Assert.DoesNotContain(55u, capabilities); // StorageImageReadWithoutFormat
        Assert.Contains(2u, formats);             // Rgba16f
    }

    [Fact]
    public void AShaderThatDoesNotCompileLeavesNothingAllocatedAndAGoodOneWorksAfterwards()
    {
        NativeRequirements.Require(typeof(Weft.Native.Slang.Slang).Assembly, "slang_c");
        string folder = Directory.CreateTempSubdirectory("weft-dfg").FullName;
        try
        {
            foreach (string file in Directory.GetFiles(ShaderFiles.Directory(), "*.slang"))
            {
                File.Copy(file, Path.Combine(folder, Path.GetFileName(file)));
            }

            File.AppendAllText(Path.Combine(folder, "dfg.slang"), "\nthis is not slang;\n");
            var files = new Weft.Content.FileSystem.VirtualFileSystem();
            files.Mount("shaders://", new Weft.Content.FileSystem.DirectorySource(folder));
            int before = Device.Bindless.SampledImageCount;

            Assert.ThrowsAny<Exception>(() => DfgLut.Acquire(Device, new ShaderLibrary(files)));

            Assert.Equal(before, Device.Bindless.SampledImageCount);
            using DfgLut good = DfgLut.Acquire(Device, ShaderLibrary.Standard(s_shaderCache));
            Assert.Equal(before + 1, Device.Bindless.SampledImageCount);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void EditingTheTablesShaderGeneratesTheTableAgainAndABrokenEditKeepsTheOldOne()
    {
        NativeRequirements.Require(typeof(Weft.Native.Slang.Slang).Assembly, "slang_c");
        string folder = Directory.CreateTempSubdirectory("weft-dfg-reload").FullName;
        try
        {
            foreach (string file in Directory.GetFiles(ShaderFiles.Directory(), "*.slang"))
            {
                File.Copy(file, Path.Combine(folder, Path.GetFileName(file)));
            }

            var files = new Weft.Content.FileSystem.VirtualFileSystem();
            files.Mount("shaders://", new Weft.Content.FileSystem.DirectorySource(folder));
            var library = new ShaderLibrary(files);
            using DfgLut lut = DfgLut.Acquire(Device, library);
            float[] before = ReadTable(Device, lut.Image);
            string path = Path.Combine(folder, "dfg.slang");
            string original = File.ReadAllText(path);

            // An edit that makes every texel (0.25, 0.5).
            File.WriteAllText(path, original.Replace("float4(dfg, sheen, 0.0)", "float4(0.25, 0.5, 0.0, 0.0)", StringComparison.Ordinal));
            library.NotifyChanged(["shaders://dfg.slang"]);
            float[] edited = ReadTable(Device, lut.Image);
            Assert.All(edited.Where((_, i) => i % 2 == 0), v => Assert.Equal(0.25f, v));
            Assert.All(edited.Where((_, i) => i % 2 == 1), v => Assert.Equal(0.5f, v));
            Assert.Empty(library.Errors);

            // One that does not compile: the error is reported and the table is as it was.
            File.WriteAllText(path, original + "\nthis is not slang;\n");
            library.NotifyChanged(["shaders://dfg.slang"]);
            Assert.Single(library.Errors);
            Assert.Equal(edited, ReadTable(Device, lut.Image));

            // Restored: the real table again, and the error is gone.
            File.WriteAllText(path, original);
            library.NotifyChanged(["shaders://dfg.slang"]);
            Assert.Empty(library.Errors);
            float[] restored = ReadTable(Device, lut.Image);
            Assert.Equal(before.Length, restored.Length);
            Assert.True(Enumerable.Range(0, before.Length).All(i => MathF.Abs(before[i] - restored[i]) <= 1e-6f), "the table is what it was");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void TheCommonSlangTableSizeIsTheOneTheRendererGenerates()
    {
        string common = File.ReadAllText(Path.Combine(ShaderFiles.Directory(), "common.slang"));
        Assert.Contains($"DFG_SIZE = {DfgLut.Size};", common, StringComparison.Ordinal);
    }
}
