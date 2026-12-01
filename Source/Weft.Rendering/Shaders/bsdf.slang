// The engine's one BSDF: glTF metallic-roughness (a Lambert diffuse lobe and a GGX specular lobe) with multiple-scattering energy compensation. The forward pass lights its pixels with it, and a
// path tracer will use the same functions as its reference, so nothing here reads a resource or a frame's data: the caller passes plain numbers (the tables' values, in BsdfLookups).
// Weft.Rendering/BsdfMath.cs is the twin on the CPU, and Docs/manual/graphics/materials.md has the maths and the references.
//
// Conventions: directions point away from the surface (N the normal, V toward the viewer, L toward the light, H = normalize(L + V)). A BSDF's value is per steradian and does not
// include the cosine of the light's angle (NoL); the callers multiply by it. Roughness is the glTF (perceptual) roughness r, and alpha = r * r is what the GGX functions take.
// The BSDF is built so that the glTF layers can be added without changing its callers: BsdfSurface holds the parameters of every lobe (f90 for KHR_materials_specular and ior, and an
// optional tangent frame for anisotropy), BsdfLookups the values read from tables (the base lobe's DFG now; a clearcoat's at its own roughness and a sheen table later, filled by one helper,
// sampleBsdfLookups in common.slang), BsdfEnergy what the lobes together reflect of a uniform white environment (and so how much the layers under another one are dimmed), BsdfAngles the cosines
// of one light direction (with the tangent-frame ones for anisotropy), and BsdfValue the lobes' values, one member per lobe. A layer adds members to those and a term in evaluateBsdf; the callers
// (the forward pass, a path tracer) build a surface, fill the lookups and call evaluateBsdf as before. None of the layers is written yet: only f90 is used.
#pragma once

static const float BSDF_PI = 3.14159265358979;

// The smallest GGX alpha. A perfectly smooth surface has a delta lobe that no point light can show; this keeps the highlight a finite, very bright dot.
static const float BSDF_MIN_ALPHA = 0.002;

// The reflectance at normal incidence of what is not metal (glTF: ior 1.5).
static const float BSDF_DIELECTRIC_F0 = 0.04;

// ---- The surface -----------------------------------------------------------------------------------------------------------------------------------------------------------------

struct BsdfSurface
{
    float3 diffuseColor;      // the albedo of the diffuse lobe: the base color of what is not metal
    float3 f0;                // the specular lobe's reflectance at normal incidence: a dielectric's 0.04, a metal's base color
    float f90;                // its reflectance at grazing angles: 1, or less where KHR_materials_specular says so
    float roughness;          // perceptual, 0 (mirror) to 1
    float alpha;              // roughness * roughness, never below BSDF_MIN_ALPHA
    float3 tangent;           // the tangent frame of an anisotropic specular lobe (unit vectors, perpendicular to the normal); both zero: isotropic. Carried by BsdfAngles, not used yet
    float3 bitangent;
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
    surface.tangent = float3(0.0, 0.0, 0.0);
    surface.bitangent = float3(0.0, 0.0, 0.0);
    return surface;
}

// Gives the surface a tangent frame, for the lobes that are not the same in every direction around the normal.
void bsdfSetFrame(inout BsdfSurface surface, float3 tangent, float3 bitangent)
{
    surface.tangent = tangent;
    surface.bitangent = bitangent;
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

// ---- Energy ----------------------------------------------------------------------------------------------------------------------------------------------------------------------

// The numbers the BSDF reads from tables, for one surface seen at one angle: the caller fills them (sampleBsdfLookups in common.slang reads them from the textures; a test or a path tracer
// can fill them its own way), and bsdfEnergy turns them into what the lobes reflect. A layer that needs a table of its own adds a member.
struct BsdfLookups
{
    float2 dfg;               // the DFG table's A and B (see bsdfIntegrateDfg) at the angle and the surface's roughness
};

// What the lobes reflect, seen from one direction, of an environment that is white (radiance 1) in every direction: the directional albedo. It follows from the lookups at the pixel's
// NoV and roughness, and sets three things: how much the specular lobe is scaled by for the light it loses to multiple scattering, how much of a uniform environment its reflection
// shows, and how much the diffuse lobe is left with.
struct BsdfEnergy
{
    float3 specularScale;     // multiplies the specular lobe's value: 1 plus the multiple-scattering share
    float3 specularAlbedo;    // what the specular lobes together reflect of a white environment
    float3 diffuseWeight;     // 1 - specularAlbedo: what the diffuse lobe gets, so that the sum stays below 1
};

// The energy of a surface seen at the angle of `lookups`. With multipleScattering false the specular lobe is the single-scattering GGX alone (it loses the light that bounces
// between its microfacets: a rough metal comes out darker than it should); with it true the lobe is scaled up to give that light back, the closed form of Fdez-Aguera 2019 applied
// to the lobe (see Docs/manual/graphics/materials.md for what is and is not as in the paper):
//   Ess = A + B, the albedo of a lobe with F = 1, and Ems = 1 - Ess the light that is not reflected after one bounce;
//   FssEss = f0 * A + f90 * B, the single-scattering albedo, and Favg = f0 + (f90 - f0) / 21 the Fresnel averaged over the hemisphere;
//   the light bounced between the facets again is FmsEms = FssEss * Ems * Favg / (1 - Favg * Ems), and the lobe is scaled by 1 + FmsEms / FssEss = 1 + Ems * Favg / (1 - Favg * Ems).
// For a white metal Favg is 1 and the scale 1 / Ess: the lobe reflects exactly what arrives.
BsdfEnergy bsdfEnergy(BsdfSurface surface, BsdfLookups lookups, bool multipleScattering)
{
    float2 dfg = lookups.dfg;
    float ess = dfg.x + dfg.y;
    float ems = saturate(1.0 - ess);
    float3 fssEss = surface.f0 * dfg.x + surface.f90 * dfg.y;
    float3 favg = surface.f0 + (surface.f90 - surface.f0) / 21.0;
    float3 ratio = multipleScattering ? ems * favg / (1.0 - favg * ems) : float3(0.0, 0.0, 0.0);

    BsdfEnergy energy;
    energy.specularScale = 1.0 + ratio;
    energy.specularAlbedo = fssEss * energy.specularScale;
    energy.diffuseWeight = saturate(1.0 - energy.specularAlbedo);
    return energy;
}

// ---- Evaluation ------------------------------------------------------------------------------------------------------------------------------------------------------------

// The BSDF's value for light from L, one member per lobe. Neither includes the cosine NoL.
struct BsdfValue
{
    float3 diffuse;
    float3 specular;
};

float3 bsdfTotal(BsdfValue value)
{
    return value.diffuse + value.specular;
}

// The cosines of one direction of light, as the lobes need them. The members after VoH are the dot products with the surface's tangent frame (zero when it has none): an anisotropic
// lobe will read them, and nothing does yet.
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
};

// The angles of light from L seen from V on a surface whose normal is N (and whose frame is the surface's).
BsdfAngles bsdfAngles(BsdfSurface surface, float3 N, float3 V, float3 L)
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
    return angles;
}

// Angles from the four cosines of an isotropic surface (the tangent-frame members are zero).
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
    return angles;
}

// The BSDF's value for the light at `angles` (NoL above 0).
BsdfValue evaluateBsdf(BsdfSurface surface, BsdfEnergy energy, BsdfAngles angles)
{
    BsdfValue value;
    // The diffuse lobe is Lambert's, dimmed by what the specular lobes reflect of the light from every direction (its share of the energy goes to them).
    value.diffuse = surface.diffuseColor * energy.diffuseWeight / BSDF_PI;
    value.specular = bsdfFresnelSchlick(surface.f0, surface.f90, angles.VoH) * (bsdfDistributionGgxSin(angles.NoH, angles.oneMinusNoH2, surface.alpha) * bsdfVisibilitySmithGgx(angles.NoV, angles.NoL, surface.alpha)) * energy.specularScale;
    return value;
}

// From the directions. Zero for light from below the surface.
BsdfValue evaluateBsdf(BsdfSurface surface, BsdfEnergy energy, float3 N, float3 V, float3 L)
{
    if (dot(N, L) <= 0.0)
    {
        BsdfValue none;
        none.diffuse = float3(0.0, 0.0, 0.0);
        none.specular = float3(0.0, 0.0, 0.0);
        return none;
    }

    return evaluateBsdf(surface, energy, bsdfAngles(surface, N, V, L));
}

// ---- Ambient light ---------------------------------------------------------------------------------------------------------------------------------------------------------

// The radiance of the environment toward which a rough surface mostly reflects: the mirror direction R for a smooth one, bending toward the normal as it gets rougher (the specular
// dominant direction, Lagarde and de Rousiers 2014). For a prefiltered environment and for a plain gradient alike.
float3 bsdfDominantDirection(float3 N, float3 R, float roughness)
{
    float a = roughness * roughness;
    return normalize(lerp(N, R, (1.0 - a) * (sqrt(1.0 - a) + a)));
}

// How much of the ambient specular light the surface's ambient occlusion hides: less than the diffuse light it hides on a smooth surface seen head-on, as much on a rough one (Lagarde and de
// Rousiers 2014). 1 where there is no occlusion. Takes the GGX alpha (roughness squared), as in the paper, and an occlusion kept between 0 and 1 (the power of a negative number is NaN).
float bsdfSpecularOcclusion(float NoV, float occlusion, float alpha)
{
    occlusion = saturate(occlusion);
    return saturate(pow(NoV + occlusion, exp2(-16.0 * alpha - 1.0)) - 1.0 + occlusion);
}

// What the surface reflects of an environment: `diffuseRadiance` is the environment's radiance convolved with the cosine lobe around N (for a uniform environment its radiance), and
// `specularRadiance` its radiance along the dominant direction. In a white furnace (both 1, no occlusion) the result is the surface's directional albedo, below 1 and 1 for a surface that
// absorbs nothing.
float3 bsdfAmbient(BsdfSurface surface, BsdfEnergy energy, float3 diffuseRadiance, float3 specularRadiance, float occlusion, float specularOcclusion)
{
    return diffuseRadiance * surface.diffuseColor * energy.diffuseWeight * occlusion + specularRadiance * energy.specularAlbedo * specularOcclusion;
}
