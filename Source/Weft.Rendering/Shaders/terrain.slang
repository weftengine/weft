// The terrain's passes (Docs/engine/terrain.md): the depth prepass, the sun's cascades and the forward pass of a terrain drawn as patches (CDLOD: continuous distance-dependent levels of detail).
// A draw is one patch grid of 32 x 32 quads (33 x 33 vertices, numbered row by row, each quad split along the diagonal from (x, z) to (x + 1, z + 1): the way the height field of the physics is) drawn once for each
// node the CPU chose (TerrainSelector): the instance is the node. A vertex is a sample of the heightmap at the node's level (every 2^level-th sample), seen from the camera: the nodes' corners are relative to the camera,
// worked out in double on the CPU, so that the picture does not shake far from the origin. A vertex that the next coarser grid does not have (odd in x or z) moves toward the height that grid's triangles have there by a
// factor of its distance from the camera over the level's morph range, so that a level is replaced by the next without a pop; along a side whose neighbour is a level coarser it has moved all the way, along a side whose
// neighbour is a level finer it has not moved at all (the node's edge flags), so that neighbouring nodes meet without a crack. The depth prepass, the cascades and the forward pass compute the position by the same
// function, which the depth test needs to be the same to the bit.
//
// The forward pass lights the pixel with the forward pass's own function (shadeForward, forward_common.slang): the normal comes from the heightmap, the material from up to 8 layers (each a .wmat's textures and
// factors, tiled every `tiling` metres), of which a pixel takes the 4 with the greatest weights from the splat maps and blends them. Holes (the map of holes is 0) are discarded in every pass.
#ifdef WEFT_RT
#include "rt.slang"
#endif
#include "common.slang"
#include "terrain_common.slang"
#include "bsdf.slang"
#include "environment.slang"
#include "fog.slang"
#include "gi.slang"
#include "shadows.slang"
#ifdef WEFT_RT
#include "rt_shadows.slang"
#include "rt_reflections.slang"
#endif

static const uint PATCH_QUADS = 32;
static const uint PATCH_VERTICES = 33;

// One patch (GpuTerrainNode mirrors it, 16 bytes).
struct TerrainNode
{
    float x;                  // the node's -x/-z corner relative to the camera
    float z;
    uint info;                // level in bits 0..3, the edge flags in bits 8..15 (TerrainEdges)
    uint grid;                // column in bits 0..15, row in bits 16..31
};

// The first two members are what forward_common.slang reads of every pass's push constants.
struct TerrainPush
{
    FrameData* frame;
    uint* commands;
    TerrainDraw* draw;
    TerrainNode* nodes;
    float4x4* viewProj;       // a cascade's, 0 for the camera's (the frame's)
};

[[vk::push_constant]] ConstantBuffer<TerrainPush> push PUSH_SLOT;

#include "forward_common.slang"

// The height of the heightmap at a place measured in samples (a whole number is a sample), in 0..1: the sampler blends the four around it.
float terrainRaw(float2 samplePosition)
{
    float2 uv = (samplePosition + 0.5) / push.draw->heights.w;
    return gTextures[push.draw->maps.x].SampleLevel(gSamplers[push.draw->maps.y], uv, 0).r;
}

float terrainHeightMetres(float raw)
{
    return push.draw->heights.x + raw * push.draw->heights.y;
}

float morphStart(uint level)
{
    return push.draw->morph[level >> 1][(level & 1) * 2];
}

float morphEnd(uint level)
{
    return push.draw->morph[level >> 1][(level & 1) * 2 + 1];
}

// A vertex of a patch: where it is relative to the camera and in the terrain (metres from its corner).
struct TerrainVertex
{
    float3 world;
    float2 terrainXZ;
    uint info;
    uint grid;
};

// TerrainMath.Vertex: the vertex `vertexId` of the node `nodeIndex`, morphed by its distance from the camera and its node's edges.
TerrainVertex terrainVertex(uint vertexId, uint nodeIndex)
{
    TerrainNode node = push.nodes[nodeIndex];
    uint level = node.info & 15u;
    uint edges = (node.info >> 8) & 255u;
    uint vx = vertexId % PATCH_VERTICES;
    uint vz = vertexId / PATCH_VERTICES;
    float step = float(1u << level);
    float cell = push.draw->heights.z;
    float2 samplePosition = float2(float(node.grid & 0xFFFFu), float(node.grid >> 16)) * (float(PATCH_QUADS) * step) + float2(float(vx), float(vz)) * step;
    float raw = terrainRaw(samplePosition);
    float3 rel = float3(node.x + float(vx) * step * cell, push.draw->origin.y + terrainHeightMetres(raw), node.z + float(vz) * step * cell);

    // The morph: how far the vertex is from the camera against its level's range, then the node's edges.
    float start = morphStart(level);
    float end = morphEnd(level);
    float morph = saturate((length(rel) - start) / max(end - start, 1e-6));
    bool coarser = (vx == 0u && (edges & 1u) != 0u) || (vx == PATCH_QUADS && (edges & 2u) != 0u) || (vz == 0u && (edges & 4u) != 0u) || (vz == PATCH_QUADS && (edges & 8u) != 0u);
    bool finer = (vx == 0u && (edges & 16u) != 0u) || (vx == PATCH_QUADS && (edges & 32u) != 0u) || (vz == 0u && (edges & 64u) != 0u) || (vz == PATCH_QUADS && (edges & 128u) != 0u);
    morph = coarser ? 1.0 : (finer ? 0.0 : morph);

    bool oddX = (vx & 1u) != 0u;
    bool oddZ = (vz & 1u) != 0u;
    if ((oddX || oddZ) && morph > 0.0)
    {
        float coarse;
        if (oddX && oddZ)
            coarse = 0.5 * (terrainRaw(samplePosition - step) + terrainRaw(samplePosition + step));
        else if (oddX)
            coarse = 0.5 * (terrainRaw(samplePosition - float2(step, 0.0)) + terrainRaw(samplePosition + float2(step, 0.0)));
        else
            coarse = 0.5 * (terrainRaw(samplePosition - float2(0.0, step)) + terrainRaw(samplePosition + float2(0.0, step)));
        rel.y = push.draw->origin.y + terrainHeightMetres(lerp(raw, coarse, morph));
    }

    TerrainVertex result;
    result.world = rel;
    result.terrainXZ = samplePosition * cell;
    result.info = node.info;
    result.grid = node.grid;
    return result;
}

// Whether the ground at a place (metres from the corner) is a hole: the map of holes is 0 there. A terrain without the map has none.
bool terrainIsHole(float2 terrainXZ)
{
    if ((push.draw->splats.w & TERRAIN_HOLES) == 0u)
        return false;

    float2 uv = terrainXZ / push.draw->origin.w;
    return gTextures[push.draw->maps.z].SampleLevel(gSamplers[push.draw->maps.w], uv, 0).r < 0.002;
}

// ---- Depth prepass and shadow cascades ----------------------------------------------------------------------------------------------------------------------------------------------------------------

struct TerrainDepthOutput
{
    float4 position : SV_Position;
    float2 terrainXZ : TEXCOORD0;
};

[shader("vertex")]
TerrainDepthOutput terrainDepthVs(uint vertexId : SV_VertexID, uint nodeIndex : SV_VulkanInstanceID)
{
    TerrainVertex v = terrainVertex(vertexId, nodeIndex);
    TerrainDepthOutput output;
    output.position = clipPosition(mul(float4(v.world, 1.0), push.frame->viewProj));
    output.terrainXZ = v.terrainXZ;
    return output;
}

// The debug views that draw the geometry (view_modes.slang): the edges of the patches, a colour for each level of detail, and the count of surfaces.
struct TerrainViewOutput
{
    float4 position : SV_Position;
    nointerpolation float4 color : TEXCOORD0;
};

[shader("vertex")]
TerrainViewOutput terrainViewVs(uint vertexId : SV_VertexID, uint nodeIndex : SV_VulkanInstanceID)
{
    TerrainVertex v = terrainVertex(vertexId, nodeIndex);
    uint view = push.frame->counts.y;
    float4 clip = mul(float4(v.world, 1.0), push.frame->viewProj);
    TerrainViewOutput output;
    output.position = clipPosition(view == DEBUG_OVERDRAW ? clip : wirePosition(clip));
    output.color = view == DEBUG_OVERDRAW ? float4(OVERDRAW_STEP, 0.0) : (view == DEBUG_WIREFRAME ? float4(levelColor(v.info & 15u), 1.0) : WIRE_OVER_SHADING);
    return output;
}

[shader("fragment")]
float4 terrainViewFs(TerrainViewOutput input) : SV_Target
{
    return input.color;
}

[shader("vertex")]
TerrainDepthOutput terrainShadowVs(uint vertexId : SV_VertexID, uint nodeIndex : SV_VulkanInstanceID)
{
    TerrainVertex v = terrainVertex(vertexId, nodeIndex);
    TerrainDepthOutput output;
    output.position = clipPosition(mul(float4(v.world, 1.0), *push.viewProj));
    output.terrainXZ = v.terrainXZ;
    return output;
}

// The passes of a terrain with holes: the same pixels are cut out as in the forward pass.
[shader("fragment")]
void terrainHolesFs(TerrainDepthOutput input)
{
    if (terrainIsHole(input.terrainXZ))
        discard;
}

// ---- Forward pass -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------

struct TerrainForwardOutput
{
    float4 position : SV_Position;
    float3 worldPosition : TEXCOORD0;
    float2 terrainXZ : TEXCOORD1;
    nointerpolation uint info : TEXCOORD2;
    nointerpolation uint grid : TEXCOORD3;
};

[shader("vertex")]
TerrainForwardOutput terrainForwardVs(uint vertexId : SV_VertexID, uint nodeIndex : SV_VulkanInstanceID)
{
    TerrainVertex v = terrainVertex(vertexId, nodeIndex);
    TerrainForwardOutput output;
    output.position = clipPosition(mul(float4(v.world, 1.0), push.frame->viewProj));
    output.worldPosition = v.world;
    output.terrainXZ = v.terrainXZ;
    output.info = v.info;
    output.grid = v.grid;
    return output;
}

// The ground's normal at a place from the heights around it: central differences a vertex spacing of the patch apart (`step` samples), which the sampler blends between the samples.
float3 terrainNormal(float2 terrainXZ, float step)
{
    float cell = push.draw->heights.z;
    float2 samplePosition = terrainXZ / cell;
    float left = terrainHeightMetres(terrainRaw(samplePosition - float2(step, 0.0)));
    float right = terrainHeightMetres(terrainRaw(samplePosition + float2(step, 0.0)));
    float down = terrainHeightMetres(terrainRaw(samplePosition - float2(0.0, step)));
    float up = terrainHeightMetres(terrainRaw(samplePosition + float2(0.0, step)));
    return normalize(float3(left - right, 2.0 * step * cell, down - up));
}

// A texture of a layer's material at the layer's texture coordinates, recording the level for the texture streaming as sampleTexture does. Every pixel of the quad calls it the same number of times in the same order,
// so the derivatives the sampler and the feedback take are well defined. The layer a call is for is the pixel's own k-th strongest, which differs between the pixels of a wave: the index of the texture is not uniform, and
// is marked so (NON_UNIFORM).
float4 sampleLayer(Material material, uint slot, uint texture, uint samplerIndex, float2 uv, Feedback feedback)
{
    float2 transformed = transformUv(material.transforms[slot * 2], material.transforms[slot * 2 + 1], uv);
    if (feedback.enabled)
    {
        float2 dx = ddx(transformed);
        float2 dy = ddy(transformed);
        uint id = material.streamIds[slot >> 2][slot & 3];
        if (feedback.sampled && id != 0)
            recordFeedback(feedback, id, material.streamSizes[slot >> 2][slot & 3], dx, dy);
    }

    return gTextures[NON_UNIFORM(texture)].Sample(gSamplers[NON_UNIFORM(samplerIndex)], transformed);
}

// The weights of the layers at a place: the splat maps' (bilinear, like TerrainData.Weights), the layers the terrain does not have taken away, and what is left divided by its sum; no weight left is layer 0's.
void terrainWeights(float2 terrainXZ, out float weights[TERRAIN_MAX_LAYERS])
{
    float2 uv = terrainXZ / push.draw->origin.w;
    float4 first = float4(0.0);
    float4 second = float4(0.0);
    if (push.draw->splats.x != 0u)
        first = gTextures[push.draw->splats.x].SampleLevel(gSamplers[push.draw->maps.y], uv, 0);

    if (push.draw->splats.y != 0u)
        second = gTextures[push.draw->splats.y].SampleLevel(gSamplers[push.draw->maps.y], uv, 0);

    uint layers = push.draw->splats.z;
    float sum = 0.0;
    [unroll]
    for (uint i = 0; i < TERRAIN_MAX_LAYERS; i++)
    {
        float w = i < 4 ? first[i] : second[i - 4];
        w = i < layers ? w : 0.0;
        weights[i] = w;
        sum += w;
    }

    if (sum <= 1e-5)
    {
        [unroll]
        for (uint i = 0; i < TERRAIN_MAX_LAYERS; i++)
            weights[i] = i == 0 ? 1.0 : 0.0;
    }
}

// The layer with the greatest weight among those not taken yet (its number, 0 when none has any) and its weight.
uint strongestLayer(float weights[TERRAIN_MAX_LAYERS], uint taken, out float weight)
{
    weight = 0.0;
    uint index = 0;
    [unroll]
    for (uint j = 0; j < TERRAIN_MAX_LAYERS; j++)
    {
        if (((taken >> j) & 1u) == 0u && weights[j] > weight)
        {
            weight = weights[j];
            index = j;
        }
    }

    return index;
}

[shader("fragment")]
float4 terrainForwardFs(TerrainForwardOutput input) : SV_Target
{
    FrameData* frame = push.frame;
    uint level = input.info & 15u;
    Feedback feedback = makeFeedback(frame, input.position.xy);
#ifdef WEFT_RT
    // The triangle's own normal (taken before anything is discarded: the neighbours of the quad are needed): where shadow rays start from.
    float3 faceNormal = cross(ddx(input.worldPosition), ddy(input.worldPosition));
    float faceNormalLength = length(faceNormal);
    faceNormal = faceNormalLength > 1e-20 ? faceNormal / faceNormalLength : float3(0.0, 1.0, 0.0);
#else
    float3 faceNormal = float3(0.0, 1.0, 0.0);
#endif
    if (terrainIsHole(input.terrainXZ))
        discard;

    float3 groundNormal = terrainNormal(input.terrainXZ, float(1u << level));
    if (frame->counts.y == DEBUG_CLUSTERS)
    {
        // The debug view of the patches: a colour for each level, shaded by the angle to the camera.
        float3 toEye = normalize(frame->cameraPosition.xyz - input.worldPosition);
        return float4(heatmap(level + 1u) * (0.35 + 0.65 * saturate(dot(groundNormal, toEye))), 0.0);
    }

    if (frame->counts.y == DEBUG_LOD_LEVELS)
    {
        float3 toEye = normalize(frame->cameraPosition.xyz - input.worldPosition);
        return float4(levelColor(level) * (0.35 + 0.65 * saturate(dot(groundNormal, toEye))), 0.0);
    }

    // The 4 layers with the greatest weights, and the weights made 1 again.
    float weights[TERRAIN_MAX_LAYERS];
    terrainWeights(input.terrainXZ, weights);
    uint active = min(push.draw->splats.z, 4u);   // the same for every pixel of the draw: a terrain of fewer layers samples fewer
    float total = 0.0;
    uint taken = 0;
    for (uint k = 0; k < active; k++)
    {
        float best;
        uint bestIndex = strongestLayer(weights, taken, best);
        taken |= 1u << bestIndex;
        total += best;
    }

    float3 baseColor = float3(0.0);
    float metallic = 0.0;
    float roughness = 0.0;
    float occlusion = 0.0;
    float2 detail = float2(0.0);
    float detailZ = 0.0;
    taken = 0;
    if (frame->counts.y == DEBUG_TEXTURE_DENSITY || frame->counts.y == DEBUG_MIP_LEVELS)
    {
        // The layer that shows the most speaks for the pixel.
        float most;
        uint top = strongestLayer(weights, 0u, most);
        Material material = push.draw->layers[top].material[0];
        float2 uv = transformUv(material.transforms[0], material.transforms[1], input.terrainXZ / max(push.draw->layers[top].tiling, 1e-3));
        float3 toEye = normalize(frame->cameraPosition.xyz - input.worldPosition);
        return float4(textureView(frame->counts.y, material.textures0.x, material.streamSizes[0][0], uv, input.worldPosition) * (0.35 + 0.65 * saturate(dot(groundNormal, toEye))), 0.0);
    }

    for (uint k = 0; k < active; k++)
    {
        float weight;
        uint layer = strongestLayer(weights, taken, weight);
        taken |= 1u << layer;
        weight /= total;   // 0 for a layer the pixel does not use: it is sampled all the same, as the pixels of the quad use different ones
        Material material = push.draw->layers[layer].material[0];
        float tiling = max(push.draw->layers[layer].tiling, 1e-3);
        float2 uv = input.terrainXZ / tiling;
        baseColor += weight * (material.baseColor * sampleLayer(material, SLOT_BASE_COLOR, material.textures0.x, material.samplers0.x, uv, feedback)).rgb;
        float4 metallicRoughness = sampleLayer(material, SLOT_METALLIC_ROUGHNESS, material.textures0.y, material.samplers0.y, uv, feedback);
        metallic += weight * saturate(material.emissiveMetallic.a * metallicRoughness.b);
        roughness += weight * clamp(material.shading.x * metallicRoughness.g, 0.045, 1.0);
        occlusion += weight * saturate(1.0 + material.shading.z * (sampleLayer(material, SLOT_OCCLUSION, material.textures0.w, material.samplers0.w, uv, feedback).r - 1.0));
        float4 normalSample = sampleLayer(material, SLOT_NORMAL, material.textures0.z, material.samplers0.z, uv, feedback);
        float3 tangentNormal = (material.textures1.y & FLAG_NORMAL_MAP) != 0 ? decodeTangentNormal(normalSample.xy, material.shading.y) : float3(0.0, 0.0, 1.0);
        detail += weight * tangentNormal.xy;
        detailZ += weight * tangentNormal.z;
    }

    // The layers' normals, blended by their weights, are laid over the ground's by whiteout blending: the ground's tangent space is the world's (x to the right, the maps' up is toward -z, the surface's up is y).
    float3 blended = normalize(float3(detail, max(detailZ, 1e-4)));
    float3 N = normalize(float3(groundNormal.x + blended.x, groundNormal.y * blended.z, groundNormal.z - blended.y));
    float3 V = normalize(frame->cameraPosition.xyz - input.worldPosition);
    float gtao = frame->postMaps.x != 0 ? gTextures[frame->postMaps.x].Load(int3(int2(input.position.xy), 0)).r : 1.0;
    Material firstMaterial = push.draw->layers[0].material[0];
    return shadeForward(
        input.position, input.worldPosition, 0u, 0u, firstMaterial, 0u, feedback, input.terrainXZ, input.terrainXZ,
        float4(baseColor, 1.0), 1.0, saturate(metallic), clamp(roughness, 0.045, 1.0), occlusion * gtao, gtao, float3(0.0),
        N, float3(0.0), float3(0.0), groundNormal, V, faceNormal);
}
