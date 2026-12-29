// The fog in front of what has no distance: a triangle over the screen at reverse-Z's far plane, like the sky's (sky.slang), blended over the sky or the clear colour where no surface was drawn.
#include "fog.slang"

struct FogPush
{
    FrameData* frame;
};
[[vk::push_constant]] ConstantBuffer<FogPush> push PUSH_SLOT;

[shader("vertex")]
float4 fogVs(uint id : SV_VertexID) : SV_Position
{
    float2 uv = float2((id << 1) & 2, id & 2);
    return clipPosition(float4(uv * 2.0 - 1.0, 0.0, 1.0));
}

[shader("fragment")]
float4 fogFs(float4 position : SV_Position) : SV_Target
{
    FrameData* frame = push.frame;
    float2 ndc = position.xy * frame->screen.zw * 2.0 - 1.0 - frame->jitter.xy;
    float3 direction = normalize(mul(frame->view, float4(ndc / frame->projScale.xy, -1.0, 0.0)).xyz);
    // Without the haze the transmittance is the same for the three channels: the alpha of a premultiplied blend.
    FogResult fog = fogBetween(frame, float3(0.0, 0.0, 0.0), direction, FOG_FAR, false);
    return float4(finiteColor(fog.light * sceneExposure(frame)), 1.0 - fog.transmittance.x);
}
