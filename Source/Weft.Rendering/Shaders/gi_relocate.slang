// Probe relocation and classification (Docs/engine/graphics/gi.md, after Majercik et al., "Scaling Probe-Based Real-Time Dynamic Global Illumination for Production", 2021). One thread for each probe a volume updates this frame; it
// runs after the blends, reads the probe's rays (the ones gi_trace.slang wrote, whose directions are found again from the frame's number), and writes the probe's data: the offset it is traced from next time, and its state.
//
//   - A probe that sees the back of surfaces with more than a quarter of its rays is inside geometry. It is moved toward the nearest back face and past it, by a margin, if that keeps the offset within 0.45 spacings on each
//     axis; if it does not, the probe cannot get out and is inactive.
//   - Otherwise a probe nearer a front face than the margin is moved straight away from it, by what is missing.
//   - A probe that sees no surface within two spacings has nothing near it to light and is inactive.
//   - An inactive probe is not traced; once in GI_RECHECK_UPDATES of its updates it traces every few-th of its rays (so few of them that the blends skip it) and is classified again from those: active when geometry has moved
//     away from it. A probe that was inactive and is active again, or that moved, is "fresh": its next blend keeps nothing of what its tiles held.
// The offset only changes when a rule fires, so a probe that has settled does not move.
#include "common.slang"
#include "gi.slang"
#include "gi_rays.slang"

// Matches GpuGiBlendPush in GpuStructs.cs (32 bytes), like the blends' push: `rays` is this volume's part of the ray buffer.
struct GiRelocatePush
{
    FrameData* frame;
    float4* rays;
    uint volume;
    uint frameIndex;
    uint unused0;
    uint unused1;
};
[[vk::push_constant]] ConstantBuffer<GiRelocatePush> push PUSH_SLOT;

// What gi_trace.slang stores for a ray (the shortening of a back face's distance, and the distance of a miss).
static const float GI_BACKFACE_SHORTENING = 0.2;
static const float GI_MISS_LIMIT = 1.0e19;
static const float GI_NONE = 1.0e30;

[shader("compute")]
[numthreads(64, 1, 1)]
void giRelocate(uint3 id : SV_DispatchThreadID)
{
    GiVolumeRecord volume = push.frame->giVolumes[push.volume];
    if (id.x >= volume.update.y)
        return;

    uint rays = volume.update.z;
    uint probe = volume.update.x + id.x;
    float4 data = giProbeData(volume, probe);
    float state = data.w;

    // An inactive probe was not traced (its rays are not there to read): it counts its updates, and on the one that traced a few rays it is classified again.
    bool inactive = state >= 1.0;
    if (inactive && state < GI_RECHECK_UPDATES)
    {
        data.w = state + 1.0;
        giSetProbeData(volume, probe, data);
        return;
    }

    uint stride = inactive ? giRecheckStride(rays) : 1u;
    float spacing = volume.origin.w;
    float minFront = GI_MIN_FRONT * spacing;
    float maxOffset = GI_MAX_OFFSET * spacing;

    uint traced = 0;
    uint backfaces = 0;
    float closestBack = GI_NONE;
    float closestFront = GI_NONE;
    uint backRay = 0;
    uint frontRay = 0;
    for (uint r = 0; r < rays; r += stride)
    {
        float d = push.rays[id.x * rays + r].w;
        traced++;
        if (d < 0.0)
        {
            backfaces++;
            float t = -d / GI_BACKFACE_SHORTENING;
            if (t < closestBack)
            {
                closestBack = t;
                backRay = r;
            }
        }
        else if (d < GI_MISS_LIMIT && d < closestFront)
        {
            closestFront = d;
            frontRay = r;
        }
    }

    float4 rotation = giFrameRotation(push.frameIndex);
    float3 offset = data.xyz;
    bool moved = false;
    bool becomesInactive = false;
    if (float(backfaces) > float(traced) * GI_BACKFACE_FRACTION)
    {
        // Inside geometry: out through the nearest back face, and a margin past it, if the limit allows.
        float3 target = offset + giRayDirection(backRay, rays, rotation) * (closestBack + minFront);
        if (all(abs(target) <= maxOffset))
        {
            offset = target;
            moved = true;
        }
        else
        {
            becomesInactive = true;
        }
    }
    else
    {
        if (closestFront < minFront)
        {
            // Too near a surface: straight away from it, by the distance that is missing (the limit is kept).
            offset = clamp(offset - giRayDirection(frontRay, rays, rotation) * (minFront - closestFront), -maxOffset, maxOffset);
            moved = true;
        }

        // Nothing within reach: no surface a point of this probe's cells could be on.
        if (min(closestBack, closestFront) > GI_FAR * spacing)
            becomesInactive = true;
    }

    // Inactive (no updates counted yet); or active again or moved, so that its next blend keeps nothing of what its tiles held; or active (a probe that was fresh and stayed where it is is settled).
    float newState = becomesInactive ? 1.0 : ((inactive || moved) ? GI_PROBE_FRESH : 0.0);

    giSetProbeData(volume, probe, float4(offset, newState));
}

// The probes' states for the dev overlay, a thread for each probe of the volume (not only those of this frame): `rays` is the frame's three counters here, the active probes, the inactive ones and the active ones that moved.
[shader("compute")]
[numthreads(64, 1, 1)]
void giCountProbes(uint3 id : SV_DispatchThreadID)
{
    GiVolumeRecord volume = push.frame->giVolumes[push.volume];
    if (id.x >= volume.counts.x * volume.counts.y * volume.counts.z)
        return;

    uint* counters = (uint*)push.rays;
    float4 data = giProbeData(volume, id.x);
    if (data.w >= 1.0)
    {
        InterlockedAdd(counters[1], 1u);
        return;
    }

    InterlockedAdd(counters[0], 1u);
    if (dot(data.xyz, data.xyz) > 1e-6)
        InterlockedAdd(counters[2], 1u);
}
