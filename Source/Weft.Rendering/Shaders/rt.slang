// Ray queries against the frame's top-level acceleration structure (Docs/engine/graphics/ray-tracing.md): the helpers the passes that trace rays share. Include it from a compute or fragment shader.
//
// The structure is reached by its device address, which is a 64-bit number in the push constants or a frame record (SceneRenderer builds it every frame): `RaytracingAccelerationStructure(address)` is
// OpConvertUToAccelerationStructureKHR in SPIR-V, so no descriptor, no change to the bindless layout. Rays are in the frame's camera-relative space, like everything the renderer draws.
//
// An instance of the structure is a mesh instance of the frame: its custom index is the index in the frame's `Instance` array (common.slang), so a hit gives the vertices, the indices (firstIndex, indexCount),
// the materials and the flags of what was hit. Its mask says what class of draw it is (RT_MASK_*), which a trace can select.
#pragma once

// Include this before common.slang (the Metal build gives the shaders that trace rays one more member of the bindless block, see there).
#define WEFT_RAY_TRACING 1
#include "common.slang"

// The attribute an entry point that traces rays carries: it names the SPIR-V capability the ray query needs, which the compiler would otherwise add to the profile with a warning. Metal needs nothing.
#ifdef WEFT_METAL
#define RT_ENTRY_POINT
#else
#define RT_ENTRY_POINT [require(spvRayQueryKHR)]
#endif

// The top-level structure of the frame. Vulkan builds it from its device address; Metal has no such conversion, so a shader that traces rays reads it from the bindless argument buffer (the member after the
// textures, samplers and storage images), where the Metal backend would put the acceleration structure's resource id (the Metal backend does not build acceleration structures yet).
#ifdef WEFT_METAL
RaytracingAccelerationStructure rtStructure(uint64_t address) { return gBindless.tlas; }
#else
RaytracingAccelerationStructure rtStructure(uint64_t address) { return RaytracingAccelerationStructure(address); }
#endif

// The mask bits of an instance, from its class (INSTANCE_* flags): `mask` of a trace is ANDed with them, so a trace for shadows can leave the blended surfaces out.
static const uint RT_MASK_OPAQUE = 1;
static const uint RT_MASK_MASKED = 2;
static const uint RT_MASK_BLEND = 4;
static const uint RT_MASK_SKINNED = 8;
static const uint RT_MASK_ALL = 0xFF;

// What a trace found.
struct RtHit
{
    bool hit;
    uint instance;          // the index of the mesh instance in the frame's instances
    uint primitive;         // the triangle, counted from the first index of the instance's draw (its indices start at instance.firstIndex)
    float2 barycentrics;    // of the hit: the weights of the triangle's second and third vertex (the first has 1 - x - y)
    float t;                // the distance along the ray, in units of its direction
    bool frontFace;         // the triangle is counter-clockwise seen from the ray's origin (the engine's front face)
};

// The extension point for alpha testing: a candidate hit on a surface that is not opaque (an instance of the masked or blended class) is offered here, and the trace commits it only when this returns true. It
// accepts everything for now; a pass that needs masked surfaces cut out reads the material of `instance` at the candidate's barycentrics and compares the alpha with the cutoff.
bool rtAcceptCandidate(uint instance, uint primitive, float2 barycentrics)
{
    return true;
}

RtHit rtNoHit()
{
    RtHit none;
    none.hit = false;
    none.instance = 0;
    none.primitive = 0;
    none.barycentrics = float2(0, 0);
    none.t = 0;
    none.frontFace = true;
    return none;
}

// What the query committed. The committed hit's properties may only be asked for when there is one (the result of asking otherwise is undefined, and a software implementation crashes).
RtHit rtCommitted(RayQuery<RAY_FLAG_NONE> query)
{
    RtHit result = rtNoHit();
    if (query.CommittedStatus() == COMMITTED_TRIANGLE_HIT)
    {
        result.hit = true;
        result.instance = query.CommittedInstanceID();
        result.primitive = query.CommittedPrimitiveIndex();
        result.barycentrics = query.CommittedTriangleBarycentrics();
        result.t = query.CommittedRayT();
        result.frontFace = query.CommittedTriangleFrontFace();
    }

    return result;
}

// The nearest surface along the ray between tMin and tMax (in units of `direction`), or no hit. `tlas` is the structure's device address.
RtHit traceClosest(uint64_t tlas, float3 origin, float3 direction, float tMin, float tMax, uint mask = RT_MASK_ALL)
{
    RayDesc ray;
    ray.Origin = origin;
    ray.Direction = direction;
    ray.TMin = tMin;
    ray.TMax = tMax;
    RayQuery<RAY_FLAG_NONE> query;
    query.TraceRayInline(rtStructure(tlas), RAY_FLAG_NONE, mask, ray);
    while (query.Proceed())
    {
        if (query.CandidateType() == CANDIDATE_NON_OPAQUE_TRIANGLE)
        {
            if (rtAcceptCandidate(query.CandidateInstanceID(), query.CandidatePrimitiveIndex(), query.CandidateTriangleBarycentrics()))
            {
                query.CommitNonOpaqueTriangleHit();
            }
        }
    }

    return rtCommitted(query);
}

// Whether anything is between tMin and tMax along the ray: the first surface found ends the query, so it is cheaper than traceClosest (shadows, ambient occlusion).
bool traceAnyHit(uint64_t tlas, float3 origin, float3 direction, float tMin, float tMax, uint mask = RT_MASK_ALL)
{
    RayDesc ray;
    ray.Origin = origin;
    ray.Direction = direction;
    ray.TMin = tMin;
    ray.TMax = tMax;
    RayQuery<RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH> query;
    query.TraceRayInline(rtStructure(tlas), RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH, mask, ray);
    while (query.Proceed())
    {
        if (query.CandidateType() == CANDIDATE_NON_OPAQUE_TRIANGLE)
        {
            if (rtAcceptCandidate(query.CandidateInstanceID(), query.CandidatePrimitiveIndex(), query.CandidateTriangleBarycentrics()))
            {
                query.CommitNonOpaqueTriangleHit();
            }
        }
    }

    return query.CommittedStatus() == COMMITTED_TRIANGLE_HIT;
}
