// The depth pyramid (Docs/engine/graphics/rendering.md, "Occlusion culling"): a chain of images, each texel of which holds the farthest depth of the pixels it covers; reverse-Z makes that the smallest value. cull.slang
// reads it to tell what a frame's depth already hides. The first level's sides are the largest powers of two not more than the depth image's (so that every level is exactly half the one before: a texel's footprint is
// then known exactly at every level), and it reads every depth pixel that intersects a texel, so a texel never misses a pixel it covers. OcclusionMath is the CPU twin.
#include "common.slang"

#ifdef WEFT_METAL
#define gHizOutput gStorage
#else
[[vk::binding(2, 0)]] [format("r32f")] RWTexture2D<float4> gHizOutput[256];
#endif

struct HizPush
{
    uint source;           // the depth image (level 0) or the level above (bindless sampled index)
    uint output;           // the level written (bindless storage index)
    uint sourceWidth;
    uint sourceHeight;
    uint width;            // the level written
    uint height;
    uint pad0;
    uint pad1;
};
[[vk::push_constant]] ConstantBuffer<HizPush> push PUSH_SLOT;

// The first level, from the depth image.
[shader("compute")] [numthreads(8, 8, 1)]
void hizFromDepth(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= push.width || id.y >= push.height)
        return;

    uint2 source = uint2(push.sourceWidth, push.sourceHeight);
    uint2 size = uint2(push.width, push.height);
    uint2 first = (id.xy * source) / size;
    uint2 end = min((((id.xy + 1) * source) + size - 1) / size, source);
    float farthest = 3.0e38;
    for (uint y = first.y; y < end.y; y++)
    {
        for (uint x = first.x; x < end.x; x++)
            farthest = min(farthest, gTextures[push.source].Load(int3(x, y, 0)).x);
    }

    gHizOutput[push.output][id.xy] = float4(farthest, 0.0, 0.0, 0.0);
}

// Each next level: the farthest of 2 x 2 of the one above.
[shader("compute")] [numthreads(8, 8, 1)]
void hizDownsample(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= push.width || id.y >= push.height)
        return;

    uint2 last = uint2(push.sourceWidth - 1, push.sourceHeight - 1);
    uint2 base = id.xy * 2;
    float farthest = gTextures[push.source].Load(int3(min(base, last), 0)).x;
    farthest = min(farthest, gTextures[push.source].Load(int3(min(base + uint2(1, 0), last), 0)).x);
    farthest = min(farthest, gTextures[push.source].Load(int3(min(base + uint2(0, 1), last), 0)).x);
    farthest = min(farthest, gTextures[push.source].Load(int3(min(base + uint2(1, 1), last), 0)).x);
    gHizOutput[push.output][id.xy] = float4(farthest, 0.0, 0.0, 0.0);
}
