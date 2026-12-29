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
#include "fog.slang"
#include "gi.slang"
#include "shadows.slang"
#ifdef WEFT_RT
#include "rt_shadows.slang"
#include "rt_reflections.slang"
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
    nointerpolation uint draw : TEXCOORD6;    // the draw's number in its indirect draw, to find its command (the debug view of the clusters; 0 on Metal, which has none)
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
    output.tangent = float4(mul(float4(v.tx, v.ty, v.tz, 0.0), instance.world).xyz, v.tw * handedness(instance.world));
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

// The feedback, the sampling of a material's textures and the lighting (shadeForward) are shared with the terrain's pass.
#include "forward_common.slang"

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
    if ((flags & FLAG_UNLIT) != 0 && frame->counts.y < DEBUG_DATA)
        return float4(finiteColor(applyFog(frame, baseColor.rgb, input.worldPosition)), (flags & FLAG_ALPHA_BLEND) != 0 ? alpha : 0.0);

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
    if ((flags & FLAG_UNLIT) != 0 && frame->counts.y < DEBUG_DATA)
        return float4(finiteColor(applyFog(frame, baseColor.rgb, input.worldPosition)), (flags & FLAG_ALPHA_BLEND) != 0 ? alpha : 0.0);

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
    return shadeForward(
        input.position, input.worldPosition, input.instance, input.draw, material, flags, feedback, input.uv, input.uv1,
        baseColor, alpha, metallic, roughness, occlusion, gtao, emissive,
        N, T, B, geometricNormal, V,
#ifdef WEFT_RT
        faceNormal
#else
        float3(0.0, 0.0, 1.0)
#endif
        );
}
