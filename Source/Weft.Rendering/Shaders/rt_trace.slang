// Traces a list of rays against the frame's top-level acceleration structure and writes what each hit (Docs/engine/graphics/ray-tracing.md): the test harness of ray queries, and a pass a tool can use to ask
// "what is along these rays?" (picking, a probe) without writing a shader. One thread per ray.
#include "rt.slang"

// A ray (GpuTraceRay mirrors it, 32 bytes): the camera-relative origin, the nearest and farthest distance in units of the direction.
struct TraceRay
{
    float ox; float oy; float oz;
    float tMin;
    float dx; float dy; float dz;
    float tMax;
};

// What a ray found (GpuTraceResult mirrors it, 32 bytes). `flags`: bit 0 set when the ray hit, bit 1 when it hit the front face.
struct TraceResult
{
    uint instance;
    uint primitive;
    float u;
    float v;
    float t;
    uint flags;
    uint pad0;
    uint pad1;
};

// Matches GpuTracePush in GpuStructs.cs (40 bytes). mode 0 finds the nearest hit; mode 1 only whether anything is hit (the result's t is then 0).
struct TracePush
{
    TraceRay* rays;
    TraceResult* results;
    uint64_t tlas;
    uint count;
    uint mode;
    uint mask;
    uint pad;
};

[[vk::push_constant]] ConstantBuffer<TracePush> push PUSH_SLOT;

[shader("compute")]
RT_ENTRY_POINT
[numthreads(64, 1, 1)]
void traceRays(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= push.count)
    {
        return;
    }

    float3 origin = float3(push.rays[id.x].ox, push.rays[id.x].oy, push.rays[id.x].oz);
    float3 direction = float3(push.rays[id.x].dx, push.rays[id.x].dy, push.rays[id.x].dz);
    float tMin = push.rays[id.x].tMin;
    float tMax = push.rays[id.x].tMax;

    RtHit hit = rtNoHit();
    if (push.mode == 1)
    {
        hit.hit = traceAnyHit(push.tlas, origin, direction, tMin, tMax, push.mask);
    }
    else
    {
        hit = traceClosest(push.tlas, origin, direction, tMin, tMax, push.mask);
    }

    TraceResult result;
    result.instance = hit.hit ? hit.instance : 0xFFFFFFFFu;
    result.primitive = hit.hit ? hit.primitive : 0xFFFFFFFFu;
    result.u = hit.barycentrics.x;
    result.v = hit.barycentrics.y;
    result.t = hit.hit ? hit.t : 0.0;
    result.flags = (hit.hit ? 1u : 0u) | (hit.frontFace && hit.hit ? 2u : 0u);
    result.pad0 = 0;
    result.pad1 = 0;
    push.results[id.x] = result;
}
