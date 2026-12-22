using System;
using System.Numerics;

namespace Weft.Rendering;

/// <summary>What a surface reflects of a uniform white environment, seen from one angle (<c>BsdfEnergy</c> in <c>bsdf.slang</c>).</summary>
/// <param name="SpecularScale">Multiplies the specular lobe's value: 1 plus the multiple-scattering share.</param>
/// <param name="SpecularAlbedo">What the specular lobes together reflect of a white environment.</param>
/// <param name="DiffuseWeight">1 minus <paramref name="SpecularAlbedo"/>: what the diffuse lobe gets.</param>
/// <param name="CoatScale">The clearcoat lobe's multiple-scattering scale (1 without a clearcoat).</param>
/// <param name="CoatAlbedo">What the clearcoat reflects of a white environment: its weight times its lobe's albedo (0 without one); the layers under it get <c>1 - CoatAlbedo</c>.</param>
/// <param name="SheenAlbedoView">The sheen lobe's albedo without its colour, seen from the viewer, kept at 1 or less (0 without a sheen).</param>
/// <param name="SheenAlbedo">What the sheen layer reflects of a white environment: its colour times <paramref name="SheenAlbedoView"/>.</param>
/// <param name="SheenScale">What the sheen layer leaves of the light that reaches the base, seen from the viewer: <c>1 - max(sheenColor) * SheenAlbedoView</c>.</param>
public readonly record struct BsdfEnergy(Vector3 SpecularScale, Vector3 SpecularAlbedo, Vector3 DiffuseWeight, float CoatScale = 1f, float CoatAlbedo = 0f, float SheenAlbedoView = 0f, Vector3 SheenAlbedo = default, float SheenScale = 1f);

/// <summary>The numbers the BSDF reads from tables for a surface seen at one angle (<c>BsdfLookups</c> in <c>bsdf.slang</c>).</summary>
/// <param name="A">The DFG table's A at the angle and the surface's (lookup) roughness.</param>
/// <param name="B">The DFG table's B.</param>
/// <param name="CoatA">The table's A at the clearcoat's roughness and the angle between its normal and the view (zero without a clearcoat).</param>
/// <param name="CoatB">The table's B there.</param>
/// <param name="SheenAlbedo">The sheen lobe's albedo at the angle and the sheen's roughness (<see cref="BsdfMath.IntegrateSheen"/>; zero without a sheen).</param>
public readonly record struct BsdfLookups(float A, float B, float CoatA = 0f, float CoatB = 0f, float SheenAlbedo = 0f);

/// <summary>The cosines of one direction of light (<c>BsdfAngles</c> in <c>bsdf.slang</c>), with the dot products with the surface's tangent frame (zero when it has none) and the clearcoat's own.</summary>
public readonly record struct BsdfAngles(float NoV, float NoL, float NoH, float VoH, float ToV = 0f, float BoV = 0f, float ToL = 0f, float BoL = 0f, float ToH = 0f, float BoH = 0f, float OneMinusNoH2 = float.NaN, float NoVc = float.NaN, float NoLc = float.NaN, float NoHc = float.NaN, float OneMinusNoHc2 = float.NaN, float SheenAlbedoL = 0f)
{
    /// <summary>The square of the sine of the angle between the normal and the half vector: <see cref="OneMinusNoH2"/> when it was given (taken from a cross product, which is exact), else <c>1 - NoH * NoH</c>.</summary>
    public float Sin2H => float.IsNaN(OneMinusNoH2) ? 1f - (NoH * NoH) : OneMinusNoH2;

    /// <summary>The cosine between the clearcoat's normal and the view: the one given, or the surface's own when the clearcoat has the surface's normal.</summary>
    public float CoatNoV => float.IsNaN(NoVc) ? NoV : NoVc;

    /// <summary>The cosine between the clearcoat's normal and the light.</summary>
    public float CoatNoL => float.IsNaN(NoLc) ? NoL : NoLc;

    /// <summary>The cosine between the clearcoat's normal and the half vector.</summary>
    public float CoatNoH => float.IsNaN(NoHc) ? NoH : NoHc;

    /// <summary>The square of the sine of the angle between the clearcoat's normal and the half vector.</summary>
    public float CoatSin2H => float.IsNaN(OneMinusNoHc2) ? (float.IsNaN(NoHc) ? Sin2H : 1f - (NoHc * NoHc)) : OneMinusNoHc2;
}

/// <summary>The parameters of a surface's lobes (<c>BsdfSurface</c> in <c>bsdf.slang</c>).</summary>
/// <param name="DiffuseColor">The albedo of the diffuse lobe.</param>
/// <param name="F0">The specular lobe's reflectance at normal incidence.</param>
/// <param name="Roughness">The perceptual roughness, 0 to 1.</param>
/// <param name="F90">The specular lobe's reflectance at grazing angles: 1, or less where <c>KHR_materials_specular</c> says so.</param>
/// <param name="Tangent">The tangent frame of an anisotropic lobe; zero with <paramref name="Bitangent"/> for an isotropic surface.</param>
/// <param name="Bitangent">The frame's bitangent.</param>
/// <param name="Anisotropy">The strength of the anisotropy, 0 (isotropic) to 1: the alpha along the tangent grows from the surface's to 1 with its square.</param>
/// <param name="Clearcoat">The weight of the clearcoat layer, 0 (none) to 1.</param>
/// <param name="ClearcoatRoughness">The clearcoat's perceptual roughness.</param>
/// <param name="SheenColor">The sheen layer's colour (zero: none).</param>
/// <param name="SheenRoughness">The sheen's perceptual roughness (kept at <see cref="BsdfMath.MinSheenRoughness"/> or more).</param>
/// <param name="DimByMax">Whether the diffuse lobe is dimmed by the largest channel of the specular's reflectance (as <c>KHR_materials_specular</c> does) instead of by each channel.</param>
public readonly record struct BsdfSurface(Vector3 DiffuseColor, Vector3 F0, float Roughness, float F90 = 1f, Vector3 Tangent = default, Vector3 Bitangent = default, float Anisotropy = 0f, float Clearcoat = 0f, float ClearcoatRoughness = 0f, Vector3 SheenColor = default, float SheenRoughness = 1f, bool DimByMax = false)
{
    /// <summary>The GGX alpha, <c>roughness * roughness</c>, never below <see cref="BsdfMath.MinAlpha"/>.</summary>
    public float Alpha => MathF.Max(Roughness * Roughness, BsdfMath.MinAlpha);

    /// <summary>The alpha along the tangent: <see cref="Alpha"/> for an isotropic surface.</summary>
    public float AlphaT => float.Lerp(Alpha, 1f, Anisotropy * Anisotropy);

    /// <summary>Whether the specular lobe is stretched.</summary>
    public bool IsAnisotropic => AlphaT > Alpha;

    /// <summary>The roughness the DFG table is read at: the surface's, or for an anisotropic lobe the isotropic one with the root mean square of the two alphas.</summary>
    public float LookupRoughness => IsAnisotropic ? MathF.Sqrt(MathF.Sqrt(0.5f * ((AlphaT * AlphaT) + (Alpha * Alpha)))) : Roughness;

    /// <summary>The clearcoat's GGX alpha.</summary>
    public float ClearcoatAlpha => MathF.Max(ClearcoatRoughness * ClearcoatRoughness, BsdfMath.MinAlpha);

    /// <summary>The sheen's perceptual roughness, clamped to at least <see cref="BsdfMath.MinSheenRoughness"/>.</summary>
    public float ClampedSheenRoughness => Math.Clamp(SheenRoughness, BsdfMath.MinSheenRoughness, 1f);

    /// <summary>The sheen's alpha, the square of its roughness.</summary>
    public float SheenAlpha => ClampedSheenRoughness * ClampedSheenRoughness;

    /// <summary>The largest component of the sheen colour.</summary>
    public float SheenMax => MathF.Max(SheenColor.X, MathF.Max(SheenColor.Y, SheenColor.Z));
}

/// <summary>The value of the BSDF for one direction of light, one member per lobe (without the cosine of the light's angle).</summary>
public readonly record struct BsdfValue(Vector3 Diffuse, Vector3 Specular, Vector3 Sheen = default, Vector3 Coat = default)
{
    /// <summary>The lobes added up.</summary>
    public Vector3 Total => Diffuse + Specular + Sheen + Coat;

    /// <summary>The value times the cosine of the light's angle, each lobe with its own normal's: the base's lobes with <paramref name="nol"/>, the clearcoat's with <paramref name="nolc"/> (<c>bsdfLit</c>).</summary>
    public Vector3 Lit(float nol, float nolc) => ((Diffuse + Specular + Sheen) * Math.Clamp(nol, 0f, 1f)) + (Coat * Math.Clamp(nolc, 0f, 1f));
}

/// <summary>The probability of drawing a direction from each lobe (<c>BsdfLobes</c> in <c>bsdf.slang</c>); the four add up to 1.</summary>
public readonly record struct BsdfLobes(float Diffuse, float Specular, float Coat, float Sheen);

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

    /// <summary>The reflectance at normal incidence of the clearcoat, a dielectric of index 1.5 (<c>BSDF_CLEARCOAT_F0</c>).</summary>
    public const float ClearcoatF0 = 0.04f;

    /// <summary>The smallest perceptual roughness of the sheen lobe (<c>BSDF_MIN_SHEEN_ROUGHNESS</c>).</summary>
    public const float MinSheenRoughness = 0.07f;

    /// <summary>The surface of a glTF metallic-roughness material.</summary>
    public static BsdfSurface MakeSurface(Vector3 baseColor, float metallic, float roughness) =>
        new(baseColor * (1f - metallic), Vector3.Lerp(new Vector3(DielectricF0), baseColor, metallic), roughness);

    /// <summary>
    /// The surface of a glTF material with <c>KHR_materials_ior</c> and <c>KHR_materials_specular</c> (<c>makeBsdfSurface</c>): what is not metal reflects <c>((ior - 1) / (ior + 1))^2</c> at normal
    /// incidence, tinted by <paramref name="specularColor"/> (kept to 1 at most) and scaled by <paramref name="specularWeight"/>, which is also its reflectance at grazing angles.
    /// </summary>
    public static BsdfSurface MakeSurface(Vector3 baseColor, float metallic, float roughness, float ior, Vector3 specularColor, float specularWeight)
    {
        float f0Ior = (ior - 1f) / (ior + 1f);
        Vector3 dielectricF0 = Vector3.Min(f0Ior * f0Ior * specularColor, Vector3.One) * specularWeight;
        return new BsdfSurface(baseColor * (1f - metallic), Vector3.Lerp(dielectricF0, baseColor, metallic), roughness, F90: float.Lerp(specularWeight, 1f, metallic), DimByMax: true);
    }

    /// <summary>The anisotropic GGX distribution (Burley 2012): <paramref name="alphaT"/> along the tangent and <paramref name="alphaB"/> along the bitangent (<c>bsdfDistributionGgxAniso</c>).</summary>
    public static float DistributionGgxAniso(float noh, float toh, float boh, float alphaT, float alphaB)
    {
        float tt = toh / alphaT;
        float bb = boh / alphaB;
        float d = (tt * tt) + (bb * bb) + (noh * noh);
        return 1f / (MathF.PI * alphaT * alphaB * d * d);
    }

    /// <summary>Smith's height-correlated visibility for the anisotropic lobe (<c>bsdfVisibilitySmithGgxAniso</c>).</summary>
    public static float VisibilitySmithGgxAniso(float nov, float nol, float tov, float bov, float tol, float bol, float alphaT, float alphaB)
    {
        float av2 = (alphaT * alphaT * tov * tov) + (alphaB * alphaB * bov * bov);
        float al2 = (alphaT * alphaT * tol * tol) + (alphaB * alphaB * bol * bol);
        float ggxV = nol * MathF.Sqrt((nov * nov) + av2);
        float ggxL = nov * MathF.Sqrt((nol * nol) + al2);
        return 0.5f / MathF.Max(ggxV + ggxL, 1e-5f);
    }

    /// <summary>The sheen lobe's "Charlie" distribution (Estevez and Kulla 2017), <c>(2 + 1 / alpha) sin(thetaH)^(1 / alpha) / (2 pi)</c>, from <c>sin^2 thetaH</c> (<c>bsdfDistributionCharlie</c>).</summary>
    public static float DistributionCharlie(float oneMinusNoH2, float alpha)
    {
        float invAlpha = 1f / alpha;
        return (2f + invAlpha) * MathF.Pow(MathF.Max(oneMinusNoH2, 1e-6f), 0.5f * invAlpha) / (2f * MathF.PI);
    }

    /// <summary>The sheen lobe's visibility (Neubelt and Pettineo 2013), <c>1 / (4 (NoL + NoV - NoL NoV))</c>, at most 1 (<c>bsdfVisibilityNeubelt</c>).</summary>
    public static float VisibilityNeubelt(float nov, float nol) => Math.Clamp(1f / (4f * (nol + nov - (nol * nov))), 0f, 1f);

    /// <summary>
    /// The albedo of the sheen lobe without its colour (<c>bsdfIntegrateSheen</c>), in double precision with the same sample points: <paramref name="sampleCount"/> points of a Hammersley set over the
    /// hemisphere of light directions, uniform in the cosine of their angle with the normal.
    /// </summary>
    /// <param name="nov">The cosine of the angle between the normal and the view direction, above 0.</param>
    /// <param name="roughness">The perceptual sheen roughness (kept at <see cref="MinSheenRoughness"/> or more).</param>
    /// <param name="sampleCount">How many points integrate it.</param>
    public static double IntegrateSheen(double nov, double roughness, int sampleCount)
    {
        double r = Math.Clamp(roughness, MinSheenRoughness, 1.0);
        double alpha = r * r;
        double invAlpha = 1.0 / alpha;
        double vx = Math.Sqrt(Math.Max(1.0 - (nov * nov), 0.0));
        double sum = 0;
        for (int i = 0; i < sampleCount; i++)
        {
            double phi = 2.0 * Math.PI * ((i + 0.5) / sampleCount);
            double cosTheta = ReverseBits((uint)i) * 2.3283064365386963e-10;
            double sinTheta = Math.Sqrt(Math.Max(1.0 - (cosTheta * cosTheta), 0.0));
            double lx = sinTheta * Math.Cos(phi);
            double ly = sinTheta * Math.Sin(phi);
            double hx = lx + vx;
            double hz = cosTheta + nov;
            double length = Math.Sqrt((hx * hx) + (ly * ly) + (hz * hz));
            double nohSquared = hz * hz / (length * length);
            double sin2 = Math.Max(1.0 - nohSquared, 1e-6);
            double d = (2.0 + invAlpha) * Math.Pow(sin2, 0.5 * invAlpha) / (2.0 * Math.PI);
            double v = Math.Clamp(1.0 / (4.0 * (cosTheta + nov - (cosTheta * nov))), 0.0, 1.0);
            sum += d * v * cosTheta;
        }

        return sum * 2.0 * Math.PI / sampleCount;
    }

    /// <summary>The sheen table on the CPU: <paramref name="size"/> x <paramref name="size"/> values (NoV along x, roughness along y, as the DFG table's third channel is), every one integrated like the GPU's.</summary>
    public static float[] BuildSheenTable(int size, int sampleCount)
    {
        float[] table = new float[size * size];
        System.Threading.Tasks.Parallel.For(0, size, y =>
        {
            for (int x = 0; x < size; x++)
            {
                table[(y * size) + x] = (float)IntegrateSheen(DfgNoV(x, size), DfgRoughness(y, size), sampleCount);
            }
        });
        return table;
    }

    /// <summary>A one-channel table (<see cref="BuildSheenTable"/>) read bilinearly the way the forward pass reads the DFG table's third channel.</summary>
    public static float LookupSheen(float[] table, int size, float nov, float roughness)
    {
        float fx = Math.Clamp(nov, 0f, 1f) * (size - 1);
        float fy = Math.Clamp(roughness, 0f, 1f) * (size - 1);
        int x0 = Math.Min((int)fx, size - 2);
        int y0 = Math.Min((int)fy, size - 2);
        float tx = fx - x0;
        float ty = fy - y0;
        float top = float.Lerp(table[(y0 * size) + x0], table[(y0 * size) + x0 + 1], tx);
        float bottom = float.Lerp(table[((y0 + 1) * size) + x0], table[((y0 + 1) * size) + x0 + 1], tx);
        return float.Lerp(top, bottom, ty);
    }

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

    /// <summary>The scale of a specular lobe for the light that bounces more than once between its microfacets, from its DFG values, f0 and f90 (<c>bsdfMultipleScatteringRatio</c>).</summary>
    public static Vector3 MultipleScatteringRatio(float a, float b, Vector3 f0, float f90)
    {
        float ems = Math.Clamp(1f - (a + b), 0f, 1f);
        Vector3 favg = f0 + ((new Vector3(f90) - f0) / 21f);
        return ems * favg / (Vector3.One - (favg * ems));
    }

    /// <summary>
    /// The energy of a surface seen at the angle <paramref name="lookups"/> are for (<c>bsdfEnergy</c>). With <paramref name="multipleScattering"/> the specular lobe is scaled up by the light it loses
    /// to bounces between its microfacets (the closed form of Fdez-Aguera 2019): <c>1 + Ems * Favg / (1 - Favg * Ems)</c>, with <c>Ems = 1 - (A + B)</c> and <c>Favg = f0 + (f90 - f0) / 21</c>; the
    /// single-scattering albedo is <c>f0 * A + f90 * B</c>. The clearcoat is such a lobe of its own (f0 0.04, f90 1) of the layer's weight, and the sheen's albedo is the table's value.
    /// </summary>
    public static BsdfEnergy Energy(BsdfSurface surface, BsdfLookups lookups, bool multipleScattering)
    {
        Vector3 fssEss = (surface.F0 * lookups.A) + new Vector3(surface.F90 * lookups.B);
        Vector3 ratio = multipleScattering ? MultipleScatteringRatio(lookups.A, lookups.B, surface.F0, surface.F90) : Vector3.Zero;
        Vector3 scale = Vector3.One + ratio;
        Vector3 albedo = fssEss * scale;

        float coatScale = 1f;
        float coatAlbedo = 0f;
        if (surface.Clearcoat > 0f)
        {
            coatScale = 1f + (multipleScattering ? MultipleScatteringRatio(lookups.CoatA, lookups.CoatB, new Vector3(ClearcoatF0), 1f).X : 0f);
            coatAlbedo = Math.Clamp(surface.Clearcoat * ((ClearcoatF0 * lookups.CoatA) + lookups.CoatB) * coatScale, 0f, 1f);
        }

        float sheenAlbedoView = 0f;
        Vector3 sheenAlbedo = Vector3.Zero;
        float sheenScale = 1f;
        if (surface.SheenMax > 0f)
        {
            sheenAlbedoView = MathF.Min(lookups.SheenAlbedo, 1f);
            sheenAlbedo = surface.SheenColor * sheenAlbedoView;
            sheenScale = Math.Clamp(1f - (surface.SheenMax * sheenAlbedoView), 0f, 1f);
        }

        Vector3 diffuseWeight = Vector3.Clamp(Vector3.One - albedo, Vector3.Zero, Vector3.One);
        if (surface.DimByMax)
        {
            diffuseWeight = Vector3.One * Math.Clamp(1f - MathF.Max(albedo.X, MathF.Max(albedo.Y, albedo.Z)), 0f, 1f);
        }

        return new BsdfEnergy(scale, albedo, diffuseWeight, coatScale, coatAlbedo, sheenAlbedoView, sheenAlbedo, sheenScale);
    }

    /// <summary>The angles of light from <paramref name="l"/> seen from <paramref name="v"/> on a surface whose normal is <paramref name="n"/> and whose clearcoat's is <paramref name="nc"/> (<c>bsdfAngles</c>).</summary>
    public static BsdfAngles Angles(BsdfSurface surface, Vector3 n, Vector3 nc, Vector3 v, Vector3 l)
    {
        Vector3 h = Vector3.Normalize(l + v);
        Vector3 nxh = Vector3.Cross(n, h);
        Vector3 ncxh = Vector3.Cross(nc, h);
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
            Vector3.Dot(nxh, nxh),
            MathF.Max(Vector3.Dot(nc, v), 1e-4f),
            Vector3.Dot(nc, l),
            Math.Clamp(Vector3.Dot(nc, h), 0f, 1f),
            Vector3.Dot(ncxh, ncxh));
    }

    /// <summary>The angles of light from <paramref name="l"/> seen from <paramref name="v"/> on a surface whose normal is <paramref name="n"/> and whose clearcoat has the same.</summary>
    public static BsdfAngles Angles(BsdfSurface surface, Vector3 n, Vector3 v, Vector3 l) => Angles(surface, n, n, v, l);

    /// <summary>
    /// The BSDF's value for the light at <paramref name="angles"/> (<c>evaluateBsdf</c>). The layers, from the top: the clearcoat's lobe, and under it, dimmed by what the clearcoat reflects, the sheen's lobe and the
    /// base's lobes dimmed by what the sheen reflects (by the larger of its albedo seen from the viewer and from the light, each kept at 1 or less). The base's lobes are zero for light below the base's normal
    /// (<c>NoL</c> not above 0); the clearcoat's own normal may still face the light.
    /// </summary>
    public static BsdfValue Evaluate(BsdfSurface surface, BsdfEnergy energy, BsdfAngles angles)
    {
        Vector3 diffuse = Vector3.Zero;
        Vector3 specular = Vector3.Zero;
        Vector3 sheen = Vector3.Zero;
        Vector3 coat = Vector3.Zero;
        float sheenMax = surface.SheenMax;
        float transmitted = surface.Clearcoat > 0f ? 1f - energy.CoatAlbedo : 1f;
        if (angles.NoL > 0f)
        {
            diffuse = surface.DiffuseColor * energy.DiffuseWeight / MathF.PI;
            if (surface.IsAnisotropic)
            {
                float d = DistributionGgxAniso(angles.NoH, angles.ToH, angles.BoH, surface.AlphaT, surface.Alpha);
                float v = VisibilitySmithGgxAniso(angles.NoV, angles.NoL, angles.ToV, angles.BoV, angles.ToL, angles.BoL, surface.AlphaT, surface.Alpha);
                specular = FresnelSchlick(surface.F0, surface.F90, angles.VoH) * (d * v) * energy.SpecularScale;
            }
            else
            {
                specular = FresnelSchlick(surface.F0, surface.F90, angles.VoH) * (DistributionGgxSin(angles.NoH, angles.Sin2H, surface.Alpha) * VisibilitySmithGgx(angles.NoV, angles.NoL, surface.Alpha)) * energy.SpecularScale;
            }

            if (sheenMax > 0f)
            {
                float scale = Math.Clamp(1f - (sheenMax * MathF.Max(energy.SheenAlbedoView, MathF.Min(angles.SheenAlbedoL, 1f))), 0f, 1f);
                diffuse *= scale;
                specular *= scale;
                sheen = surface.SheenColor * (DistributionCharlie(angles.Sin2H, surface.SheenAlpha) * VisibilityNeubelt(angles.NoV, angles.NoL));
            }

            diffuse *= transmitted;
            specular *= transmitted;
            sheen *= transmitted;
        }

        if (surface.Clearcoat > 0f && angles.CoatNoL > 0f)
        {
            float x = 1f - angles.VoH;
            float fresnel = ClearcoatF0 + ((1f - ClearcoatF0) * x * x * x * x * x);
            float lobe = DistributionGgxSin(angles.CoatNoH, angles.CoatSin2H, surface.ClearcoatAlpha) * VisibilitySmithGgx(angles.CoatNoV, angles.CoatNoL, surface.ClearcoatAlpha);
            coat = Vector3.One * (surface.Clearcoat * fresnel * lobe * energy.CoatScale);
        }

        return new BsdfValue(diffuse, specular, sheen, coat);
    }

    /// <summary>The BSDF's value for light from <paramref name="l"/> seen from <paramref name="v"/>, on a surface whose normal is <paramref name="n"/> (zero for light from below it).</summary>
    public static BsdfValue Evaluate(BsdfSurface surface, BsdfEnergy energy, Vector3 n, Vector3 v, Vector3 l) =>
        Vector3.Dot(n, l) <= 0f ? default : Evaluate(surface, energy, Angles(surface, n, v, l));

    /// <summary>
    /// What the surface shows of an environment (<c>bsdfAmbient</c>): <paramref name="coatRadiance"/> and <paramref name="coatSpecularOcclusion"/> are the clearcoat's reflection's radiance and occlusion; the
    /// sheen layer reflects the diffuse radiance.
    /// </summary>
    public static Vector3 Ambient(BsdfSurface surface, BsdfEnergy energy, Vector3 diffuseRadiance, Vector3 specularRadiance, Vector3 coatRadiance, float occlusion, float specularOcclusion, float coatSpecularOcclusion)
    {
        Vector3 baseLight = (diffuseRadiance * surface.DiffuseColor * energy.DiffuseWeight * occlusion) + (specularRadiance * energy.SpecularAlbedo * specularOcclusion);
        Vector3 layered = (baseLight * energy.SheenScale) + (diffuseRadiance * energy.SheenAlbedo * occlusion);
        return (layered * (1f - energy.CoatAlbedo)) + (coatRadiance * (energy.CoatAlbedo * coatSpecularOcclusion));
    }

    /// <summary>
    /// What a surface shows of an environment that is not the same from everywhere (<c>bsdfImageBased</c>): <paramref name="irradiance"/> is the irradiance over pi on it, the radiances the environment prefiltered
    /// for each lobe. The light that bounced more than once between the microfacets is lit by the irradiance (Fdez-Aguera 2019); in a uniform environment this is <c>Ambient</c>.
    /// </summary>
    public static Vector3 ImageBased(BsdfSurface surface, BsdfEnergy energy, Vector3 irradiance, Vector3 specularRadiance, Vector3 coatRadiance, float occlusion, float specularOcclusion, float coatSpecularOcclusion)
    {
        Vector3 single = energy.SpecularAlbedo / energy.SpecularScale;
        Vector3 multiple = energy.SpecularAlbedo - single;
        Vector3 baseLight = (irradiance * surface.DiffuseColor * energy.DiffuseWeight * occlusion) + (((specularRadiance * single) + (irradiance * multiple)) * specularOcclusion);
        Vector3 layered = (baseLight * energy.SheenScale) + (irradiance * energy.SheenAlbedo * occlusion);
        return (layered * (1f - energy.CoatAlbedo)) + (coatRadiance * (energy.CoatAlbedo * coatSpecularOcclusion));
    }

    /// <summary>What the surface shows of an environment (<c>bsdfAmbient</c>) when its clearcoat, if it has one, reflects what the base does.</summary>
    public static Vector3 Ambient(BsdfSurface surface, BsdfEnergy energy, Vector3 diffuseRadiance, Vector3 specularRadiance, float occlusion, float specularOcclusion) =>
        Ambient(surface, energy, diffuseRadiance, specularRadiance, specularRadiance, occlusion, specularOcclusion, specularOcclusion);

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

    /// <summary>
    /// The normal a reflection of an environment is taken from (<c>bsdfAnisotropicNormal</c>): a surface stretched along its tangent reflects as if it were curved around its bitangent, so the normal turns toward the
    /// part of <paramref name="v"/> that is across the bitangent, by the anisotropy and (it fades on a smooth surface) by <c>5 * roughness</c>. A surface that is not anisotropic keeps <paramref name="n"/>.
    /// </summary>
    public static Vector3 AnisotropicNormal(BsdfSurface surface, Vector3 n, Vector3 v)
    {
        if (!surface.IsAnisotropic)
        {
            return n;
        }

        Vector3 acrossTangent = Vector3.Cross(surface.Bitangent, v);
        Vector3 facing = Vector3.Cross(acrossTangent, surface.Bitangent);
        Vector3 bent = Vector3.Lerp(n, facing, surface.Anisotropy * Math.Clamp(5f * surface.Roughness, 0f, 1f));
        return bent.LengthSquared() > 1e-8f ? Vector3.Normalize(bent) : n;
    }

    // ---- Sampling a direction (path tracing) -----------------------------------------------------------------------------------

    /// <summary>The smallest probability sum that tells the lobes apart (<c>BSDF_MIN_PROBABILITY</c>); below it the diffuse lobe alone is drawn.</summary>
    public const float MinProbability = 1e-6f;

    /// <summary>The luminance of a color (<c>bsdfLuminance</c>).</summary>
    public static float Luminance(Vector3 color) => Vector3.Dot(color, new Vector3(0.2126f, 0.7152f, 0.0722f));

    /// <summary>Two unit vectors that make a frame with the unit vector <paramref name="n"/> (<c>bsdfBasis</c>).</summary>
    public static (Vector3 T, Vector3 B) Basis(Vector3 n)
    {
        float s = n.Z >= 0f ? 1f : -1f;
        float a = -1f / (s + n.Z);
        float c = n.X * n.Y * a;
        return (new Vector3(1f + (s * n.X * n.X * a), s * c, -s * n.X), new Vector3(c, s + (n.Y * n.Y * a), -n.Y));
    }

    /// <summary>A direction in tangent space drawn with the density NoL / pi (<c>bsdfSampleCosine</c>).</summary>
    public static Vector3 SampleCosine(float u1, float u2)
    {
        float phi = 2f * MathF.PI * u1;
        float sinTheta = MathF.Sqrt(u2);
        return new Vector3(sinTheta * MathF.Cos(phi), sinTheta * MathF.Sin(phi), MathF.Sqrt(1f - u2));
    }

    /// <summary>The probability of drawing a direction from each lobe, from what the lobes reflect (<c>bsdfLobes</c>).</summary>
    public static BsdfLobes Lobes(BsdfSurface surface, BsdfEnergy energy)
    {
        float underCoat = 1f - energy.CoatAlbedo;
        float baseShare = underCoat * energy.SheenScale;
        float diffuse = Luminance(surface.DiffuseColor * energy.DiffuseWeight) * baseShare;
        float specular = Luminance(energy.SpecularAlbedo) * baseShare;
        float coat = energy.CoatAlbedo;
        float sheen = Luminance(energy.SheenAlbedo) * underCoat;
        float sum = diffuse + specular + coat + sheen;
        return sum > MinProbability ? new BsdfLobes(diffuse / sum, specular / sum, coat / sum, sheen / sum) : new BsdfLobes(1f, 0f, 0f, 0f);
    }

    /// <summary>
    /// A half vector of the GGX lobe of alphas (<paramref name="alphaT"/> along x, <paramref name="alphaB"/> along y), in the frame whose z is the normal, drawn with the density of the normals a viewer in direction
    /// <paramref name="v"/> (z above 0) sees: D(h) * G1(v) * max(0, v.h) / v.z (Heitz 2018, Listing 1; <c>bsdfSampleVisibleNormal</c>).
    /// </summary>
    public static Vector3 SampleVisibleNormal(Vector3 v, float alphaT, float alphaB, float u1, float u2)
    {
        Vector3 vh = Vector3.Normalize(new Vector3(alphaT * v.X, alphaB * v.Y, v.Z));
        float lengthSquared = (vh.X * vh.X) + (vh.Y * vh.Y);
        Vector3 t1 = lengthSquared > 1e-12f ? new Vector3(-vh.Y, vh.X, 0f) / MathF.Sqrt(lengthSquared) : Vector3.UnitX;
        Vector3 t2 = Vector3.Cross(vh, t1);
        float r = MathF.Sqrt(u1);
        float phi = 2f * MathF.PI * u2;
        float p1 = r * MathF.Cos(phi);
        float p2 = r * MathF.Sin(phi);
        float s = 0.5f * (1f + vh.Z);
        p2 = ((1f - s) * MathF.Sqrt(MathF.Max(1f - (p1 * p1), 0f))) + (s * p2);
        Vector3 nh = (p1 * t1) + (p2 * t2) + (MathF.Sqrt(MathF.Max(1f - (p1 * p1) - (p2 * p2), 0f)) * vh);
        return Vector3.Normalize(new Vector3(alphaT * nh.X, alphaB * nh.Y, MathF.Max(nh.Z, 0f)));
    }

    /// <summary>The density, per steradian of the light direction, of the direction that reflects v about the visible normal (<c>bsdfVisibleNormalPdf</c>): G1(v) * D(h) / (4 * NoV).</summary>
    public static float VisibleNormalPdf(float nov, float noh, float oneMinusNoH2, float alpha)
    {
        float a2 = alpha * alpha;
        float g1 = 2f * nov / (nov + MathF.Sqrt(a2 + ((1f - a2) * nov * nov)));
        return g1 * DistributionGgxSin(noh, oneMinusNoH2, alpha) / (4f * nov);
    }

    /// <summary>The density of the anisotropic lobe's visible normals (<c>bsdfVisibleNormalPdfAniso</c>).</summary>
    public static float VisibleNormalPdfAniso(float nov, float tov, float bov, float noh, float toh, float boh, float alphaT, float alphaB)
    {
        float g1 = 2f * nov / (nov + MathF.Sqrt((nov * nov) + (alphaT * alphaT * tov * tov) + (alphaB * alphaB * bov * bov)));
        return g1 * DistributionGgxAniso(noh, toh, boh, alphaT, alphaB) / (4f * nov);
    }

    /// <summary>
    /// The density of drawing the direction <paramref name="l"/> from the lobes of the surface seen from <paramref name="v"/>: the mixture of the lobes' densities, weighted by their probabilities
    /// (<see cref="Lobes"/>; <c>bsdfPdf</c>). <paramref name="n"/> is the surface's normal and <paramref name="nc"/> its clearcoat's.
    /// </summary>
    public static float Pdf(BsdfSurface surface, BsdfEnergy energy, Vector3 n, Vector3 nc, Vector3 v, Vector3 l)
    {
        BsdfLobes lobes = Lobes(surface, energy);
        Vector3 h = Vector3.Normalize(l + v);
        float voh = Vector3.Dot(v, h);
        float pdf = 0f;
        float nol = Vector3.Dot(n, l);
        if (nol > 0f)
        {
            pdf += (lobes.Diffuse + lobes.Sheen) * nol / MathF.PI;
            if (lobes.Specular > 0f && voh > 0f)
            {
                float nov = MathF.Max(Vector3.Dot(n, v), 1e-4f);
                float noh = Math.Clamp(Vector3.Dot(n, h), 0f, 1f);
                Vector3 nxh = Vector3.Cross(n, h);
                pdf += surface.IsAnisotropic
                    ? lobes.Specular * VisibleNormalPdfAniso(nov, Vector3.Dot(surface.Tangent, v), Vector3.Dot(surface.Bitangent, v), noh, Vector3.Dot(surface.Tangent, h), Vector3.Dot(surface.Bitangent, h), surface.AlphaT, surface.Alpha)
                    : lobes.Specular * VisibleNormalPdf(nov, noh, Vector3.Dot(nxh, nxh), surface.Alpha);
            }
        }

        if (lobes.Coat > 0f && voh > 0f && Vector3.Dot(nc, l) > 0f)
        {
            Vector3 ncxh = Vector3.Cross(nc, h);
            pdf += lobes.Coat * VisibleNormalPdf(MathF.Max(Vector3.Dot(nc, v), 1e-4f), Math.Clamp(Vector3.Dot(nc, h), 0f, 1f), Vector3.Dot(ncxh, ncxh), surface.ClearcoatAlpha);
        }

        return pdf;
    }

    /// <summary>
    /// A direction drawn from the surface's lobes (<c>bsdfSample</c>): the lobe by <paramref name="u"/>.X, the direction by Y and Z, all uniform in [0, 1). False for a draw that goes below the surface (the sample is
    /// lost, which is what the density integrating to less than 1 accounts for); otherwise the unit direction and its <see cref="Pdf"/>.
    /// </summary>
    public static bool TrySample(BsdfSurface surface, BsdfEnergy energy, Vector3 n, Vector3 nc, Vector3 v, Vector3 u, out Vector3 direction, out float pdf)
    {
        BsdfLobes lobes = Lobes(surface, energy);
        direction = Vector3.UnitZ;
        pdf = 0f;
        Vector3 l;
        if (u.X < lobes.Diffuse + lobes.Sheen)
        {
            (Vector3 t, Vector3 b) = Basis(n);
            Vector3 local = SampleCosine(u.Y, u.Z);
            l = (t * local.X) + (b * local.Y) + (n * local.Z);
        }
        else
        {
            bool coat = u.X >= lobes.Diffuse + lobes.Sheen + lobes.Specular;
            Vector3 normal = coat ? nc : n;
            Vector3 t;
            Vector3 b;
            float alphaT;
            float alphaB;
            if (!coat && surface.IsAnisotropic)
            {
                t = surface.Tangent;
                b = surface.Bitangent;
                alphaT = surface.AlphaT;
                alphaB = surface.Alpha;
            }
            else
            {
                (t, b) = Basis(normal);
                alphaT = coat ? surface.ClearcoatAlpha : surface.Alpha;
                alphaB = alphaT;
            }

            var local = new Vector3(Vector3.Dot(v, t), Vector3.Dot(v, b), MathF.Max(Vector3.Dot(v, normal), 1e-3f));
            Vector3 h = SampleVisibleNormal(local, alphaT, alphaB, u.Y, u.Z);
            Vector3 reflected = (2f * Vector3.Dot(local, h) * h) - local;
            if (reflected.Z <= 0f)
            {
                return false;
            }

            l = (t * reflected.X) + (b * reflected.Y) + (normal * reflected.Z);
        }

        l = Vector3.Normalize(l);
        pdf = Pdf(surface, energy, n, nc, v, l);
        if (!(pdf > 0f))
        {
            return false;
        }

        direction = l;
        return true;
    }
}
