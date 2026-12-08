using System;
using System.Numerics;
using Weft.Content.Environments;
using Xunit;

namespace Weft.Rendering.Tests;

/// <summary>The CPU twins of the sky's maths: spherical harmonics, the prefiltered mips' roughness, and the atmosphere's rays.</summary>
public class SkyMathTests
{
    private static readonly Vector3[] s_directions =
    [
        Vector3.UnitX, -Vector3.UnitX, Vector3.UnitY, -Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ,
        Vector3.Normalize(new Vector3(1, 1, 1)), Vector3.Normalize(new Vector3(-0.3f, 0.8f, 0.5f)),
    ];

    private static Vector3[] Project(Func<Vector3, Vector3> radiance, int size = 32) => IblMath.ProjectSh(size, (face, x, y) => radiance(CubeMap.TexelDirection(face, x, y, size)));

    private static void AssertClose(Vector3 expected, Vector3 actual, float tolerance, string what) =>
        Assert.True(Vector3.Distance(expected, actual) <= tolerance, $"{what}: expected {expected}, got {actual}");

    [Fact]
    public void TheIrradianceOfAUniformEnvironmentIsItsRadiance()
    {
        var radiance = new Vector3(0.25f, 1f, 4f);
        Vector3[] sh = Project(_ => radiance);

        foreach (Vector3 n in s_directions)
        {
            AssertClose(radiance, IblMath.EvaluateSh(sh, n), 0.01f, $"facing {n}");
        }
    }

    [Fact]
    public void ALinearEnvironmentKeepsTwoThirdsOfItsSlope()
    {
        // L(d) = 1 + 0.5 d.axis. The cosine lobe passes band 0 whole and two thirds of band 1, so E / pi = 1 + (1/3) n.axis.
        foreach (Vector3 axis in new[] { Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ, Vector3.Normalize(new Vector3(1, -2, 3)) })
        {
            Vector3[] sh = Project(d => new Vector3(1f + (0.5f * Vector3.Dot(d, axis))));
            foreach (Vector3 n in s_directions)
            {
                AssertClose(new Vector3(1f + (Vector3.Dot(n, axis) / 3f)), IblMath.EvaluateSh(sh, n), 0.01f, $"axis {axis}, facing {n}");
            }
        }
    }

    [Fact]
    public void ASquaredCosineKeepsAQuarterOfItsSecondBand()
    {
        // L(d) = (d.axis)^2 = 1/3 + (that - 1/3): the second part is band 2, which the cosine lobe passes a quarter of.
        foreach (Vector3 axis in new[] { Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ, Vector3.Normalize(new Vector3(2, 1, -1)) })
        {
            Vector3[] sh = Project(d => new Vector3(MathF.Pow(Vector3.Dot(d, axis), 2f)));
            foreach (Vector3 n in s_directions)
            {
                float expected = (1f / 3f) + (0.25f * (MathF.Pow(Vector3.Dot(n, axis), 2f) - (1f / 3f)));
                AssertClose(new Vector3(expected), IblMath.EvaluateSh(sh, n), 0.01f, $"axis {axis}, facing {n}");
            }
        }
    }

    [Fact]
    public void TheIrradianceOfABrightHalfIsClosedToTheCosineIntegralAndNeverNegative()
    {
        // The upper half white, the lower black: a surface facing up gets all of it, one facing down none, one on its side half.
        Vector3[] sh = Project(d => d.Y > 0 ? Vector3.One : Vector3.Zero);

        AssertClose(Vector3.One, IblMath.EvaluateSh(sh, Vector3.UnitY), 0.02f, "up");
        AssertClose(new Vector3(0.5f), IblMath.EvaluateSh(sh, Vector3.UnitX), 0.02f, "side");
        Vector3 down = IblMath.EvaluateSh(sh, -Vector3.UnitY);
        Assert.InRange(down.X, 0f, 0.02f);
    }

    [Theory]
    [InlineData(64, 4)]
    [InlineData(128, 5)]
    [InlineData(256, 6)]
    [InlineData(8, 1)]
    public void ThePrefilteredMipsGoDownToEightTexels(int size, int mips)
    {
        Assert.Equal(mips, IblMath.PrefilterMipCount(size));
        Assert.Equal(8, size >> (mips - 1));
    }

    [Theory]
    [InlineData(16, 64)]
    [InlineData(64, 64)]
    [InlineData(128, 128)]
    [InlineData(1024, 256)]
    public void ThePrefilteredSizeIsTheMapsWithinItsLimits(int source, int size) => Assert.Equal(size, IblMath.PrefilteredSize(source));

    [Fact]
    public void RoughnessRunsEvenlyFromTheFirstMipToTheLastAndBack()
    {
        const int Mips = 6;
        Assert.Equal(0f, IblMath.RoughnessForMip(0, Mips));
        Assert.Equal(1f, IblMath.RoughnessForMip(Mips - 1, Mips));
        for (int mip = 0; mip < Mips; mip++)
        {
            Assert.Equal(mip, IblMath.MipForRoughness(IblMath.RoughnessForMip(mip, Mips), Mips), 1e-5f);
        }

        Assert.Equal(2.5f, IblMath.MipForRoughness(0.5f, Mips), 1e-5f);
        Assert.Equal(0f, IblMath.MipForRoughness(-1f, Mips));
        Assert.Equal(5f, IblMath.MipForRoughness(2f, Mips));
        Assert.Equal(0f, IblMath.MipForRoughness(0.7f, 1));
        Assert.Equal(0f, IblMath.RoughnessForMip(0, 1));
    }

    [Fact]
    public void ASampleThatStandsForMoreOfTheSphereReadsACoarserMip()
    {
        float rare = IblMath.SampleLod(0.01f, 256, 128);
        float common = IblMath.SampleLod(10f, 256, 128);

        Assert.True(rare > common);
        Assert.True(common >= 0f);
        // Four times fewer samples stand for four times the solid angle: one level coarser.
        Assert.Equal(rare + 1f, IblMath.SampleLod(0.01f, 64, 128), 1e-4f);
    }

    [Fact]
    public void TheTransmittanceStraightUpIsWhatTheColumnsOfAirHazeAndOzoneGive()
    {
        // The optical depth of an exponential column is its coefficient times its scale height; the ozone's tent holds its peak times its half width.
        Vector3 depth = (AtmosphereMath.RayleighScattering * AtmosphereMath.RayleighScaleHeight)
            + new Vector3((AtmosphereMath.MieScattering + AtmosphereMath.MieAbsorption) * AtmosphereMath.MieScaleHeight)
            + (AtmosphereMath.OzoneAbsorption * AtmosphereMath.OzoneHalfWidth);
        var expected = new Vector3(MathF.Exp(-depth.X), MathF.Exp(-depth.Y), MathF.Exp(-depth.Z));

        AssertClose(expected, AtmosphereMath.Transmittance(0f, 1f), 0.002f, "zenith");

        // About 0.94, 0.86, 0.76: the air takes the blue.
        AssertClose(new Vector3(0.936f, 0.864f, 0.759f), expected, 0.003f, "the numbers");
    }

    [Fact]
    public void TheTransmittanceFallsTowardTheHorizonAndRisesWithAltitude()
    {
        Vector3 previous = new(2f);
        foreach (float mu in new[] { 1f, 0.5f, 0.2f, 0.05f, 0f })
        {
            Vector3 t = AtmosphereMath.Transmittance(0.001f, mu);
            Assert.True(t.X < previous.X && t.Y < previous.Y && t.Z < previous.Z, $"mu {mu}: {t} is not under {previous}");
            Assert.True(t.X > t.Y && t.Y > t.Z, $"mu {mu}: the red gets through best ({t})");
            previous = t;
        }

        Assert.True(AtmosphereMath.Transmittance(10f, 0.1f).Z > AtmosphereMath.Transmittance(0.001f, 0.1f).Z);
        AssertClose(Vector3.One, AtmosphereMath.Transmittance(99.999f, 1f), 1e-3f, "above the air");
        Assert.Equal(Vector3.Zero, AtmosphereMath.Transmittance(1f, -0.5f)); // into the ground
    }

    [Fact]
    public void ARayAlongTheHorizonIsPreciseNearTheGround()
    {
        // 2 m up, level: sqrt(r^2 + d^2) - R must not lose the altitude in the size of the radius.
        Assert.Equal(0.002f + (10f * 10f / (2f * AtmosphereMath.GroundRadius)), AtmosphereMath.AltitudeAlong(0.002f, 0f, 10f), 1e-5f);
        Assert.Equal(0.002f, AtmosphereMath.AltitudeAlong(0.002f, 0f, 0f), 1e-7f);
        Assert.Equal(1.002f, AtmosphereMath.AltitudeAlong(0.002f, 1f, 1f), 1e-5f);
    }

    [Fact]
    public void TheSunSetsAsItsDiskGoesUnderTheHorizon()
    {
        float altitude = 0.001f;
        float horizon = AtmosphereMath.HorizonCosine(altitude);
        Vector3 noon = AtmosphereMath.SunlightAt(altitude, 1f);
        Vector3 low = AtmosphereMath.SunlightAt(altitude, 0.05f);
        Vector3 half = AtmosphereMath.SunlightAt(altitude, horizon);

        AssertClose(AtmosphereMath.Transmittance(altitude, 1f), noon, 1e-6f, "noon");
        Assert.True(low.Z / low.X < 0.5f * (noon.Z / noon.X), $"a low sun is red: {low}");
        Assert.True(half.X > 0f && half.X < low.X);
        Assert.Equal(Vector3.Zero, AtmosphereMath.SunlightAt(altitude, horizon - 0.01f));
        Assert.Equal(Vector3.Zero, AtmosphereMath.SunlightAt(altitude, -1f));
    }

    [Theory]
    [InlineData(0.001f)]
    [InlineData(1f)]
    [InlineData(30f)]
    public void TheTablesMappingsTurnBack(float altitude)
    {
        float horizon = AtmosphereMath.HorizonCosine(altitude);
        foreach (float mu in new[] { 1f, 0.6f, 0.1f, horizon + 0.01f })
        {
            (float h, float m) = AtmosphereMath.TransmittanceRay(AtmosphereMath.TransmittanceUv(altitude, mu));
            Assert.Equal(altitude, h, Math.Max(1e-3f, altitude * 1e-3f));
            Assert.Equal(mu, m, 2e-3f);
        }

        float horizonAngle = MathF.Acos(horizon);
        foreach (float zenith in new[] { 0f, 0.7f, horizonAngle - 0.01f, horizonAngle + 0.01f, 3f })
        {
            foreach (float azimuth in new[] { 0f, 1f, 3f })
            {
                (float z, float a) = AtmosphereMath.SkyViewDirection(altitude, AtmosphereMath.SkyViewUv(altitude, zenith, azimuth));
                Assert.Equal(zenith, z, 2e-3f);
                Assert.Equal(azimuth, a, 2e-3f);
            }
        }

        // The horizon is in the middle of the table.
        Assert.Equal(0.5f, AtmosphereMath.SkyViewUv(altitude, horizonAngle, 0f).Y, 2e-3f);
    }

    [Fact]
    public void AnAnisotropicSurfaceIsReflectedFromANormalBentAcrossItsBitangent()
    {
        Vector3 n = Vector3.UnitZ;
        Vector3 v = Vector3.Normalize(new Vector3(0.6f, 0.5f, 0.6f));
        BsdfSurface Brushed(float roughness, float strength) => BsdfMath.MakeSurface(Vector3.One, 1f, roughness) with { Anisotropy = strength, Tangent = Vector3.UnitX, Bitangent = Vector3.UnitY };

        // Not anisotropic: nothing moves.
        Assert.Equal(n, BsdfMath.AnisotropicNormal(Brushed(0.3f, 0f), n, v));

        // The most anisotropic, and rough enough for the effect not to fade: the normal is the view with its part along the bitangent taken out.
        Vector3 expected = Vector3.Normalize(new Vector3(v.X, 0f, v.Z));
        AssertClose(expected, BsdfMath.AnisotropicNormal(Brushed(0.3f, 1f), n, v), 1e-5f, "full strength");

        // Half the strength goes halfway before it is normalised; a smooth surface (roughness 0.04 fades it to 0.2) bends less.
        Vector3 facing = new(v.X, 0f, v.Z);
        AssertClose(Vector3.Normalize(Vector3.Lerp(n, facing, 0.5f)), BsdfMath.AnisotropicNormal(Brushed(0.3f, 0.5f), n, v), 1e-5f, "half strength");
        AssertClose(Vector3.Normalize(Vector3.Lerp(n, facing, 0.2f)), BsdfMath.AnisotropicNormal(Brushed(0.04f, 1f), n, v), 1e-5f, "smooth");

        // Seen along the bitangent there is no across, and the normal stays.
        AssertClose(n, BsdfMath.AnisotropicNormal(Brushed(0.3f, 1f), n, Vector3.UnitY), 1e-5f, "along the bitangent");
    }

    [Fact]
    public void ImageBasedLightFromAUniformEnvironmentIsTheAmbientLight()
    {
        BsdfSurface surface = BsdfMath.MakeSurface(new Vector3(0.8f, 0.5f, 0.2f), 0.6f, 0.7f);
        BsdfEnergy energy = BsdfMath.Energy(surface, new BsdfLookups(0.6f, 0.05f), true);
        var light = new Vector3(2f, 1f, 0.5f);

        AssertClose(BsdfMath.Ambient(surface, energy, light, light, light, 0.8f, 0.7f, 0.9f), BsdfMath.ImageBased(surface, energy, light, light, light, 0.8f, 0.7f, 0.9f), 1e-5f, "uniform");

        // Not uniform: the light that bounced more than once comes from the irradiance.
        Vector3 single = energy.SpecularAlbedo / energy.SpecularScale;
        Vector3 mirror = BsdfMath.ImageBased(surface, energy, Vector3.Zero, Vector3.One, Vector3.One, 1f, 1f, 1f);
        AssertClose(single, mirror, 1e-5f, "one bounce");
        Assert.True(energy.SpecularAlbedo.X > single.X);
    }
}
