// The engine's one BSDF: glTF metallic-roughness (a Lambert diffuse lobe and a GGX specular lobe) with multiple-scattering energy compensation, and the glTF layers over it: a clearcoat, a sheen,
// an anisotropic specular lobe, and the specular colour and index of refraction of KHR_materials_specular and KHR_materials_ior. The forward pass lights its pixels with it, and a
// path tracer will use the same functions as its reference, so nothing here reads a resource or a frame's data: the caller passes plain numbers (the tables' values, in BsdfLookups).
// Weft.Rendering/BsdfMath.cs is the twin on the CPU, and Docs/manual/graphics/materials.md has the maths and the references.
//
// Conventions: directions point away from the surface (N the normal, V toward the viewer, L toward the light, H = normalize(L + V)). A BSDF's value is per steradian and does not
// include the cosine of the light's angle (NoL); the callers multiply by it. Roughness is the glTF (perceptual) roughness r, and alpha = r * r is what the GGX functions take.
// BsdfSurface holds the parameters of every lobe, BsdfLookups the values read from tables (the DFG table at the base lobe's roughness, at the clearcoat's, and the sheen's albedo), filled by
// one helper, sampleBsdfLookups in common.slang), BsdfEnergy what the lobes together reflect of a uniform white environment (and so how much the layers under another one are dimmed),
// BsdfAngles the cosines of one light direction (with the tangent-frame ones for anisotropy, and the clearcoat's own), and BsdfValue the lobes' values, one member per lobe. The layers go over
// the base in the order of the glTF extensions: the sheen over the base, the clearcoat over both, each dimming what is under it by the albedo of its own lobe.
#pragma once

static const float BSDF_PI = 3.14159265358979;

// The smallest GGX alpha. A perfectly smooth surface has a delta lobe that no point light can show; this keeps the highlight a finite, very bright dot.
static const float BSDF_MIN_ALPHA = 0.002;

// The reflectance at normal incidence of what is not metal (glTF: ior 1.5).
static const float BSDF_DIELECTRIC_F0 = 0.04;

// The clearcoat is a dielectric of index 1.5 too (KHR_materials_clearcoat): the same reflectance at normal incidence.
static const float BSDF_CLEARCOAT_F0 = 0.04;

// The smallest roughness of the sheen lobe: Charlie's distribution has a power of 1 / alpha, so a roughness of 0 would be a power of infinity.
static const float BSDF_MIN_SHEEN_ROUGHNESS = 0.07;

// ---- The surface -----------------------------------------------------------------------------------------------------------------------------------------------------------------

struct BsdfSurface
{
    float3 diffuseColor;      // the albedo of the diffuse lobe: the base color of what is not metal
    float3 f0;                // the specular lobe's reflectance at normal incidence: a dielectric's 0.04, a metal's base color
    float f90;                // its reflectance at grazing angles: 1, or less where KHR_materials_specular says so
    float roughness;          // perceptual, 0 (mirror) to 1
    float alpha;              // roughness * roughness, never below BSDF_MIN_ALPHA
    float alphaT;             // the specular lobe's alpha along the tangent: alpha for an isotropic surface, larger (up to 1) for an anisotropic one (alpha is then the one along the bitangent)
    float3 tangent;           // the tangent frame of an anisotropic specular lobe (unit vectors, perpendicular to the normal); both zero: isotropic. BsdfAngles carries the dot products with it
    float3 bitangent;
    float clearcoat;          // KHR_materials_clearcoat: the weight of the clearcoat layer, 0 (none) to 1
    float clearcoatRoughness; // its perceptual roughness
    float clearcoatAlpha;     // its GGX alpha
    float dimByMax;           // 1 where the diffuse is dimmed by the largest channel of the specular's reflectance (KHR_materials_specular does: a saturated specular colour must not shift the diffuse's hue), 0 per channel
    float3 sheenColor;        // KHR_materials_sheen: the colour of the sheen layer (zero: none)
    float sheenRoughness;     // its perceptual roughness, never below BSDF_MIN_SHEEN_ROUGHNESS
    float sheenAlpha;         // sheenRoughness * sheenRoughness
};

// The surface of a glTF metallic-roughness material.
BsdfSurface makeBsdfSurface(float3 baseColor, float metallic, float roughness)
{
    BsdfSurface surface;
    surface.diffuseColor = baseColor * (1.0 - metallic);
    surface.f0 = lerp(float3(BSDF_DIELECTRIC_F0, BSDF_DIELECTRIC_F0, BSDF_DIELECTRIC_F0), baseColor, metallic);
    surface.f90 = 1.0;
    surface.roughness = roughness;
    surface.alpha = max(roughness * roughness, BSDF_MIN_ALPHA);
    surface.alphaT = surface.alpha;
    surface.tangent = float3(0.0, 0.0, 0.0);
    surface.bitangent = float3(0.0, 0.0, 0.0);
    surface.dimByMax = 0.0;
    surface.clearcoat = 0.0;
    surface.clearcoatRoughness = 0.0;
    surface.clearcoatAlpha = BSDF_MIN_ALPHA;
    surface.sheenColor = float3(0.0, 0.0, 0.0);
    surface.sheenRoughness = 1.0;
    surface.sheenAlpha = 1.0;
    return surface;
}

// The surface of a glTF material with KHR_materials_ior and KHR_materials_specular: what is not metal reflects f0 = ((ior - 1) / (ior + 1))^2 at normal incidence, tinted by `specularColor` and
// scaled by `specularWeight` (at most 1; the reflectance at grazing angles is then the weight instead of 1), so ior = 1.5, a white specular colour and a weight of 1 are the plain material.
// A metal keeps its base color as f0 and 1 as f90.
BsdfSurface makeBsdfSurface(float3 baseColor, float metallic, float roughness, float ior, float3 specularColor, float specularWeight)
{
    BsdfSurface surface = makeBsdfSurface(baseColor, metallic, roughness);
    float f0Ior = (ior - 1.0) / (ior + 1.0);
    float3 dielectricF0 = min(f0Ior * f0Ior * specularColor, float3(1.0, 1.0, 1.0)) * specularWeight;
    surface.f0 = lerp(dielectricF0, baseColor, metallic);
    surface.f90 = lerp(specularWeight, 1.0, metallic);
    surface.dimByMax = 1.0;
    return surface;
}

// Gives the surface a tangent frame, for the lobes that are not the same in every direction around the normal.
void bsdfSetFrame(inout BsdfSurface surface, float3 tangent, float3 bitangent)
{
    surface.tangent = tangent;
    surface.bitangent = bitangent;
}

// KHR_materials_anisotropy: the specular lobe is stretched along `tangent` (a unit vector perpendicular to the normal; `bitangent` is the normal crossed with it). The alpha along the tangent
// grows from the surface's alpha to 1 with the square of the strength (0 to 1), the one along the bitangent stays.
void bsdfSetAnisotropy(inout BsdfSurface surface, float strength, float3 tangent, float3 bitangent)
{
    bsdfSetFrame(surface, tangent, bitangent);
    surface.alphaT = lerp(surface.alpha, 1.0, strength * strength);
}

bool bsdfIsAnisotropic(BsdfSurface surface)
{
    return surface.alphaT > surface.alpha;
}

// The roughness the DFG table is read at: the surface's, or for an anisotropic lobe the one of the isotropic lobe whose alpha is the root mean square of the two. It is an estimate: an anisotropic
// lobe's albedo depends on the azimuth of the view around the tangent frame, which a table of isotropic lobes cannot follow. Of the means that were tried (the root mean square, the
// arithmetic and the geometric ones) it gives the smallest error in the albedo that results; the compensation scale comes from it, so a white anisotropic metal under lights reflects between 0.59 and
// 1.12 of what arrives over roughness 0.045 to 0.5, strength 0.3 to 1, NoV 0.05 to 1 and every azimuth (see Docs/manual/graphics/materials.md), while the ambient term is exactly the table's. An
// albedo table that knows the view's azimuth would remove the difference.
float bsdfLookupRoughness(BsdfSurface surface)
{
    return bsdfIsAnisotropic(surface) ? sqrt(sqrt(0.5 * (surface.alphaT * surface.alphaT + surface.alpha * surface.alpha))) : surface.roughness;
}

// KHR_materials_clearcoat: a clear dielectric layer of the given weight (0 to 1) and perceptual roughness over everything else.
void bsdfSetClearcoat(inout BsdfSurface surface, float weight, float roughness)
{
    surface.clearcoat = weight;
    surface.clearcoatRoughness = roughness;
    surface.clearcoatAlpha = max(roughness * roughness, BSDF_MIN_ALPHA);
}

// KHR_materials_sheen: a layer of fibres, of the given color and perceptual roughness, over the base.
void bsdfSetSheen(inout BsdfSurface surface, float3 color, float roughness)
{
    surface.sheenColor = color;
    surface.sheenRoughness = clamp(roughness, BSDF_MIN_SHEEN_ROUGHNESS, 1.0);
    surface.sheenAlpha = surface.sheenRoughness * surface.sheenRoughness;
}

float bsdfMax3(float3 v)
{
    return max(v.x, max(v.y, v.z));
}

// ---- GGX ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------

// The microfacet normals' distribution D (Trowbridge-Reitz, as Walter et al. 2007 write GGX): the density of normals along H, per steradian of H.
float bsdfDistributionGgx(float NoH, float alpha)
{
    float a2 = alpha * alpha;
    float d = NoH * NoH * (a2 - 1.0) + 1.0;
    return a2 / (BSDF_PI * d * d);
}

// The same from sin^2 of the angle between N and H, which the caller takes from |cross(N, H)|^2: NoH^2 (alpha^2 - 1) + 1 is sin^2 + alpha^2 cos^2, and for a smooth surface seen near the peak
// of its lobe the subtraction in the first form rounds away a percent or more of it in float. Used by evaluateBsdf; the value is the same.
float bsdfDistributionGgxSin(float NoH, float oneMinusNoH2, float alpha)
{
    float a2 = alpha * alpha;
    float d = oneMinusNoH2 + NoH * NoH * a2;
    return a2 / (BSDF_PI * d * d);
}

// The visibility V = G2 / (4 NoL NoV): Smith's masking-shadowing with the height-correlated form (Heitz 2014), so the specular lobe is D * V * F.
float bsdfVisibilitySmithGgx(float NoV, float NoL, float alpha)
{
    float a2 = alpha * alpha;
    float ggxV = NoL * sqrt(NoV * NoV * (1.0 - a2) + a2);
    float ggxL = NoV * sqrt(NoL * NoL * (1.0 - a2) + a2);
    return 0.5 / max(ggxV + ggxL, 1e-5);
}

float bsdfPow5(float x)
{
    float x2 = x * x;
    return x2 * x2 * x;
}

// Schlick's approximation of the Fresnel reflectance, from f0 at normal incidence to f90 at grazing angles.
float3 bsdfFresnelSchlick(float3 f0, float f90, float VoH)
{
    return f0 + (f90 - f0) * bsdfPow5(1.0 - VoH);
}

// The anisotropic GGX distribution (Burley, *Physically-Based Shading at Disney*, 2012): `alphaT` along the tangent and `alphaB` along the bitangent, with ToH and BoH the dot products of
// the half vector with them. It is the isotropic one when the two alphas are equal.
float bsdfDistributionGgxAniso(float NoH, float ToH, float BoH, float alphaT, float alphaB)
{
    float tt = ToH / alphaT;
    float bb = BoH / alphaB;
    float d = tt * tt + bb * bb + NoH * NoH;
    return 1.0 / (BSDF_PI * alphaT * alphaB * d * d);
}

// The same height-correlated Smith visibility for the anisotropic lobe (Heitz 2014, whose Lambda takes the alphas along the tangent and the bitangent): a direction's roughness is
// alphaT^2 ToX^2 + alphaB^2 BoX^2, where the isotropic form has alpha^2 (1 - NoX^2).
float bsdfVisibilitySmithGgxAniso(float NoV, float NoL, float ToV, float BoV, float ToL, float BoL, float alphaT, float alphaB)
{
    float av2 = alphaT * alphaT * ToV * ToV + alphaB * alphaB * BoV * BoV;
    float al2 = alphaT * alphaT * ToL * ToL + alphaB * alphaB * BoL * BoL;
    float ggxV = NoL * sqrt(NoV * NoV + av2);
    float ggxL = NoV * sqrt(NoL * NoL + al2);
    return 0.5 / max(ggxV + ggxL, 1e-5);
}

// The sheen lobe's distribution, "Charlie" (Estevez and Kulla, *Production Friendly Microfacet Sheen BRDF*, 2017): the density of fibres' normals, which is largest at grazing angles,
// (2 + 1 / alpha) sin(thetaH)^(1 / alpha) / (2 pi), from sin^2 of the angle between N and H.
float bsdfDistributionCharlie(float oneMinusNoH2, float alpha)
{
    float invAlpha = 1.0 / alpha;
    return (2.0 + invAlpha) * pow(max(oneMinusNoH2, 1e-6), 0.5 * invAlpha) / (2.0 * BSDF_PI);
}

// The sheen lobe's visibility term (Neubelt and Pettineo, *Crafting a Next-Gen Material Pipeline for The Order: 1886*, 2013), 1 / (4 (NoL + NoV - NoL NoV)), kept to 1 at most as glTF's
// KHR_materials_sheen does.
float bsdfVisibilityNeubelt(float NoV, float NoL)
{
    return saturate(1.0 / (4.0 * (NoL + NoV - NoL * NoV)));
}

// ---- Importance sampling -------------------------------------------------------------------------------------------------------------------------------------------

// A half vector H in tangent space (z is the normal) drawn with the density D(H) * NoH over the hemisphere, from two uniform numbers: the distribution of GGX's normals as it is, which is
// the sampling of the DFG table and of a prefiltered environment. The reflected direction is L = 2 * dot(V, H) * H - V, with the density bsdfGgxPdf.
float3 bsdfImportanceSampleGgx(float2 xi, float alpha)
{
    float phi = 2.0 * BSDF_PI * xi.x;
    float cosTheta = sqrt((1.0 - xi.y) / (1.0 + (alpha * alpha - 1.0) * xi.y));
    float sinTheta = sqrt(max(1.0 - cosTheta * cosTheta, 0.0));
    return float3(sinTheta * cos(phi), sinTheta * sin(phi), cosTheta);
}

// The density, per steradian of L, with which bsdfImportanceSampleGgx's half vector gives the direction L.
float bsdfGgxPdf(float NoH, float VoH, float alpha)
{
    return bsdfDistributionGgx(NoH, alpha) * NoH / max(4.0 * VoH, 1e-5);
}

// A direction in tangent space drawn with the density NoL / pi (Lambert's lobe).
float3 bsdfSampleCosine(float2 xi)
{
    float phi = 2.0 * BSDF_PI * xi.x;
    float cosTheta = sqrt(1.0 - xi.y);
    float sinTheta = sqrt(xi.y);
    return float3(sinTheta * cos(phi), sinTheta * sin(phi), cosTheta);
}

float bsdfCosinePdf(float NoL)
{
    return NoL / BSDF_PI;
}

// The two integrals of the split-sum approximation (Karis 2013) of the specular lobe's albedo for a Fresnel of f0 + (1 - f0) * (1 - VoH)^5: the albedo is f0 * A + B, with
// A = integral of (1 - (1 - VoH)^5) * D * V * NoL and B = integral of (1 - VoH)^5 * D * V * NoL over the hemisphere of L. They depend on NoV and the roughness only, so a table of them
// (dfg.slang makes it, indexed by NoV and roughness) serves every material. `sampleCount` points of a Hammersley set are used.
float2 bsdfIntegrateDfg(float NoV, float roughness, uint sampleCount)
{
    float alpha = max(roughness * roughness, BSDF_MIN_ALPHA);
    float3 V = float3(sqrt(max(1.0 - NoV * NoV, 0.0)), 0.0, NoV);
    float a = 0.0;
    float b = 0.0;
    for (uint i = 0; i < sampleCount; i++)
    {
        // Point i of a Hammersley set of sampleCount points, its first coordinate moved to the middle of its cell: (i + 0.5) / n, and the bits of i mirrored around the binary point.
        float2 xi = float2((float(i) + 0.5) / float(sampleCount), float(reversebits(i)) * 2.3283064365386963e-10);
        float3 H = bsdfImportanceSampleGgx(xi, alpha);
        float VoH = dot(V, H);
        float NoL = 2.0 * VoH * H.z - NoV;
        if (NoL > 0.0 && VoH > 0.0)
        {
            // V * NoL / pdf, with the pdf of L being D * NoH / (4 VoH): the D cancels.
            float weight = bsdfVisibilitySmithGgx(NoV, NoL, alpha) * 4.0 * NoL * VoH / H.z;
            float fc = bsdfPow5(1.0 - VoH);
            a += (1.0 - fc) * weight;
            b += fc * weight;
        }
    }

    return float2(a, b) / float(sampleCount);
}

// The albedo of the sheen lobe without its colour, E(NoV) = integral of D_charlie * V_neubelt * NoL over the hemisphere of light directions, seen from NoV, for a perceptual sheen roughness
// (clamped to BSDF_MIN_SHEEN_ROUGHNESS): what the sheen layer reflects of a white environment per unit of its colour, and what the layers under it are dimmed by. Charlie's distribution is not
// one that can be sampled by its normals, so the directions are a uniform Hammersley set over the hemisphere (dL = 2 pi per unit of cos theta). `sampleCount` points are used. The table the
// renderer reads is made of it (dfg.slang) in the third channel of the DFG table, which has the same two axes.
float bsdfIntegrateSheen(float NoV, float roughness, uint sampleCount)
{
    float alpha = clamp(roughness, BSDF_MIN_SHEEN_ROUGHNESS, 1.0);
    alpha *= alpha;
    float3 V = float3(sqrt(max(1.0 - NoV * NoV, 0.0)), 0.0, NoV);
    float sum = 0.0;
    for (uint i = 0; i < sampleCount; i++)
    {
        float2 xi = float2((float(i) + 0.5) / float(sampleCount), float(reversebits(i)) * 2.3283064365386963e-10);
        float phi = 2.0 * BSDF_PI * xi.x;
        float cosTheta = xi.y;
        float sinTheta = sqrt(max(1.0 - cosTheta * cosTheta, 0.0));
        float3 L = float3(sinTheta * cos(phi), sinTheta * sin(phi), cosTheta);
        float3 H = normalize(L + V);
        float oneMinusNoH2 = max(1.0 - H.z * H.z, 0.0);
        sum += bsdfDistributionCharlie(oneMinusNoH2, alpha) * bsdfVisibilityNeubelt(NoV, cosTheta) * cosTheta;
    }

    return sum * (2.0 * BSDF_PI) / float(sampleCount);
}

// ---- Energy ----------------------------------------------------------------------------------------------------------------------------------------------------------------------

// The numbers the BSDF reads from tables, for one surface seen at one angle: the caller fills them (sampleBsdfLookups in common.slang reads them from the textures; a test or a path tracer
// can fill them its own way), and bsdfEnergy turns them into what the lobes reflect. A layer that needs a table of its own adds a member.
struct BsdfLookups
{
    float2 dfg;               // the DFG table's A and B (see bsdfIntegrateDfg) at the angle and the surface's (lookup) roughness
    float2 coatDfg;           // the same at the clearcoat's roughness, and the angle between its normal and the view (zero without a clearcoat)
    float sheenAlbedo;        // bsdfIntegrateSheen at the angle and the sheen's roughness (zero without a sheen)
};

BsdfLookups bsdfNoLookups()
{
    BsdfLookups lookups;
    lookups.dfg = float2(0.0, 0.0);
    lookups.coatDfg = float2(0.0, 0.0);
    lookups.sheenAlbedo = 0.0;
    return lookups;
}

// What the lobes reflect, seen from one direction, of an environment that is white (radiance 1) in every direction: the directional albedo. It follows from the lookups at the pixel's
// NoV and roughness, and sets three things: how much the specular lobe is scaled by for the light it loses to multiple scattering, how much of a uniform environment its reflection
// shows, and how much the diffuse lobe is left with. The layers add what they reflect and what they leave to the ones under them.
struct BsdfEnergy
{
    float3 specularScale;     // multiplies the specular lobe's value: 1 plus the multiple-scattering share
    float3 specularAlbedo;    // what the specular lobes together reflect of a white environment
    float3 diffuseWeight;     // 1 - specularAlbedo: what the diffuse lobe gets, so that the sum stays below 1
    float coatScale;          // the clearcoat lobe's multiple-scattering scale (1 without a clearcoat)
    float coatAlbedo;         // what the clearcoat reflects of a white environment: its weight times its lobe's albedo (0 without a clearcoat); the layers under it get 1 - coatAlbedo
    float sheenAlbedoView;    // the sheen lobe's albedo without its colour, seen from V, kept at 1 or less (0 without a sheen): Charlie's lobe is not normalised, the table holds up to 1.9 near grazing angles
    float3 sheenAlbedo;       // what the sheen layer reflects of a white environment: its color times that
    float sheenScale;         // 1 - max(sheenColor) * sheenAlbedoView: what the sheen layer leaves of the light that reaches the base, seen from V
};

// The scale of a specular lobe for the light that bounces more than once between its microfacets, from its DFG values, f0 and f90 (see bsdfEnergy).
float3 bsdfMultipleScatteringRatio(float2 dfg, float3 f0, float f90)
{
    float ems = saturate(1.0 - (dfg.x + dfg.y));
    float3 favg = f0 + (f90 - f0) / 21.0;
    return ems * favg / (1.0 - favg * ems);
}

// The energy of a surface seen at the angle of `lookups`. With multipleScattering false the specular lobe is the single-scattering GGX alone (it loses the light that bounces
// between its microfacets: a rough metal comes out darker than it should); with it true the lobe is scaled up to give that light back, the closed form of Fdez-Aguera 2019 applied
// to the lobe (see Docs/manual/graphics/materials.md for what is and is not as in the paper):
//   Ess = A + B, the albedo of a lobe with F = 1, and Ems = 1 - Ess the light that is not reflected after one bounce;
//   FssEss = f0 * A + f90 * B, the single-scattering albedo, and Favg = f0 + (f90 - f0) / 21 the Fresnel averaged over the hemisphere;
//   the light bounced between the facets again is FmsEms = FssEss * Ems * Favg / (1 - Favg * Ems), and the lobe is scaled by 1 + FmsEms / FssEss = 1 + Ems * Favg / (1 - Favg * Ems).
// For a white metal Favg is 1 and the scale 1 / Ess: the lobe reflects exactly what arrives.
// The clearcoat is such a lobe of its own (f0 = 0.04, f90 = 1, at its roughness), of the weight of the layer; the sheen's albedo is the table's value.
BsdfEnergy bsdfEnergy(BsdfSurface surface, BsdfLookups lookups, bool multipleScattering)
{
    float2 dfg = lookups.dfg;
    float3 fssEss = surface.f0 * dfg.x + surface.f90 * dfg.y;
    float3 ratio = multipleScattering ? bsdfMultipleScatteringRatio(dfg, surface.f0, surface.f90) : float3(0.0, 0.0, 0.0);

    BsdfEnergy energy;
    energy.specularScale = 1.0 + ratio;
    energy.specularAlbedo = fssEss * energy.specularScale;
    energy.diffuseWeight = saturate(1.0 - energy.specularAlbedo);
    if (surface.dimByMax > 0.5)
        energy.diffuseWeight = float3(1.0, 1.0, 1.0) * saturate(1.0 - bsdfMax3(energy.specularAlbedo));

    energy.coatScale = 1.0;
    energy.coatAlbedo = 0.0;
    if (surface.clearcoat > 0.0)
    {
        float3 coatF0 = float3(BSDF_CLEARCOAT_F0, BSDF_CLEARCOAT_F0, BSDF_CLEARCOAT_F0);
        energy.coatScale = 1.0 + (multipleScattering ? bsdfMultipleScatteringRatio(lookups.coatDfg, coatF0, 1.0).x : 0.0);
        energy.coatAlbedo = saturate(surface.clearcoat * (BSDF_CLEARCOAT_F0 * lookups.coatDfg.x + lookups.coatDfg.y) * energy.coatScale);
    }

    energy.sheenAlbedoView = 0.0;
    energy.sheenAlbedo = float3(0.0, 0.0, 0.0);
    energy.sheenScale = 1.0;
    float sheenMax = bsdfMax3(surface.sheenColor);
    if (sheenMax > 0.0)
    {
        energy.sheenAlbedoView = min(lookups.sheenAlbedo, 1.0);
        energy.sheenAlbedo = surface.sheenColor * energy.sheenAlbedoView;
        energy.sheenScale = saturate(1.0 - sheenMax * energy.sheenAlbedoView);
    }

    return energy;
}

// ---- Evaluation ------------------------------------------------------------------------------------------------------------------------------------------------------------

// The BSDF's value for light from L, one member per lobe. Neither includes the cosine NoL. The layers' lobes are already dimmed by the ones over them.
struct BsdfValue
{
    float3 diffuse;
    float3 specular;
    float3 sheen;
    float3 coat;
};

float3 bsdfTotal(BsdfValue value)
{
    return value.diffuse + value.specular + value.sheen + value.coat;
}

// The cosines of one direction of light, as the lobes need them. ToV to BoH are the dot products with the surface's tangent frame (zero when it has none): an anisotropic lobe reads them.
// The clearcoat has a normal of its own (the geometric one, or from its normal map): NoVc to oneMinusNoHc2 are what NoV to oneMinusNoH2 are for it (the same numbers when it has none).
// sheenAlbedoL is the sheen lobe's albedo (bsdfIntegrateSheen) at NoL, for the layer's dimming: the caller reads it from the table (0 when it does not: the albedo at NoV alone is used).
struct BsdfAngles
{
    float NoV;                // above 0
    float NoL;                // above 0 for light on the surface's side
    float NoH;
    float VoH;
    float oneMinusNoH2;       // sin^2 of the angle between N and H: 1 - NoH * NoH, exactly (see bsdfDistributionGgxSin)
    float ToV;
    float BoV;
    float ToL;
    float BoL;
    float ToH;
    float BoH;
    float NoVc;
    float NoLc;
    float NoHc;
    float oneMinusNoHc2;
    float sheenAlbedoL;
};

// The value times the cosine of the light's angle, each lobe with its own normal's cosine: the base's lobes with NoL, the clearcoat's with NoLc (its normal is not always the base's).
float3 bsdfLit(BsdfValue value, BsdfAngles angles)
{
    return (value.diffuse + value.specular + value.sheen) * saturate(angles.NoL) + value.coat * saturate(angles.NoLc);
}

// The angles of light from L seen from V on a surface whose normal is N, whose clearcoat's normal is Nc, and whose frame is the surface's.
BsdfAngles bsdfAngles(BsdfSurface surface, float3 N, float3 Nc, float3 V, float3 L)
{
    float3 H = normalize(L + V);
    BsdfAngles angles;
    angles.NoV = max(dot(N, V), 1e-4);
    angles.NoL = dot(N, L);
    angles.NoH = saturate(dot(N, H));
    angles.VoH = saturate(dot(V, H));
    float3 NxH = cross(N, H);
    angles.oneMinusNoH2 = dot(NxH, NxH);
    angles.ToV = dot(surface.tangent, V);
    angles.BoV = dot(surface.bitangent, V);
    angles.ToL = dot(surface.tangent, L);
    angles.BoL = dot(surface.bitangent, L);
    angles.ToH = dot(surface.tangent, H);
    angles.BoH = dot(surface.bitangent, H);
    float3 NcxH = cross(Nc, H);
    angles.NoVc = max(dot(Nc, V), 1e-4);
    angles.NoLc = dot(Nc, L);
    angles.NoHc = saturate(dot(Nc, H));
    angles.oneMinusNoHc2 = dot(NcxH, NcxH);
    angles.sheenAlbedoL = 0.0;
    return angles;
}

BsdfAngles bsdfAngles(BsdfSurface surface, float3 N, float3 V, float3 L)
{
    return bsdfAngles(surface, N, N, V, L);
}

// Angles from the four cosines of an isotropic surface (the tangent-frame members are zero, and the clearcoat's normal is the surface's).
BsdfAngles bsdfIsotropicAngles(float NoV, float NoL, float NoH, float VoH)
{
    BsdfAngles angles;
    angles.NoV = NoV;
    angles.NoL = NoL;
    angles.NoH = NoH;
    angles.VoH = VoH;
    angles.oneMinusNoH2 = 1.0 - NoH * NoH;
    angles.ToV = 0.0;
    angles.BoV = 0.0;
    angles.ToL = 0.0;
    angles.BoL = 0.0;
    angles.ToH = 0.0;
    angles.BoH = 0.0;
    angles.NoVc = NoV;
    angles.NoLc = NoL;
    angles.NoHc = NoH;
    angles.oneMinusNoHc2 = angles.oneMinusNoH2;
    angles.sheenAlbedoL = 0.0;
    return angles;
}

// The BSDF's value for the light at `angles`. The layers, from the top: the clearcoat's lobe, and under it, dimmed by what the clearcoat reflects, the sheen's lobe and the base's lobes dimmed by
// what the sheen reflects. The sheen dims by the larger of its albedo seen from V and from L, each kept at 1 or less (glTF's KHR_materials_sheen takes the smaller of the two scalings; the
// Charlie lobe's albedo goes above 1 near grazing angles, where the dimming is simply clamped to 0 or more). The base's lobes are zero for light below the base's normal (NoL not above 0): the
// clearcoat's own normal may still face the light, and its lobe is kept (use bsdfLit to multiply each lobe by its own cosine).
BsdfValue evaluateBsdf(BsdfSurface surface, BsdfEnergy energy, BsdfAngles angles)
{
    BsdfValue value;
    value.diffuse = float3(0.0, 0.0, 0.0);
    value.specular = float3(0.0, 0.0, 0.0);
    value.sheen = float3(0.0, 0.0, 0.0);
    value.coat = float3(0.0, 0.0, 0.0);

    float sheenMax = bsdfMax3(surface.sheenColor);
    float transmitted = surface.clearcoat > 0.0 ? 1.0 - energy.coatAlbedo : 1.0;
    if (angles.NoL > 0.0)
    {
        // The diffuse lobe is Lambert's, dimmed by what the specular lobes reflect of the light from every direction (its share of the energy goes to them).
        value.diffuse = surface.diffuseColor * energy.diffuseWeight / BSDF_PI;
        if (bsdfIsAnisotropic(surface))
        {
            float D = bsdfDistributionGgxAniso(angles.NoH, angles.ToH, angles.BoH, surface.alphaT, surface.alpha);
            float V = bsdfVisibilitySmithGgxAniso(angles.NoV, angles.NoL, angles.ToV, angles.BoV, angles.ToL, angles.BoL, surface.alphaT, surface.alpha);
            value.specular = bsdfFresnelSchlick(surface.f0, surface.f90, angles.VoH) * (D * V) * energy.specularScale;
        }
        else
        {
            value.specular = bsdfFresnelSchlick(surface.f0, surface.f90, angles.VoH) * (bsdfDistributionGgxSin(angles.NoH, angles.oneMinusNoH2, surface.alpha) * bsdfVisibilitySmithGgx(angles.NoV, angles.NoL, surface.alpha)) * energy.specularScale;
        }

        if (sheenMax > 0.0)
        {
            float scale = saturate(1.0 - sheenMax * max(energy.sheenAlbedoView, min(angles.sheenAlbedoL, 1.0)));
            value.diffuse *= scale;
            value.specular *= scale;
            value.sheen = surface.sheenColor * (bsdfDistributionCharlie(angles.oneMinusNoH2, surface.sheenAlpha) * bsdfVisibilityNeubelt(angles.NoV, angles.NoL));
        }

        value.diffuse *= transmitted;
        value.specular *= transmitted;
        value.sheen *= transmitted;
    }

    if (surface.clearcoat > 0.0 && angles.NoLc > 0.0)
    {
        float fresnel = BSDF_CLEARCOAT_F0 + (1.0 - BSDF_CLEARCOAT_F0) * bsdfPow5(1.0 - angles.VoH);
        float lobe = bsdfDistributionGgxSin(angles.NoHc, angles.oneMinusNoHc2, surface.clearcoatAlpha) * bsdfVisibilitySmithGgx(angles.NoVc, angles.NoLc, surface.clearcoatAlpha);
        value.coat = float3(1.0, 1.0, 1.0) * (surface.clearcoat * fresnel * lobe * energy.coatScale);
    }

    return value;
}

// From the directions (the clearcoat has the surface's normal). Zero for light from below the surface.
BsdfValue evaluateBsdf(BsdfSurface surface, BsdfEnergy energy, float3 N, float3 V, float3 L)
{
    if (dot(N, L) <= 0.0)
    {
        BsdfValue none;
        none.diffuse = float3(0.0, 0.0, 0.0);
        none.specular = float3(0.0, 0.0, 0.0);
        none.sheen = float3(0.0, 0.0, 0.0);
        none.coat = float3(0.0, 0.0, 0.0);
        return none;
    }

    return evaluateBsdf(surface, energy, bsdfAngles(surface, N, V, L));
}

// ---- Sampling a direction (path tracing) ---------------------------------------------------------------------------------------------------------------------------

// A path tracer picks the next direction of a path from the same lobes evaluateBsdf has: one lobe is chosen with a probability that follows what it reflects (its albedo), and a direction is drawn
// from that lobe's own distribution. The density of the direction is the mixture's (bsdfPdf), so every direction any lobe can give has a density, and value * cosine / density is the weight of the
// sample (bsdfLit gives the first two). The lobes' proposals: the diffuse and the sheen lobes by the cosine of the angle with the normal, the specular and the clearcoat lobes by the distribution
// of the normals a viewer sees (Heitz 2018, "Sampling the GGX Distribution of Visible Normals"), which is also what keeps a sample of a rough lobe seen at a grazing angle from being thrown away.
// The layers are the evaluation's: a sample can come from a lobe whose value is then dimmed by the ones over it, and the sheen's own lobe is sampled as a cosine lobe, which is not its shape (Charlie's
// distribution is not sampled by its normals), so a rough sheen is noisier than the other lobes. Weft.Rendering/BsdfMath.cs has the twins of these functions.

static const float BSDF_MIN_PROBABILITY = 1e-6;

float bsdfLuminance(float3 color)
{
    return dot(color, float3(0.2126, 0.7152, 0.0722));
}

// Two unit vectors that make a frame with the unit vector n (Duff et al., branchless).
void bsdfBasis(float3 n, out float3 t, out float3 b)
{
    float s = n.z >= 0.0 ? 1.0 : -1.0;
    float a = -1.0 / (s + n.z);
    float c = n.x * n.y * a;
    t = float3(1.0 + s * n.x * n.x * a, s * c, -s * n.x);
    b = float3(c, s + n.y * n.y * a, -n.y);
}

// The probability of drawing a direction from each lobe, from what the lobes reflect (BsdfEnergy): the share of the diffuse and the specular lobes under the layers over them, the clearcoat's albedo,
// and the sheen's. They add up to 1.
struct BsdfLobes
{
    float diffuse;
    float specular;
    float coat;
    float sheen;
};

BsdfLobes bsdfLobes(BsdfSurface surface, BsdfEnergy energy)
{
    float underCoat = 1.0 - energy.coatAlbedo;
    float base = underCoat * energy.sheenScale;
    BsdfLobes lobes;
    lobes.diffuse = bsdfLuminance(surface.diffuseColor * energy.diffuseWeight) * base;
    lobes.specular = bsdfLuminance(energy.specularAlbedo) * base;
    lobes.coat = energy.coatAlbedo;
    lobes.sheen = bsdfLuminance(energy.sheenAlbedo) * underCoat;
    float sum = lobes.diffuse + lobes.specular + lobes.coat + lobes.sheen;
    if (!(sum > BSDF_MIN_PROBABILITY))
    {
        lobes.diffuse = 1.0;
        lobes.specular = 0.0;
        lobes.coat = 0.0;
        lobes.sheen = 0.0;
        return lobes;
    }

    lobes.diffuse /= sum;
    lobes.specular /= sum;
    lobes.coat /= sum;
    lobes.sheen /= sum;
    return lobes;
}

// A half vector of the GGX lobe of alphas (alphaT along x, alphaB along y), in the frame whose z is the normal, drawn with the density of the normals a viewer in direction `v` (z above 0) sees:
// D(h) * G1(v) * max(0, v.h) / v.z (Heitz 2018, the algorithm of his Listing 1).
float3 bsdfSampleVisibleNormal(float3 v, float alphaT, float alphaB, float2 xi)
{
    float3 vh = normalize(float3(alphaT * v.x, alphaB * v.y, v.z));
    float lengthSquared = vh.x * vh.x + vh.y * vh.y;
    float3 t1 = lengthSquared > 1e-12 ? float3(-vh.y, vh.x, 0.0) * rsqrt(lengthSquared) : float3(1.0, 0.0, 0.0);
    float3 t2 = cross(vh, t1);
    float r = sqrt(xi.x);
    float phi = 2.0 * BSDF_PI * xi.y;
    float p1 = r * cos(phi);
    float p2 = r * sin(phi);
    float s = 0.5 * (1.0 + vh.z);
    p2 = (1.0 - s) * sqrt(max(1.0 - p1 * p1, 0.0)) + s * p2;
    float3 nh = p1 * t1 + p2 * t2 + sqrt(max(1.0 - p1 * p1 - p2 * p2, 0.0)) * vh;
    return normalize(float3(alphaT * nh.x, alphaB * nh.y, max(nh.z, 0.0)));
}

// The density, per steradian of the light direction, of the direction that reflects v about the visible normal h (see bsdfSampleVisibleNormal): G1(v) * D(h) / (4 * NoV), with Smith's masking G1 of
// the view direction and the distribution D of the half vector. The isotropic form takes the alpha and sin^2 of the angle between N and H; the anisotropic one the dot products with the frame.
float bsdfVisibleNormalPdf(float NoV, float NoH, float oneMinusNoH2, float alpha)
{
    float a2 = alpha * alpha;
    float g1 = 2.0 * NoV / (NoV + sqrt(a2 + (1.0 - a2) * NoV * NoV));
    return g1 * bsdfDistributionGgxSin(NoH, oneMinusNoH2, alpha) / (4.0 * NoV);
}

float bsdfVisibleNormalPdfAniso(float NoV, float ToV, float BoV, float NoH, float ToH, float BoH, float alphaT, float alphaB)
{
    float g1 = 2.0 * NoV / (NoV + sqrt(NoV * NoV + alphaT * alphaT * ToV * ToV + alphaB * alphaB * BoV * BoV));
    return g1 * bsdfDistributionGgxAniso(NoH, ToH, BoH, alphaT, alphaB) / (4.0 * NoV);
}

// The density of drawing the direction L from the lobes of the surface seen from V: the mixture of the lobes' densities, weighted by their probabilities (bsdfLobes). `N` is the surface's normal and `Nc`
// its clearcoat's. Zero for a direction no lobe can give (below every lobe's normal).
float bsdfPdf(BsdfSurface surface, BsdfEnergy energy, float3 N, float3 Nc, float3 V, float3 L)
{
    BsdfLobes lobes = bsdfLobes(surface, energy);
    float3 H = normalize(L + V);
    float VoH = dot(V, H);
    float pdf = 0.0;
    float NoL = dot(N, L);
    if (NoL > 0.0)
    {
        pdf += (lobes.diffuse + lobes.sheen) * NoL / BSDF_PI;
        if (lobes.specular > 0.0 && VoH > 0.0)
        {
            float NoV = max(dot(N, V), 1e-4);
            float NoH = saturate(dot(N, H));
            float3 NxH = cross(N, H);
            if (bsdfIsAnisotropic(surface))
                pdf += lobes.specular * bsdfVisibleNormalPdfAniso(NoV, dot(surface.tangent, V), dot(surface.bitangent, V), NoH, dot(surface.tangent, H), dot(surface.bitangent, H), surface.alphaT, surface.alpha);
            else
                pdf += lobes.specular * bsdfVisibleNormalPdf(NoV, NoH, dot(NxH, NxH), surface.alpha);
        }
    }

    if (lobes.coat > 0.0 && VoH > 0.0 && dot(Nc, L) > 0.0)
    {
        float3 NcxH = cross(Nc, H);
        pdf += lobes.coat * bsdfVisibleNormalPdf(max(dot(Nc, V), 1e-4), saturate(dot(Nc, H)), dot(NcxH, NcxH), surface.clearcoatAlpha);
    }

    return pdf;
}

// A direction drawn from the surface's lobes (one lobe by `u.x`, the direction by `u.y` and `u.z`, all uniform in [0, 1)). Returns false for a draw that is below the surface (a visible normal whose
// reflection goes under the horizon of the lobe's normal: the sample is lost, which is what the density's integral being below 1 accounts for); otherwise `direction` is the unit vector and `pdf` is
// bsdfPdf of it.
bool bsdfSample(BsdfSurface surface, BsdfEnergy energy, float3 N, float3 Nc, float3 V, float3 u, out float3 direction, out float pdf)
{
    BsdfLobes lobes = bsdfLobes(surface, energy);
    direction = float3(0.0, 0.0, 1.0);
    pdf = 0.0;
    float3 L;
    if (u.x < lobes.diffuse + lobes.sheen)
    {
        // The sheen's lobe is drawn like the diffuse one (a cosine lobe): the lobes are told apart by the weights alone.
        float3 t;
        float3 b;
        bsdfBasis(N, t, b);
        float3 local = bsdfSampleCosine(u.yz);
        L = t * local.x + b * local.y + N * local.z;
    }
    else
    {
        bool coat = u.x >= lobes.diffuse + lobes.sheen + lobes.specular;
        float3 normal = coat ? Nc : N;
        float3 t;
        float3 b;
        float alphaT;
        float alphaB;
        if (!coat && bsdfIsAnisotropic(surface))
        {
            t = surface.tangent;
            b = surface.bitangent;
            alphaT = surface.alphaT;
            alphaB = surface.alpha;
        }
        else
        {
            bsdfBasis(normal, t, b);
            alphaT = coat ? surface.clearcoatAlpha : surface.alpha;
            alphaB = alphaT;
        }

        float3 v = float3(dot(V, t), dot(V, b), max(dot(V, normal), 1e-3));
        float3 h = bsdfSampleVisibleNormal(v, alphaT, alphaB, u.yz);
        float3 lLocal = 2.0 * dot(v, h) * h - v;
        if (lLocal.z <= 0.0)
            return false;

        L = t * lLocal.x + b * lLocal.y + normal * lLocal.z;
    }

    L = normalize(L);
    pdf = bsdfPdf(surface, energy, N, Nc, V, L);
    if (!(pdf > 0.0))
        return false;

    direction = L;
    return true;
}

// ---- Ambient light ---------------------------------------------------------------------------------------------------------------------------------------------------------

// The radiance of the environment toward which a rough surface mostly reflects: the mirror direction R for a smooth one, bending toward the normal as it gets rougher (the specular
// dominant direction, Lagarde and de Rousiers 2014). For a prefiltered environment and for a plain gradient alike.
float3 bsdfDominantDirection(float3 N, float3 R, float roughness)
{
    float a = roughness * roughness;
    return normalize(lerp(N, R, (1.0 - a) * (sqrt(1.0 - a) + a)));
}

// KHR_materials_anisotropy under image-based light: the normal a reflection is taken from. A surface stretched along the tangent reflects as if it were curved around the bitangent, so the normal
// turns toward the view's part that is across the bitangent, by the strength (the anisotropy of the lobe, recovered from its alpha) and, as the effect fades on a smooth surface, by the roughness
// (a common approximation; the bend is a guess at where a single prefiltered lookup should look, the lobe itself is not stretched). A surface that is not anisotropic keeps its normal.
// BsdfMath.AnisotropicNormal is the twin.
float3 bsdfAnisotropicNormal(BsdfSurface surface, float3 N, float3 V)
{
    if (!bsdfIsAnisotropic(surface))
        return N;

    float strength = sqrt(saturate((surface.alphaT - surface.alpha) / max(1.0 - surface.alpha, 1e-6)));
    float3 acrossTangent = cross(surface.bitangent, V);
    float3 facing = cross(acrossTangent, surface.bitangent);
    float3 bent = lerp(N, facing, strength * saturate(5.0 * surface.roughness));
    return dot(bent, bent) > 1e-8 ? normalize(bent) : N;
}

// How much of the ambient specular light the surface's ambient occlusion hides: less than the diffuse light it hides on a smooth surface seen head-on, as much on a rough one (Lagarde and de
// Rousiers 2014). 1 where there is no occlusion. Takes the GGX alpha (roughness squared), as in the paper, and an occlusion kept between 0 and 1 (the power of a negative number is NaN).
float bsdfSpecularOcclusion(float NoV, float occlusion, float alpha)
{
    occlusion = saturate(occlusion);
    return saturate(pow(NoV + occlusion, exp2(-16.0 * alpha - 1.0)) - 1.0 + occlusion);
}

// What the surface reflects of an environment: `diffuseRadiance` is the environment's radiance convolved with the cosine lobe around N (for a uniform environment its radiance), and
// `specularRadiance` its radiance along the dominant direction; `coatRadiance` is the radiance along the clearcoat's (with its own normal and roughness) and `coatSpecularOcclusion` the
// occlusion of that reflection. The sheen layer reflects the diffuse radiance. In a white furnace (all 1, no occlusion) the result is the surface's directional albedo, below 1 and 1 for
// a surface that absorbs nothing.
float3 bsdfAmbient(BsdfSurface surface, BsdfEnergy energy, float3 diffuseRadiance, float3 specularRadiance, float3 coatRadiance, float occlusion, float specularOcclusion, float coatSpecularOcclusion)
{
    float3 base = diffuseRadiance * surface.diffuseColor * energy.diffuseWeight * occlusion + specularRadiance * energy.specularAlbedo * specularOcclusion;
    float3 layered = base * energy.sheenScale + diffuseRadiance * energy.sheenAlbedo * occlusion;
    return layered * (1.0 - energy.coatAlbedo) + coatRadiance * (energy.coatAlbedo * coatSpecularOcclusion);
}

// The ambient light of a surface without a clearcoat (or whose clearcoat reflects what the base does).
float3 bsdfAmbient(BsdfSurface surface, BsdfEnergy energy, float3 diffuseRadiance, float3 specularRadiance, float occlusion, float specularOcclusion)
{
    return bsdfAmbient(surface, energy, diffuseRadiance, specularRadiance, specularRadiance, occlusion, specularOcclusion, specularOcclusion);
}

// What a surface shows of an environment that is not the same from everywhere (image-based lighting): `irradiance` is the irradiance over pi on the surface, `specularRadiance` and
// `coatRadiance` the environment prefiltered for each lobe's roughness. As bsdfAmbient, except that the light that bounced more than once between the microfacets, which leaves in no
// particular direction, is lit by the irradiance and not by the mirror's side of the environment (Fdez-Aguera 2019). In a uniform environment the two are the same function.
float3 bsdfImageBased(BsdfSurface surface, BsdfEnergy energy, float3 irradiance, float3 specularRadiance, float3 coatRadiance, float occlusion, float specularOcclusion, float coatSpecularOcclusion)
{
    float3 single = energy.specularAlbedo / energy.specularScale;   // the albedo of one bounce
    float3 multiple = energy.specularAlbedo - single;
    float3 base = irradiance * surface.diffuseColor * energy.diffuseWeight * occlusion + (specularRadiance * single + irradiance * multiple) * specularOcclusion;
    float3 layered = base * energy.sheenScale + irradiance * energy.sheenAlbedo * occlusion;
    return layered * (1.0 - energy.coatAlbedo) + coatRadiance * (energy.coatAlbedo * coatSpecularOcclusion);
}
