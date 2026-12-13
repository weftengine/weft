// The sky behind everything: a triangle over the screen at reverse-Z's far plane (depth 0), tested against the depth so that it fills only what nothing was drawn on. It shows the atmosphere
// (from the sky-view table, with the sun's disk) or an environment map, as light, exposed like the rest of the scene.
#include "atmosphere_common.slang"
#include "environment.slang"

struct SkyPush
{
    FrameData* frame;
    uint atmosphere;          // 1: the atmosphere; 0: the environment map
    uint texture;             // the sky-view table, or the map (a cube with its mips)
    uint samplerIndex;        // linear with mips, clamped
    uint transmittance;       // atmosphere: the transmittance table
    float altitude;           // atmosphere: km
    float mapSize;            // map: the side of its faces
    float4 sunDirection;      // atmosphere: toward the sun; w: 1 over the sky's brightness (2^stops), which the sun's disk is not scaled by
};
[[vk::push_constant]] ConstantBuffer<SkyPush> push PUSH_SLOT;

[shader("vertex")]
float4 skyVs(uint id : SV_VertexID) : SV_Position
{
    float2 uv = float2((id << 1) & 2, id & 2);
    return clipPosition(float4(uv * 2.0 - 1.0, 0.0, 1.0));
}

[shader("fragment")]
float4 skyFs(float4 position : SV_Position) : SV_Target
{
    FrameData* frame = push.frame;

    // The world direction through the pixel: in view space it is (ndc / projection scale, -1), and the view has no translation, so its transpose turns it back to the world.
    float2 ndc = position.xy * frame->screen.zw * 2.0 - 1.0 - frame->jitter.xy;
    float3 viewDirection = float3(ndc / frame->projScale.xy, -1.0);
    float3 direction = normalize(mul(frame->view, float4(viewDirection, 0.0)).xyz);

    float3 radiance;
    float3 disk = float3(0.0, 0.0, 0.0);
    if (push.atmosphere != 0)
    {
        radiance = sampleSkyView(push.texture, push.samplerIndex, push.altitude, direction, push.sunDirection.xyz);

        // The sun's disk: its illuminance spread over its solid angle, through the air the view crosses, softened over a pixel. The ground cuts it pixel by pixel, which is all the horizon takes
        // from it (the transmittance is read as it is: the smoothstep of sunTransmittance is the share of the whole disk above the horizon, and would cut it a second time).
        float angle = acos(clamp(dot(direction, push.sunDirection.xyz), -1.0, 1.0));
        float pixel = 2.0 * frame->screen.w / abs(frame->projScale.y);
        float coverage = saturate((SUN_ANGULAR_RADIUS - angle) / max(pixel, 1e-6) + 0.5);
        if (coverage > 0.0 && !hitsGround(push.altitude, direction.y))
        {
            float solidAngle = 2.0 * PI * (1.0 - cos(SUN_ANGULAR_RADIUS));
            disk = sunDiskTransmittance(push.transmittance, push.samplerIndex, push.altitude, direction.y) * (coverage / solidAngle);
        }
    }
    else
    {
        // The level whose texels are about a pixel, so a large map does not shimmer on a small screen.
        float pixel = 2.0 * frame->screen.w / abs(frame->projScale.y);
        float lod = max(log2(pixel * push.mapSize * 0.5), 0.0);
        radiance = gCubes[push.texture].SampleLevel(gSamplers[push.samplerIndex], environmentDirection(frame, direction), lod).rgb;
    }

    // The scale is the sun's colour times the sky's brightness; the disk is the sun, which the brightness does not change (sunDirection.w takes it out).
    float3 color = (radiance + disk * push.sunDirection.w) * frame->environmentScale.rgb * sceneExposure(frame);

    // Kept finite and inside the half floats of the HDR image, as forward.slang does (a sun's disk is far beyond them).
    return float4(min(max(color, float3(0.0, 0.0, 0.0)), float3(65504.0, 65504.0, 65504.0)), 1.0);
}
