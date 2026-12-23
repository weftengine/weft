// Folding the probes' rays into the atlases (Docs/engine/graphics/gi.md). One workgroup for each probe a volume updates this frame, one thread for each texel of the probe's tile: the rays of the probe (the ones
// gi_trace.slang wrote, and their directions, found again from the frame's number) are staged in the group's memory and every texel adds them up with a weight by how well the ray's direction fits the texel's.
//
// Irradiance (giBlendIrradiance): the weight is the cosine between the texel's direction and the ray's, below 0 left out, so that the sum divided by the weights' sum is the cosine-weighted mean radiance: the irradiance over pi.
// A ray that hit the back of a surface (a negative distance) is left out: the probe is inside geometry there, and what that surface sends back is not light. The result is stored to the power of 1 / 5, so that the half
// float's precision goes where the eye looks, and blended with what the texel held by the volume's hysteresis (in that encoded space) unless it changed by more than GiMath.ChangeThreshold of its value (or of 1) three frames in
// a row the same way (GiMath.Streak), where the old value is dropped: a light that is switched on is seen in three frames, not in a hundred, and noisy rays, which go one way and then the other, do not make the probe blink. In a volume's first sweep (it was just made, or moved) nothing of the old value is kept.
//
// Distance (giBlendDistance): the weight is the cosine to the power of 50 (a narrow lobe: the distance of what is in that direction), and the texel gets the mean distance and the mean of its square, with every distance
// shortened to what the atlas keeps (1.5 spacings; the distance of a ray that hit a back face counts as its absolute value, which is the shortened one), blended with the same hysteresis.
//
// A probe that is inactive was not traced: its workgroup does nothing. A probe that is fresh (it was just made active again, or relocation moved it) keeps nothing of what its tiles held, as in a volume's first sweep.
#include "common.slang"
#include "gi.slang"
#include "gi_rays.slang"

#ifdef WEFT_METAL
#define gGiIrradiance gStorage
#define gGiDistance gStorage
#else
[[vk::binding(2, 0)]] [format("rgba16f")] RWTexture2D<float4> gGiIrradiance[256];
[[vk::binding(2, 0)]] [format("rg16f")] RWTexture2D<float4> gGiDistance[256];
#endif

// Matches GpuGiBlendPush in GpuStructs.cs (32 bytes). `rays` is this volume's part of the ray buffer: the rays of local probe p are rays[p * raysPerProbe ...].
struct GiBlendPush
{
    FrameData* frame;
    float4* rays;
    uint volume;
    uint frameIndex;
    uint unused0;
    uint unused1;
};
[[vk::push_constant]] ConstantBuffer<GiBlendPush> push PUSH_SLOT;

static const float GI_CHANGE_THRESHOLD = 0.25;   // GiMath.ChangeThreshold
static const float GI_CHANGE_FRAMES = 3.0;        // GiMath.ChangeFrames
static const float GI_DISTANCE_SHARPNESS = 50.0;

groupshared float4 sRays[256];
groupshared float3 sDirections[256];

// Stages the rays of the workgroup's probe, and their directions. `threads` is the group's size.
void stageRays(uint probeInGroup, uint rays, uint index, uint threads)
{
    float4 rotation = giFrameRotation(push.frameIndex);
    for (uint i = index; i < rays; i += threads)
    {
        sRays[i] = push.rays[probeInGroup * rays + i];
        sDirections[i] = giRayDirection(i, rays, rotation);
    }

    GroupMemoryBarrierWithGroupSync();
}

[shader("compute")]
[numthreads(8, 8, 1)]
void giBlendIrradiance(uint3 group : SV_GroupID, uint3 local : SV_GroupThreadID, uint index : SV_GroupIndex)
{
    GiVolumeRecord volume = push.frame->giVolumes[push.volume];
    uint rays = volume.update.z;
    uint probe = volume.update.x + group.x;
    float4 data = giProbeData(volume, probe);
    if (data.w >= 1.0)
        return;   // inactive: its rays were not traced (the whole group takes this way)

    stageRays(group.x, rays, index, 64u);

    float3 texelDirection = giOctDecode((float2(local.xy) + 0.5) / float(GI_IRRADIANCE_TEXELS) * 2.0 - 1.0);
    float3 sum = float3(0.0, 0.0, 0.0);
    float weightSum = 0.0;
    for (uint r = 0; r < rays; r++)
    {
        float4 ray = sRays[r];
        if (ray.w < 0.0)
            continue;

        float weight = max(0.0, dot(texelDirection, sDirections[r]));
        sum += ray.rgb * weight;
        weightSum += weight;
    }

    float3 mean = weightSum > 1e-6 ? sum / weightSum : float3(0.0, 0.0, 0.0);
    float3 encoded = pow(clamp(mean, float3(0.0, 0.0, 0.0), float3(60000.0, 60000.0, 60000.0)), float3(1.0 / GI_IRRADIANCE_GAMMA, 1.0 / GI_IRRADIANCE_GAMMA, 1.0 / GI_IRRADIANCE_GAMMA));

    uint2 coord = giTileOrigin(probe, volume.counts.w, GI_IRRADIANCE_TEXELS + 2u) + 1u + local.xy;
    float3 result = encoded;
    float changed = 0.0;
    if ((volume.update.w & GI_VOLUME_FIRST_SWEEP) == 0 && data.w >= 0.0)
    {
        // A large change (GiMath.IsLargeChange): by more than the threshold of the stored value, or of 1 below it. The stored value is the radiance to the power of 1/5, so the test is relative: the light must become about three
        // times as bright, or a quarter, which the noise of the rays (a hit that sees the sun or does not) does not do on its own. The old value is dropped only when the change is large GI_CHANGE_FRAMES frames in a row, the
        // same way (GiMath.Streak): a light that is switched on stays on, and noise goes one way and then the other (a frame of it used to be kept whole, and the probes blinked). The alpha channel counts the large changes in
        // a row, positive for brighter and negative for darker.
        float4 stored = gGiIrradiance[volume.irradiance.y][coord];
        float3 previous = stored.rgb;
        float3 delta = encoded - previous;
        float3 change = abs(delta);
        float largest = max(previous.x, max(previous.y, previous.z));
        bool large = max(change.x, max(change.y, change.z)) > GI_CHANGE_THRESHOLD * max(largest, 1.0);
        float direction = dot(delta, float3(1.0, 1.0, 1.0)) >= 0.0 ? 1.0 : -1.0;
        float streak = large ? (stored.a * direction > 0.0 ? stored.a + direction : direction) : 0.0;
        float hysteresis = volume.params.z;
        if (abs(streak) >= GI_CHANGE_FRAMES)
        {
            hysteresis = 0.0;
            streak = 0.0;
        }
        changed = streak;
        result = lerp(encoded, previous, hysteresis);
    }

    gGiIrradiance[volume.irradiance.y][coord] = float4(result, changed);
}

[shader("compute")]
[numthreads(16, 16, 1)]
void giBlendDistance(uint3 group : SV_GroupID, uint3 local : SV_GroupThreadID, uint index : SV_GroupIndex)
{
    GiVolumeRecord volume = push.frame->giVolumes[push.volume];
    uint rays = volume.update.z;
    uint probe = volume.update.x + group.x;
    float4 data = giProbeData(volume, probe);
    if (data.w >= 1.0)
        return;

    stageRays(group.x, rays, index, 256u);

    float maxDistance = volume.params.w;
    float3 texelDirection = giOctDecode((float2(local.xy) + 0.5) / float(GI_DISTANCE_TEXELS) * 2.0 - 1.0);
    float2 sum = float2(0.0, 0.0);
    float weightSum = 0.0;
    for (uint r = 0; r < rays; r++)
    {
        float weight = pow(max(0.0, dot(texelDirection, sDirections[r])), GI_DISTANCE_SHARPNESS);
        float distance = min(abs(sRays[r].w), maxDistance);
        sum += float2(distance, distance * distance) * weight;
        weightSum += weight;
    }

    float2 moments = weightSum > 1e-9 ? sum / weightSum : float2(maxDistance, maxDistance * maxDistance);
    uint2 coord = giTileOrigin(probe, volume.counts.w, GI_DISTANCE_TEXELS + 2u) + 1u + local.xy;
    float2 result = moments;
    if ((volume.update.w & GI_VOLUME_FIRST_SWEEP) == 0 && data.w >= 0.0)
    {
        float2 previous = gGiDistance[volume.distance.y][coord].rg;
        result = lerp(moments, previous, volume.params.z);
    }

    gGiDistance[volume.distance.y][coord] = float4(result, 0.0, 0.0);
}
