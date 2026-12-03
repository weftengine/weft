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
                sum += BsdfMath.Evaluate(surface, perLight, angles).Lit(cos, angles.CoatNoL) * sin;
            }
        }

        return sum * ((MathF.PI / 2f / thetas) * (2f * MathF.PI / phis));
    }

    [Fact]
    public void TheSheenTableIsTheAlbedoOfCharliesLobeAsAnIndependentQuadratureSaysItIs()
    {
        double worst = 0;
        foreach (double roughness in new[] { 0.07, 0.1, 0.15, 0.2, 0.4, 0.7, 1.0 })
        {
            foreach (double nov in new[] { 0.05, 0.2, 0.5, 0.8, 1.0 })
            {
                double expected = BsdfReference.SheenAlbedo(nov, roughness * roughness);
                double actual = BsdfMath.IntegrateSheen(nov, roughness, DfgLut.SampleCount);
                worst = Math.Max(worst, Math.Abs(actual - expected));
                Assert.True(Math.Abs(actual - expected) <= 0.01 + (0.03 * expected), $"roughness {roughness}, NoV {nov}: the table's integration {actual}, the quadrature {expected}");
                Assert.InRange(expected, 0.0, 1.25);      // Charlie's lobe is not normalised: smooth fibres seen at a grazing angle reflect more than arrives (1.06 at NoV 0.05 and roughness 0.07, 1.19 at roughness 0.1, 1.9 at NoV 0.001)
            }
        }

        // Fabric reflects most at grazing angles: head on a smooth sheen reflects little, and a rougher one more.
        Assert.True(BsdfMath.IntegrateSheen(0.05, 0.3, DfgLut.SampleCount) > BsdfMath.IntegrateSheen(1.0, 0.3, DfgLut.SampleCount));
        Assert.True(BsdfMath.IntegrateSheen(1.0, 1.0, DfgLut.SampleCount) > BsdfMath.IntegrateSheen(1.0, 0.1, DfgLut.SampleCount));

        // The values above 1: the albedo of the lobe itself, which the layer does not rescale (the dimming it causes is kept at 1 or less).
        Assert.InRange(BsdfReference.SheenAlbedo(0.05, 0.1 * 0.1), 1.1, 1.3);
        Assert.InRange(BsdfMath.IntegrateSheen(0.05, 0.1, DfgLut.SampleCount), 1.1, 1.3);
    }

    [Fact]
    public void ASheenLobeIntegratesToItsColorTimesTheTable()
    {
        // The lobe's value integrated against the cosine over the light directions is what the table holds (the diffuse and the specular lobe of a black dielectric are removed with a zero f0).
        foreach (float roughness in new[] { 0.3f, 0.7f })
        {
            foreach (float nov in new[] { 0.1f, 0.5f, 0.9f })
            {
                var surface = new BsdfSurface(Vector3.Zero, Vector3.Zero, 1f, F90: 0f, SheenColor: new Vector3(1f, 0.5f, 0.25f), SheenRoughness: roughness);
                Vector3 albedo = Albedo(surface, nov);
                float expected = BsdfMath.LookupSheen(s_sheen.Value, DfgLut.Size, nov, roughness);
                Assert.True(MathF.Abs(albedo.X - expected) <= 0.02f + (0.04f * expected), $"roughness {roughness}, NoV {nov}: the lobe reflects {albedo.X}, the table says {expected}");
                Assert.Equal(albedo.X * 0.5f, albedo.Y, 1e-3f);
                Assert.InRange(expected, 0f, 1.25f);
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
    public void AnAnisotropicWhiteMetalUnderLightsReflectsBetweenTheBoundsOfTheRmsEstimateAtEveryViewAzimuth()
    {
        // The compensation of an anisotropic lobe comes from the isotropic table read at the root mean square of its two alphas, but the lobe's albedo depends on the azimuth of the view around the
        // tangent frame. A white metal's albedo under lights is the lobe's own albedo (integrated here over the half vector, independently of the engine) times the compensation scale from the
        // estimate: it is not 1. Measured over this grid (and by an independent sampler for the review of this code) it is between 0.59 and 1.12, and the estimate of Ess itself is off by 0.36 at the worst (a grazing view along the bitangent of the strongest lobe), which the compensation scale turns into those gains.
        double lowest = double.MaxValue;
        double highest = 0;
        double worstEstimate = 0;
        string worstAt = "";
        foreach (float roughness in new[] { 0.045f, 0.2f, 0.5f })
        {
            foreach (float strength in new[] { 0.3f, 0.65f, 1f })
            {
                foreach (float nov in new[] { 0.05f, 0.2f, 0.5f, 1f })
                {
                    foreach (double azimuth in new[] { 0.0, Math.PI / 4.0, Math.PI / 2.0 })
                    {
                        var surface = new BsdfSurface(Vector3.Zero, Vector3.One, roughness, Tangent: Vector3.UnitX, Bitangent: Vector3.UnitY, Anisotropy: strength);
                        BsdfLookups lookups = Lookups(surface, nov, nov);
                        BsdfEnergy energy = BsdfMath.Energy(surface, lookups, true);
                        double ess = BsdfReference.AnisotropicEss(nov, azimuth, surface.AlphaT, surface.Alpha, 300, 180);
                        double gain = ess * energy.SpecularScale.X;
                        string at = $"roughness {roughness}, strength {strength}, NoV {nov}, azimuth {azimuth:F2}";
                        Assert.True(gain is >= 0.55 and <= 1.13, $"{at}: albedo {gain} (Ess {ess}, scale {energy.SpecularScale.X}, lookup {lookups.A + lookups.B})");
                        lowest = Math.Min(lowest, gain);
                        highest = Math.Max(highest, gain);
                        if (Math.Abs(lookups.A + lookups.B - ess) > worstEstimate)
                        {
                            worstEstimate = Math.Abs(lookups.A + lookups.B - ess);
                            worstAt = $"{at}: lookup {lookups.A + lookups.B}, integral {ess}";
                        }

                        // The ambient light uses the estimate itself: exactly the furnace.
                        Assert.True(BsdfMath.Ambient(surface, energy, Vector3.One, Vector3.One, 1f, 1f).X <= 1.0015f, at);
                    }
                }
            }
        }

        Assert.True(highest > 1.05, $"the grid has the lobes that gain: {highest}");        // the grid reaches the cases where the estimate is too low: it must see them
        Assert.True(lowest < 0.8, $"the grid has the lobes that lose: {lowest}");
        Assert.True(worstEstimate <= 0.4, $"the estimate of Ess is off by {worstEstimate} ({worstAt})");

        // A white anisotropic metal's albedo under the lights of the quadrature (the BSDF integrated over the light directions) agrees with that product where the lobe is wide enough for the grid.
        var wide = new BsdfSurface(Vector3.Zero, Vector3.One, 0.5f, Tangent: Vector3.UnitX, Bitangent: Vector3.UnitY, Anisotropy: 0.9f);
        BsdfEnergy wideEnergy = BsdfMath.Energy(wide, Lookups(wide, 0.5f, 0.5f), true);
        Assert.Equal(BsdfReference.AnisotropicEss(0.5, 0.0, wide.AlphaT, wide.Alpha) * wideEnergy.SpecularScale.X, Albedo(wide, 0.5f).X, 0.03f);
    }

    [Fact]
    public void ASaturatedSpecularColorDoesNotShiftTheHueOfTheDiffuseLobe()
    {
        var baseColor = new Vector3(0.8f, 0.5f, 0.2f);
        // A specular colour of (12.5, 0, 0) is an f0 of (0.5, 0, 0): the diffuse is dimmed by the largest channel, the same for all three, as KHR_materials_specular says.
        BsdfSurface surface = BsdfMath.MakeSurface(baseColor, 0f, 0.5f, 1.5f, new Vector3(12.5f, 0f, 0f), 1f);
        Assert.True(Vector3.Distance(new Vector3(0.5f, 0f, 0f), surface.F0) < 1e-5f);
        BsdfEnergy energy = BsdfMath.Energy(surface, Lookups(surface, 0.7f, 0.7f), true);
        Assert.Equal(energy.DiffuseWeight.X, energy.DiffuseWeight.Y);
        Assert.Equal(energy.DiffuseWeight.X, energy.DiffuseWeight.Z);
        Vector3 diffuse = BsdfMath.Evaluate(surface, energy, BsdfMath.Angles(surface, Vector3.UnitZ, Vector3.Normalize(new Vector3(0.3f, 0.2f, 0.9f)), Vector3.Normalize(new Vector3(-0.2f, 0.4f, 0.8f)))).Diffuse;
        Assert.Equal(baseColor.X / baseColor.Y, diffuse.X / diffuse.Y, 1e-4f);
        Assert.Equal(baseColor.Y / baseColor.Z, diffuse.Y / diffuse.Z, 1e-4f);
        Assert.True(diffuse.X > 0f);

        // A plain surface keeps its per-channel dimming (the same f0 without the flag: the red diffuse goes dark and the others do not).
        BsdfSurface perChannel = surface with { DimByMax = false };
        BsdfEnergy plain = BsdfMath.Energy(perChannel, Lookups(perChannel, 0.7f, 0.7f), true);
        Assert.True(plain.DiffuseWeight.X < plain.DiffuseWeight.Y - 0.1f);
    }

    [Fact]
    public void AnIorOfZeroIsASpecularReflectanceOfOneAsKhrMaterialsIorSaysForTheSpecularGlossinessMode()
    {
        BsdfSurface surface = BsdfMath.MakeSurface(new Vector3(0.5f), 0f, 0.5f, 0f, new Vector3(0.25f, 0.5f, 1f), 1f);
        Assert.Equal(new Vector3(0.25f, 0.5f, 1f), surface.F0);
    }

    [Fact]
    public void TheSheenAlbedoAtTheLightIsKeptAtOneLikeTheViewsAndABaseFacingAwayStillShowsTheCoat()
    {
        BsdfSurface surface = BsdfMath.MakeSurface(Vector3.One, 0f, 0.5f) with { SheenColor = new Vector3(0.6f), SheenRoughness = 0.1f };
        BsdfEnergy energy = BsdfMath.Energy(surface, Lookups(surface, 0.3f, 0.3f), true);
        var n = Vector3.UnitZ;
        var v = Vector3.Normalize(new Vector3(0.5f, 0.1f, 0.4f));
        var l = Vector3.Normalize(new Vector3(-0.5f, 0.1f, 0.1f));
        BsdfAngles angles = BsdfMath.Angles(surface, n, v, l);
        Assert.Equal(BsdfMath.Evaluate(surface, energy, angles with { SheenAlbedoL = 1f }), BsdfMath.Evaluate(surface, energy, angles with { SheenAlbedoL = 1.9f }));
        Assert.True(BsdfMath.Evaluate(surface, energy, angles with { SheenAlbedoL = 0.5f }).Diffuse.X > BsdfMath.Evaluate(surface, energy, angles with { SheenAlbedoL = 1f }).Diffuse.X);

        // A clearcoat whose normal faces the light where the base's does not: the coat's highlight is there and the base's lobes are not.
        BsdfSurface coated = BsdfMath.MakeSurface(Vector3.One, 0f, 0.5f) with { Clearcoat = 1f, ClearcoatRoughness = 0.2f };
        BsdfEnergy coatedEnergy = BsdfMath.Energy(coated, Lookups(coated, 0.7f, 0.7f), true);
        var view = Vector3.Normalize(new Vector3(0f, 0.3f, 0.95f));
        var light = Vector3.Normalize(new Vector3(0f, -0.5f, 0.85f));
        var tippedAway = Vector3.Normalize(new Vector3(0f, 0.95f, 0.1f));      // the base's normal (bumped), with the light below it
        BsdfValue value = BsdfMath.Evaluate(coated, coatedEnergy, BsdfMath.Angles(coated, tippedAway, Vector3.UnitZ, view, light));
        Assert.True(Vector3.Dot(tippedAway, light) < 0f);
        Assert.Equal(Vector3.Zero, value.Diffuse + value.Specular + value.Sheen);
        Assert.True(value.Coat.X > 0f);
        Assert.True(value.Lit(Vector3.Dot(tippedAway, light), Vector3.Dot(Vector3.UnitZ, light)).X > 0f);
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
    public void ASheenWithItsAlbedoScalingNeverExceedsOneInAFurnaceAndOnlyTheLobesOwnExcessUnderLights()
    {
        foreach (Vector3 sheenColor in new[] { Vector3.One, new Vector3(1f, 0.4f, 0.1f), new Vector3(0.3f) })
        {
            foreach (float sheenRoughness in new[] { 0.07f, 0.1f, 0.3f, 0.6f, 1f })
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
                        // Charlie's lobe is not normalised: near grazing angles the sheen alone reflects up to 1.2 of what arrives (the dimming it causes is kept at 1 or less, and the ambient light is clamped).
                        Assert.True(lights.X <= 1.22f && lights.Y <= 1.22f && lights.Z <= 1.22f, $"{at}: albedo under lights {lights}");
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
