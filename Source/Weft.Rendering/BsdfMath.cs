using System;
using System.Numerics;

namespace Weft.Rendering;

/// <summary>What a surface reflects of a uniform white environment, seen from one angle (<c>BsdfEnergy</c> in <c>bsdf.slang</c>).</summary>
/// <param name="SpecularScale">Multiplies the specular lobe's value: 1 plus the multiple-scattering share.</param>
/// <param name="SpecularAlbedo">What the specular lobes together reflect of a white environment.</param>
/// <param name="DiffuseWeight">1 minus <paramref name="SpecularAlbedo"/>: what the diffuse lobe gets.</param>
public readonly record struct BsdfEnergy(Vector3 SpecularScale, Vector3 SpecularAlbedo, Vector3 DiffuseWeight);

/// <summary>The numbers the BSDF reads from tables for a surface seen at one angle (<c>BsdfLookups</c> in <c>bsdf.slang</c>). A layer that needs a table of its own adds a member.</summary>
/// <param name="A">The DFG table's A at the angle and the surface's roughness.</param>
/// <param name="B">The DFG table's B.</param>
public readonly record struct BsdfLookups(float A, float B);

/// <summary>The cosines of one direction of light (<c>BsdfAngles</c> in <c>bsdf.slang</c>), with the dot products with the surface's tangent frame (zero when it has none).</summary>
public readonly record struct BsdfAngles(float NoV, float NoL, float NoH, float VoH, float ToV = 0f, float BoV = 0f, float ToL = 0f, float BoL = 0f, float ToH = 0f, float BoH = 0f, float OneMinusNoH2 = float.NaN)
{
    /// <summary>The square of the sine of the angle between the normal and the half vector: <see cref="OneMinusNoH2"/> when it was given (taken from a cross product, which is exact), else <c>1 - NoH * NoH</c>.</summary>
    public float Sin2H => float.IsNaN(OneMinusNoH2) ? 1f - (NoH * NoH) : OneMinusNoH2;
}

/// <summary>The parameters of a surface's lobes (<c>BsdfSurface</c> in <c>bsdf.slang</c>).</summary>
/// <param name="DiffuseColor">The albedo of the diffuse lobe.</param>
/// <param name="F0">The specular lobe's reflectance at normal incidence.</param>
/// <param name="Roughness">The perceptual roughness, 0 to 1.</param>
/// <param name="F90">The specular lobe's reflectance at grazing angles: 1, or less where <c>KHR_materials_specular</c> says so.</param>
/// <param name="Tangent">The tangent frame of an anisotropic lobe; zero with <paramref name="Bitangent"/> for an isotropic surface. Carried by <see cref="BsdfAngles"/>, not used yet.</param>
/// <param name="Bitangent">The frame's bitangent.</param>
public readonly record struct BsdfSurface(Vector3 DiffuseColor, Vector3 F0, float Roughness, float F90 = 1f, Vector3 Tangent = default, Vector3 Bitangent = default)
{
    /// <summary>The GGX alpha, <c>roughness * roughness</c>, never below <see cref="BsdfMath.MinAlpha"/>.</summary>
    public float Alpha => MathF.Max(Roughness * Roughness, BsdfMath.MinAlpha);
}

/// <summary>The value of the BSDF for one direction of light, one member per lobe (without the cosine of the light's angle).</summary>
public readonly record struct BsdfValue(Vector3 Diffuse, Vector3 Specular)
{
    /// <summary>The lobes added up.</summary>
    public Vector3 Total => Diffuse + Specular;
}

/// <summary>
/// The BSDF of <c>bsdf.slang</c> on the CPU: the GGX functions, the Fresnel term, the integration of the DFG table (<see cref="IntegrateDfg"/>) and the energy compensation, written the same way
/// so that tests compare the shader with them. See <c>Docs/manual/graphics/materials.md</c> for the maths and its references. Directions are as in the shader: away from the surface, with the
/// cosines passed in.
/// </summary>
public static class BsdfMath
{
    /// <summary>The smallest GGX alpha (<c>BSDF_MIN_ALPHA</c>).</summary>
    public const float MinAlpha = 0.002f;

    /// <summary>The reflectance at normal incidence of what is not metal (<c>BSDF_DIELECTRIC_F0</c>).</summary>
    public const float DielectricF0 = 0.04f;

    /// <summary>The surface of a glTF metallic-roughness material.</summary>
    public static BsdfSurface MakeSurface(Vector3 baseColor, float metallic, float roughness) =>
        new(baseColor * (1f - metallic), Vector3.Lerp(new Vector3(DielectricF0), baseColor, metallic), roughness);

    /// <summary>GGX's distribution of the microfacet normals, per steradian of the half vector.</summary>
    public static float DistributionGgx(float noh, float alpha)
    {
        float a2 = alpha * alpha;
        float d = (noh * noh * (a2 - 1f)) + 1f;
        return a2 / (MathF.PI * d * d);
    }

    /// <summary>The same from the square of the sine of the angle between the normal and the half vector (<c>bsdfDistributionGgxSin</c>): no cancellation near the peak of a smooth surface's lobe.</summary>
    public static float DistributionGgxSin(float noh, float sin2H, float alpha)
    {
        float d = sin2H + (noh * noh * alpha * alpha);
        return alpha * alpha / (MathF.PI * d * d);
    }

    /// <summary>Smith's height-correlated visibility, <c>G2 / (4 NoL NoV)</c>.</summary>
    public static float VisibilitySmithGgx(float nov, float nol, float alpha)
    {
        float a2 = alpha * alpha;
        float ggxV = nol * MathF.Sqrt((nov * nov * (1f - a2)) + a2);
        float ggxL = nov * MathF.Sqrt((nol * nol * (1f - a2)) + a2);
        return 0.5f / MathF.Max(ggxV + ggxL, 1e-5f);
    }

    /// <summary>Schlick's Fresnel, from <paramref name="f0"/> at normal incidence to <paramref name="f90"/> at grazing angles.</summary>
    public static Vector3 FresnelSchlick(Vector3 f0, float f90, float voh)
    {
        float x = 1f - voh;
        float x2 = x * x;
        return f0 + ((new Vector3(f90) - f0) * (x2 * x2 * x));
    }

    /// <summary>The density, per steradian of the light direction, of drawing it by sampling GGX's half vector.</summary>
    public static float GgxPdf(float noh, float voh, float alpha) => DistributionGgx(noh, alpha) * noh / MathF.Max(4f * voh, 1e-5f);

    /// <summary>
    /// The integrals A and B of the split-sum approximation of the specular lobe's albedo (Karis 2013): the albedo is <c>f0 * A + B</c> for a Schlick Fresnel. It is <c>bsdfIntegrateDfg</c> in double
    /// precision, with the same sample points: <paramref name="sampleCount"/> of a Hammersley set, importance sampled from GGX.
    /// </summary>
    /// <param name="nov">The cosine of the angle between the normal and the view direction, above 0.</param>
    /// <param name="roughness">The perceptual roughness.</param>
    /// <param name="sampleCount">How many points integrate it.</param>
    public static (double A, double B) IntegrateDfg(double nov, double roughness, int sampleCount)
    {
        double alpha = Math.Max(roughness * roughness, MinAlpha);
        double a2 = alpha * alpha;
        double vx = Math.Sqrt(Math.Max(1.0 - (nov * nov), 0.0));
        double a = 0;
        double b = 0;
        for (int i = 0; i < sampleCount; i++)
        {
            double xx = (i + 0.5) / sampleCount;
            double xy = ReverseBits((uint)i) * 2.3283064365386963e-10;
            double phi = 2.0 * Math.PI * xx;
            double cosTheta = Math.Sqrt((1.0 - xy) / (1.0 + ((a2 - 1.0) * xy)));
            double sinTheta = Math.Sqrt(Math.Max(1.0 - (cosTheta * cosTheta), 0.0));
            double hx = sinTheta * Math.Cos(phi);
            double hz = cosTheta;
            double voh = (vx * hx) + (nov * hz);
            double nol = (2.0 * voh * hz) - nov;
            if (nol > 0.0 && voh > 0.0)
            {
                double ggxV = nol * Math.Sqrt((nov * nov * (1.0 - a2)) + a2);
                double ggxL = nov * Math.Sqrt((nol * nol * (1.0 - a2)) + a2);
                double visibility = 0.5 / Math.Max(ggxV + ggxL, 1e-5);
                double weight = visibility * 4.0 * nol * voh / hz;
                double fc = Math.Pow(1.0 - voh, 5.0);
                a += (1.0 - fc) * weight;
                b += fc * weight;
            }
        }

        return (a / sampleCount, b / sampleCount);
    }

    private static uint ReverseBits(uint v)
    {
        v = (v >> 16) | (v << 16);
        v = ((v & 0xff00ff00u) >> 8) | ((v & 0x00ff00ffu) << 8);
        v = ((v & 0xf0f0f0f0u) >> 4) | ((v & 0x0f0f0f0fu) << 4);
        v = ((v & 0xccccccccu) >> 2) | ((v & 0x33333333u) << 2);
        return ((v & 0xaaaaaaaau) >> 1) | ((v & 0x55555555u) << 1);
    }

    /// <summary>The NoV that texel column <paramref name="x"/> of a table <paramref name="size"/> wide holds (never below 0.001).</summary>
    public static float DfgNoV(int x, int size) => MathF.Max(x / (float)(size - 1), 0.001f);

    /// <summary>The roughness that texel row <paramref name="y"/> of a table <paramref name="size"/> high holds.</summary>
    public static float DfgRoughness(int y, int size) => y / (float)(size - 1);

    /// <summary>The whole DFG table on the CPU: <paramref name="size"/> x <paramref name="size"/> texels of (A, B), row by row, every texel integrated like the GPU's.</summary>
    public static float[] BuildDfgTable(int size, int sampleCount)
    {
        float[] table = new float[size * size * 2];
        System.Threading.Tasks.Parallel.For(0, size, y =>
        {
            for (int x = 0; x < size; x++)
            {
                (double a, double b) = IntegrateDfg(DfgNoV(x, size), DfgRoughness(y, size), sampleCount);
                table[(((y * size) + x) * 2)] = (float)a;
                table[(((y * size) + x) * 2) + 1] = (float)b;
            }
        });
        return table;
    }

    /// <summary>A table read the way the forward pass reads it: bilinearly between the texel centers, clamped at the edges (<c>sampleDfg</c> in <c>forward.slang</c>).</summary>
    public static (float A, float B) LookupDfg(float[] table, int size, float nov, float roughness)
    {
        // The texel centers are at (x + 0.5) / size, and texel x holds the value x / (size - 1): a value v is at texel coordinate v * (size - 1).
        float fx = Math.Clamp(nov, 0f, 1f) * (size - 1);
        float fy = Math.Clamp(roughness, 0f, 1f) * (size - 1);
        int x0 = Math.Min((int)fx, size - 2);
        int y0 = Math.Min((int)fy, size - 2);
        float tx = fx - x0;
        float ty = fy - y0;
        float Channel(int channel)
        {
            float top = float.Lerp(table[(((y0 * size) + x0) * 2) + channel], table[(((y0 * size) + x0 + 1) * 2) + channel], tx);
            float bottom = float.Lerp(table[((((y0 + 1) * size) + x0) * 2) + channel], table[((((y0 + 1) * size) + x0 + 1) * 2) + channel], tx);
            return float.Lerp(top, bottom, ty);
        }

        return (Channel(0), Channel(1));
    }

    /// <summary>
    /// The energy of a surface seen at the angle <paramref name="lookups"/> are for (<c>bsdfEnergy</c>). With <paramref name="multipleScattering"/> the specular lobe is scaled up by the light it loses
    /// to bounces between its microfacets (the closed form of Fdez-Aguera 2019): <c>1 + Ems * Favg / (1 - Favg * Ems)</c>, with <c>Ems = 1 - (A + B)</c> and <c>Favg = f0 + (f90 - f0) / 21</c>; the
    /// single-scattering albedo is <c>f0 * A + f90 * B</c>.
    /// </summary>
    public static BsdfEnergy Energy(BsdfSurface surface, BsdfLookups lookups, bool multipleScattering)
    {
        float ess = lookups.A + lookups.B;
        float ems = Math.Clamp(1f - ess, 0f, 1f);
        Vector3 fssEss = (surface.F0 * lookups.A) + new Vector3(surface.F90 * lookups.B);
        Vector3 favg = surface.F0 + ((new Vector3(surface.F90) - surface.F0) / 21f);
        Vector3 ratio = multipleScattering ? ems * favg / (Vector3.One - (favg * ems)) : Vector3.Zero;
        Vector3 scale = Vector3.One + ratio;
        Vector3 albedo = fssEss * scale;
        return new BsdfEnergy(scale, albedo, Vector3.Clamp(Vector3.One - albedo, Vector3.Zero, Vector3.One));
    }

    /// <summary>The angles of light from <paramref name="l"/> seen from <paramref name="v"/> on a surface whose normal is <paramref name="n"/> (<c>bsdfAngles</c>).</summary>
    public static BsdfAngles Angles(BsdfSurface surface, Vector3 n, Vector3 v, Vector3 l)
    {
        Vector3 h = Vector3.Normalize(l + v);
        Vector3 nxh = Vector3.Cross(n, h);
        return new BsdfAngles(
            MathF.Max(Vector3.Dot(n, v), 1e-4f),
            Vector3.Dot(n, l),
            Math.Clamp(Vector3.Dot(n, h), 0f, 1f),
            Math.Clamp(Vector3.Dot(v, h), 0f, 1f),
            Vector3.Dot(surface.Tangent, v),
            Vector3.Dot(surface.Bitangent, v),
            Vector3.Dot(surface.Tangent, l),
            Vector3.Dot(surface.Bitangent, l),
            Vector3.Dot(surface.Tangent, h),
            Vector3.Dot(surface.Bitangent, h),
            Vector3.Dot(nxh, nxh));
    }

    /// <summary>The BSDF's value for the light at <paramref name="angles"/> (<c>evaluateBsdf</c>); the light must be above the surface (<c>NoL</c> above 0).</summary>
    public static BsdfValue Evaluate(BsdfSurface surface, BsdfEnergy energy, BsdfAngles angles)
    {
        Vector3 diffuse = surface.DiffuseColor * energy.DiffuseWeight / MathF.PI;
        Vector3 specular = FresnelSchlick(surface.F0, surface.F90, angles.VoH) * (DistributionGgxSin(angles.NoH, angles.Sin2H, surface.Alpha) * VisibilitySmithGgx(angles.NoV, angles.NoL, surface.Alpha)) * energy.SpecularScale;
        return new BsdfValue(diffuse, specular);
    }

    /// <summary>The BSDF's value for light from <paramref name="l"/> seen from <paramref name="v"/>, on a surface whose normal is <paramref name="n"/> (zero for light from below it).</summary>
    public static BsdfValue Evaluate(BsdfSurface surface, BsdfEnergy energy, Vector3 n, Vector3 v, Vector3 l) =>
        Vector3.Dot(n, l) <= 0f ? default : Evaluate(surface, energy, Angles(surface, n, v, l));

    /// <summary>What the surface shows of an environment (<c>bsdfAmbient</c>).</summary>
    public static Vector3 Ambient(BsdfSurface surface, BsdfEnergy energy, Vector3 diffuseRadiance, Vector3 specularRadiance, float occlusion, float specularOcclusion) =>
        (diffuseRadiance * surface.DiffuseColor * energy.DiffuseWeight * occlusion) + (specularRadiance * energy.SpecularAlbedo * specularOcclusion);

    /// <summary>
    /// How much of the ambient specular light the occlusion hides (<c>bsdfSpecularOcclusion</c>; Lagarde and de Rousiers 2014): it takes the GGX alpha, <c>roughness * roughness</c>, as in the paper, and
    /// an occlusion kept between 0 and 1.
    /// </summary>
    public static float SpecularOcclusion(float nov, float occlusion, float alpha)
    {
        occlusion = Math.Clamp(occlusion, 0f, 1f);
        return Math.Clamp(MathF.Pow(nov + occlusion, MathF.Pow(2f, (-16f * alpha) - 1f)) - 1f + occlusion, 0f, 1f);
    }

    /// <summary>The direction toward which a rough surface mostly reflects (<c>bsdfDominantDirection</c>): <paramref name="r"/>, the mirror direction, bent toward <paramref name="n"/> by the roughness.</summary>
    public static Vector3 DominantDirection(Vector3 n, Vector3 r, float roughness)
    {
        float a = roughness * roughness;
        return Vector3.Normalize(Vector3.Lerp(n, r, (1f - a) * (MathF.Sqrt(1f - a) + a)));
    }
}
