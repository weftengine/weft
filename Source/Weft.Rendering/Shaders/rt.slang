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
static const uint RT_MASK_NO_SHADOW = 16;    // an opaque instance that casts no shadows, in place of RT_MASK_OPAQUE
static const uint RT_MASK_ALL = 0xFF;

// The rays of the shadows: what blocks light. Blended surfaces do not cast a shadow, as they do not in the shadow maps.
static const uint RT_SHADOW_MASK = RT_MASK_OPAQUE | RT_MASK_MASKED;

// The rays that look for a surface (reflections, light probes, ambient occlusion): what blocks light, and what is there although it casts no shadow.
static const uint RT_VISIBLE_MASK = RT_SHADOW_MASK | RT_MASK_NO_SHADOW;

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

// A number in [0, 1) from three integers (PCG hashes of them): the random choice a stochastically transparent surface makes for one candidate of one trace.
float rtHashToUnit(uint a, uint b, uint c)
{
    uint state = (a ^ (b * 0x9E3779B1u) ^ (c * 0x85EBCA77u)) * 747796405u + 2891336453u;
    uint word = ((state >> ((state >> 28u) + 4u)) ^ state) * 277803737u;
    state = (word >> 22u) ^ word;
    state = state * 747796405u + 2891336453u + c;
    word = ((state >> ((state >> 28u) + 4u)) ^ state) * 277803737u;
    return float(((word >> 22u) ^ word) >> 8) * (1.0 / 16777216.0);
}

// Whether a candidate hit on a surface that is not opaque (an instance of the masked or blended class) is solid: it is offered here, and the trace commits it only when this returns true. `instances` is the address
// of the frame's `Instance` array (FrameData::instances); 0 accepts every candidate, which is what a trace that has no instances to read does (rt_trace.slang).
//
// A masked instance is cut out as its raster shadow pass cuts it (shadow.slang): the alpha is the material's base color factor times the alpha of its base color texture at the hit's texture coordinates
// (the set, and the KHR_texture_transform, the material names), read at the finest level (mip 0: a ray has no footprint, and the coarser levels, whose alpha was averaged, would make a thin cutout fade), and
// the candidate is solid when it is not below the material's cutoff. The coordinates are interpolated from the candidate's three vertices (the indices of the instance's draw start at its firstIndex, and count
// from its vertexOffset). The material's own shader (a graph) is not run: it belongs to the pixel's material, not to the surface that was hit, so the base color is what every caster is cut out by.
//
// A blended instance is solid for every trace that gives a `seed` (not 0), with the probability of its alpha, drawn from the seed, the instance and the triangle (stochastic transparency: the path tracer's
// way to see through a blended surface, which averages to the blend); a trace without a seed accepts it whole, as the shadows do.
bool rtAcceptCandidate(uint64_t instances, uint instance, uint primitive, float2 barycentrics, uint seed = 0)
{
    if (instances == 0)
        return true;

    // The instance record holds pointers: it is read field by field where it is used, never copied into a variable.
    uint flags = ((Instance*)instances)[instance].flags;
    bool masked = (flags & INSTANCE_MASK) != 0;
    bool blended = seed != 0 && (flags & INSTANCE_BLEND) != 0;
    if ((!masked && !blended) || (uint64_t)((Instance*)instances)[instance].indices == 0)
        return true;

    uint corner = ((Instance*)instances)[instance].firstIndex + primitive * 3;
    uint i0 = ((Instance*)instances)[instance].vertexOffset + ((Instance*)instances)[instance].indices[corner];
    uint i1 = ((Instance*)instances)[instance].vertexOffset + ((Instance*)instances)[instance].indices[corner + 1];
    uint i2 = ((Instance*)instances)[instance].vertexOffset + ((Instance*)instances)[instance].indices[corner + 2];
    float w1 = barycentrics.x;
    float w2 = barycentrics.y;
    float w0 = 1.0 - w1 - w2;
    float2 uv0 = float2(((Instance*)instances)[instance].vertices[i0].u, ((Instance*)instances)[instance].vertices[i0].v) * w0
        + float2(((Instance*)instances)[instance].vertices[i1].u, ((Instance*)instances)[instance].vertices[i1].v) * w1
        + float2(((Instance*)instances)[instance].vertices[i2].u, ((Instance*)instances)[instance].vertices[i2].v) * w2;
    float2 uv1 = float2(((Instance*)instances)[instance].vertices[i0].u1, ((Instance*)instances)[instance].vertices[i0].v1) * w0
        + float2(((Instance*)instances)[instance].vertices[i1].u1, ((Instance*)instances)[instance].vertices[i1].v1) * w1
        + float2(((Instance*)instances)[instance].vertices[i2].u1, ((Instance*)instances)[instance].vertices[i2].v1) * w2;

    // The material's fields are read through its address, one by one: its whole record is large, and only these are needed.
    uint material = ((Instance*)instances)[instance].material;
    float2 uv = ((((Instance*)instances)[instance].materials[material].textures1.z >> SLOT_BASE_COLOR) & 1u) != 0 ? uv1 : uv0;
    float2 transformed = transformUv(((Instance*)instances)[instance].materials[material].transforms[0], ((Instance*)instances)[instance].materials[material].transforms[1], uv);
    float alpha = ((Instance*)instances)[instance].materials[material].baseColor.a
        * gTextures[NonUniformResourceIndex(((Instance*)instances)[instance].materials[material].textures0.x)].SampleLevel(gSamplers[NonUniformResourceIndex(((Instance*)instances)[instance].materials[material].samplers0.x)], transformed, 0.0).a;
    if (masked)
        return alpha >= ((Instance*)instances)[instance].materials[material].shading.w;

    return rtHashToUnit(seed, instance, primitive) < alpha;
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

// The nearest surface along the ray between tMin and tMax (in units of `direction`), or no hit. `tlas` is the structure's device address; `instances` is that of the frame's instances, which the alpha test of masked
// surfaces reads (rtAcceptCandidate), 0 to accept every candidate. `seed` (not 0) makes blended surfaces stochastically solid (rtAcceptCandidate).
RtHit traceClosest(uint64_t tlas, float3 origin, float3 direction, float tMin, float tMax, uint mask = RT_MASK_ALL, uint64_t instances = 0, uint seed = 0)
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
            if (rtAcceptCandidate(instances, query.CandidateInstanceID(), query.CandidatePrimitiveIndex(), query.CandidateTriangleBarycentrics(), seed))
            {
                query.CommitNonOpaqueTriangleHit();
            }
        }
    }

    return rtCommitted(query);
}

// Whether anything is between tMin and tMax along the ray: the first surface found ends the query, so it is cheaper than traceClosest (shadows, ambient occlusion).
bool traceAnyHit(uint64_t tlas, float3 origin, float3 direction, float tMin, float tMax, uint mask = RT_MASK_ALL, uint64_t instances = 0, uint seed = 0)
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
            if (rtAcceptCandidate(instances, query.CandidateInstanceID(), query.CandidatePrimitiveIndex(), query.CandidateTriangleBarycentrics(), seed))
            {
                query.CommitNonOpaqueTriangleHit();
            }
        }
    }

    return query.CommittedStatus() == COMMITTED_TRIANGLE_HIT;
}
