// The probes' rays (Docs/engine/graphics/gi.md): one thread for each ray of each probe a volume updates this frame (an inactive probe's threads end at once). A ray leaves the probe, from where relocation put it, along a direction of the spherical Fibonacci set, turned by the frame's random
// rotation, and finds the nearest solid surface (opaque and alpha-masked instances, the masked ones cut out by their alpha). What it brings back, in float4 (radiance, distance), is
//   - a miss: the sky, as a reflection ray that misses sees it, and a distance too large to matter;
//   - the back of a surface that is drawn on one side only: radiance 0 and the distance shortened to 0.2 of what it was and made negative, the sign that the probe is inside geometry (the blends ignore the radiance and
//     use the distance to keep the probe from lighting what it cannot see);
//   - otherwise the light the hit sends back (rtHitRadiance): its emission, the sun and one local light with a shadow ray each, and the diffuse light that reaches it from everywhere else, which is the light of this
//     same volume's probes at the hit (the atlas the previous frames made, read as the forward pass reads it), or the environment's outside the volume. That is what makes the light bounce more than once: each frame adds a bounce.
// The blend passes (gi_blend.slang) fold the rays into the atlases.
#include "rt.slang"
#include "rt_lighting.slang"
#include "gi.slang"
#include "gi_rays.slang"

// Matches GpuGiTracePush in GpuStructs.cs (32 bytes). `rays` is this volume's part of the ray buffer.
struct GiTracePush
{
    FrameData* frame;
    float4* rays;
    uint volume;
    uint frameIndex;
    uint flags;       // GI_TRACE_* (the same bits as RT_LIGHT_*: the sun casts a shadow, the local lights that have one cast it)
    uint unused0;
};
[[vk::push_constant]] ConstantBuffer<GiTracePush> push PUSH_SLOT;

// How far a probe's ray goes: past it the surface is the sky's (the probes' atlases keep 1.5 spacings of it anyway).
static const float GI_RAY_END = 1.0e4;

// The distance a ray that hit nothing is given: the blends clamp it to what the atlas keeps.
static const float GI_MISS_DISTANCE = 1.0e20;

// The share of the distance to the back of a surface that a probe inside geometry remembers.
static const float GI_BACKFACE_SHORTENING = 0.2;

[shader("compute")]
RT_ENTRY_POINT
[numthreads(64, 1, 1)]
void giTrace(uint3 id : SV_DispatchThreadID)
{
    FrameData* frame = push.frame;
    GiVolumeRecord volume = frame->giVolumes[push.volume];
    uint rays = volume.update.z;
    uint thread = id.x;
    if (thread >= volume.update.y * rays)
        return;

    uint local = thread / rays;
    uint ray = thread - local * rays;
    uint probe = volume.update.x + local;

    // An inactive probe is not traced, except once in a while (GI_RECHECK_UPDATES of its updates) with a few of its rays, to see whether it can be active again: the rest of its threads end here.
    float4 data = giProbeData(volume, probe);
    if (data.w >= 1.0)
    {
        if (data.w < GI_RECHECK_UPDATES || (ray % giRecheckStride(rays)) != 0)
            return;
    }

    float3 origin = giProbePosition(volume, probe) + data.xyz;   // where relocation put the probe
    float3 direction = giRayDirection(ray, rays, giFrameRotation(push.frameIndex));

    float4 result;
    RtHit hit = traceClosest(frame->tlas, origin, direction, 0.0, GI_RAY_END, RT_SHADOW_MASK, (uint64_t)frame->instances);
    if (!hit.hit)
    {
        result = float4(rtSky(frame, direction), GI_MISS_DISTANCE);
    }
    else if (!hit.frontFace && (frame->instances[hit.instance].flags & INSTANCE_DOUBLE_SIDED) == 0)
    {
        result = float4(0.0, 0.0, 0.0, -GI_BACKFACE_SHORTENING * hit.t);
    }
    else
    {
        // The ray's cone is the share of the sphere one ray stands for: the textures are read at the level that averages what it covers.
        float spread = sqrt(4.0 * GI_PI / float(rays));
        RtSurface h = rtLoadHit(frame, hit, direction, spread * hit.t);
        RtShading s = rtShade(frame, h);
        float3 V = -direction;

        float4 own = giVolumeIrradiance(frame, push.volume, h.position, s.N, V);
        float3 irradiance = lerp(rtEnvironmentIrradiance(frame, s.N), own.rgb, own.w);
        float pick = giHashUnit(push.frameIndex * 0x2545F491u + probe, ray + 77u);
        float3 radiance = rtHitRadiance(frame, pick, h, s, V, push.flags, irradiance, 1.0);

        // A radiance that is not a number (a degenerate triangle) is dark: it would spread through the atlases for good.
        float total = radiance.x + radiance.y + radiance.z;
        result = float4((isnan(total) || isinf(total)) ? float3(0.0, 0.0, 0.0) : min(radiance, float3(60000.0, 60000.0, 60000.0)), hit.t);
    }

    push.rays[thread] = result;
}
