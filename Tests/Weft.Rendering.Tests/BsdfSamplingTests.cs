using System;
using System.Numerics;
using Xunit;

namespace Weft.Rendering.Tests;

/// <summary>
/// The BSDF's sampling on the CPU (<see cref="BsdfMath.TrySample"/> and <see cref="BsdfMath.Pdf"/>, the twins of <c>bsdfSample</c> and <c>bsdfPdf</c>): the lobes' probabilities add up, the density of the directions
/// drawn integrates to the share of the draws that stay above the surface, and the directions drawn follow it (a chi-square test over cells of equal solid angle). The random numbers come from a seeded generator.
/// </summary>
public class BsdfSamplingTests
{
    private static BsdfEnergy EnergyOf(BsdfSurface surface, float nov)
    {
        (double a, double b) = BsdfMath.IntegrateDfg(nov, surface.LookupRoughness, 512);
        double coatA = 0;
        double coatB = 0;
        if (surface.Clearcoat > 0f)
        {
            (coatA, coatB) = BsdfMath.IntegrateDfg(nov, surface.ClearcoatRoughness, 512);
        }

        float sheen = surface.SheenMax > 0f ? (float)BsdfMath.IntegrateSheen(nov, surface.ClampedSheenRoughness, 512) : 0f;
        return BsdfMath.Energy(surface, new BsdfLookups((float)a, (float)b, (float)coatA, (float)coatB, sheen), multipleScattering: true);
    }

    public static TheoryData<string, float> Surfaces => new()
    {
        { "rough dielectric", 50f },
        { "smooth dielectric", 20f },
        { "rough metal", 65f },
        { "stretched metal", 40f },
        { "clearcoat", 55f },
        { "sheen", 60f },
        { "grazing", 85f },
    };

    private static BsdfSurface SurfaceNamed(string name) => name switch
    {
        "rough dielectric" => BsdfMath.MakeSurface(new Vector3(0.8f, 0.5f, 0.3f), 0f, 0.6f),
        "smooth dielectric" => BsdfMath.MakeSurface(new Vector3(0.6f, 0.7f, 0.9f), 0f, 0.35f),
        "rough metal" => BsdfMath.MakeSurface(new Vector3(0.95f, 0.64f, 0.54f), 1f, 0.5f),
        "stretched metal" => BsdfMath.MakeSurface(new Vector3(0.9f), 1f, 0.55f) with { Tangent = Vector3.UnitX, Bitangent = Vector3.UnitY, Anisotropy = 0.7f },
        "clearcoat" => BsdfMath.MakeSurface(new Vector3(0.7f, 0.1f, 0.1f), 0f, 0.6f) with { Clearcoat = 1f, ClearcoatRoughness = 0.35f },
        "sheen" => BsdfMath.MakeSurface(new Vector3(0.3f, 0.4f, 0.8f), 0f, 0.7f) with { SheenColor = new Vector3(0.8f, 0.7f, 0.9f), SheenRoughness = 0.5f },
        _ => BsdfMath.MakeSurface(new Vector3(0.8f), 0f, 0.6f),
    };

    private static Vector3 View(float degrees) => new(MathF.Sin(degrees * MathF.PI / 180f), 0f, MathF.Cos(degrees * MathF.PI / 180f));

    [Theory]
    [MemberData(nameof(Surfaces))]
    public void TheProbabilitiesOfTheLobesAddUpToOne(string name, float degrees)
    {
        BsdfSurface surface = SurfaceNamed(name);
        BsdfLobes lobes = BsdfMath.Lobes(surface, EnergyOf(surface, MathF.Cos(degrees * MathF.PI / 180f)));
        Assert.Equal(1f, lobes.Diffuse + lobes.Specular + lobes.Coat + lobes.Sheen, 4);
        Assert.True(lobes.Diffuse >= 0f && lobes.Specular >= 0f && lobes.Coat >= 0f && lobes.Sheen >= 0f);
    }

    [Fact]
    public void ASurfaceThatReflectsNothingDrawsFromItsDiffuseLobe()
    {
        BsdfSurface black = BsdfMath.MakeSurface(Vector3.Zero, 0f, 0.5f) with { F0 = Vector3.Zero };
        BsdfLobes lobes = BsdfMath.Lobes(black, new BsdfEnergy(Vector3.One, Vector3.Zero, Vector3.One));
        Assert.Equal(new BsdfLobes(1f, 0f, 0f, 0f), lobes);
    }

    [Theory]
    [MemberData(nameof(Surfaces))]
    public void TheDensityIntegratesToTheShareOfDrawsThatStayAboveTheSurface(string name, float degrees)
    {
        BsdfSurface surface = SurfaceNamed(name);
        Vector3 v = View(degrees);
        BsdfEnergy energy = EnergyOf(surface, v.Z);

        // The integral of the density over the hemisphere (midpoint rule in the cosine and the azimuth).
        const int heights = 1200;
        const int azimuths = 1200;
        double integral = 0;
        for (int i = 0; i < heights; i++)
        {
            float z = (i + 0.5f) / heights;
            float sin = MathF.Sqrt(1f - (z * z));
            for (int j = 0; j < azimuths; j++)
            {
                float phi = (j + 0.5f) / azimuths * 2f * MathF.PI;
                var l = new Vector3(sin * MathF.Cos(phi), sin * MathF.Sin(phi), z);
                integral += BsdfMath.Pdf(surface, energy, Vector3.UnitZ, Vector3.UnitZ, v, l);
            }
        }

        integral *= 1.0 / heights * (2 * Math.PI / azimuths);

        // The share of the draws that give a direction.
        var random = new Random(20241222);
        const int draws = 200_000;
        int kept = 0;
        for (int i = 0; i < draws; i++)
        {
            var u = new Vector3(random.NextSingle(), random.NextSingle(), random.NextSingle());
            if (BsdfMath.TrySample(surface, energy, Vector3.UnitZ, Vector3.UnitZ, v, u, out Vector3 l, out float pdf))
            {
                kept++;
                Assert.InRange(l.Length(), 0.999f, 1.001f);
                Assert.True(l.Z > 0f && pdf > 0f && float.IsFinite(pdf));
            }
        }

        double share = kept / (double)draws;
        Assert.True(integral <= 1.005, $"{name}: the density integrates to {integral}");
        Assert.InRange(integral, share - 0.008, share + 0.008);
    }

    [Theory]
    [MemberData(nameof(Surfaces))]
    public void TheDirectionsDrawnFollowTheDensity(string name, float degrees)
    {
        BsdfSurface surface = SurfaceNamed(name);
        Vector3 v = View(degrees);
        BsdfEnergy energy = EnergyOf(surface, v.Z);

        // Cells of equal solid angle: the cosine in `heights` slices and the azimuth in `azimuths`. The expected share of each is the density's integral over it (a midpoint rule inside the cell).
        const int heights = 6;
        const int azimuths = 12;
        const int inside = 24;
        const int draws = 600_000;
        var expected = new double[heights * azimuths];
        for (int cell = 0; cell < expected.Length; cell++)
        {
            int ci = cell / azimuths;
            int cj = cell % azimuths;
            double sum = 0;
            for (int a = 0; a < inside; a++)
            {
                float z = (ci + ((a + 0.5f) / inside)) / heights;
                float sin = MathF.Sqrt(1f - (z * z));
                for (int b = 0; b < inside; b++)
                {
                    float phi = (cj + ((b + 0.5f) / inside)) / azimuths * 2f * MathF.PI;
                    sum += BsdfMath.Pdf(surface, energy, Vector3.UnitZ, Vector3.UnitZ, v, new Vector3(sin * MathF.Cos(phi), sin * MathF.Sin(phi), z));
                }
            }

            expected[cell] = sum / (inside * inside) * (1.0 / heights) * (2 * Math.PI / azimuths) * draws;
        }

        var observed = new int[expected.Length];
        var random = new Random(7);
        for (int i = 0; i < draws; i++)
        {
            var u = new Vector3(random.NextSingle(), random.NextSingle(), random.NextSingle());
            if (BsdfMath.TrySample(surface, energy, Vector3.UnitZ, Vector3.UnitZ, v, u, out Vector3 l, out _))
            {
                int ci = Math.Min((int)(l.Z * heights), heights - 1);
                float phi = MathF.Atan2(l.Y, l.X);
                if (phi < 0f)
                {
                    phi += 2f * MathF.PI;
                }

                observed[(ci * azimuths) + Math.Min((int)(phi / (2f * MathF.PI) * azimuths), azimuths - 1)]++;
            }
        }

        double chiSquare = 0;
        int degreesOfFreedom = 0;
        for (int cell = 0; cell < expected.Length; cell++)
        {
            if (expected[cell] >= 20)
            {
                chiSquare += Math.Pow(observed[cell] - expected[cell], 2) / expected[cell];
                degreesOfFreedom++;
            }
            else
            {
                // A cell the density gives (almost) nothing is not given any by the draws either.
                Assert.True(observed[cell] <= (expected[cell] * 3) + 30, $"{name}: cell {cell} holds {observed[cell]} draws, the density gives {expected[cell]}");
            }
        }

        Assert.True(degreesOfFreedom >= 10, $"{name}: {degreesOfFreedom} cells to test");
        // The statistic of a fair fit is about its degrees of freedom, give or take a few of its standard deviations (sqrt(2 * dof)); the quadrature of the density and the float arithmetic add a little.
        Assert.True(chiSquare < degreesOfFreedom + (6 * Math.Sqrt(2.0 * degreesOfFreedom)) + 20, $"{name}: chi-square {chiSquare} for {degreesOfFreedom} cells");
    }

    [Fact]
    public void ADrawnVisibleNormalOfASmoothLobeIsNearTheSurfacesNormal()
    {
        var random = new Random(3);
        Vector3 v = View(30f);
        int near = 0;
        for (int i = 0; i < 2000; i++)
        {
            Vector3 h = BsdfMath.SampleVisibleNormal(v, 0.05f, 0.05f, random.NextSingle(), random.NextSingle());
            Assert.InRange(h.Length(), 0.999f, 1.001f);
            Assert.True(h.Z > 0f);
            near += h.Z > 0.95f ? 1 : 0;
        }

        // GGX's tail is long, but a lobe of alpha 0.05 keeps nearly all of its normals within 18 degrees of the surface's.
        Assert.True(near > 1900, $"{near} of 2000");
    }
}
