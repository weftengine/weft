// Shadow depth rendering for directional cascades and local spot/point atlas tiles.
// Opaque geometry runs only the vertex shader; alpha-masked geometry also runs the fragment shader to discard cutouts. A material with a custom shader (the engine puts its evaluateMaterialGraph in
// front of this file and defines USE_MATERIAL_GRAPH) discards by the alpha of that shader, as the forward pass does; the view direction and the side of the surface the normal faces are the camera's, not the light's.
#include "common.slang"

[[vk::push_constant]] ConstantBuffer<ShadowPush> push PUSH_SLOT;

struct ShadowOutput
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
ShadowOutput shadowVs(uint vertexId : SV_VertexID, uint instanceIndex : SV_VulkanInstanceID)
{
    FrameData* frame = push.frame;
    Instance instance = frame->instances[instanceIndex];
    Vertex v = instance.vertices[instance.vertexOffset + vertexId];

    float4 world = mul(float4(v.px, v.py, v.pz, 1.0), instance.world);
    ShadowOutput output;
    output.position = clipPosition(mul(world, *push.viewProj));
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
void shadowMaskFs(ShadowOutput input)
{
    Material material = loadMaterial(push.frame, input.instance);
#ifdef USE_MATERIAL_GRAPH
    // The shader is given what the forward pass gives it: the normal turned toward the viewer (the camera, not the light: SV_IsFrontFace here is the light's), and the camera's view direction. The forward pass turns
    // the normal over for a back face; here the face is told apart by which side of the surface the camera is on, so that a shader that reads the normal cuts the same holes in the shadow as on the screen.
    float3 N = normalize(input.normal);
    float3 V = normalize(push.frame->cameraPosition.xyz - input.worldPosition);
    if (dot(N, V) < 0.0)
        N = -N;
    float alpha = evaluateMaterialGraph(material, input.worldPosition, N, V, input.uv, input.uv1).alpha;
#else
    float2 uv = transformUv(material.transforms[0], material.transforms[1], ((material.textures1.z >> SLOT_BASE_COLOR) & 1u) != 0 ? input.uv1 : input.uv);
    float alpha = material.baseColor.a * gTextures[material.textures0.x].Sample(gSamplers[material.samplers0.x], uv).a;
#endif
    if (alpha < material.shading.w)
        discard;
}
