// What a ray found, as the shading needs it (Docs/engine/graphics/ray-tracing.md): the point and attributes of a hit read from the triangle's vertices, the material's surface at it (the engine's BSDF, from the same
// Material record the forward pass reads, with the textures at the level of the ray's cone), and the helpers that weigh the frame's lights. Shared by the path tracer (pathtrace.slang) and by the forward pass's
// ray-traced reflections (rt_reflections.slang), which shade what a reflected ray hits.
//
// The functions take the frame's data (FrameData*) and read the instance records through it, field by field: the record holds pointers and is never copied into a variable (see rt.slang).
#pragma once

#include "rt.slang"
#include "environment.slang"

// ---- Hits ------------------------------------------------------------------------------------------------------------------------------------------------------------------

// What a hit gives the shading: the surface's point and the interpolated attributes, in the frame's camera-relative world space, and the numbers of the texture level of detail.
struct RtSurface
{
    float3 position;
    float3 geometricNormal;   // unit, on the side the ray came from
    float3 normal;            // the interpolated normal
    float3 tangent;
    float tangentSign;
    float2 uv0;
    float2 uv1;
    float lodBase0;           // the level of a texture of one texel per unit of the first coordinate set, before the texture's own size (see rtLoadHit)
    float lodBase1;
    uint instance;
    bool frontFace;
};

// The vertex `corner` (0 to 2) of the triangle of a hit.
Vertex rtVertex(FrameData* frame, uint instance, uint primitive, uint corner)
{
    uint index = frame->instances[instance].vertexOffset + frame->instances[instance].indices[frame->instances[instance].firstIndex + primitive * 3 + corner];
    return frame->instances[instance].vertices[index];
}

float rtCross2(float2 a, float2 b)
{
    return a.x * b.y - a.y * b.x;
}

// The point and attributes of a hit, interpolated from the triangle's vertices and carried to the world by the instance's matrices. `coneWidth` is the width of the ray's cone where it hit (ray cones, Akenine-Moller
// et al., "Texture Level of Detail Strategies for Real-Time Ray Tracing", 2019): the footprint of the pixel on the surface is that width over the cosine of the angle between the ray and the surface, and the level of
// detail is the log2 of the footprint measured in texels, which with the triangle's texel density is
//     lod = log2(coneWidth / |n.d|) + 0.5 * log2(uvArea * texelArea / worldArea)
// (the areas of the triangle in texture coordinates and in the world: a texture adds its own size and the scale of its KHR_texture_transform in rtSample). lodBase0 and lodBase1 are the first term, and the
// density of the world, and the triangle's area in each set of coordinates.
RtSurface rtLoadHit(FrameData* frame, RtHit hit, float3 direction, float coneWidth)
{
    Vertex v0 = rtVertex(frame, hit.instance, hit.primitive, 0);
    Vertex v1 = rtVertex(frame, hit.instance, hit.primitive, 1);
    Vertex v2 = rtVertex(frame, hit.instance, hit.primitive, 2);
    float4x4 world = frame->instances[hit.instance].world;
    float4x4 normalMatrix = frame->instances[hit.instance].normalMatrix;
    float3 p0 = mul(float4(v0.px, v0.py, v0.pz, 1.0), world).xyz;
    float3 p1 = mul(float4(v1.px, v1.py, v1.pz, 1.0), world).xyz;
    float3 p2 = mul(float4(v2.px, v2.py, v2.pz, 1.0), world).xyz;
    float w1 = hit.barycentrics.x;
    float w2 = hit.barycentrics.y;
    float w0 = 1.0 - w1 - w2;

    RtSurface h;
    h.instance = hit.instance;
    h.frontFace = hit.frontFace;
    h.position = p0 * w0 + p1 * w1 + p2 * w2;
    float3 faceCross = cross(p1 - p0, p2 - p0);
    float faceArea = max(length(faceCross), 1e-20);
    float3 faceNormal = faceCross / faceArea;
    h.geometricNormal = dot(faceNormal, direction) > 0.0 ? -faceNormal : faceNormal;

    float3 objectNormal = float3(v0.nx, v0.ny, v0.nz) * w0 + float3(v1.nx, v1.ny, v1.nz) * w1 + float3(v2.nx, v2.ny, v2.nz) * w2;
    float3 worldNormal = mul(float4(objectNormal, 0.0), normalMatrix).xyz;
    h.normal = dot(worldNormal, worldNormal) > 1e-20 ? normalize(worldNormal) : faceNormal;
    float3 objectTangent = float3(v0.tx, v0.ty, v0.tz) * w0 + float3(v1.tx, v1.ty, v1.tz) * w1 + float3(v2.tx, v2.ty, v2.tz) * w2;
    h.tangent = mul(float4(objectTangent, 0.0), world).xyz;
    h.tangentSign = v0.tw;
    h.uv0 = float2(v0.u, v0.v) * w0 + float2(v1.u, v1.v) * w1 + float2(v2.u, v2.v) * w2;
    h.uv1 = float2(v0.u1, v0.v1) * w0 + float2(v1.u1, v1.v1) * w1 + float2(v2.u1, v2.v1) * w2;

    float footprint = max(coneWidth, 1e-6) / max(abs(dot(faceNormal, direction)), 0.05);
    float lodWorld = log2(footprint) - 0.5 * log2(faceArea);
    float uvArea0 = abs(rtCross2(float2(v1.u - v0.u, v1.v - v0.v), float2(v2.u - v0.u, v2.v - v0.v)));
    float uvArea1 = abs(rtCross2(float2(v1.u1 - v0.u1, v1.v1 - v0.v1), float2(v2.u1 - v0.u1, v2.v1 - v0.v1)));
    h.lodBase0 = lodWorld + 0.5 * log2(max(uvArea0, 1e-20));
    h.lodBase1 = lodWorld + 0.5 * log2(max(uvArea1, 1e-20));
    return h;
}

// A texture of the material at the hit: the coordinate set the texture names, transformed by its KHR_texture_transform, read at the level of the ray cone (rtLoadHit) through the bindless arrays. The level is
// taken from the size of the image view as it is (a streamed texture whose finest levels are not loaded has its coarser ones: that is what is read, the path tracer asks the streamer for nothing).
// Neighbouring rays hit different materials, so the indices are marked: a GPU that reads a descriptor once for a whole wave would read one ray's texture for the others.
float4 rtSample(Material material, uint slot, uint texture, uint samplerIndex, RtSurface h)
{
    bool second = ((material.textures1.z >> slot) & 1u) != 0;
    float4 row0 = material.transforms[slot * 2];
    float4 row1 = material.transforms[slot * 2 + 1];
    float2 uv = transformUv(row0, row1, second ? h.uv1 : h.uv0);
    float width;
    float height;
    gTextures[NonUniformResourceIndex(texture)].GetDimensions(width, height);
    float texels = max(abs(row0.x * row1.y - row0.y * row1.x) * width * height, 1e-12);
    float lod = max((second ? h.lodBase1 : h.lodBase0) + 0.5 * log2(texels), 0.0);
    return gTextures[NonUniformResourceIndex(texture)].SampleLevel(gSamplers[NonUniformResourceIndex(samplerIndex)], uv, lod);
}

// What a hit is made of, for the BSDF and for the light that leaves it.
struct RtShading
{
    BsdfSurface surface;
    float3 emissive;
    float3 N;                 // the shading normal and the clearcoat's, on the side the ray came from
    float3 Nc;
    bool unlit;
    float3 baseColor;
};

// The material's surface at a hit: what forward.slang builds from the same Material record (base color, metallic and roughness, normal map, emission, KHR_materials_specular, _ior, _anisotropy, _clearcoat and
// _sheen), with the textures read at the ray cone's level. Not read: the occlusion texture (the paths find the occlusion themselves), the material's custom shader (a graph belongs to a pixel of the raster
// pass), and the alpha, which the trace has already used.
RtShading rtShade(FrameData* frame, RtSurface h)
{
    Material material = frame->instances[h.instance].materials[frame->instances[h.instance].material];
    uint flags = material.textures1.y;
    RtShading s;
    float4 baseColor = material.baseColor * rtSample(material, SLOT_BASE_COLOR, material.textures0.x, material.samplers0.x, h);
    s.baseColor = baseColor.rgb;
    s.unlit = (flags & FLAG_UNLIT) != 0;
    s.emissive = material.emissiveMetallic.rgb * rtSample(material, SLOT_EMISSIVE, material.textures1.x, material.samplers1.x, h).rgb;
    s.surface = makeBsdfSurface(float3(0.0, 0.0, 0.0), 0.0, 1.0);
    s.N = h.normal;
    s.Nc = h.normal;
    if (s.unlit)
        return s;

    float4 metallicRoughness = rtSample(material, SLOT_METALLIC_ROUGHNESS, material.textures0.y, material.samplers0.y, h);
    float metallic = saturate(material.emissiveMetallic.a * metallicRoughness.b);
    float roughness = clamp(material.shading.x * metallicRoughness.g, 0.045, 1.0);

    // The geometric frame (forward.slang's geometricFrame): the normal, and the tangent and bitangent when something reads them; seen from behind, the frame turns over.
    float3 N = h.normal;
    float3 T = float3(0.0, 0.0, 0.0);
    float3 B = float3(0.0, 0.0, 0.0);
    if ((flags & (FLAG_NORMAL_MAP | FLAG_CLEARCOAT_NORMAL_MAP | FLAG_ANISOTROPY)) != 0)
    {
        T = orthogonalTangent(h.tangent, N);
        B = cross(N, T) * h.tangentSign;
    }

    if (!h.frontFace)
    {
        N = -N;
        T = -T;
        B = -B;
    }

    float3 geometricNormal = N;
    if ((flags & FLAG_NORMAL_MAP) != 0)
    {
        float3 tangentNormal = decodeTangentNormal(rtSample(material, SLOT_NORMAL, material.textures0.z, material.samplers0.z, h).xy, material.shading.y);
        N = normalize(T * tangentNormal.x + B * tangentNormal.y + N * tangentNormal.z);
    }

    BsdfSurface surface;
    if ((flags & FLAG_SPECULAR) != 0)
    {
        float3 specularColor = material.specular.rgb * rtSample(material, SLOT_SPECULAR_COLOR, material.textures3.z, material.samplers3.z, h).rgb;
        float specularWeight = saturate(material.specular.a * rtSample(material, SLOT_SPECULAR, material.textures3.y, material.samplers3.y, h).a);
        surface = makeBsdfSurface(baseColor.rgb, metallic, roughness, material.layers.x, specularColor, specularWeight);
    }
    else
    {
        surface = makeBsdfSurface(baseColor.rgb, metallic, roughness);
    }

    if ((flags & FLAG_ANISOTROPY) != 0)
    {
        float2 direction = material.layers.zw;
        float strength = material.layers.y;
        if (material.textures3.w != 0)
        {
            float4 map = rtSample(material, SLOT_ANISOTROPY, material.textures3.w, material.samplers3.w, h);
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
            float3 anisotropyT = orthogonalTangent(T * direction.x + B * direction.y, N);
            bsdfSetAnisotropy(surface, strength, anisotropyT, cross(N, anisotropyT));
        }
    }

    float3 Nc = N;
    if ((flags & FLAG_CLEARCOAT) != 0)
    {
        float clearcoat = saturate(material.clearcoat.x * rtSample(material, SLOT_CLEARCOAT, material.textures2.x, material.samplers2.x, h).r);
        float clearcoatRoughness = clamp(material.clearcoat.y * rtSample(material, SLOT_CLEARCOAT_ROUGHNESS, material.textures2.y, material.samplers2.y, h).g, 0.045, 1.0);
        if (clearcoat > 0.0)
        {
            bsdfSetClearcoat(surface, clearcoat, clearcoatRoughness);
            Nc = geometricNormal;
            if ((flags & FLAG_CLEARCOAT_NORMAL_MAP) != 0)
            {
                float3 coatNormal = decodeTangentNormal(rtSample(material, SLOT_CLEARCOAT_NORMAL, material.textures2.z, material.samplers2.z, h).xy, material.clearcoat.z);
                Nc = normalize(T * coatNormal.x + B * coatNormal.y + geometricNormal * coatNormal.z);
            }
        }
    }

    if ((flags & FLAG_SHEEN) != 0)
    {
        float3 sheenColor = material.sheen.rgb * rtSample(material, SLOT_SHEEN_COLOR, material.textures2.w, material.samplers2.w, h).rgb;
        float sheenRoughness = saturate(material.sheen.a * rtSample(material, SLOT_SHEEN_ROUGHNESS, material.textures3.x, material.samplers3.x, h).a);
        bsdfSetSheen(surface, sheenColor, sheenRoughness);
    }

    s.surface = surface;
    s.N = N;
    s.Nc = Nc;
    return s;
}


// The radiance a ray that hits nothing sees: the environment at its sharpest, or the flat sky and ground colors the forward pass lights by when the scene has no environment. The ray-traced reflections and the light probes'
// rays read it (the path tracer has its own, which also draws the sun's disc).
float3 rtSky(FrameData* frame, float3 direction)
{
    if (frame->environment.w != 0)
        return environmentRadiance(frame, direction, 0.0);

    return lerp(frame->ambientGround.rgb, frame->ambientSky.rgb, direction.y * 0.5 + 0.5);
}

// ---- Direct light ----------------------------------------------------------------------------------------------------------------------------------------------------------

// The illuminance a local light gives a point, as forward.slang computes it: its color times the inverse square of the distance, windowed to reach zero at the light's radius, and for a spot light the
// square of the smooth cone. `toLight` is the unit direction to the light's center, `distance` the distance to it.
float3 rtLightIlluminance(Light light, float3 position, out float3 toLight, out float distance)
{
    float3 span = light.positionRadius.xyz - position;
    float distance2 = max(dot(span, span), 1e-4);
    float invDistance = rsqrt(distance2);
    distance = distance2 * invDistance;
    toLight = span * invDistance;
    float radius2 = light.positionRadius.w * light.positionRadius.w;
    float window = saturate(1.0 - (distance2 / radius2) * (distance2 / radius2));
    float attenuation = window * window / distance2;
    if (light.colorType.a > 0.5)
    {
        float cone = saturate(dot(light.directionCone.xyz, -toLight) * light.spot.x + light.spot.y);
        attenuation *= cone * cone;
    }

    return light.colorType.rgb * attenuation;
}

// What a light is worth to a vertex when one is picked among the lights: the luminance of its illuminance (color times falloff) times a cosine that is zero for a light under the horizon of the surface and
// grows to one for a light straight above it, with room for the size of its source (a lamp that is partly above the horizon counts). Not the BSDF, and not the shadow: only so that a light that
// brings little is rarely picked and a light that brings nothing never is.
float rtLightWeight(Light light, float3 position, float3 geometricNormal)
{
    float3 toLight;
    float distance;
    float3 illuminance = rtLightIlluminance(light, position, toLight, distance);
    float cosine = saturate(dot(toLight, geometricNormal) + light.spot.w / distance);
    return bsdfLuminance(illuminance) * cosine;
}

