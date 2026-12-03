// The DFG table: bsdfIntegrateDfg's two integrals (A and B of the split-sum approximation) for every NoV and roughness, and in its third channel the albedo of the sheen lobe (bsdfIntegrateSheen,
// at the same NoV and the roughness read as the sheen's), in a 2D texture. The renderer makes it once per device at start-up
// (Weft.Rendering/DfgLut.cs, which also has the CPU twin of the integration) and the forward pass reads it through the bindless heap.
//
// Texel (x, y) holds the integrals at NoV = x / (size - 1) (kept off 0, at 0.001, so that the view vector of the integration is not degenerate) and roughness = y / (size - 1), so the first and
// last texels are exact and a lookup at (NoV, roughness) reads the texture at ((NoV, roughness) * (size - 1) + 0.5) / size. The table is an RGBA16F image (A in red, B in green): the format
// is declared to the compiler, so that no optional device feature (storage images written without a format) is needed. The sheen's albedo is in blue.
#include "common.slang"
#include "bsdf.slang"

// The storage images with the table's format declared (Vulkan: the SPIR-V says Rgba16f, and a device has to support that format as a storage image, which every one does). It is the same binding as
// gStorage (see common.slang), and the table is the only image written through it. Metal has no formats in the shader: its gStorage is read through the texture's own.
#ifdef WEFT_METAL
#define gDfgOutput gStorage
#else
#pragma warning(push)
#pragma warning(disable: 39001)
[[vk::binding(2, 0)]] [format("rgba16f")] RWTexture2D<float4> gDfgOutput[256];
#pragma warning(pop)
#endif

struct DfgPush
{
    uint output;              // the storage image, in gDfgOutput
    uint size;                // the table's width and height
    uint sampleCount;
    uint unused;
};
[[vk::push_constant]] ConstantBuffer<DfgPush> push PUSH_SLOT;

[shader("compute")] [numthreads(8, 8, 1)]
void generateDfg(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= push.size || id.y >= push.size)
        return;

    float scale = 1.0 / float(push.size - 1);
    float2 dfg = bsdfIntegrateDfg(max(float(id.x) * scale, 0.001), float(id.y) * scale, push.sampleCount);
    float sheen = bsdfIntegrateSheen(max(float(id.x) * scale, 0.001), float(id.y) * scale, push.sampleCount);
    gDfgOutput[push.output][id.xy] = float4(dfg, sheen, 0.0);
}
