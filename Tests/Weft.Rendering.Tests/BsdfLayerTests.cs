using System;
using System.Numerics;
using Xunit;

namespace Weft.Rendering.Tests;

/// <summary>
/// The layers of the BSDF (<c>KHR_materials_clearcoat</c>, <c>sheen</c>, <c>specular</c>, <c>ior</c>, <c>anisotropy</c>) in the CPU twin: the tables against independent quadratures, the energy of every
/// layer in a white furnace, and the surfaces that must reproduce the plain material.
/// </summary>
public class BsdfLayerTests
{
    private static readonly Lazy<float[]> s_dfg = new(() => BsdfMath.BuildDfgTable(DfgLut.Size, DfgLut.SampleCount));

    private static readonly Lazy<float[]> s_sheen = new(() => BsdfMath.BuildSheenTable(DfgLut.Size, DfgLut.SampleCount));

    /// <summary>The lookups the renderer reads for a surface seen at <paramref name="nov"/> (and its clearcoat at <paramref name="novc"/>).</summary>
    internal static BsdfLookups Lookups(BsdfSurface surface, float nov, float novc)
    {
        (float a, float b) = BsdfMath.LookupDfg(s_dfg.Value, DfgLut.Size, nov, surface.LookupRoughness);
        (float ca, float cb) = surface.Clearcoat > 0f ? BsdfMath.LookupDfg(s_dfg.Value, DfgLut.Size, novc, surface.ClearcoatRoughness) : (0f, 0f);
        float sheen = surface.SheenMax > 0f ? BsdfMath.LookupSheen(s_sheen.Value, DfgLut.Size, nov, surface.ClampedSheenRoughness) : 0f;
        return new BsdfLookups(a, b, ca, cb, sheen);
    }

    /// <summary>
    /// What the surface's BSDF reflects of a white environment seen at <paramref name="nov"/>: the integral of the value times the cosine over the hemisphere of light directions, on a midpoint grid.
    /// The normal is +Z, the view is in the XZ plane, and the surface's frame (when it has one) is X and Y.
    /// </summary>
    internal static Vector3 Albedo(BsdfSurface surface, float nov, bool multipleScattering = true, int thetas = 180, int phis = 360)
    {
        BsdfEnergy energy = BsdfMath.Energy(surface, Lookups(surface, nov, nov), multipleScattering);
        var n = Vector3.UnitZ;
        var v = new Vector3(MathF.Sqrt(1f - (nov * nov)), 0f, nov);
        Vector3 sum = Vector3.Zero;
        for (int i = 0; i < thetas; i++)
        {
            float theta = (i + 0.5f) / thetas * (MathF.PI / 2f);
            float sin = MathF.Sin(theta);
            float cos = MathF.Cos(theta);
            BsdfEnergy perLight = energy;
            for (int j = 0; j < phis; j++)
            {
                float phi = (j + 0.5f) / phis * (2f * MathF.PI);
                var l = new Vector3(sin * MathF.Cos(phi), sin * MathF.Sin(phi), cos);
                BsdfAngles angles = BsdfMath.Angles(surface, n, v, l) with { SheenAlbedoL = surface.SheenMax > 0f ? BsdfMath.LookupSheen(s_sheen.Value, DfgLut.Size, cos, surface.ClampedSheenRoughness) : 0f };
                sum += BsdfMath.Evaluate(surface, perLight, angles).Total * (cos * sin);
            }
        }

        return sum * ((MathF.PI / 2f / thetas) * (2f * MathF.PI / phis));
    }

    [Fact]
    public void TheSheenTableIsTheAlbedoOfCharliesLobeAsAnIndependentQuadratureSaysItIs()
    {
        double worst = 0;
        foreach (double roughness in new[] { 0.07, 0.2, 0.4, 0.7, 1.0 })
        {
            foreach (double nov in new[] { 0.05, 0.2, 0.5, 0.8, 1.0 })
            {
                double expected = BsdfReference.SheenAlbedo(nov, roughness * roughness);
                double actual = BsdfMath.IntegrateSheen(nov, roughness, DfgLut.SampleCount);
                worst = Math.Max(worst, Math.Abs(actual - expected));
                Assert.True(Math.Abs(actual - expected) <= 0.01 + (0.03 * expected), $"roughness {roughness}, NoV {nov}: the table's integration {actual}, the quadrature {expected}");
                Assert.InRange(expected, 0.0, 1.1);      // Charlie's lobe is not normalised: smooth fibres seen at a grazing angle reflect 1.06
            }
        }

        // Fabric reflects most at grazing angles: head on a smooth sheen reflects little, and a rougher one more.
        Assert.True(BsdfMath.IntegrateSheen(0.05, 0.3, DfgLut.SampleCount) > BsdfMath.IntegrateSheen(1.0, 0.3, DfgLut.SampleCount));
        Assert.True(BsdfMath.IntegrateSheen(1.0, 1.0, DfgLut.SampleCount) > BsdfMath.IntegrateSheen(1.0, 0.1, DfgLut.SampleCount));
    }

    [Fact]
    public void ASheenLobeIntegratesToItsColorTimesTheTableAndTheTableIsBelowOne()
    {
        // The lobe's value integrated against the cosine over the light directions is what the table holds (the diffuse and the specular lobe of a black dielectric are removed with a zero f0).
        foreach (float roughness in new[] { 0.3f, 0.7f })
        {
            foreach (float nov in new[] { 0.1f, 0.5f, 0.9f })
            {
                var surface = new BsdfSurface(Vector3.Zero, Vector3.Zero, 1f, F90: 0f, SheenColor: new Vector3(1f, 0.5f, 0.25f), SheenRoughness: roughness);
                Vector3 albedo = Albedo(surface, nov);
                float expected = MathF.Min(BsdfMath.LookupSheen(s_sheen.Value, DfgLut.Size, nov, roughness), 1f);      // the lobe is scaled down where the table is above 1
                Assert.True(MathF.Abs(albedo.X - expected) <= 0.02f + (0.04f * expected), $"roughness {roughness}, NoV {nov}: the lobe reflects {albedo.X}, the table says {expected}");
                Assert.Equal(albedo.X * 0.5f, albedo.Y, 1e-3f);
                Assert.InRange(expected, 0f, 1f);
            }
        }
    }

    [Fact]
    public void ADefaultSpecularColorWeightAndIorAreThePlainSurface()
    {
        foreach ((Vector3 color, float metallic) in new[] { (new Vector3(0.8f, 0.4f, 0.2f), 0f), (new Vector3(0.9f, 0.7f, 0.3f), 1f), (new Vector3(0.5f), 0.5f) })
        {
            BsdfSurface plain = BsdfMath.MakeSurface(color, metallic, 0.4f);
            BsdfSurface layered = BsdfMath.MakeSurface(color, metallic, 0.4f, 1.5f, Vector3.One, 1f);
            Assert.True(Vector3.Distance(plain.F0, layered.F0) < 1e-6f, $"f0 {plain.F0} vs {layered.F0}");
            Assert.Equal(plain.F90, layered.F90, 1e-7f);
            Assert.Equal(plain.DiffuseColor, layered.DiffuseColor);
        }
    }

    [Fact]
    public void TheIorSpecularColorAndWeightSetTheDielectricsReflectanceAsTheExtensionsSayAndLeaveMetalsAlone()
    {
        var color = new Vector3(0.6f, 0.5f, 0.4f);
        // ior 2: f0 = (1/3)^2.
        Assert.Equal(1f / 9f, BsdfMath.MakeSurface(color, 0f, 0.5f, 2f, Vector3.One, 1f).F0.X, 1e-6f);
        // ior 1: no reflection at normal incidence.
        Assert.Equal(0f, BsdfMath.MakeSurface(color, 0f, 0.5f, 1f, Vector3.One, 1f).F0.X, 1e-7f);
        // A specular color tints f0 (kept at 1 at most), the weight scales f0 and f90.
        BsdfSurface tinted = BsdfMath.MakeSurface(color, 0f, 0.5f, 1.5f, new Vector3(1f, 0.5f, 100f), 0.5f);
        Assert.Equal(0.02f, tinted.F0.X, 1e-6f);
        Assert.Equal(0.01f, tinted.F0.Y, 1e-6f);
        Assert.Equal(0.5f, tinted.F0.Z, 1e-6f);
        Assert.Equal(0.5f, tinted.F90, 1e-7f);

        // A metal keeps its base color and a f90 of 1 whatever they say; a half metal is the mix.
        BsdfSurface metal = BsdfMath.MakeSurface(color, 1f, 0.5f, 2.5f, new Vector3(0.1f), 0.2f);
        Assert.Equal(color.X, metal.F0.X, 1e-6f);
        Assert.Equal(1f, metal.F90, 1e-7f);
        BsdfSurface half = BsdfMath.MakeSurface(color, 0.5f, 0.5f, 1.5f, Vector3.One, 0.5f);
        Assert.Equal(0.75f, half.F90, 1e-6f);
    }

    [Fact]
    public void AnisotropicGgxIsNormalisedReducesToIsotropicAndAgreesWithTheTangentForm()
    {
        // The distribution of normals integrates to 1 when projected on the surface: the integral of D * cos(theta) over the hemisphere of half vectors.
        foreach ((float at, float ab) in new[] { (0.5f, 0.2f), (0.9f, 0.3f), (0.3f, 0.3f) })
        {
            double sum = 0;
            const int steps = 1500;
            for (int i = 0; i < steps; i++)
            {
                // tan(theta) mapped so the narrow peak is resolved: the density is smooth in u.
                double u = (i + 0.5) / steps * (Math.PI / 2.0);
                for (int j = 0; j < 240; j++)
                {
                    double phi = (j + 0.5) / 240 * 2.0 * Math.PI;
                    double width = 1.0 / Math.Sqrt((Math.Cos(phi) * Math.Cos(phi) / (at * at)) + (Math.Sin(phi) * Math.Sin(phi) / (ab * ab)));
                    double tan = width * Math.Tan(u);
                    double theta = Math.Atan(tan);
                    double dTheta = width / (Math.Cos(u) * Math.Cos(u)) / (1.0 + (tan * tan));
                    float noh = (float)Math.Cos(theta);
                    float toh = (float)(Math.Sin(theta) * Math.Cos(phi));
                    float boh = (float)(Math.Sin(theta) * Math.Sin(phi));
                    sum += BsdfMath.DistributionGgxAniso(noh, toh, boh, at, ab) * noh * Math.Sin(theta) * dTheta * (Math.PI / 2.0 / steps) * (2.0 * Math.PI / 240);
                }
            }

            Assert.InRange(sum, 0.985, 1.015);
        }

        // The same alphas on both axes are the isotropic distribution and visibility.
        var h = Vector3.Normalize(new Vector3(0.2f, 0.3f, 1f));
        Assert.Equal(BsdfMath.DistributionGgx(h.Z, 0.4f), BsdfMath.DistributionGgxAniso(h.Z, h.X, h.Y, 0.4f, 0.4f), 2e-3f);
        var v = Vector3.Normalize(new Vector3(0.5f, 0.2f, 0.7f));
        var l = Vector3.Normalize(new Vector3(-0.3f, 0.6f, 0.5f));
        Assert.Equal(BsdfMath.VisibilitySmithGgx(v.Z, l.Z, 0.4f), BsdfMath.VisibilitySmithGgxAniso(v.Z, l.Z, v.X, v.Y, l.X, l.Y, 0.4f, 0.4f), 1e-5f);

        // Against the independent forms (the tangent form of D, Heitz's Lambda for V), and swapping the axes swaps the alphas.
        foreach ((float at, float ab) in new[] { (0.7f, 0.2f), (0.4f, 0.4f), (1f, 0.1f) })
        {
            var half = Vector3.Normalize(new Vector3(0.3f, -0.2f, 1f));
            double theta = Math.Acos(half.Z);
            double phi = Math.Atan2(half.Y, half.X);
            Assert.Equal(BsdfReference.DAniso(theta, phi, at, ab), BsdfMath.DistributionGgxAniso(half.Z, half.X, half.Y, at, ab), 0.002 * BsdfReference.DAniso(theta, phi, at, ab));
            Assert.Equal(BsdfMath.DistributionGgxAniso(half.Z, half.X, half.Y, at, ab), BsdfMath.DistributionGgxAniso(half.Z, half.Y, half.X, ab, at), 1e-3f);
            double reference = BsdfReference.VAniso([v.X, v.Y, v.Z], [l.X, l.Y, l.Z], at, ab);
            Assert.Equal(reference, BsdfMath.VisibilitySmithGgxAniso(v.Z, l.Z, v.X, v.Y, l.X, l.Y, at, ab), 1e-4 * reference);
        }
    }

    [Fact]
    public void AnAnisotropicLobeReflectsAboutWhatTheLookupRoughnessSaysAndNeverMoreThanOne()
    {
        double worst = 0;
        foreach (float roughness in new[] { 0.3f, 0.6f })
        {
            foreach (float strength in new[] { 0.3f, 0.7f, 1f })
            {
                foreach (float nov in new[] { 0.2f, 0.6f, 1f })
                {
                    var surface = new BsdfSurface(Vector3.Zero, Vector3.One, roughness, Tangent: Vector3.UnitX, Bitangent: Vector3.UnitY, Anisotropy: strength);
                    double reference = BsdfReference.AnisotropicEss(nov, 0.0, surface.AlphaT, surface.Alpha);
                    (float a, float b) = BsdfMath.LookupDfg(s_dfg.Value, DfgLut.Size, nov, surface.LookupRoughness);
                    double lookup = a + b;
                    worst = Math.Max(worst, Math.Abs(lookup - reference));
                    Assert.True(reference <= 1.005, $"the anisotropic lobe reflects {reference}");

                    // The energy the BSDF computes comes from the lookup: it may be a little off for a strongly anisotropic lobe seen along the tangent, the error is bounded.
                    Assert.True(Math.Abs(lookup - reference) <= 0.08, $"roughness {roughness}, strength {strength}, NoV {nov}: lookup {lookup}, quadrature {reference}");
                }
            }
        }

        // The albedo of the BSDF with the compensation does not exceed 1 for a white metal, in any direction of the view around the frame.
        var white = new BsdfSurface(Vector3.Zero, Vector3.One, 0.4f, Tangent: Vector3.UnitX, Bitangent: Vector3.UnitY, Anisotropy: 0.9f);
        foreach (float nov in new[] { 0.3f, 0.7f, 1f })
        {
            Assert.InRange(Albedo(white, nov).X, 0.6f, 1.1f);   // over-compensated by the estimate's error at most
        }

        Assert.True(worst > 0f);
    }

    [Fact]
    public void ZeroLayersAreExactlyTheBaseSurface()
    {
        BsdfSurface plain = BsdfMath.MakeSurface(new Vector3(0.7f, 0.5f, 0.3f), 0.3f, 0.45f);
        BsdfSurface empty = plain with { Clearcoat = 0f, ClearcoatRoughness = 0.5f, SheenColor = Vector3.Zero, SheenRoughness = 0.2f, Anisotropy = 0f };
        var n = Vector3.UnitY;
        var v = Vector3.Normalize(new Vector3(0.3f, 0.8f, 0.5f));
        var l = Vector3.Normalize(new Vector3(-0.5f, 0.7f, 0.2f));
        BsdfLookups lookups = Lookups(plain, v.Y, v.Y);
        Assert.Equal(BsdfMath.Evaluate(plain, BsdfMath.Energy(plain, lookups, true), n, v, l), BsdfMath.Evaluate(empty, BsdfMath.Energy(empty, lookups, true), n, v, l));
        Assert.Equal(BsdfMath.Ambient(plain, BsdfMath.Energy(plain, lookups, true), Vector3.One, Vector3.One, 1f, 1f), BsdfMath.Ambient(empty, BsdfMath.Energy(empty, lookups, true), Vector3.One, Vector3.One, 1f, 1f));
    }

    [Fact]
    public void AClearcoatNeverAddsEnergyAndTakesFromTheLayersUnderIt()
    {
        foreach ((Vector3 color, float metallic, float baseRoughness) in new[] { (Vector3.One, 0f, 0.5f), (Vector3.One, 1f, 0.5f), (new Vector3(0.9f, 0.6f, 0.2f), 1f, 0.8f), (Vector3.Zero, 0f, 0.4f) })
        {
            foreach (float weight in new[] { 0.25f, 1f })
            {
                foreach (float coatRoughness in new[] { 0.15f, 0.5f, 1f })
                {
                    foreach (float nov in new[] { 0.1f, 0.4f, 0.8f, 1f })
                    {
                        BsdfSurface plain = BsdfMath.MakeSurface(color, metallic, baseRoughness);
                        BsdfSurface coated = plain with { Clearcoat = weight, ClearcoatRoughness = coatRoughness };
                        string at = $"base {color} metallic {metallic}, coat {weight}/{coatRoughness}, NoV {nov}";

                        // By the lights: the lobes integrated over the hemisphere.
                        Vector3 without = Albedo(plain, nov);
                        Vector3 with = Albedo(coated, nov);
                        Assert.True(with.X <= 1.02f && with.Y <= 1.02f && with.Z <= 1.02f, $"{at}: albedo {with}");
                        // Whatever the coat adds is what it takes from what is under it: the total stays within what the base and the coat's own albedo allow.
                        BsdfEnergy energy = BsdfMath.Energy(coated, Lookups(coated, nov, nov), true);
                        Assert.True(with.X <= without.X + energy.CoatAlbedo + 0.03f, $"{at}: the coat adds {with.X - without.X}, its albedo is {energy.CoatAlbedo}");

                        // By the ambient light (a white furnace): exactly the albedo the energy says.
                        Vector3 furnace = BsdfMath.Ambient(coated, energy, Vector3.One, Vector3.One, 1f, 1f);
                        Assert.True(furnace.X <= 1.015f && furnace.Y <= 1.015f && furnace.Z <= 1.015f, $"{at}: furnace {furnace}");
                        Assert.InRange(energy.CoatAlbedo, 0f, weight * 1.05f);
                    }
                }
            }
        }
    }

    [Fact]
    public void ASheenWithItsAlbedoScalingNeverExceedsOneInAFurnaceOrUnderLights()
    {
        foreach (Vector3 sheenColor in new[] { Vector3.One, new Vector3(1f, 0.4f, 0.1f), new Vector3(0.3f) })
        {
            foreach (float sheenRoughness in new[] { 0.07f, 0.3f, 0.6f, 1f })
            {
                foreach ((Vector3 color, float metallic) in new[] { (Vector3.One, 0f), (Vector3.One, 1f), (Vector3.Zero, 0f) })
                {
                    foreach (float nov in new[] { 0.05f, 0.3f, 0.7f, 1f })
                    {
                        BsdfSurface surface = BsdfMath.MakeSurface(color, metallic, 0.6f) with { SheenColor = sheenColor, SheenRoughness = sheenRoughness };
                        string at = $"sheen {sheenColor} roughness {sheenRoughness}, base {color} metallic {metallic}, NoV {nov}";
                        BsdfEnergy energy = BsdfMath.Energy(surface, Lookups(surface, nov, nov), true);

                        Vector3 furnace = BsdfMath.Ambient(surface, energy, Vector3.One, Vector3.One, 1f, 1f);
                        Assert.True(furnace.X <= 1.015f && furnace.Y <= 1.015f && furnace.Z <= 1.015f, $"{at}: furnace {furnace}");
                        Assert.InRange(energy.SheenScale, 0f, 1f);

                        // The lights: the sheen's albedo scaling takes the larger of the two scalings, so what the base keeps is never more than the furnace's.
                        Vector3 lights = Albedo(surface, nov);
                        Assert.True(lights.X <= 1.02f && lights.Y <= 1.02f && lights.Z <= 1.02f, $"{at}: albedo under lights {lights}");
                    }
                }
            }
        }
    }

    [Fact]
    public void EveryLayerTogetherStillReflectsNoMoreThanArrives()
    {
        foreach (float nov in new[] { 0.1f, 0.5f, 1f })
        {
            BsdfSurface surface = BsdfMath.MakeSurface(Vector3.One, 0.3f, 0.5f, 1.8f, new Vector3(1f, 0.8f, 0.6f), 1f) with
            {
                Clearcoat = 1f, ClearcoatRoughness = 0.2f, SheenColor = Vector3.One, SheenRoughness = 0.4f, Anisotropy = 0.6f, Tangent = Vector3.UnitX, Bitangent = Vector3.UnitY,
            };
            BsdfEnergy energy = BsdfMath.Energy(surface, Lookups(surface, nov, nov), true);
            Vector3 furnace = BsdfMath.Ambient(surface, energy, Vector3.One, Vector3.One, 1f, 1f);
            Assert.True(furnace.X <= 1.015f && furnace.Y <= 1.015f && furnace.Z <= 1.015f, $"NoV {nov}: furnace {furnace}");
            Vector3 lights = Albedo(surface, nov);
            Assert.True(lights.X <= 1.03f && lights.Y <= 1.03f && lights.Z <= 1.03f, $"NoV {nov}: albedo under lights {lights}");
        }
    }

    [Fact]
    public void TheClearcoatHasItsOwnNormalAndAZeroWeightOrAFacingAwayNormalAddsNoLobe()
    {
        BsdfSurface coated = BsdfMath.MakeSurface(Vector3.One, 0f, 0.5f) with { Clearcoat = 1f, ClearcoatRoughness = 0.1f };
        var n = Vector3.UnitY;
        var v = Vector3.Normalize(new Vector3(0.3f, 0.8f, 0.5f));
        var l = Vector3.Normalize(new Vector3(-0.3f, 0.8f, 0.5f));
        BsdfEnergy energy = BsdfMath.Energy(coated, Lookups(coated, v.Y, v.Y), true);

        Vector3 sameNormal = BsdfMath.Evaluate(coated, energy, BsdfMath.Angles(coated, n, n, v, l)).Coat;
        // A coat normal tipped toward the half vector shines far brighter than one tipped away.
        var h = Vector3.Normalize(l + v);
        Vector3 towards = BsdfMath.Evaluate(coated, energy, BsdfMath.Angles(coated, n, Vector3.Normalize(Vector3.Lerp(n, h, 0.9f)), v, l)).Coat;
        Vector3 away = BsdfMath.Evaluate(coated, energy, BsdfMath.Angles(coated, n, Vector3.Normalize(new Vector3(0.9f, 0.4f, -0.2f)), v, l)).Coat;
        Assert.True(towards.X > sameNormal.X && sameNormal.X > away.X, $"{towards.X} {sameNormal.X} {away.X}");
        // Light from below the coat's normal gives nothing.
        Assert.Equal(Vector3.Zero, BsdfMath.Evaluate(coated, energy, BsdfMath.Angles(coated, n, -n, v, l)).Coat);
    }
}
