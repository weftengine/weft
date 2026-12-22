// The probe visualisation of the dev overlay (Docs/engine/graphics/gi.md): every probe of the active volumes as a small sphere at the place relocation put it, shaded by the irradiance the probe holds for the direction of
// each point of the sphere's surface (so the sphere is the octahedral map of the probe, seen from outside). Two passes:
//   - giProbesGather (compute, a thread for each probe of a volume) makes the lists the draw reads: the active probes, and with the second toggle the inactive ones, each with the arguments of an indirect draw (the instance
//     count is what the threads add up, so the number of spheres drawn is the number of active probes);
//   - giProbesVs and giProbesFs draw them, depth tested against the scene's depth, over the picture the tone mapper reads (where the debug draw's lines are drawn).
// A probe that relocation moved from its place in the grid has a magenta rim; an inactive probe is a small flat grey sphere.
#include "common.slang"
#include "gi.slang"

// Matches GpuGiProbesPush in GpuStructs.cs (48 bytes). The two argument blocks are 32 bytes apart: uints 0 to 4 are the active spheres' draw (index count, instance count, first index, vertex offset, first instance), 8 to 12 the
// inactive ones'.
struct GiProbesPush
{
    FrameData* frame;
    uint* arguments;
    uint* active;       // the probes to draw, by index
    uint* inactive;
    uint volume;
    uint indexCount;
    uint showInactive;
    uint unused0;
};
[[vk::push_constant]] ConstantBuffer<GiProbesPush> push PUSH_SLOT;

// The sphere: GI_SPHERE_RINGS rings of GI_SPHERE_SEGMENTS quads, whose vertices are numbered ring by ring (the index buffer's values are the vertex numbers, and the vertex shader finds the position from the number).
static const uint GI_SPHERE_SEGMENTS = 12;
static const uint GI_SPHERE_RINGS = 8;

[shader("compute")]
[numthreads(64, 1, 1)]
void giProbesGather(uint3 id : SV_DispatchThreadID)
{
    GiVolumeRecord volume = push.frame->giVolumes[push.volume];
    uint probes = volume.counts.x * volume.counts.y * volume.counts.z;
    if (id.x == 0)
    {
        push.arguments[0] = push.indexCount;
        push.arguments[8] = push.indexCount;
    }

    if (id.x >= probes)
        return;

    float4 data = giProbeData(volume, id.x);
    uint slot;
    if (data.w >= 1.0)
    {
        if (push.showInactive != 0)
        {
            InterlockedAdd(push.arguments[9], 1u, slot);
            push.inactive[slot] = id.x;
        }
    }
    else
    {
        InterlockedAdd(push.arguments[1], 1u, slot);
        push.active[slot] = id.x;
    }
}

struct GiProbesOutput
{
    float4 position : SV_Position;
    float3 normal : TEXCOORD0;
    float3 toEye : TEXCOORD1;
    nointerpolation uint probe : TEXCOORD2;
    nointerpolation float moved : TEXCOORD3;
};

GiProbesOutput giProbesVertex(uint vertexId, uint instance, bool inactive)
{
    FrameData* frame = push.frame;
    GiVolumeRecord volume = frame->giVolumes[push.volume];
    uint probe = inactive ? push.inactive[instance] : push.active[instance];
    float4 data = giProbeData(volume, probe);
    float3 center = giProbePosition(volume, probe) + data.xyz;

    uint ring = vertexId / (GI_SPHERE_SEGMENTS + 1u);
    uint segment = vertexId - ring * (GI_SPHERE_SEGMENTS + 1u);
    float theta = float(ring) / float(GI_SPHERE_RINGS) * 3.14159265;
    float phi = float(segment) / float(GI_SPHERE_SEGMENTS) * 6.2831853;
    float3 normal = float3(sin(theta) * cos(phi), cos(theta), sin(theta) * sin(phi));

    // The spheres are a tenth of the spacing across, the inactive ones half of that.
    float radius = volume.origin.w * (inactive ? 0.03 : 0.06);
    float3 world = center + normal * radius;

    GiProbesOutput output;
    output.position = clipPosition(mul(mul(float4(world, 1.0), frame->view), frame->proj));
    output.normal = normal;
    output.toEye = -world;
    output.probe = probe;
    output.moved = dot(data.xyz, data.xyz) > 1e-6 ? 1.0 : 0.0;
    return output;
}

[shader("vertex")]
GiProbesOutput giProbesActiveVs(uint vertexId : SV_VertexID, uint instance : SV_VulkanInstanceID)
{
    return giProbesVertex(vertexId, instance, false);
}

[shader("vertex")]
GiProbesOutput giProbesInactiveVs(uint vertexId : SV_VertexID, uint instance : SV_VulkanInstanceID)
{
    return giProbesVertex(vertexId, instance, true);
}

[shader("fragment")]
float4 giProbesActiveFs(GiProbesOutput input) : SV_Target
{
    FrameData* frame = push.frame;
    GiVolumeRecord volume = frame->giVolumes[push.volume];
    float3 N = normalize(input.normal);
    float3 light = giProbeIrradiance(volume, input.probe, giOctUv(N)) * sceneExposure(frame);
    float rim = pow(1.0 - saturate(dot(N, normalize(input.toEye))), 3.0);
    // Display-referred magenta for the rim, like the debug draw's colors (it is not exposed).
    return float4(lerp(light, float3(1.0, 0.1, 0.8), input.moved * rim), 1.0);
}

[shader("fragment")]
float4 giProbesInactiveFs(GiProbesOutput input) : SV_Target
{
    return float4(0.25, 0.25, 0.25, 1.0);
}
