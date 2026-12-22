// The forward pass: glTF metallic-roughness PBR (the BSDF of bsdf.slang: GGX with multiple-scattering energy compensation), lit by the sun and by the lights of the pixel's cluster.
// Light is photometric: the sun's color is multiplied by its illuminance in lux, a point or spot light's by its intensity in candela (falling off with the inverse square of the distance, so lux
// at the surface), the ambient colors are radiances and the emissive color is in cd/m2 (nits, as glTF's emissive strength is). The result is luminance in cd/m2, then exposed (sceneExposure).
// The ray tracing variant (WEFT_RT, which the compiler's options define: the engine's import lists it as a variant of this file, and a material's shader is made once more with it), drawn when the frame traces its shadows
// or its reflections: the sun's and the local lights' visibility come from ray queries against the frame's acceleration structure (rt_shadows.slang) instead of shadow maps, and the specular light of a smooth surface is
// traced (rt_reflections.slang) instead of read from the prefiltered environment; each is on in the frame's data (rayShadows, rayReflections), which are zero when it is not. rt.slang goes first, as the Metal build of a
// shader that traces rays needs.
#ifdef WEFT_RT
#include "rt.slang"
#endif
#include "common.slang"
#include "bsdf.slang"
#include "environment.slang"
#include "gi.slang"
#include "shadows.slang"
#ifdef WEFT_RT
#include "rt_shadows.slang"
#include "rt_reflections.slang"
#define FORWARD_RT_ENTRY RT_ENTRY_POINT
#else
#define FORWARD_RT_ENTRY
#endif

[[vk::push_constant]] ConstantBuffer<DrawPush> push PUSH_SLOT;

struct ForwardInput
{
    float4 position : SV_Position;
    float3 worldPosition : TEXCOORD0;
    float3 normal : TEXCOORD1;
    float4 tangent : TEXCOORD2;
    float2 uv : TEXCOORD3;
    nointerpolation uint instance : TEXCOORD4;
    float2 uv1 : TEXCOORD5;
    nointerpolation uint draw : TEXCOORD6;    // the draw's number in its indirect draw: each cluster of a mesh drawn by clusters has its own (the debug view of the clusters; 0 on Metal, which has none)
};

[shader("vertex")]
ForwardInput forwardVs(uint vertexId : SV_VertexID, uint instanceIndex : SV_VulkanInstanceID
#ifndef WEFT_METAL
    , uint drawIndex : SV_DrawIndex
#endif
    )
{
    FrameData* frame = push.frame;
    Instance instance = frame->instances[instanceIndex];
    Vertex v = instance.vertices[instance.vertexOffset + vertexId];

    float4 world = mul(float4(v.px, v.py, v.pz, 1.0), instance.world);
    ForwardInput output;
    output.position = clipPosition(mul(world, frame->viewProj));
    output.worldPosition = world.xyz;
    output.normal = mul(float4(v.nx, v.ny, v.nz, 0.0), instance.normalMatrix).xyz;
    output.tangent = float4(mul(float4(v.tx, v.ty, v.tz, 0.0), instance.world).xyz, v.tw);
    output.uv = float2(v.u, v.v);
    output.uv1 = float2(v.u1, v.v1);
    output.instance = instanceIndex;
#ifndef WEFT_METAL
    output.draw = drawIndex;
#else
    output.draw = 0;
#endif
    return output;
}

// A colour of its own for each draw (the debug view of the clusters): a hash of the instance and the draw's number.
float3 drawColor(uint instance, uint draw)
{
    uint h = (instance * 0x9E3779B1u) ^ (draw * 0x85EBCA77u);
    h ^= h >> 15;
    h *= 0x2C1B3C6Du;
    h ^= h >> 12;
    return float3(float(h & 255u), float((h >> 8) & 255u), float((h >> 16) & 255u)) / 255.0 * 0.75 + 0.25;
}

// The widest anisotropic filtering the materials' samplers allow (GpuModel.MaxAnisotropy): the hardware samples a sharper level than the pixel's footprint is wide when the footprint is long and thin, by
// up to this ratio, and the feedback below has to ask for the level it samples.
static const float MAX_ANISOTROPY = 8.0;

// Which pixels record the texture feedback this frame, and where.
struct Feedback
{
    bool enabled;       // the same for every pixel of the frame: derivatives are taken only when it is set
    bool sampled;       // this pixel is one of the sparse subset that records, which varies with the frame so that every pixel has its turn
};

Feedback makeFeedback(FrameData* frame, float2 pixel)
{
    Feedback feedback;
    feedback.enabled = frame->counts.w != 0;
    uint2 p = uint2(pixel);
    uint h = (p.x * 0x9E3779B1u) ^ (p.y * 0x85EBCA77u) ^ (frame->counts.z * 0xC2B2AE3Du);
    h ^= h >> 15;
    h *= 0x2C1B3C6Du;
    h ^= h >> 12;
    feedback.sampled = feedback.enabled && (h & frame->postMaps.y) == 0;
    return feedback;
}

// The level of detail the sampler uses for a footprint of `dx` and `dy` (the derivatives of the texture coordinates over a pixel), taken in texels of the texture's FULL size (`size`, level 0), so that it
// is the same whatever the levels the image has resident. The footprint is the ellipse of the two vectors: its longer axis is the isotropic footprint, and the anisotropic filtering takes as many samples along
// it as the ratio of the longer to the shorter axis, at most MAX_ANISOTROPY, each seen at the footprint of the longer axis over their number: the level of the SHORTER axis, unless the ratio is over the limit,
// where it is the longer axis over the limit. (The hardware rounds the number of samples in ways that differ from one GPU to another; this is the finest of them, which is the safe one to load for.)
// Returns false for a footprint without width (the coordinates do not vary).
bool footprintLevel(float2 dx, float2 dy, float2 size, out float lod)
{
    float2 tx = dx * size;
    float2 ty = dy * size;
    float lx = dot(tx, tx);
    float ly = dot(ty, ty);
    float major = sqrt(max(lx, ly));
    float minor = sqrt(min(lx, ly));
    lod = 0.0;
    if (!(major > 1e-10) || major > 1e10)
        return false;

    lod = log2(max(minor, major / MAX_ANISOTROPY));
    return true;
}

// Records that a streamed texture (its stream id) was sampled at the level `lod`: the buffer keeps the finest of the frame. The derivatives were taken by the caller, in control flow every pixel of the
// quad reaches.
void recordFeedback(Feedback feedback, uint id, uint packedSize, float2 dx, float2 dy)
{
    float lod;
    if (!footprintLevel(dx, dy, float2(packedSize & 0xFFFFu, packedSize >> 16), lod))
        return;

    uint level = lod <= 0.0 ? 0u : uint(min(lod, 30.0));
    InterlockedMin(push.frame->feedback[id], level);   // the buffer: the finest level each streamed texture was sampled at, a uint for each stream id (cleared to 0xFFFFFFFF each frame)
}

// A texture of the material, at the texture coordinates of the set that its texCoord names (the second when its bit is set in the mask, the first otherwise), transformed by its KHR_texture_transform. A
// streamed texture's level is recorded for some of the frame's pixels (Feedback): the derivatives are taken for all of them first, and only the pixels that record go on.
float4 sampleTexture(Material material, uint slot, uint texture, uint sampler, float2 uv0, float2 uv1, Feedback feedback)
{
    float2 uv = ((material.textures1.z >> slot) & 1u) != 0 ? uv1 : uv0;
    float2 transformed = transformUv(material.transforms[slot * 2], material.transforms[slot * 2 + 1], uv);
    if (feedback.enabled)
    {
        float2 dx = ddx(transformed);
        float2 dy = ddy(transformed);
        uint id = material.streamIds[slot >> 2][slot & 3];
        if (feedback.sampled && id != 0)
            recordFeedback(feedback, id, material.streamSizes[slot >> 2][slot & 3], dx, dy);
    }

    return gTextures[texture].Sample(gSamplers[sampler], transformed);
}

// How many lights a cluster has: nothing is dark, then blue, cyan, green, yellow and red from one light to eight or more.
float3 heatmap(uint count)
{
    if (count == 0)
        return float3(0.02, 0.02, 0.02);

    float t = saturate(float(count - 1) / 7.0);
    return float3(saturate(1.5 - abs(4.0 * t - 3.0)), saturate(1.5 - abs(4.0 * t - 2.0)), saturate(1.5 - abs(4.0 * t - 1.0)));
}

// The geometric frame of the pixel: the normal and, when the material uses a normal map, a clearcoat normal map or anisotropy, the tangent and bitangent that go with it. Seen from behind (a
// double-sided material) the whole frame turns over: the normal, the tangent and the bitangent are negated, so that the maps and the anisotropy's direction are not mirrored. Without those
// features T and B are zero (nothing reads them).
void geometricFrame(ForwardInput input, uint flags, bool frontFacing, out float3 N, out float3 T, out float3 B)
{
    N = normalize(input.normal);
    T = float3(0.0, 0.0, 0.0);
    B = float3(0.0, 0.0, 0.0);
    if ((flags & (FLAG_NORMAL_MAP | FLAG_CLEARCOAT_NORMAL_MAP | FLAG_ANISOTROPY)) != 0)
    {
        T = orthogonalTangent(input.tangent.xyz, N);
        B = cross(N, T) * input.tangent.w;
    }

    if (!frontFacing)
    {
        N = -N;
        T = -T;
        B = -B;
    }
}

[shader("fragment")]
FORWARD_RT_ENTRY
float4 forwardFs(ForwardInput input, bool frontFacing : SV_IsFrontFace) : SV_Target
{
    FrameData* frame = push.frame;
    Material material = loadMaterial(push.frame, input.instance);
    uint flags = material.textures1.y;
    Feedback feedback = makeFeedback(frame, input.position.xy);
#ifdef WEFT_RT
    // The triangle's own normal, from the way its position changes across the screen (taken before anything is discarded: the neighbours of the quad are needed): where shadow rays start from.
    float3 faceNormal = cross(ddx(input.worldPosition), ddy(input.worldPosition));
    float faceNormalLength = length(faceNormal);
    faceNormal = faceNormalLength > 1e-20 ? faceNormal / faceNormalLength : normalize(input.normal);
#endif

#ifdef USE_MATERIAL_GRAPH
    // A custom material shader (a graph or a .slang file that defines evaluateMaterialGraph, put in front of this file by the engine) gives the base color, alpha, metallic, roughness, normal, occlusion and
    // emissive color instead of the material's textures and factors. The frame, the clearcoat, sheen, specular and anisotropy layers of the material still apply as they do to any other.
    float3 N;
    float3 T;
    float3 B;
    geometricFrame(input, flags, frontFacing, N, T, B);
    float3 geometricNormal = N;
    float3 V = normalize(frame->cameraPosition.xyz - input.worldPosition);
    MaterialGraphOutput surfaceOutput = evaluateMaterialGraph(material, input.worldPosition, geometricNormal, V, input.uv, input.uv1);
    float4 baseColor = float4(surfaceOutput.baseColor, surfaceOutput.alpha);
    if ((flags & FLAG_ALPHA_MASK) != 0 && baseColor.a < material.shading.w)
        discard;

    float alpha = (flags & FLAG_ALPHA_BLEND) != 0 ? baseColor.a : 1.0;
    if ((flags & FLAG_UNLIT) != 0)
        return float4(baseColor.rgb, (flags & FLAG_ALPHA_BLEND) != 0 ? alpha : 0.0);

    float metallic = saturate(surfaceOutput.metallic);
    float roughness = clamp(surfaceOutput.roughness, 0.045, 1.0);
    float gtao = ((flags & FLAG_ALPHA_BLEND) == 0 && frame->postMaps.x != 0) ? gTextures[frame->postMaps.x].Load(int3(int2(input.position.xy), 0)).r : 1.0;
    float occlusion = saturate(surfaceOutput.occlusion) * gtao;
    float3 emissive = surfaceOutput.emissive;
    // A normal that is zero (or NaN) has no direction: the geometric one stands in.
    float normalLengthSquared = dot(surfaceOutput.normal, surfaceOutput.normal);
    N = normalLengthSquared >= 1e-12 ? surfaceOutput.normal * rsqrt(normalLengthSquared) : geometricNormal;
#else
    float4 baseColor = material.baseColor * sampleTexture(material, SLOT_BASE_COLOR, material.textures0.x, material.samplers0.x, input.uv, input.uv1, feedback);
    if ((flags & FLAG_ALPHA_MASK) != 0 && baseColor.a < material.shading.w)
        discard;

    float alpha = (flags & FLAG_ALPHA_BLEND) != 0 ? baseColor.a : 1.0;
    // An unlit color is display-referred, not light: it is not exposed, and (opaque) it writes alpha 0 to the HDR image so that the auto-exposure does not measure it as luminance. The
    // opaque pipelines do not blend, so the alpha is what the target holds. (A blended unlit surface mixes with what is behind it and is measured with it.)
    if ((flags & FLAG_UNLIT) != 0)
        return float4(baseColor.rgb, (flags & FLAG_ALPHA_BLEND) != 0 ? alpha : 0.0);

    float4 metallicRoughness = sampleTexture(material, SLOT_METALLIC_ROUGHNESS, material.textures0.y, material.samplers0.y, input.uv, input.uv1, feedback);
    float metallic = saturate(material.emissiveMetallic.a * metallicRoughness.b);
    float roughness = clamp(material.shading.x * metallicRoughness.g, 0.045, 1.0);
    // glTF keeps the occlusion strength between 0 and 1; a file that does not would make this negative, and the power in the specular occlusion NaN.
    float occlusion = saturate(1.0 + material.shading.z * (sampleTexture(material, SLOT_OCCLUSION, material.textures0.w, material.samplers0.w, input.uv, input.uv1, feedback).r - 1.0));
    float gtao = ((flags & FLAG_ALPHA_BLEND) == 0 && frame->postMaps.x != 0) ? gTextures[frame->postMaps.x].Load(int3(int2(input.position.xy), 0)).r : 1.0;
    occlusion *= gtao;
    float3 emissive = material.emissiveMetallic.rgb * sampleTexture(material, SLOT_EMISSIVE, material.textures1.x, material.samplers1.x, input.uv, input.uv1, feedback).rgb;

    float3 N;
    float3 T;
    float3 B;
    geometricFrame(input, flags, frontFacing, N, T, B);
    float3 geometricNormal = N;

    if ((flags & FLAG_NORMAL_MAP) != 0)
    {
        float3 tangentNormal = decodeTangentNormal(sampleTexture(material, SLOT_NORMAL, material.textures0.z, material.samplers0.z, input.uv, input.uv1, feedback).xy, material.shading.y);
        N = normalize(T * tangentNormal.x + B * tangentNormal.y + N * tangentNormal.z);
    }

    float3 V = normalize(frame->cameraPosition.xyz - input.worldPosition);
#endif
    BsdfSurface surface;
    if ((flags & FLAG_SPECULAR) != 0)
    {
        // KHR_materials_specular: the colour (a texture's rgb, in sRGB) and the weight (a texture's alpha) of the dielectric's reflection, and KHR_materials_ior's index of refraction.
        float3 specularColor = material.specular.rgb * sampleTexture(material, SLOT_SPECULAR_COLOR, material.textures3.z, material.samplers3.z, input.uv, input.uv1, feedback).rgb;
        float specularWeight = saturate(material.specular.a * sampleTexture(material, SLOT_SPECULAR, material.textures3.y, material.samplers3.y, input.uv, input.uv1, feedback).a);
        surface = makeBsdfSurface(baseColor.rgb, metallic, roughness, material.layers.x, specularColor, specularWeight);
    }
    else
    {
        surface = makeBsdfSurface(baseColor.rgb, metallic, roughness);
    }

    if ((flags & FLAG_ANISOTROPY) != 0)
    {
        // KHR_materials_anisotropy: the direction is (cos, sin) of the rotation in the tangent frame; a texture replaces it with its red and green (a direction, rotated by the rotation) and its
        // blue scales the strength. Bindless index 0 is the white texel a material without the texture gets.
        float2 direction = material.layers.zw;
        float strength = material.layers.y;
        if (material.textures3.w != 0)
        {
            float4 map = sampleTexture(material, SLOT_ANISOTROPY, material.textures3.w, material.samplers3.w, input.uv, input.uv1, feedback);
            float2 mapped = map.xy * 2.0 - 1.0;
            if (dot(mapped, mapped) > 1e-8)
            {
                mapped = normalize(mapped);
                direction = float2(mapped.x * material.layers.z - mapped.y * material.layers.w, mapped.x * material.layers.w + mapped.y * material.layers.z);
            }

            strength = saturate(strength * map.b);
        }

        if (strength > 0.0)
        {
            // The frame is made perpendicular to the (normal-mapped) normal.
            float3 anisotropyT = orthogonalTangent(T * direction.x + B * direction.y, N);
            bsdfSetAnisotropy(surface, strength, anisotropyT, cross(N, anisotropyT));
        }
    }

    float3 Nc = N;
    if ((flags & FLAG_CLEARCOAT) != 0)
    {
        float clearcoat = saturate(material.clearcoat.x * sampleTexture(material, SLOT_CLEARCOAT, material.textures2.x, material.samplers2.x, input.uv, input.uv1, feedback).r);
        float clearcoatRoughness = clamp(material.clearcoat.y * sampleTexture(material, SLOT_CLEARCOAT_ROUGHNESS, material.textures2.y, material.samplers2.y, input.uv, input.uv1, feedback).g, 0.045, 1.0);
        if (clearcoat > 0.0)
        {
            bsdfSetClearcoat(surface, clearcoat, clearcoatRoughness);
            // The clearcoat's own bumps: its normal map, or none (it does not follow the base layer's normal map: glTF says the geometric normal).
            Nc = geometricNormal;
            if ((flags & FLAG_CLEARCOAT_NORMAL_MAP) != 0)
            {
                float3 coatNormal = decodeTangentNormal(sampleTexture(material, SLOT_CLEARCOAT_NORMAL, material.textures2.z, material.samplers2.z, input.uv, input.uv1, feedback).xy, material.clearcoat.z);
                Nc = normalize(T * coatNormal.x + B * coatNormal.y + geometricNormal * coatNormal.z);
            }
        }
    }

    if ((flags & FLAG_SHEEN) != 0)
    {
        float3 sheenColor = material.sheen.rgb * sampleTexture(material, SLOT_SHEEN_COLOR, material.textures2.w, material.samplers2.w, input.uv, input.uv1, feedback).rgb;
        float sheenRoughness = saturate(material.sheen.a * sampleTexture(material, SLOT_SHEEN_ROUGHNESS, material.textures3.x, material.samplers3.x, input.uv, input.uv1, feedback).a);
        bsdfSetSheen(surface, sheenColor, sheenRoughness);
    }

    float NoV = max(dot(N, V), 1e-4);
    float NoVc = max(dot(Nc, V), 1e-4);
    BsdfEnergy energy = bsdfEnergy(surface, sampleBsdfLookups(frame->dfg, surface, NoV, NoVc), frame->counts.y != DEBUG_SINGLE_SCATTERING);

    float viewDepth = -mul(float4(input.worldPosition, 1.0), frame->view).z;
    uint sunCascade = 0;
    float3 sunLight = evaluateLight(frame->sunDirection.xyz, frame->sunColor.rgb, N, Nc, V, surface, energy, frame->dfg);
    float sunVisibility = 1.0;
#ifdef WEFT_RT
    // The triangle's normal on the side of the surface that is shaded (the viewer's): the rays leave from there.
    faceNormal = dot(faceNormal, geometricNormal) < 0.0 ? -faceNormal : faceNormal;
    if ((uint(frame->rayShadows.z) & RT_SHADOW_SUN) != 0)
    {
        if (dot(N, frame->sunDirection.xyz) > 0.0 || dot(Nc, frame->sunDirection.xyz) > 0.0)
            sunVisibility = rtSunVisibility(frame, uint2(input.position.xy), input.worldPosition, faceNormal, frame->sunDirection.xyz, viewDepth);
    }
    else
#endif
    if (frame->shadowMaps.w > 0 && (dot(N, frame->sunDirection.xyz) > 0.0 || dot(Nc, frame->sunDirection.xyz) > 0.0 || frame->counts.y == DEBUG_SHADOW_CASCADES))
        sunVisibility = evaluateSunShadow(frame, input.worldPosition, geometricNormal, frame->sunDirection.xyz, viewDepth, sunCascade);
    float3 color = sunLight * sunVisibility;

    // The lights of this pixel's cluster.
    uint cx = min(uint(input.position.x * frame->screen.z * float(CLUSTERS_X)), CLUSTERS_X - 1);
    uint cy = min(uint(input.position.y * frame->screen.w * float(CLUSTERS_Y)), CLUSTERS_Y - 1);
    uint cluster = (clusterSlice(frame, viewDepth) * CLUSTERS_Y + cy) * CLUSTERS_X + cx;
    uint* list = frame->clusterLights + cluster * CLUSTER_STRIDE;
    uint lightCount = list[0];

    for (uint i = 0; i < lightCount; i++)
    {
        Light light = frame->lights[list[1 + i]];
        float3 toLight = light.positionRadius.xyz - input.worldPosition;
        float distance2 = max(dot(toLight, toLight), 1e-4);
        float invDistance = rsqrt(distance2);
        float3 L = toLight * invDistance;

        // Inverse-square falloff that reaches exactly zero at the light's radius.
        float radius2 = light.positionRadius.w * light.positionRadius.w;
        float window = saturate(1.0 - (distance2 / radius2) * (distance2 / radius2));
        float attenuation = window * window / distance2;
        if (light.colorType.a > 0.5)
        {
            float cone = saturate(dot(light.directionCone.xyz, -L) * light.spot.x + light.spot.y);
            attenuation *= cone * cone;
        }

        float3 contrib = evaluateLight(L, light.colorType.rgb * attenuation, N, Nc, V, surface, energy, frame->dfg);
        if (attenuation > 0.0 && (dot(N, L) > 0.0 || dot(Nc, L) > 0.0))
        {
#ifdef WEFT_RT
            if ((uint(frame->rayShadows.z) & RT_SHADOW_LOCAL) != 0)
            {
                // Every light that casts a shadow is traced (spot.z is 0 for those, -1 for the others): there is no atlas to have a tile in.
                if (light.spot.z >= 0.0)
                    contrib *= rtLocalVisibility(frame, uint2(input.position.xy), list[1 + i], light.positionRadius.xyz, light.spot.w, input.worldPosition, faceNormal, L, viewDepth);
            }
            else
#endif
            contrib *= evaluateLocalShadow(frame, light, input.worldPosition, geometricNormal, L, 1.0 / invDistance);
        }

        color += contrib;
    }

    // The light that comes from everywhere: the scene's environment (image-based lighting) when it has one, else a flat two-colour hemisphere. The diffuse lobe sees what is around the normal,
    // the specular lobes what is toward the direction they mostly reflect. Inside a light probe volume (gi.slang) the diffuse lobe's light is the probes' instead (the environment's, or the hemisphere's, at its faces); the
    // occlusion (GTAO, the material's) multiplies it as it does the others, which counts the occlusion of the light twice a little where the probes already see the surroundings.
    float3 R = reflect(-V, N);
    float3 specularDirection = bsdfDominantDirection(N, R, roughness);
    float3 coatDirection = surface.clearcoat > 0.0 ? bsdfDominantDirection(Nc, reflect(-V, Nc), surface.clearcoatRoughness) : specularDirection;
    float specularOcclusion = bsdfSpecularOcclusion(NoV, occlusion, surface.alpha);
    float coatSpecularOcclusion = surface.clearcoat > 0.0 ? bsdfSpecularOcclusion(NoVc, occlusion, surface.clearcoatAlpha) : specularOcclusion;
    float3 ambient;
#ifdef WEFT_RT
    // Ray-traced reflections: the base specular lobe's light of a smooth surface comes from a ray (an anisotropic lobe and the clearcoat keep the environment). Between 0.7 and 1 times the roughness limit the traced light
    // fades into the prefiltered environment, so that no edge shows.
    float tracedWeight = 0.0;
    float3 tracedRadiance = float3(0.0, 0.0, 0.0);
    if (frame->rayReflections.x != 0.0 && !bsdfIsAnisotropic(surface))
    {
        tracedWeight = rtReflectionWeight(frame, roughness);
        if (tracedWeight > 0.0)
            tracedRadiance = rtReflectionRadiance(frame, uint2(input.position.xy), input.worldPosition, faceNormal, N, V, surface.alpha, viewDepth);
    }
#endif
    if (frame->environment.w != 0)
    {
        // Inside a light probe volume the environment's specular light is scaled by the share of its diffuse light the probes leave (giSpecularScale): what hides the sky from the point hides its reflection too.
        float3 openIrradiance = environmentIrradiance(frame, N);
        float3 diffuseIrradiance = giIrradiance(frame, input.worldPosition, N, V, openIrradiance);
        float environmentSpecular = giSpecularScale(diffuseIrradiance, openIrradiance);
        float3 specularRadiance;
        if (bsdfIsAnisotropic(surface))
        {
            // An anisotropic lobe is shown by the isotropic lobe its energy was found for (bsdfLookupRoughness), looking along the reflection of the bent normal. The occlusion takes that roughness too.
            float reflectionRoughness = bsdfLookupRoughness(surface);
            float3 bentNormal = bsdfAnisotropicNormal(surface, N, V);
            specularRadiance = environmentRadiance(frame, bsdfDominantDirection(bentNormal, reflect(-V, bentNormal), reflectionRoughness), reflectionRoughness);
            specularOcclusion = bsdfSpecularOcclusion(NoV, occlusion, reflectionRoughness * reflectionRoughness);
            if (surface.clearcoat <= 0.0)
                coatSpecularOcclusion = specularOcclusion;
        }
        else
        {
            specularRadiance = environmentRadiance(frame, specularDirection, roughness);
        }

        specularRadiance *= environmentSpecular;
#ifdef WEFT_RT
        specularRadiance = lerp(specularRadiance, tracedRadiance, tracedWeight);
        specularOcclusion = lerp(specularOcclusion, 1.0, tracedWeight);   // the ray saw what hides the reflection
#endif
        float3 coatRadiance = surface.clearcoat > 0.0 ? environmentRadiance(frame, coatDirection, surface.clearcoatRoughness) * environmentSpecular : specularRadiance;
        ambient = bsdfImageBased(surface, energy, diffuseIrradiance, specularRadiance, coatRadiance, occlusion, specularOcclusion, coatSpecularOcclusion);
    }
    else
    {
        float3 openRadiance = lerp(frame->ambientGround.rgb, frame->ambientSky.rgb, N.y * 0.5 + 0.5);
        float3 diffuseRadiance = giIrradiance(frame, input.worldPosition, N, V, openRadiance);
        float hemisphereSpecular = giSpecularScale(diffuseRadiance, openRadiance);
        float3 specularRadiance = lerp(frame->ambientGround.rgb, frame->ambientSky.rgb, specularDirection.y * 0.5 + 0.5) * hemisphereSpecular;
#ifdef WEFT_RT
        specularRadiance = lerp(specularRadiance, tracedRadiance, tracedWeight);
        specularOcclusion = lerp(specularOcclusion, 1.0, tracedWeight);
#endif
        float3 coatRadiance = surface.clearcoat > 0.0 ? lerp(frame->ambientGround.rgb, frame->ambientSky.rgb, coatDirection.y * 0.5 + 0.5) * hemisphereSpecular : specularRadiance;
        ambient = bsdfAmbient(surface, energy, diffuseRadiance, specularRadiance, coatRadiance, occlusion, specularOcclusion, coatSpecularOcclusion);
    }

    // The emission is under the clearcoat, which dims it by what it reflects (the engine's albedo of the coat, like the layers' dimming: see materials.md; KHR_materials_clearcoat says 1 - weight * F(NoVc)).
    color += ambient + emissive * (1.0 - energy.coatAlbedo);

    // The light above is photometric (cd/m2): the camera's exposure brings it to the range of the HDR image. Unlit colors above and the debug heatmap are already display-referred.
    // Kept finite and inside the half floats of the HDR image (65 504): a bright highlight of a point light at a low EV100 would overflow to infinity there, and an infinity turns into NaN in later passes.
    color = finiteColor(color * sceneExposure(frame));

    // The debug views are display-referred too, and not measured by the auto-exposure.
    if (frame->counts.y == 1)
    {
        color = lerp(color * 0.25, heatmap(lightCount), 0.85);
        if ((flags & FLAG_ALPHA_BLEND) == 0)
            alpha = 0.0;
    }
    else if (frame->counts.y == DEBUG_SHADOW_CASCADES && frame->shadowMaps.w > 0 && viewDepth <= frame->shadowParams.z)
    {
        color = lerp(color, cascadeDebugColor(sunCascade), 0.45);
        if ((flags & FLAG_ALPHA_BLEND) == 0)
            alpha = 0.0;
    }
    else if (frame->counts.y == DEBUG_AMBIENT_OCCLUSION)
    {
        color = float3(gtao, gtao, gtao);
        if ((flags & FLAG_ALPHA_BLEND) == 0)
            alpha = 0.0;
    }
    else if (frame->counts.y == DEBUG_CLUSTERS)
    {
        // Shaded by the angle to the camera, so the shape shows through the colours.
        color = drawColor(input.instance, input.draw) * (0.35 + 0.65 * saturate(dot(geometricNormal, V)));
        if ((flags & FLAG_ALPHA_BLEND) == 0)
            alpha = 0.0;
    }

    return float4(color, alpha);
}
