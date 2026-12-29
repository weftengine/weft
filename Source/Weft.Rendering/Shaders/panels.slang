// The panels in the world (Docs/engine/graphics/panels.md): one quad of six vertices each, with the picture the panel's owner drew (premultiplied sRGB colours, mip levels). Nothing is written to depth and the depth
// buffer is not an attachment: the fragment shader reads the frame's depth at its pixel, as the particles' does, and drops what the scene hides. A panel is drawn one of two ways. In the scene (a luminance above 0)
// into the HDR picture: the colour is made linear and as bright as the panel says, exposed and fogged like a surface. Or over the finished image (luminance 0) with its colours as they are. Both use the projection
// without jitter, as the picture they are drawn into has none.
#include "common.slang"
#include "fog.slang"

static const uint PANEL_IN_SCENE = 1u;
static const uint PANEL_ON_TOP = 2u;

struct PanelPush
{
    FrameData* frame;
    uint picture;        // bindless index
    uint sampler;
    float4 center;       // camera-relative, in the world's axes; w: the luminance of white, cd/m2
    float4 right;        // from the centre to the middle of the right edge
    float4 up;           // from the centre to the middle of the top edge
    uint depth;          // bindless index of the frame's depth
    uint flags;          // PANEL_*
};
[[vk::push_constant]] ConstantBuffer<PanelPush> push PUSH_SLOT;

struct PanelOutput
{
    float4 position : SV_Position;
    float2 uv : TEXCOORD0;
    float3 world : TEXCOORD1;
    float viewDepth : TEXCOORD2;
};

[shader("vertex")]
PanelOutput panelVs(uint id : SV_VertexID)
{
    FrameData* frame = push.frame;
    // Two triangles: (-1, -1), (1, -1), (-1, 1), (-1, 1), (1, -1), (1, 1).
    float2 c = float2((id == 1u || id == 4u || id == 5u) ? 1.0 : -1.0, (id == 2u || id == 3u || id == 5u) ? 1.0 : -1.0);
    float3 world = push.center.xyz + push.right.xyz * c.x + push.up.xyz * c.y;
    float3 view = mul(float4(world, 1.0), frame->view).xyz;
    PanelOutput output;
    // The near plane is at depth 1 (reverse-Z, infinitely far is 0): the hardware clips what crosses it.
    output.position = clipPosition(float4(view.x * frame->projScale.x, view.y * frame->projScale.y, frame->clusterParams.x, -view.z));
    output.uv = float2(c.x * 0.5 + 0.5, 0.5 - c.y * 0.5);
    output.world = world;
    output.viewDepth = -view.z;
    return output;
}

float3 srgbToLinear(float3 c)
{
    float3 low = c / 12.92;
    float3 high = pow((c + 0.055) / 1.055, float3(2.4, 2.4, 2.4));
    return float3(c.r <= 0.04045 ? low.r : high.r, c.g <= 0.04045 ? low.g : high.g, c.b <= 0.04045 ? low.b : high.b);
}

[shader("fragment")]
float4 panelFs(PanelOutput input) : SV_Target
{
    FrameData* frame = push.frame;
    float4 color = gTextures[NON_UNIFORM(push.picture)].Sample(gSamplers[push.sampler], input.uv);
    if (color.a <= 0.0)
        discard;

    if ((push.flags & PANEL_ON_TOP) == 0u)
    {
        float depth = gTextures[push.depth].Load(int3(int2(input.position.xy), 0)).x;
        float sceneDepth = depth > 0.0 ? frame->clusterParams.x / depth : 1.0e30;
        if (input.viewDepth > sceneDepth * 1.0005 + 0.001)
            discard;
    }

    if ((push.flags & PANEL_IN_SCENE) == 0u)
        return color;

    float3 light = srgbToLinear(saturate(color.rgb / color.a)) * push.center.w * sceneExposure(frame);
    if (hasFog(frame))
    {
        float away = length(input.world);
        FogResult fog = fogBetween(frame, float3(0.0, 0.0, 0.0), input.world / max(away, 1e-6), away, true);
        light = light * fog.transmittance + fog.light * sceneExposure(frame);
    }

    return float4(finiteColor(light * color.a), color.a);
}
