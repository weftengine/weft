// The borders of the probes' tiles (Docs/engine/graphics/gi.md). A tile of an atlas is the octahedral map of a probe with a border of one texel all around, so that the bilinear filter of the sampler, at the edge of the
// map, finds what is on the other side of the octahedron. A border texel is a copy of an interior one: across an edge of the square the map wraps with the other axis mirrored, and a corner is the opposite corner of the
// interior. One workgroup for each probe a volume updates this frame (the tile's texels, the interior ones doing nothing); it runs after the blends have written the interiors.
#include "common.slang"
#include "gi.slang"

#ifdef WEFT_METAL
#define gGiIrradiance gStorage
#define gGiDistance gStorage
#else
[[vk::binding(2, 0)]] [format("rgba16f")] RWTexture2D<float4> gGiIrradiance[256];
[[vk::binding(2, 0)]] [format("rg16f")] RWTexture2D<float4> gGiDistance[256];
#endif

// Matches GpuGiBlendPush in GpuStructs.cs: the frame and the volume are what this pass reads.
struct GiBorderPush
{
    FrameData* frame;
    uint64_t unused;
    uint volume;
    uint frameIndex;
    uint unused0;
    uint unused1;
};
[[vk::push_constant]] ConstantBuffer<GiBorderPush> push PUSH_SLOT;

// Which interior texel (in the tile, border included: the interior is 1 to `interior`) a border texel copies.
uint2 giBorderSource(uint2 p, uint interior)
{
    uint last = interior + 1u;
    bool left = p.x == 0u;
    bool right = p.x == last;
    bool top = p.y == 0u;
    bool bottom = p.y == last;
    if ((left || right) && (top || bottom))
        return uint2(left ? interior : 1u, top ? interior : 1u);

    if (left || right)
        return uint2(left ? 1u : interior, last - p.y);

    return uint2(last - p.x, top ? 1u : interior);
}

bool giIsBorder(uint2 p, uint interior)
{
    return p.x == 0u || p.y == 0u || p.x == interior + 1u || p.y == interior + 1u;
}

[shader("compute")]
[numthreads(10, 10, 1)]
void giBordersIrradiance(uint3 group : SV_GroupID, uint3 local : SV_GroupThreadID)
{
    GiVolumeRecord volume = push.frame->giVolumes[push.volume];
    uint2 p = local.xy;
    if (!giIsBorder(p, GI_IRRADIANCE_TEXELS))
        return;

    uint2 tile = giTileOrigin(volume.update.x + group.x, volume.counts.w, GI_IRRADIANCE_TEXELS + 2u);
    gGiIrradiance[volume.irradiance.y][tile + p] = gGiIrradiance[volume.irradiance.y][tile + giBorderSource(p, GI_IRRADIANCE_TEXELS)];
}

[shader("compute")]
[numthreads(18, 18, 1)]
void giBordersDistance(uint3 group : SV_GroupID, uint3 local : SV_GroupThreadID)
{
    GiVolumeRecord volume = push.frame->giVolumes[push.volume];
    uint2 p = local.xy;
    if (!giIsBorder(p, GI_DISTANCE_TEXELS))
        return;

    uint2 tile = giTileOrigin(volume.update.x + group.x, volume.counts.w, GI_DISTANCE_TEXELS + 2u);
    gGiDistance[volume.distance.y][tile + p] = gGiDistance[volume.distance.y][tile + giBorderSource(p, GI_DISTANCE_TEXELS)];
}
