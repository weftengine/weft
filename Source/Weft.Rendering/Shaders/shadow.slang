// Shadow depth rendering for directional cascades and local spot/point atlas tiles.
// Opaque geometry runs only the vertex shader; alpha-masked geometry also runs the fragment shader to discard cutouts.
#include "common.slang"

[[vk::push_constant]] ConstantBuffer<ShadowPush> push PUSH_SLOT;

struct ShadowOutput
{
    float4 position : SV_Position;
    float2 uv : TEXCOORD0;
    nointerpolation uint material : TEXCOORD1;
    float2 uv1 : TEXCOORD2;
};

[shader("vertex")]
ShadowOutput shadowVs(uint vertexId : SV_VertexID)
{
    FrameData* frame = push.frame;
    Instance instance = frame->instances[push.instance];
    Vertex v = push.vertices[instance.vertexOffset + vertexId];

    ShadowOutput output;
    output.position = clipPosition(mul(mul(float4(v.px, v.py, v.pz, 1.0), instance.world), *push.viewProj));
    output.uv = float2(v.u, v.v);
    output.uv1 = float2(v.u1, v.v1);
    output.material = instance.material;
    return output;
}

[shader("fragment")]
void shadowMaskFs(ShadowOutput input)
{
    Material material = push.materials[input.material];
    float2 uv = transformUv(material.transforms[0], material.transforms[1], ((material.textures1.z >> SLOT_BASE_COLOR) & 1u) != 0 ? input.uv1 : input.uv);
    float alpha = material.baseColor.a * gTextures[material.textures0.x].Sample(gSamplers[material.samplers0.x], uv).a;
    if (alpha < material.shading.w)
        discard;
}
