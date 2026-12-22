// Ray-traced ambient occlusion (Docs/engine/graphics/ray-tracing.md): the AO image the forward pass reads, made by tracing rays instead of marching the depth buffer (gtao.slang), when the frame can trace rays. A thread
// per pixel finds the pixel's position and surface normal from the depth buffer exactly as GTAO does (gtao_depth.slang), traces `rays` cosine-weighted directions about the normal, as far as the occlusion radius, with
// a ray query against the frame's acceleration structure, and writes the share of them that nothing blocks, raised to the strength. GTAO's spatial denoise runs on the result as it does on GTAO's own.
//
// The rays see the whole scene, not only what the depth buffer holds: what is behind a surface, off screen or thinner than a pixel occludes as well. The noise is the interleaved gradient noise of the pixel, moved along
// the R2 sequence by the frame's index (rt_shadows.slang's rtNoise2), so a still camera with temporal anti-aliasing averages the frames' rays.
#include "rt.slang"
#include "rt_shadows.slang"

// Matches GpuRtAoPush in GpuStructs.cs (48 bytes). The fields the shared depth functions read are named as GTAO's push constants have them.
struct RtAoPush
{
    FrameData* frame;
    uint64_t tlas;
    uint depth;
    uint output;
    uint width;
    uint height;
    uint frameIndex;
    uint rays;
    float radius;
    float strength;
};
[[vk::push_constant]] ConstantBuffer<RtAoPush> push PUSH_SLOT;
#include "gtao_depth.slang"

// The salt that makes the numbers of the occlusion rays differ from the shadows' and the reflections'.
static const uint RT_AO_SALT = 13;

[shader("compute")]
RT_ENTRY_POINT
[numthreads(8, 8, 1)]
void computeRtAo(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= push.width || id.y >= push.height)
        return;

    int2 pixel = int2(id.xy);
    float depth = loadDepth(pixel);
    if (depth <= 0.0)
    {
        gGtaoOutput[push.output][id.xy] = float4(1.0, 1.0, 1.0, 1.0);
        return;
    }

    // The point and the normal of the surface in view space (as GTAO has them), taken to the camera-relative world the structure is in: the view matrix is a rotation, and a rotation's transpose is its inverse.
    float3 viewPosition = reconstructViewPosition(pixel, depth);
    float3 viewNormal = reconstructViewNormal(pixel, depth, viewPosition);
    float3 position = mul(push.frame->view, float4(viewPosition, 0.0)).xyz;
    float3 normal = normalize(mul(push.frame->view, float4(viewNormal, 0.0)).xyz);
    float3 origin = rtShadowOrigin(position, normal, -viewPosition.z);
    float radius = max(push.radius, 0.05);

    float3 t;
    float3 b;
    rtBasis(normal, t, b);
    uint rays = clamp(push.rays, 1u, 8u);
    float blocked = 0.0;
    for (uint i = 0; i < rays; i++)
    {
        // A direction with a density proportional to the cosine of its angle to the normal, so that each ray counts the same.
        float2 u = rtNoise2(uint2(id.xy), push.frameIndex * rays + i, RT_AO_SALT);
        float r = sqrt(u.x);
        float phi = 2.0 * PI * u.y;
        float3 direction = t * (r * cos(phi)) + b * (r * sin(phi)) + normal * sqrt(saturate(1.0 - u.x));
        if (traceAnyHit(push.tlas, origin, direction, 0.0, radius, RT_SHADOW_MASK, (uint64_t)push.frame->instances))
            blocked += 1.0;
    }

    float raw = 1.0 - blocked / float(rays);
    float ao = pow(max(raw, 1e-4), max(push.strength, 0.0));
    gGtaoOutput[push.output][id.xy] = float4(ao, ao, ao, 1.0);
}
