// The depth prepass. Opaque geometry needs only the vertex shader; alpha-masked geometry also runs the fragment shader to discard holes. A material with a custom shader (the engine puts its
// evaluateMaterialGraph in front of this file and defines USE_MATERIAL_GRAPH) discards by the alpha of that shader, as the forward pass does, so that the two agree on what is a hole.
#include "common.slang"

[[vk::push_constant]] ConstantBuffer<DrawPush> push PUSH_SLOT;

struct DepthOutput
{
    float4 position : SV_Position;
    float2 uv : TEXCOORD0;
    nointerpolation uint instance : TEXCOORD1;
    float2 uv1 : TEXCOORD2;
#ifdef USE_MATERIAL_GRAPH
    float3 worldPosition : TEXCOORD3;
    float3 normal : TEXCOORD4;
#endif
};

[shader("vertex")]
DepthOutput depthVs(uint vertexId : SV_VertexID, uint instanceIndex : SV_VulkanInstanceID)
{
    FrameData* frame = push.frame;
    Instance instance = frame->instances[instanceIndex];
    Vertex v = instance.vertices[instance.vertexOffset + vertexId];

    float4 world = mul(float4(v.px, v.py, v.pz, 1.0), instance.world);
    DepthOutput output;
    output.position = clipPosition(mul(world, frame->viewProj));
    output.uv = float2(v.u, v.v);
    output.uv1 = float2(v.u1, v.v1);
    output.instance = instanceIndex;
#ifdef USE_MATERIAL_GRAPH
    output.worldPosition = world.xyz;
    output.normal = mul(float4(v.nx, v.ny, v.nz, 0.0), instance.normalMatrix).xyz;
#endif
    return output;
}

[shader("fragment")]
void depthMaskFs(DepthOutput input, bool frontFacing : SV_IsFrontFace)
{
    Material material = loadMaterial(push.frame, input.instance);
#ifdef USE_MATERIAL_GRAPH
    float3 N = normalize(input.normal);
    if (!frontFacing)
        N = -N;
    float3 V = normalize(push.frame->cameraPosition.xyz - input.worldPosition);
    float alpha = evaluateMaterialGraph(material, input.worldPosition, N, V, input.uv, input.uv1).alpha;
#else
    // The base color texture reads the texture coordinate set its texCoord names (bit SLOT_BASE_COLOR of the mask), as the forward pass does.
    float2 uv = transformUv(material.transforms[0], material.transforms[1], ((material.textures1.z >> SLOT_BASE_COLOR) & 1u) != 0 ? input.uv1 : input.uv);
    float alpha = material.baseColor.a * gTextures[material.textures0.x].Sample(gSamplers[material.samplers0.x], uv).a;
#endif
    if (alpha < material.shading.w)
        discard;
}
