// The colour map of a terrain for ray tracing (Docs/engine/terrain.md): a ray that hits the ground does not blend the layers' textures as the forward pass does, it reads two small images that cover the whole
// terrain. One thread per texel takes the layers' weights from the splat maps (as terrain.slang does) and mixes, for each layer, the average of its textures (their coarsest level, which is the mean of the whole
// texture) times its factors: the base colour into one image, the roughness (green) and metalness (blue) into the other. Every layer is sampled by every thread, so that the textures' indices are the same
// across a wave.
#include "common.slang"
#include "terrain_common.slang"

#ifdef WEFT_METAL
#define gColorMapOutput gStorage
#define gSurfaceMapOutput gStorage
#else
[[vk::binding(2, 0)]] [format("rgba16f")] RWTexture2D<float4> gColorMapOutput[256];
[[vk::binding(2, 0)]] [format("rgba8")] RWTexture2D<float4> gSurfaceMapOutput[256];
#endif

// GpuTerrainColorPush mirrors it (24 bytes).
struct ColorMapPush
{
    TerrainDraw* draw;
    uint color;               // the storage image of the base colour
    uint surface;             // the storage image of the roughness and metalness
    uint size;                // the images' width and height
    uint unused;
};
[[vk::push_constant]] ConstantBuffer<ColorMapPush> push PUSH_SLOT;

// The mean of a texture: its coarsest level (the sampler clamps the level to the last there is).
float4 mean(uint texture, uint samplerIndex)
{
    return gTextures[texture].SampleLevel(gSamplers[samplerIndex], float2(0.5, 0.5), 32.0);
}

[shader("compute")]
[numthreads(8, 8, 1)]
void bakeTerrainColor(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= push.size || id.y >= push.size)
        return;

    float2 uv = (float2(id.xy) + 0.5) / float(push.size);
    float4 first = float4(0.0);
    float4 second = float4(0.0);
    if (push.draw->splats.x != 0u)
        first = gTextures[push.draw->splats.x].SampleLevel(gSamplers[push.draw->maps.y], uv, 0);

    if (push.draw->splats.y != 0u)
        second = gTextures[push.draw->splats.y].SampleLevel(gSamplers[push.draw->maps.y], uv, 0);

    float3 baseColor = float3(0.0);
    float2 surface = float2(0.0);
    float sum = 0.0;
    uint layers = min(push.draw->splats.z, TERRAIN_MAX_LAYERS);
    for (uint i = 0; i < layers; i++)
    {
        float weight = i < 4 ? first[i] : second[i - 4];
        Material material = push.draw->layers[i].material[0];
        float4 metallicRoughness = mean(material.textures0.y, material.samplers0.y);
        baseColor += weight * (material.baseColor * mean(material.textures0.x, material.samplers0.x)).rgb;
        surface += weight * float2(clamp(material.shading.x * metallicRoughness.g, 0.045, 1.0), saturate(material.emissiveMetallic.a * metallicRoughness.b));
        sum += weight;
    }

    if (sum <= 1e-5)
    {
        // No weight anywhere: the first layer, as the forward pass has it.
        Material material = push.draw->layers[0].material[0];
        float4 metallicRoughness = mean(material.textures0.y, material.samplers0.y);
        baseColor = (material.baseColor * mean(material.textures0.x, material.samplers0.x)).rgb;
        surface = float2(clamp(material.shading.x * metallicRoughness.g, 0.045, 1.0), saturate(material.emissiveMetallic.a * metallicRoughness.b));
        sum = 1.0;
    }

    gColorMapOutput[push.color][id.xy] = float4(baseColor / sum, 1.0);
    gSurfaceMapOutput[push.surface][id.xy] = float4(0.0, surface.x / sum, surface.y / sum, 1.0);
}
