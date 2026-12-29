// The debug views that draw the geometry itself (DebugView.Wireframe, ShadedWireframe and Overdraw): the triangles' edges, and how many surfaces lie over each pixel. The draws are the ones the cull pass listed for
// the camera and the blended ones, as in the forward pass. The terrain's vertices come from terrain.slang (terrainViewVs).
#include "common.slang"

[[vk::push_constant]] ConstantBuffer<DrawPush> push PUSH_SLOT;

struct ViewOutput
{
    float4 position : SV_Position;
    nointerpolation float4 color : TEXCOORD0;
};

[shader("vertex")]
ViewOutput wireVs(uint vertexId : SV_VertexID, uint instanceIndex : SV_VulkanInstanceID)
{
    FrameData* frame = push.frame;
    Instance* instance = frame->instances + instanceIndex;
    Vertex* v = instance->vertices + (instance->vertexOffset + vertexId);
    float4 world = mul(float4(v->px, v->py, v->pz, 1.0), instance->world);
    ViewOutput output;
    output.position = clipPosition(wirePosition(mul(world, frame->viewProj)));
    output.color = frame->counts.y == DEBUG_WIREFRAME ? float4(drawColor(instanceIndex, 0u), 1.0) : WIRE_OVER_SHADING;
    return output;
}

[shader("vertex")]
ViewOutput overdrawVs(uint vertexId : SV_VertexID, uint instanceIndex : SV_VulkanInstanceID)
{
    FrameData* frame = push.frame;
    Instance* instance = frame->instances + instanceIndex;
    Vertex* v = instance->vertices + (instance->vertexOffset + vertexId);
    ViewOutput output;
    output.position = clipPosition(mul(mul(float4(v->px, v->py, v->pz, 1.0), instance->world), frame->viewProj));
    output.color = float4(OVERDRAW_STEP, 0.0);
    return output;
}

[shader("fragment")]
float4 viewFs(ViewOutput input) : SV_Target
{
    return input.color;
}
