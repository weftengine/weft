// Shared by every renderer shader: the bindless arrays, and the structs the CPU writes (Weft.Rendering/GpuStructs.cs mirrors them).
// Matrices are row-major and used with row vectors, mul(v, M), exactly like System.Numerics. Structs reached through pointers contain only
// 16-byte aligned members (float4, uint4, matrices, pointers in pairs) so that every layout rule agrees on their size.
#pragma once

// The BSDF reads no resources; common.slang reads its tables (sampleBsdfLookups below) so that whatever shades a surface fills its lookups the same way.
#include "bsdf.slang"

// Metal has no descriptor sets or push constants: the push constants are a buffer at index 0 and the bindless block an argument buffer at index 1, in every entry point (the
// Metal backend relies on it). WEFT_METAL is defined by the compiler for the Metal build only; the SPIR-V build does not see these annotations.
#ifdef WEFT_METAL
#define PUSH_SLOT : register(b0)
#define BINDLESS_SLOT : register(b1)
#else
#define PUSH_SLOT
#define BINDLESS_SLOT
#endif

// Vulkan's clip space has +y pointing down (the engine's projection is built for it) and Metal's has +y up, so the Metal build flips y in the vertex shaders to draw the same picture.
// Front faces are counter-clockwise on screen in both, so the winding needs no change.
#ifdef WEFT_METAL
float4 clipPosition(float4 p) { return float4(p.x, -p.y, p.z, p.w); }
#else
float4 clipPosition(float4 p) { return p; }
#endif

// An index into the bindless arrays that is not the same for the whole wave (neighbouring rays, the layers of a terrain): SPIR-V has to be told, or a GPU that reads a descriptor once for a wave reads one
// thread's texture for the others. Metal has nothing to be told, and the compiler refuses the mark in its fragment shaders.
#ifdef WEFT_METAL
#define NON_UNIFORM(index) (index)
#else
#define NON_UNIFORM(index) NonUniformResourceIndex(index)
#endif

// The bindless arrays: the engine's one descriptor set (see BindlessHeap). A texture's index comes from the heap's AddSampledImage. The sampled textures of every dimension share one index
// space: a texture added to the heap is read through the array of its own type (a 2D view as gTextures, a cube view as gCubes, a 2D-array view as gArrays, a 3D view as gVolumes, a view of an
// unsigned integer format as gUintTextures) and is not read through the others. gStorage holds the storage images, a separate index space (views added with AddStorageImage).
// The sizes are BindlessHeap.MaxSampledImages, MaxSamplers and MaxStorageImages.
//
// On Vulkan these are globals with explicit bindings: binding 0 is the sampled images (every sampled array is aliased on it: the descriptor type is the same whatever the dimension), 1 the
// samplers, 2 the storage images. On Metal they are the members of a parameter block, an argument buffer at buffer 1 (push constants are buffer 0), and there is no aliasing: each member
// is its own run of 8-byte resource ids, in declaration order. Keep the order below in step with MetalBindlessHeap: textures, samplers, then the rest.
#ifdef WEFT_METAL
struct BindlessResources
{
    Texture2D<float4> textures[16384];
    SamplerState samplers[256];
    TextureCube<float4> cubes[16384];
    Texture2DArray<float4> arrays[16384];
    Texture3D<float4> volumes[16384];
    Texture2D<uint> uintTextures[16384];
    RWTexture2D<float4> storage[256];
#if (defined(WEFT_RAY_TRACING) || defined(WEFT_RT)) && defined(WEFT_METAL)
    // Only Metal's shaders that trace rays (they include rt.slang first, or are the ray-traced shadows variant of the forward pass) have this member, which comes last so that the others' layout is unchanged. Vulkan reaches the structure by its device address instead.
    RaytracingAccelerationStructure tlas;
#endif
};
ParameterBlock<BindlessResources> gBindless BINDLESS_SLOT;
#define gTextures gBindless.textures
#define gSamplers gBindless.samplers
#define gCubes gBindless.cubes
#define gArrays gBindless.arrays
#define gVolumes gBindless.volumes
#define gUintTextures gBindless.uintTextures
#define gStorage gBindless.storage
#else
[[vk::binding(0, 0)]] Texture2D<float4> gTextures[16384];
[[vk::binding(1, 0)]] SamplerState gSamplers[256];
// The aliasing below is on purpose (warning 39001 is disabled for SPIR-V in weft_slang.cpp).
[[vk::binding(0, 0)]] TextureCube<float4> gCubes[16384];
[[vk::binding(0, 0)]] Texture2DArray<float4> gArrays[16384];
[[vk::binding(0, 0)]] Texture3D<float4> gVolumes[16384];
[[vk::binding(0, 0)]] Texture2D<uint> gUintTextures[16384];
[[vk::binding(2, 0)]] RWTexture2D<float4> gStorage[256];
#endif

static const float PI = 3.14159265358979;
static const uint CLUSTERS_X = 16;
static const uint CLUSTERS_Y = 9;
static const uint CLUSTERS_Z = 24;
static const uint MAX_LIGHTS_PER_CLUSTER = 64;
static const uint CLUSTER_STRIDE = MAX_LIGHTS_PER_CLUSTER + 1;    // a cluster's light count, then its light indices

static const uint DFG_SIZE = 128;                 // the DFG table's width and height (DfgLut.Size)
static const uint DEBUG_SINGLE_SCATTERING = 2;     // FrameData::counts.y: the debug view without the energy compensation (DebugView)
static const uint DEBUG_SHADOW_CASCADES = 3;       // FrameData::counts.y: tint lit surfaces by the active directional shadow cascade (DebugView)
static const uint DEBUG_AMBIENT_OCCLUSION = 4;     // FrameData::counts.y: display screen-space GTAO (DebugView)
static const uint DEBUG_CLUSTERS = 5;              // FrameData::counts.y: a colour for each draw, so each cluster of a mesh drawn by clusters (DebugView)
// The views that light a surface in place of the scene's own (DebugView): the picture is made as always.
static const uint DEBUG_LIGHTING = 6;              // every surface a plain grey, without its normal map
static const uint DEBUG_DETAIL_LIGHTING = 7;       // every surface a plain grey, with its normal map
static const uint DEBUG_REFLECTIONS = 8;           // every surface a mirror
// The views from here on show data, not light (DebugViews.IsData): what they write is what the display gets (tonemap.slang passes it on), without fog, sky or particles, and the exposure does not measure it (alpha 0).
static const uint DEBUG_DATA = 16;
static const uint DEBUG_UNLIT = 16;
static const uint DEBUG_NORMALS = 17;
static const uint DEBUG_ROUGHNESS = 18;
static const uint DEBUG_METALLIC = 19;
static const uint DEBUG_MATERIAL_OCCLUSION = 20;
static const uint DEBUG_EMISSIVE = 21;
static const uint DEBUG_DEPTH = 22;
static const uint DEBUG_LOD_LEVELS = 23;
static const uint DEBUG_TEXTURE_DENSITY = 24;
static const uint DEBUG_MIP_LEVELS = 25;
static const uint DEBUG_OVERDRAW = 26;             // view_modes.slang draws it: a count of surfaces, which the tone mapper's pass colours
static const uint DEBUG_WIREFRAME = 27;            // view_modes.slang draws it
static const float3 OVERDRAW_STEP = float3(0.10, 0.04, 0.015);     // DEBUG_OVERDRAW: what each surface adds to a pixel: dark red for one, orange for ten, white for many
static const uint DEBUG_SHADED_WIREFRAME = 9;      // the lit picture; view_modes.slang draws the edges over it

static const uint FLAG_ALPHA_MASK = 1;
static const uint FLAG_ALPHA_BLEND = 2;
static const uint FLAG_DOUBLE_SIDED = 4;
static const uint FLAG_UNLIT = 8;
static const uint FLAG_NORMAL_MAP = 16;
static const uint FLAG_CLEARCOAT = 32;            // KHR_materials_clearcoat
static const uint FLAG_SHEEN = 64;                // KHR_materials_sheen
static const uint FLAG_ANISOTROPY = 128;          // KHR_materials_anisotropy
static const uint FLAG_SPECULAR = 256;            // KHR_materials_specular or KHR_materials_ior with something other than their defaults
static const uint FLAG_CLEARCOAT_NORMAL_MAP = 512;

// The slots of a material's textures: the index of its transform in Material::transforms (two rows each) and of its place in the texture and sampler indices.
static const uint SLOT_BASE_COLOR = 0;
static const uint SLOT_METALLIC_ROUGHNESS = 1;
static const uint SLOT_NORMAL = 2;
static const uint SLOT_OCCLUSION = 3;
static const uint SLOT_EMISSIVE = 4;
static const uint SLOT_CLEARCOAT = 5;
static const uint SLOT_CLEARCOAT_ROUGHNESS = 6;
static const uint SLOT_CLEARCOAT_NORMAL = 7;
static const uint SLOT_SHEEN_COLOR = 8;
static const uint SLOT_SHEEN_ROUGHNESS = 9;
static const uint SLOT_SPECULAR = 10;
static const uint SLOT_SPECULAR_COLOR = 11;
static const uint SLOT_ANISOTROPY = 12;
static const uint SLOT_COUNT = 13;

// 14 floats, no float3: this is the 56-byte Weft.Content.Vertex.
struct Vertex
{
    float px; float py; float pz;
    float nx; float ny; float nz;
    float tx; float ty; float tz; float tw;
    float u; float v;
    float u1; float v1;       // the second set of texture coordinates
};

// The instance flags (GpuInstanceFlags): the class of the draw (none set: opaque), and what its pipeline depends on.
static const uint INSTANCE_MASK = 1;              // alpha-masked
static const uint INSTANCE_BLEND = 2;             // alpha-blended
static const uint INSTANCE_DOUBLE_SIDED = 4;      // drawn without culling back faces
static const uint INSTANCE_SKINNED = 8;           // vertices are this frame's skinned ones
static const uint INSTANCE_CLUSTERED = 16;        // drawn by the clusters of its levels of detail (cull.slang)
static const uint INSTANCE_NO_SHADOW = 32;        // a terrain that casts no shadows: shadow rays pass it by
static const uint INSTANCE_MIRRORED_SKIN = 64;    // the joints mirror the mesh: its skinned triangles are the other way round

// Instance::range of a draw that is not culled and listed by the GPU (a blended one, or one without indices).
static const uint NO_RANGE = 0xFFFFFFFF;

// One mesh instance of the frame (GpuInstance mirrors it, 224 bytes): where it is, its box, and everything a draw reads: its vertices, indices and materials, and the pipeline state it needs.
struct Instance
{
    float4x4 world;
    float4x4 normalMatrix;    // transpose(inverse(world)), for row vectors
    float4 boxCenter;         // xyz: the box around the mesh instance, relative to the camera and oriented like the world; w: unused
    float4 boxExtents;        // xyz: its half sizes along the world's axes
    Vertex* vertices;         // the model's, or this frame's skinned ones
    Material* materials;      // the model's, or the override's
    uint vertexOffset;        // added to SV_VertexID to find the vertex in `vertices`
    uint material;            // index in `materials`
    uint firstIndex;          // of the draw, in the geometry pool's index buffer
    uint indexCount;
    uint flags;               // INSTANCE_*
    uint bucket;              // class x cull mode x custom shader (DrawBuckets.BucketOf)
    uint range;               // the draw's entry in the cull pass's table of command ranges (cull.slang), NO_RANGE for a draw the GPU does not cull and list (blended, or without indices)
    uint pad1;
    uint64_t blas;            // the mesh's bottom-level acceleration structure (its device address), 0 for none (rt.slang)
    uint* indices;            // the index buffer of the geometry pool block the mesh is in (firstIndex counts from its start, the indices from vertexOffset), 0 when the frame traces no rays (rt.slang)
};

struct Material
{
    float4 baseColor;
    float4 emissiveMetallic;  // rgb: emissive, a: metallic
    float4 shading;           // x: roughness, y: normal scale, z: occlusion strength, w: alpha cutoff
    uint4 textures0;          // bindless indices: base color, metallic-roughness, normal, occlusion
    uint4 textures1;          // emissive, flags, texture coordinate sets (bit SLOT_* set: that texture reads the second set), unused
    uint4 samplers0;
    uint4 samplers1;          // emissive, unused
    float4 clearcoat;         // x: clearcoat factor, y: its roughness, z: its normal scale, w: unused
    float4 sheen;             // rgb: sheen color factor, a: sheen roughness factor
    float4 specular;          // rgb: specular color factor, a: specular factor
    float4 layers;            // x: index of refraction, y: anisotropy strength, z: cos and w: sin of the anisotropy rotation
    uint4 textures2;          // bindless indices: clearcoat, clearcoat roughness, clearcoat normal, sheen color
    uint4 textures3;          // sheen roughness, specular, specular color, anisotropy
    uint4 samplers2;
    uint4 samplers3;
    float4 transforms[26];    // per texture (SLOT_*), two rows (m00 m01 m02 _) and (m10 m11 m12 _)
    uint4 streamIds[4];       // per texture (SLOT_*, four to a vector): its id in the texture feedback buffer, 0 when it is not streamed or not watched
    uint4 streamSizes[4];     // per texture: the size of its level 0 (width in the low 16 bits, height in the high 16), for the absolute level the feedback records
};

// What a custom material shader (a .vshd visual shader or a .slang file, see Docs/manual/graphics/custom-material-shaders.md) gives for a pixel: it replaces the material's textures and factors in the
// forward pass, and in the depth and shadow passes of an alpha-masked material (where only `alpha` is read). Linear values; `normal` is in world space.
struct MaterialGraphOutput
{
    float3 baseColor;
    float alpha;
    float metallic;
    float roughness;
    float3 normal;
    float occlusion;
    float3 emissive;
};

struct Light
{
    float4 positionRadius;    // world position, culling radius
    float4 colorType;         // rgb: color * intensity, a: 0 point, 1 spot
    float4 directionCone;     // spot: direction the light shines, w: cosine of the outer cone angle
    float4 spot;              // x: 1 / (cos inner - cos outer), y: -cos outer * x, z: base index in localShadows (negative if unshadowed)
};

// How much of a point or spot light's intensity reaches a point: the inverse square of the distance, with a window that brings it to exactly zero at the light's radius, and for a spot the cone's falloff. `L` is
// the unit vector from the point to the light and `distance` the distance. The forward pass and the lit particles use the same function.
float localLightAttenuation(Light light, float3 worldPosition, out float3 L, out float distance)
{
    float3 toLight = light.positionRadius.xyz - worldPosition;
    float distance2 = max(dot(toLight, toLight), 1e-4);
    float invDistance = rsqrt(distance2);
    L = toLight * invDistance;
    distance = 1.0 / invDistance;
    float radius2 = light.positionRadius.w * light.positionRadius.w;
    float window = saturate(1.0 - (distance2 / radius2) * (distance2 / radius2));
    float attenuation = window * window / distance2;
    if (light.colorType.a > 0.5)
    {
        float cone = saturate(dot(light.directionCone.xyz, -L) * light.spot.x + light.spot.y);
        attenuation *= cone * cone;
    }

    return attenuation;
}

struct ShadowCascade
{
    float4x4 viewProj;
    float4 params;            // x: split far distance, y: world texel size, z: normal bias (texels), w: reverse-Z depth bias
};

struct LocalShadow
{
    float4x4 viewProj;
    float4 atlasRect;         // xy: tile origin in normalized atlas UVs, zw: tile size in normalized atlas UVs
    float4 params;            // x: world texel scale per unit distance, y: normal bias (texels), z: reverse-Z depth bias, w: 1 point face, 0 spot
};

struct ShadowPush
{
    FrameData* frame;
    float4x4* viewProj;
};

// One volume of light probes (GpuGiVolume mirrors it, 112 bytes; gi.slang reads them). Positions are relative to the camera, like everything else of the frame. It holds no pointers, so it is copied into variables.
struct GiVolumeRecord
{
    float4 origin;            // xyz: where probe (0, 0, 0) is; w: the distance between two probes
    uint4 counts;             // xyz: the probes along each axis; w: how many probe tiles an atlas has in a row
    float4 params;            // x: the normal bias, y: the view bias (metres); z: the hysteresis; w: the longest distance the distance atlas keeps
    uint4 irradiance;         // the irradiance atlas: x: its bindless sampled index, y: its storage index, zw: its size in texels
    uint4 distance;           // the distance atlas: the same
    uint4 update;             // x: the first probe this frame updates, y: how many, z: rays per probe, w: GI_VOLUME_* bits
    uint4 misc;               // x: the bindless sampler (linear, clamped); yz: the device address of the probe data (a float4 a probe: the relocation offset in metres, and the state), low and high word
};

struct FrameData
{
    float4x4 view;
    float4x4 proj;
    float4x4 viewProj;
    float4 cameraPosition;    // w: time in seconds
    float4 screen;            // width, height, 1 / width, 1 / height
    float4 clusterParams;     // near, far, 1 / log(far / near), unused
    uint4 counts;             // light count, debug mode, the frame's number (varies the pixels the texture feedback samples), the number of stream ids in the feedback buffer
    float4 sunDirection;      // xyz: toward the sun
    float4 sunColor;          // rgb: color * illuminance
    float4 ambientSky;
    float4 ambientGround;
    float4 projScale;         // proj[0][0], proj[1][1]
    Instance* instances;
    uint2 reserved2;          // the vertices and materials are per mesh instance, in Instance
    uint* feedback;           // the texture feedback buffer (forward.slang): the finest level each streamed texture was sampled at, one uint per stream id (0 when off)
    Light* lights;
    float4* clusterBounds;    // per cluster: view-space AABB min, max
    uint* clusterLights;      // per cluster: CLUSTER_STRIDE uints
    float4* irradiance;       // the nine spherical harmonic coefficients of the environment (ibl.slang writes them)
    uint64_t tlas;            // the frame's top-level acceleration structure (rt.slang makes the structure from it), 0 for none
    float4 exposure;          // x: the exposure the CPU chose, y: the compensation, z: 1 to take the auto-exposure's (exposureState) instead
    float4* exposureState;    // written by exposure.slang: x: exposure (without compensation), y: the adapted EV100, z: the scene's average luminance
    uint2 dfg;                // the DFG table (dfg.slang): x: its bindless index, y: the (linear, clamped) sampler's
    uint4 environment;        // x: the prefiltered environment (a cube), y: its sampler, z: its mip count, w: 1 when the scene is lit by it, 0 by ambientSky and ambientGround
    float4 environmentScale;  // rgb: what the environment's values are multiplied by (for the atmosphere, the sun's illuminance above the air)
    float4 environmentRotation; // x: cos, y: sin of the environment's turn about +Y
    ShadowCascade* shadowCascades;
    LocalShadow* localShadows;
    uint4 shadowMaps;         // x: directional CSM array bindless index, y: local shadow atlas bindless index, z: unused, w: cascade count (0 or 4)
    float4 shadowParams;      // x: inv directional map size, y: fade start distance, z: shadow max distance, w: inv local atlas size
    float4 jitter;            // xy: current frame NDC jitter, zw: unused
    uint4 postMaps;           // x: denoised GTAO texture bindless index (0 when disabled), y: the mask of the texture feedback's pixel hash (a pixel is sampled when its hash has none of the bits)
    float4 rayShadows;        // ray-traced shadows (forward.slang's WEFT_RT variant): x: cosine of the sun's angular radius, y: rays per pixel and light, z: bits (1 the sun, 2 local lights), w: unused
    float4 rayReflections;    // ray-traced reflections (the same variant): x: 1 when they are traced, y: the roughness above which the prefiltered environment is kept, z: bits (1 the sun casts a shadow, 2 the lights with a shadow cast it), w: unused
    GiVolumeRecord* giVolumes; // the active light probe volumes, the lowest priority first (gi.slang), 0 for none
    uint2 giCounts;           // x: how many volumes; y: GI_FRAME_* bits
    float4 fog0;              // the fog (fog.slang): x: density per metre, 0 for none, y: how fast it thins out above its height, z: the camera's height above that height, w: where it begins
    float4 fog1;              // rgb: its colour, w: the most it hides
    float4 fog2;              // x: its phase, y: the haze, in times the Earth's air, z: the camera's height above sea level (m), w: 1 when there is fog or haze
};

// The vertex shaders find their instance record by the draw's first instance (SV_VulkanInstanceID: exactly the first instance of an instance count of 1, on SPIR-V and, through Slang, on Metal, where
// [[instance_id]] includes the base instance; SV_InstanceID would subtract it again), so that a direct draw and an indirect one, whose commands the cull pass wrote, are the same shader.
// `commands` is the first command of an indirect draw (0 for a direct one): the debug view of the clusters reads a draw's first index from it (GpuDrawPush.Commands).
struct DrawPush
{
    FrameData* frame;
    uint* commands;
};

// The material of an instance. The fragment shaders of the passes read it through the instance's index (an interpolant that does not vary), not through a pointer they are handed: a pointer would take two
// more interpolants and the fragment shader has the frame (a push constant) to find the record with anyway.
Material loadMaterial(FrameData* frame, uint instanceIndex)
{
    Instance instance = frame->instances[instanceIndex];
    return instance.materials[instance.material];
}

float2 transformUv(float4 row0, float4 row1, float2 uv)
{
    return float2(row0.x * uv.x + row0.y * uv.y + row0.z, row1.x * uv.x + row1.y * uv.y + row1.z);
}

// The DFG table's two values (A and B, see bsdf.slang) at a NoV and a roughness: `textureIndex` and `samplerIndex` are the table's bindless indices (FrameData::dfg). Texel x holds the value x / (size - 1)
// (see dfg.slang), so the coordinate is stretched to the texel centers: the first and last texels are exactly the table's edges.
float2 sampleDfg(uint textureIndex, uint samplerIndex, float NoV, float roughness)
{
    float2 uv = (float2(saturate(NoV), saturate(roughness)) * float(DFG_SIZE - 1) + 0.5) / float(DFG_SIZE);
    return gTextures[textureIndex].SampleLevel(gSamplers[samplerIndex], uv, 0).rg;
}

// The sheen's albedo (the table's third channel, see dfg.slang) at a NoV and a sheen roughness.
float sampleDfgSheen(uint textureIndex, uint samplerIndex, float NoV, float roughness)
{
    float2 uv = (float2(saturate(NoV), saturate(roughness)) * float(DFG_SIZE - 1) + 0.5) / float(DFG_SIZE);
    return gTextures[textureIndex].SampleLevel(gSamplers[samplerIndex], uv, 0).b;
}

// Everything the BSDF reads from tables for a surface seen at NoV: `dfgTable` is the DFG table's bindless texture and sampler (FrameData::dfg). The base lobe's DFG at its roughness (its
// lookup roughness when anisotropic), the clearcoat's at its own roughness and at NoVc (the cosine between its normal and the view), and the sheen's albedo, the last two only for a surface
// that has the layer.
BsdfLookups sampleBsdfLookups(uint2 dfgTable, BsdfSurface surface, float NoV, float NoVc)
{
    BsdfLookups lookups = bsdfNoLookups();
    lookups.dfg = sampleDfg(dfgTable.x, dfgTable.y, NoV, bsdfLookupRoughness(surface));
    if (surface.clearcoat > 0.0)
        lookups.coatDfg = sampleDfg(dfgTable.x, dfgTable.y, NoVc, surface.clearcoatRoughness);

    if (bsdfMax3(surface.sheenColor) > 0.0)
        lookups.sheenAlbedo = sampleDfgSheen(dfgTable.x, dfgTable.y, NoV, surface.sheenRoughness);

    return lookups;
}

// The same for a surface whose clearcoat (if any) has the normal of the surface.
BsdfLookups sampleBsdfLookups(uint2 dfgTable, BsdfSurface surface, float NoV)
{
    return sampleBsdfLookups(dfgTable, surface, NoV, NoV);
}

// The light from direction L, reflected towards V. `illuminance` is color * lux on a surface perpendicular to the light: the BSDF times it times NoL is the luminance (cd/m2). `Nc` is the
// clearcoat's normal (N when there is none). A sheen layer dims what is under it by its albedo seen from the light as well as from the viewer, which is read from the table here.
float3 evaluateLight(float3 L, float3 illuminance, float3 N, float3 Nc, float3 V, BsdfSurface surface, BsdfEnergy energy, uint2 dfgTable)
{
    // The clearcoat's own normal may face the light when the base's (bumped) one does not.
    if (dot(N, L) <= 0.0 && dot(Nc, L) <= 0.0)
        return float3(0.0, 0.0, 0.0);

    BsdfAngles angles = bsdfAngles(surface, N, Nc, V, L);
    if (bsdfMax3(surface.sheenColor) > 0.0)
        angles.sheenAlbedoL = sampleDfgSheen(dfgTable.x, dfgTable.y, saturate(angles.NoL), surface.sheenRoughness);

    return bsdfLit(evaluateBsdf(surface, energy, angles), angles) * illuminance;
}

// -1 for a matrix that mirrors, 1 for one that does not: it turns over the winding of a mesh and the bitangent of its tangent frame (cross(N, T) * w).
float handedness(float4x4 m)
{
    return dot(cross(m[0].xyz, m[1].xyz), m[2].xyz) < 0.0 ? -1.0 : 1.0;
}

// The unit vector in the tangent plane of N that is closest to `tangent`: `tangent` without its component along N. A tangent that is zero or along N (a mesh without UVs' worth of tangents, a
// normal-mapped N that lies in the tangent plane) has no direction: any perpendicular one takes its place, so that nothing is NaN.
float3 orthogonalTangent(float3 tangent, float3 N)
{
    float3 t = tangent - N * dot(N, tangent);
    float lengthSquared = dot(t, t);
    if (!(lengthSquared >= 1e-12))
    {
        float3 axis = abs(N.x) < 0.9 ? float3(1.0, 0.0, 0.0) : float3(0.0, 1.0, 0.0);
        t = cross(N, axis);
        lengthSquared = dot(t, t);
    }

    return t * rsqrt(max(lengthSquared, 1e-30));
}

// Reconstructs a tangent-space normal from its X and Y channels so RGB and two-channel (BC5) normal maps decode the same way.
float3 decodeTangentNormal(float2 encoded, float scale)
{
    float2 xy = encoded * 2.0 - 1.0;
    float z = sqrt(saturate(1.0 - dot(xy, xy)));
    float3 n = float3(xy * scale, z);
    return dot(n, n) <= 1e-12 ? float3(0.0, 0.0, 1.0) : n;
}

// A color without NaN (a NaN would spread through the later passes; it is dark here) and inside the half floats of the HDR image (65 504): a bright highlight of a point light at a low EV100 would
// overflow to infinity there, and an infinity turns into NaN too.
float3 finiteColor(float3 color)
{
    float3 clean = float3(isnan(color.x) ? 0.0 : color.x, isnan(color.y) ? 0.0 : color.y, isnan(color.z) ? 0.0 : color.z);
    return min(clean, float3(65504.0, 65504.0, 65504.0));
}

// Which of the 24 depth slices a view-space distance (positive, in front of the camera) falls in.
uint clusterSlice(FrameData* frame, float viewDepth)
{
    float slice = log(max(viewDepth, frame->clusterParams.x) / frame->clusterParams.x) * frame->clusterParams.z * float(CLUSTERS_Z);
    return min(uint(slice), CLUSTERS_Z - 1);
}

// The depth where slice k starts.
float sliceDepth(FrameData* frame, uint k)
{
    return frame->clusterParams.x * pow(frame->clusterParams.y / frame->clusterParams.x, float(k) / float(CLUSTERS_Z));
}

// The exposure the forward pass multiplies the scene's luminance (cd/m2) by, so that the HDR image holds exposed values: 1.0 is the luminance that saturates the sensor
// (ExposureMath.Scale on the CPU). With auto-exposure it is the one the previous frame's histogram led to, so no frame waits for the GPU.
float sceneExposure(FrameData* frame)
{
    return frame->exposure.z > 0.5 ? frame->exposureState[0].x * frame->exposure.y : frame->exposure.x;
}

// A colour of its own for each draw (the debug view of the clusters): a hash of the instance and the draw's first index (a direct draw's number, 0).
float3 drawColor(uint instance, uint draw)
{
    uint h = (instance * 0x9E3779B1u) ^ (draw * 0x85EBCA77u);
    h ^= h >> 15;
    h *= 0x2C1B3C6Du;
    h ^= h >> 12;
    return float3(float(h & 255u), float((h >> 8) & 255u), float((h >> 16) & 255u)) / 255.0 * 0.75 + 0.25;
}

// The colour of the edges drawn over the shaded picture (DEBUG_SHADED_WIREFRAME).
static const float4 WIRE_OVER_SHADING = float4(0.0, 0.0, 0.0, 0.6);

// A clip position a little nearer to the camera, so that the edges of a surface lie in front of it (the nearest depth is the greatest).
float4 wirePosition(float4 clip)
{
    clip.z *= 1.0015;
    return clip;
}
