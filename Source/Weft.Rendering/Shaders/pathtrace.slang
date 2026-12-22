// The reference path tracer (Docs/engine/graphics/path-tracer.md): one path per pixel per frame, traced with ray queries against the frame's acceleration structures, shaded with the engine's BSDF
// (bsdf.slang), and added to a running sum that is kept between frames. The average is what the frame shows, so a still camera converges to the picture the scene's light makes, and anything that
// changes the picture starts the sum again (SceneRenderer decides: it passes `sampleIndex` 0).
//
// Units are the forward pass's: the sun's color is its illuminance (lux), a point or spot light's color is its intensity (candela, falling off with the inverse square of the distance, and the same window
// the forward pass gives it), emission and the ambient and sky colors are radiances (cd/m2). The sum holds radiance without the exposure; the exposure is applied when the average is written, exactly as the
// forward pass applies it (sceneExposure), so the auto-exposure and the tone mapping that follow see the scale they always do.
//
// Sampling: at every vertex of a path the sun (a cone of the sun's angular size) and one local light (picked by what it contributes, then a point of its source sphere) are sampled directly, with a shadow
// ray; the next direction is drawn from the BSDF (bsdfSample). The sun's disc is also seen by the paths that escape, and the two ways of reaching it are combined by multiple importance sampling (the power
// heuristic). The local lights have no geometry, so a path never hits one and they need no combining. The sky is reached by the BSDF's samples only.
#include "rt.slang"
#include "environment.slang"
#include "atmosphere_common.slang"

// Matches GpuPathTracePush in GpuStructs.cs (80 bytes).
struct PathTracePush
{
    FrameData* frame;
    float4* accum;            // per pixel: the sum of the radiance of the samples (rgb) and their count (a)
    uint output;              // the HDR image (a storage image's bindless index)
    uint width;
    uint height;
    uint sampleIndex;         // the samples the sum already has: 0 starts it again
    uint maxBounces;
    uint flags;               // PT_*
    float clampLuminance;     // the largest exposed luminance of one sample, 0 for no limit (fireflies)
    float sunRadius;          // the sun's angular radius, radians
    uint skyTexture;          // the sky-view table (atmosphere) or the environment map (a cube)
    uint skySampler;
    uint skyTransmittance;
    float skyAltitude;        // km
    float4 skySun;            // xyz: toward the sun
};
[[vk::push_constant]] ConstantBuffer<PathTracePush> push PUSH_SLOT;

// The frame's data, through the push constants: the pointer is read where it is used.
#define FRAME push.frame

static const uint PT_ADD_SAMPLE = 1;          // trace a sample this frame (otherwise the sum only gets written to the image)
static const uint PT_BSDF_ONLY = 2;           // no direct light sampling: the sun is found by the BSDF's samples alone (a test of the two strategies)
static const uint PT_SUN_SHADOWS = 4;         // the sun's shadow rays are traced (it casts shadows)
static const uint PT_SKY_ATMOSPHERE = 8;      // the sky is the atmosphere's sky-view table
static const uint PT_SKY_MAP = 16;            // the sky is an environment map (a cube); neither: the ambient colors
static const uint PT_NO_SCENE = 32;           // the frame has no acceleration structure: every ray escapes

// The dimensions of a path's random numbers, per bounce.
static const uint DIM_LOBE = 0;
static const uint DIM_DIRECTION = 1;          // and 2
static const uint DIM_ROULETTE = 3;
static const uint DIM_LIGHT_PICK = 4;
static const uint DIM_LIGHT_POINT = 5;        // and 6
static const uint DIM_SUN = 7;                // and 8
static const uint DIM_PIXEL = 10;             // and 11, bounce 0 only: the pixel's own offset of the sub-pixel jitter

static const float PT_RAY_END = 1.0e6;
static const uint PT_ROULETTE_FROM = 3;

// ---- Random numbers --------------------------------------------------------------------------------------------------------------------------------------------------------

// A PCG hash (O'Neill, "PCG: A Family of Simple Fast Space-Efficient Statistically Good Algorithms for Random Number Generation").
uint ptPcg(uint v)
{
    uint state = v * 747796405u + 2891336453u;
    uint word = ((state >> ((state >> 28u) + 4u)) ^ state) * 277803737u;
    return (word >> 22u) ^ word;
}

// A number in [0, 1) that depends on the pixel, the sample, the bounce and the dimension, and on nothing else: the same path every time it is asked for.
float ptRandAt(uint2 pixel, uint sampleIndex, uint bounce, uint dimension)
{
    uint h = ptPcg(pixel.x + ptPcg(pixel.y + ptPcg(sampleIndex + ptPcg(bounce * 16u + dimension))));
    return float(h >> 8) * (1.0 / 16777216.0);
}

float ptRand(uint2 pixel, uint bounce, uint dimension)
{
    return ptRandAt(pixel, push.sampleIndex, bounce, dimension);
}

// The seed of a trace's stochastic transparency (never 0, which means none).
uint ptSeed(uint2 pixel, uint bounce, uint trace)
{
    return ptPcg(pixel.x ^ ptPcg(pixel.y ^ ptPcg(push.sampleIndex ^ ptPcg(bounce * 8u + trace + 1000u)))) | 1u;
}

// The power heuristic of multiple importance sampling (Veach, exponent 2): the weight of the strategy whose density is `a`, against the other's `b`.
float ptPower(float a, float b)
{
    float a2 = a * a;
    return a2 / max(a2 + b * b, 1e-30);
}

// ---- The environment -------------------------------------------------------------------------------------------------------------------------------------------------------

// The radiance a ray that escapes sees along `direction`, in cd/m2 and without the sun's disc: the atmosphere's sky or the environment map as the sky pass draws them, else the colors the forward pass
// lights by (the flat sky and ground ambient).
float3 ptSkyRadiance(float3 direction)
{
    uint flags = push.flags;
    if ((flags & PT_SKY_ATMOSPHERE) != 0)
        return sampleSkyView(push.skyTexture, push.skySampler, push.skyAltitude, direction, push.skySun.xyz) * FRAME->environmentScale.rgb;

    if ((flags & PT_SKY_MAP) != 0)
        return gCubes[push.skyTexture].SampleLevel(gSamplers[push.skySampler], environmentDirection(FRAME, direction), 0.0).rgb * FRAME->environmentScale.rgb;

    return lerp(FRAME->ambientGround.rgb, FRAME->ambientSky.rgb, direction.y * 0.5 + 0.5);
}

// 1 - cos of the sun's angular radius (from the half angle: exact where the cosine would not be), and the solid angle of its disc.
float ptSunOneMinusCos()
{
    float s = sin(0.5 * push.sunRadius);
    return 2.0 * s * s;
}

float ptSunSolidAngle()
{
    return 2.0 * PI * ptSunOneMinusCos();
}

bool ptHasSun()
{
    return max(FRAME->sunColor.r, max(FRAME->sunColor.g, FRAME->sunColor.b)) > 0.0;
}

// What a ray that leaves the scene brings back: the sky, and the sun's disc. The disc is a light that direct sampling also finds (with a cone of the same size), so a path that reached it by a BSDF sample
// (`bsdfPdf` is that sample's density, 0 for a camera ray) counts it with the weight the power heuristic gives that strategy.
float3 ptEscape(float3 direction, float bsdfPdf)
{
    float3 color = ptSkyRadiance(direction);
    float oneMinusCos = ptSunOneMinusCos();
    if (ptHasSun() && oneMinusCos > 1e-9 && dot(direction, FRAME->sunDirection.xyz) >= 1.0 - oneMinusCos)
    {
        float solidAngle = ptSunSolidAngle();
        float weight = 1.0;
        if (bsdfPdf > 0.0 && (push.flags & PT_BSDF_ONLY) == 0)
            weight = ptPower(bsdfPdf, 1.0 / solidAngle);

        color += FRAME->sunColor.rgb / solidAngle * weight;
    }

    return color;
}

// ---- The camera ------------------------------------------------------------------------------------------------------------------------------------------------------------

// The direction of the camera ray of a pixel: the R2 sequence of the sample's number (Roberts), shifted by a number of the pixel's own, places the ray in the pixel, which anti-aliases the picture as
// the samples add up. The same construction as the sky pass's, so the sky lines up with the raster picture.
float3 ptCameraDirection(uint2 pixel)
{
    float2 shift = float2(ptRandAt(pixel, 0u, 0u, DIM_PIXEL), ptRandAt(pixel, 0u, 0u, DIM_PIXEL + 1u));
    // The sequence's n * (alpha1, alpha2) mod 1 in whole numbers (2^32 times the alphas, truncated), which stays exact for any sample number; 24 bits of it make the fraction.
    uint2 steps = uint2(push.sampleIndex * 3242174889u, push.sampleIndex * 2447445414u);
    float2 jitter = frac(shift + float2(steps >> 8u) * (1.0 / 16777216.0));
    float2 ndc = (float2(pixel) + jitter) * FRAME->screen.zw * 2.0 - 1.0;
    float3 viewDirection = float3(ndc / FRAME->projScale.xy, -1.0);
    return normalize(mul(FRAME->view, float4(viewDirection, 0.0)).xyz);
}

// ---- Hits ------------------------------------------------------------------------------------------------------------------------------------------------------------------

// What a hit gives the shading: the surface's point and the interpolated attributes, in the frame's camera-relative world space, and the numbers of the texture level of detail.
struct PtHit
{
    float3 position;
    float3 geometricNormal;   // unit, on the side the ray came from
    float3 normal;            // the interpolated normal
    float3 tangent;
    float tangentSign;
    float2 uv0;
    float2 uv1;
    float lodBase0;           // the level of a texture of one texel per unit of the first coordinate set, before the texture's own size (see ptLoadHit)
    float lodBase1;
    uint instance;
    bool frontFace;
};

// The vertex `corner` (0 to 2) of the triangle of a hit.
Vertex ptVertex(uint instance, uint primitive, uint corner)
{
    uint index = FRAME->instances[instance].vertexOffset + FRAME->instances[instance].indices[FRAME->instances[instance].firstIndex + primitive * 3 + corner];
    return FRAME->instances[instance].vertices[index];
}

float ptCross2(float2 a, float2 b)
{
    return a.x * b.y - a.y * b.x;
}

// The point and attributes of a hit, interpolated from the triangle's vertices and carried to the world by the instance's matrices. `coneWidth` is the width of the ray's cone where it hit (ray cones, Akenine-Moller
// et al., "Texture Level of Detail Strategies for Real-Time Ray Tracing", 2019): the footprint of the pixel on the surface is that width over the cosine of the angle between the ray and the surface, and the level of
// detail is the log2 of the footprint measured in texels, which with the triangle's texel density is
//     lod = log2(coneWidth / |n.d|) + 0.5 * log2(uvArea * texelArea / worldArea)
// (the areas of the triangle in texture coordinates and in the world: a texture adds its own size and the scale of its KHR_texture_transform in ptSample). lodBase0 and lodBase1 are the first term, and the
// density of the world, and the triangle's area in each set of coordinates.
PtHit ptLoadHit(RtHit hit, float3 direction, float coneWidth)
{
    Vertex v0 = ptVertex(hit.instance, hit.primitive, 0);
    Vertex v1 = ptVertex(hit.instance, hit.primitive, 1);
    Vertex v2 = ptVertex(hit.instance, hit.primitive, 2);
    float4x4 world = FRAME->instances[hit.instance].world;
    float4x4 normalMatrix = FRAME->instances[hit.instance].normalMatrix;
    float3 p0 = mul(float4(v0.px, v0.py, v0.pz, 1.0), world).xyz;
    float3 p1 = mul(float4(v1.px, v1.py, v1.pz, 1.0), world).xyz;
    float3 p2 = mul(float4(v2.px, v2.py, v2.pz, 1.0), world).xyz;
    float w1 = hit.barycentrics.x;
    float w2 = hit.barycentrics.y;
    float w0 = 1.0 - w1 - w2;

    PtHit h;
    h.instance = hit.instance;
    h.frontFace = hit.frontFace;
    h.position = p0 * w0 + p1 * w1 + p2 * w2;
    float3 faceCross = cross(p1 - p0, p2 - p0);
    float faceArea = max(length(faceCross), 1e-20);
    float3 faceNormal = faceCross / faceArea;
    h.geometricNormal = dot(faceNormal, direction) > 0.0 ? -faceNormal : faceNormal;

    float3 objectNormal = float3(v0.nx, v0.ny, v0.nz) * w0 + float3(v1.nx, v1.ny, v1.nz) * w1 + float3(v2.nx, v2.ny, v2.nz) * w2;
    float3 worldNormal = mul(float4(objectNormal, 0.0), normalMatrix).xyz;
    h.normal = dot(worldNormal, worldNormal) > 1e-20 ? normalize(worldNormal) : faceNormal;
    float3 objectTangent = float3(v0.tx, v0.ty, v0.tz) * w0 + float3(v1.tx, v1.ty, v1.tz) * w1 + float3(v2.tx, v2.ty, v2.tz) * w2;
    h.tangent = mul(float4(objectTangent, 0.0), world).xyz;
    h.tangentSign = v0.tw;
    h.uv0 = float2(v0.u, v0.v) * w0 + float2(v1.u, v1.v) * w1 + float2(v2.u, v2.v) * w2;
    h.uv1 = float2(v0.u1, v0.v1) * w0 + float2(v1.u1, v1.v1) * w1 + float2(v2.u1, v2.v1) * w2;

    float footprint = max(coneWidth, 1e-6) / max(abs(dot(faceNormal, direction)), 0.05);
    float lodWorld = log2(footprint) - 0.5 * log2(faceArea);
    float uvArea0 = abs(ptCross2(float2(v1.u - v0.u, v1.v - v0.v), float2(v2.u - v0.u, v2.v - v0.v)));
    float uvArea1 = abs(ptCross2(float2(v1.u1 - v0.u1, v1.v1 - v0.v1), float2(v2.u1 - v0.u1, v2.v1 - v0.v1)));
    h.lodBase0 = lodWorld + 0.5 * log2(max(uvArea0, 1e-20));
    h.lodBase1 = lodWorld + 0.5 * log2(max(uvArea1, 1e-20));
    return h;
}

// A texture of the material at the hit: the coordinate set the texture names, transformed by its KHR_texture_transform, read at the level of the ray cone (ptLoadHit) through the bindless arrays. The level is
// taken from the size of the image view as it is (a streamed texture whose finest levels are not loaded has its coarser ones: that is what is read, the path tracer asks the streamer for nothing).
float4 ptSample(Material material, uint slot, uint texture, uint samplerIndex, PtHit h)
{
    bool second = ((material.textures1.z >> slot) & 1u) != 0;
    float4 row0 = material.transforms[slot * 2];
    float4 row1 = material.transforms[slot * 2 + 1];
    float2 uv = transformUv(row0, row1, second ? h.uv1 : h.uv0);
    float width;
    float height;
    gTextures[texture].GetDimensions(width, height);
    float texels = max(abs(row0.x * row1.y - row0.y * row1.x) * width * height, 1e-12);
    float lod = max((second ? h.lodBase1 : h.lodBase0) + 0.5 * log2(texels), 0.0);
    return gTextures[texture].SampleLevel(gSamplers[samplerIndex], uv, lod);
}

// What a hit is made of, for the BSDF and for the light that leaves it.
struct PtShading
{
    BsdfSurface surface;
    float3 emissive;
    float3 N;                 // the shading normal and the clearcoat's, on the side the ray came from
    float3 Nc;
    bool unlit;
    float3 baseColor;
};

// The material's surface at a hit: what forward.slang builds from the same Material record (base color, metallic and roughness, normal map, emission, KHR_materials_specular, _ior, _anisotropy, _clearcoat and
// _sheen), with the textures read at the ray cone's level. Not read: the occlusion texture (the paths find the occlusion themselves), the material's custom shader (a graph belongs to a pixel of the raster
// pass), and the alpha, which the trace has already used.
PtShading ptShade(PtHit h)
{
    Material material = FRAME->instances[h.instance].materials[FRAME->instances[h.instance].material];
    uint flags = material.textures1.y;
    PtShading s;
    float4 baseColor = material.baseColor * ptSample(material, SLOT_BASE_COLOR, material.textures0.x, material.samplers0.x, h);
    s.baseColor = baseColor.rgb;
    s.unlit = (flags & FLAG_UNLIT) != 0;
    s.emissive = material.emissiveMetallic.rgb * ptSample(material, SLOT_EMISSIVE, material.textures1.x, material.samplers1.x, h).rgb;
    s.surface = makeBsdfSurface(float3(0.0, 0.0, 0.0), 0.0, 1.0);
    s.N = h.normal;
    s.Nc = h.normal;
    if (s.unlit)
        return s;

    float4 metallicRoughness = ptSample(material, SLOT_METALLIC_ROUGHNESS, material.textures0.y, material.samplers0.y, h);
    float metallic = saturate(material.emissiveMetallic.a * metallicRoughness.b);
    float roughness = clamp(material.shading.x * metallicRoughness.g, 0.045, 1.0);

    // The geometric frame (forward.slang's geometricFrame): the normal, and the tangent and bitangent when something reads them; seen from behind, the frame turns over.
    float3 N = h.normal;
    float3 T = float3(0.0, 0.0, 0.0);
    float3 B = float3(0.0, 0.0, 0.0);
    if ((flags & (FLAG_NORMAL_MAP | FLAG_CLEARCOAT_NORMAL_MAP | FLAG_ANISOTROPY)) != 0)
    {
        T = orthogonalTangent(h.tangent, N);
        B = cross(N, T) * h.tangentSign;
    }

    if (!h.frontFace)
    {
        N = -N;
        T = -T;
        B = -B;
    }

    float3 geometricNormal = N;
    if ((flags & FLAG_NORMAL_MAP) != 0)
    {
        float3 tangentNormal = decodeTangentNormal(ptSample(material, SLOT_NORMAL, material.textures0.z, material.samplers0.z, h).xy, material.shading.y);
        N = normalize(T * tangentNormal.x + B * tangentNormal.y + N * tangentNormal.z);
    }

    BsdfSurface surface;
    if ((flags & FLAG_SPECULAR) != 0)
    {
        float3 specularColor = material.specular.rgb * ptSample(material, SLOT_SPECULAR_COLOR, material.textures3.z, material.samplers3.z, h).rgb;
        float specularWeight = saturate(material.specular.a * ptSample(material, SLOT_SPECULAR, material.textures3.y, material.samplers3.y, h).a);
        surface = makeBsdfSurface(baseColor.rgb, metallic, roughness, material.layers.x, specularColor, specularWeight);
    }
    else
    {
        surface = makeBsdfSurface(baseColor.rgb, metallic, roughness);
    }

    if ((flags & FLAG_ANISOTROPY) != 0)
    {
        float2 direction = material.layers.zw;
        float strength = material.layers.y;
        if (material.textures3.w != 0)
        {
            float4 map = ptSample(material, SLOT_ANISOTROPY, material.textures3.w, material.samplers3.w, h);
            float2 mapped = map.xy * 2.0 - 1.0;
            if (dot(mapped, mapped) > 1e-8)
            {
                mapped = normalize(mapped);
                direction = float2(mapped.x * material.layers.z - mapped.y * material.layers.w, mapped.x * material.layers.w + mapped.y * material.layers.z);
            }

            strength = saturate(strength * map.b);
        }

        if (strength > 0.0)
        {
            float3 anisotropyT = orthogonalTangent(T * direction.x + B * direction.y, N);
            bsdfSetAnisotropy(surface, strength, anisotropyT, cross(N, anisotropyT));
        }
    }

    float3 Nc = N;
    if ((flags & FLAG_CLEARCOAT) != 0)
    {
        float clearcoat = saturate(material.clearcoat.x * ptSample(material, SLOT_CLEARCOAT, material.textures2.x, material.samplers2.x, h).r);
        float clearcoatRoughness = clamp(material.clearcoat.y * ptSample(material, SLOT_CLEARCOAT_ROUGHNESS, material.textures2.y, material.samplers2.y, h).g, 0.045, 1.0);
        if (clearcoat > 0.0)
        {
            bsdfSetClearcoat(surface, clearcoat, clearcoatRoughness);
            Nc = geometricNormal;
            if ((flags & FLAG_CLEARCOAT_NORMAL_MAP) != 0)
            {
                float3 coatNormal = decodeTangentNormal(ptSample(material, SLOT_CLEARCOAT_NORMAL, material.textures2.z, material.samplers2.z, h).xy, material.clearcoat.z);
                Nc = normalize(T * coatNormal.x + B * coatNormal.y + geometricNormal * coatNormal.z);
            }
        }
    }

    if ((flags & FLAG_SHEEN) != 0)
    {
        float3 sheenColor = material.sheen.rgb * ptSample(material, SLOT_SHEEN_COLOR, material.textures2.w, material.samplers2.w, h).rgb;
        float sheenRoughness = saturate(material.sheen.a * ptSample(material, SLOT_SHEEN_ROUGHNESS, material.textures3.x, material.samplers3.x, h).a);
        bsdfSetSheen(surface, sheenColor, sheenRoughness);
    }

    s.surface = surface;
    s.N = N;
    s.Nc = Nc;
    return s;
}

// ---- Rays ------------------------------------------------------------------------------------------------------------------------------------------------------------------

// Where a ray leaving a surface starts: moved off the surface, on the side the ray came from, by a distance that grows with the distance from the camera (the position is a float relative to it), the
// same offset the ray-traced shadows use (rt_shadows.slang). `geometricNormal` is the triangle's own normal.
float3 ptOrigin(float3 position, float3 geometricNormal)
{
    return position + geometricNormal * (0.003 + 0.0004 * length(position));
}

// The nearest hit along a ray. Surfaces that are not opaque are offered to the stochastic alpha test (rtAcceptCandidate: masked ones are cut out, blended ones solid with the probability of their alpha). The
// camera's ray goes through the back of a one-sided surface, as the raster pass, which does not draw it, does; every other ray finds it, so that the scene is closed to light the way its meshes are.
RtHit ptClosest(float3 origin, float3 direction, uint bounce, uint2 pixel)
{
    if ((push.flags & PT_NO_SCENE) != 0)
        return rtNoHit();

    float3 start = origin;
    float traveled = 0.0;
    for (uint attempt = 0; attempt < 8u; attempt++)
    {
        RtHit hit = traceClosest(FRAME->tlas, start, direction, 0.0, PT_RAY_END, RT_MASK_ALL, (uint64_t)FRAME->instances, ptSeed(pixel, bounce, 0u) + attempt * 2u);
        if (!hit.hit)
            return hit;

        hit.t += traveled;
        if (bounce > 0 || hit.frontFace || (FRAME->instances[hit.instance].flags & INSTANCE_DOUBLE_SIDED) != 0)
            return hit;

        float advance = hit.t - traveled + 0.003 + 0.0004 * hit.t;
        start += direction * advance;
        traveled += advance;
    }

    return rtNoHit();
}

// Whether something is between a point and the distance `end` along the direction (a shadow ray: the first solid surface found ends the search).
bool ptOccluded(float3 origin, float3 direction, float end, uint bounce, uint trace, uint2 pixel)
{
    if ((push.flags & PT_NO_SCENE) != 0)
        return false;

    return traceAnyHit(FRAME->tlas, origin, direction, 0.0, end, RT_MASK_ALL, (uint64_t)FRAME->instances, ptSeed(pixel, bounce, trace));
}

// ---- Direct light ----------------------------------------------------------------------------------------------------------------------------------------------------------

// The illuminance a local light gives a point, as forward.slang computes it: its color times the inverse square of the distance, windowed to reach zero at the light's radius, and for a spot light the
// square of the smooth cone. `toLight` is the unit direction to the light's center, `distance` the distance to it.
float3 ptLightIlluminance(Light light, float3 position, out float3 toLight, out float distance)
{
    float3 span = light.positionRadius.xyz - position;
    float distance2 = max(dot(span, span), 1e-4);
    float invDistance = rsqrt(distance2);
    distance = distance2 * invDistance;
    toLight = span * invDistance;
    float radius2 = light.positionRadius.w * light.positionRadius.w;
    float window = saturate(1.0 - (distance2 / radius2) * (distance2 / radius2));
    float attenuation = window * window / distance2;
    if (light.colorType.a > 0.5)
    {
        float cone = saturate(dot(light.directionCone.xyz, -toLight) * light.spot.x + light.spot.y);
        attenuation *= cone * cone;
    }

    return light.colorType.rgb * attenuation;
}

// What a light is worth to a vertex when one is picked among the lights: the luminance of its illuminance (color times falloff) times a cosine that is zero for a light under the horizon of the surface and
// grows to one for a light straight above it, with room for the size of its source (a lamp that is partly above the horizon counts). Not the BSDF, and not the shadow: only so that a light that
// brings little is rarely picked and a light that brings nothing never is.
float ptLightWeight(Light light, float3 position, float3 geometricNormal)
{
    float3 toLight;
    float distance;
    float3 illuminance = ptLightIlluminance(light, position, toLight, distance);
    float cosine = saturate(dot(toLight, geometricNormal) + light.spot.w / distance);
    return bsdfLuminance(illuminance) * cosine;
}

// The light the sun and one local light bring to a vertex, in cd/m2: the BSDF times the cosine times the light, over the density of the direction that was drawn, and visible where no shadow ray is stopped.
float3 ptDirectLight(PtShading s, BsdfEnergy energy, PtHit h, float3 V, uint bounce, uint2 pixel)
{
    float3 total = float3(0.0, 0.0, 0.0);
    float3 origin = ptOrigin(h.position, h.geometricNormal);

    // The sun: a direction drawn uniformly from its disc (a cone), or its direction when it has no size; with the BSDF's own samples that reach the disc as the other strategy.
    if (ptHasSun() && (push.flags & PT_BSDF_ONLY) == 0)
    {
        float3 toSun = FRAME->sunDirection.xyz;
        float oneMinusCos = ptSunOneMinusCos();
        float3 L = toSun;
        if (oneMinusCos > 1e-9)
        {
            float cosTheta = 1.0 - ptRand(pixel, bounce, DIM_SUN) * oneMinusCos;
            float sinTheta = sqrt(max(1.0 - cosTheta * cosTheta, 0.0));
            float phi = 2.0 * PI * ptRand(pixel, bounce, DIM_SUN + 1u);
            float3 t;
            float3 b;
            bsdfBasis(toSun, t, b);
            L = t * (sinTheta * cos(phi)) + b * (sinTheta * sin(phi)) + toSun * cosTheta;
        }

        if (dot(L, h.geometricNormal) > 0.0)
        {
            float3 lit = evaluateLight(L, FRAME->sunColor.rgb, s.N, s.Nc, V, s.surface, energy, FRAME->dfg);
            if (bsdfMax3(lit) > 0.0 && ((push.flags & PT_SUN_SHADOWS) == 0 || !ptOccluded(origin, L, 1.0e5, bounce, 1u, pixel)))
            {
                float weight = 1.0;
                if (oneMinusCos > 1e-9)
                    weight = ptPower(1.0 / ptSunSolidAngle(), bsdfPdf(s.surface, energy, s.N, s.Nc, V, L));

                total += lit * weight;
            }
        }
    }

    // A local light, picked with a probability that follows what it brings here (its color times its falloff and a cosine, without the BSDF or the shadow), then a point of its source: a direction drawn
    // uniformly from the cone of the sphere of its radius (a light with none has its one direction). The light is taken as a source of the illuminance above, spread evenly over its disc, so a lamp with a
    // size lights as it does without one and only its shadows soften.
    uint lightCount = FRAME->counts.x;
    float sum = 0.0;
    for (uint i = 0; i < lightCount; i++)
    {
        sum += ptLightWeight(FRAME->lights[i], h.position, h.geometricNormal);
    }

    if (sum > 0.0)
    {
        float target = ptRand(pixel, bounce, DIM_LIGHT_PICK) * sum;
        float running = 0.0;
        uint picked = 0;
        float pickedWeight = 0.0;
        for (uint j = 0; j < lightCount; j++)
        {
            float weight = ptLightWeight(FRAME->lights[j], h.position, h.geometricNormal);
            if (weight > 0.0)
            {
                picked = j;
                pickedWeight = weight;
                running += weight;
                if (running >= target)
                    break;
            }
        }

        Light light = FRAME->lights[picked];
        float3 toLight;
        float distance;
        float3 illuminance = ptLightIlluminance(light, h.position, toLight, distance);
        float radius = light.spot.w;
        float3 L = toLight;
        float end = distance;
        if (radius > 0.0 && distance > radius * 1.001)
        {
            float sinMax2 = radius * radius / (distance * distance);
            float cosMax = sqrt(1.0 - sinMax2);
            float cosTheta = 1.0 - ptRand(pixel, bounce, DIM_LIGHT_POINT) * (1.0 - cosMax);
            float sinTheta = sqrt(max(1.0 - cosTheta * cosTheta, 0.0));
            float phi = 2.0 * PI * ptRand(pixel, bounce, DIM_LIGHT_POINT + 1u);
            float3 t;
            float3 b;
            bsdfBasis(toLight, t, b);
            L = t * (sinTheta * cos(phi)) + b * (sinTheta * sin(phi)) + toLight * cosTheta;
            // Where the ray meets the sphere first.
            end = distance * cosTheta - sqrt(max(radius * radius - distance * distance * sinTheta * sinTheta, 0.0));
        }

        if (dot(L, h.geometricNormal) > 0.0)
        {
            float3 lit = evaluateLight(L, illuminance, s.N, s.Nc, V, s.surface, energy, FRAME->dfg);
            // A light with a negative spot.z does not cast shadows (SceneRenderer: 0 casts, -1 does not).
            if (bsdfMax3(lit) > 0.0 && (light.spot.z < 0.0 || !ptOccluded(origin, L, max(end - max(0.01, end * 1e-3), 0.0), bounce, 2u, pixel)))
                total += lit * (sum / pickedWeight);
        }
    }

    return total;
}

// ---- The path --------------------------------------------------------------------------------------------------------------------------------------------------------------

// The radiance one path brings to a pixel, in cd/m2 (before the exposure). Segment `bounce` of the path is the ray after `bounce` scatterings; the vertices up to `PathTracePush::maxBounces` find their light
// directly (so 1 is direct light only), and the last ray's emission and sky are added with what the path carries.
float3 ptTrace(uint2 pixel)
{
    float3 direction = ptCameraDirection(pixel);
    float3 origin = float3(0.0, 0.0, 0.0);
    float3 throughput = float3(1.0, 1.0, 1.0);
    float3 radiance = float3(0.0, 0.0, 0.0);
    float coneWidth = 0.0;
    float spread = 2.0 * FRAME->screen.w / abs(FRAME->projScale.y);
    float bsdfPdfOfRay = 0.0;
    uint maxBounces = push.maxBounces;

    for (uint bounce = 0; bounce <= maxBounces; bounce++)
    {
        RtHit hit = ptClosest(origin, direction, bounce, pixel);
        if (!hit.hit)
        {
            radiance += throughput * ptEscape(direction, bsdfPdfOfRay);
            break;
        }

        PtHit h = ptLoadHit(hit, direction, coneWidth + spread * hit.t);
        coneWidth += spread * hit.t;
        PtShading s = ptShade(h);
        if (s.unlit)
        {
            // An unlit color is shown as it is: an emitter of that color, which reflects nothing.
            radiance += throughput * s.baseColor;
            break;
        }

        float3 V = -direction;
        float NoV = max(dot(s.N, V), 1e-4);
        float NoVc = max(dot(s.Nc, V), 1e-4);
        BsdfEnergy energy = bsdfEnergy(s.surface, sampleBsdfLookups(FRAME->dfg, s.surface, NoV, NoVc), true);
        radiance += throughput * s.emissive * (1.0 - energy.coatAlbedo);
        if (bounce >= maxBounces)
            break;

        radiance += throughput * ptDirectLight(s, energy, h, V, bounce, pixel);

        // The next direction.
        float3 u = float3(ptRand(pixel, bounce, DIM_LOBE), ptRand(pixel, bounce, DIM_DIRECTION), ptRand(pixel, bounce, DIM_DIRECTION + 1u));
        float3 L;
        float pdf;
        if (!bsdfSample(s.surface, energy, s.N, s.Nc, V, u, L, pdf) || dot(L, h.geometricNormal) <= 0.0)
            break;

        float3 weight = evaluateLight(L, float3(1.0, 1.0, 1.0), s.N, s.Nc, V, s.surface, energy, FRAME->dfg) / pdf;
        throughput *= weight;
        if (!(bsdfMax3(throughput) > 0.0) || isnan(throughput.x + throughput.y + throughput.z))
            break;

        if (bounce + 1 >= PT_ROULETTE_FROM)
        {
            // Russian roulette: a path with little left is ended with the probability it is short of 1, and the ones that go on are heavier by as much, which leaves the mean as it is.
            float survive = clamp(bsdfMax3(throughput), 0.05, 1.0);
            if (ptRand(pixel, bounce, DIM_ROULETTE) >= survive)
                break;

            throughput /= survive;
        }

        origin = ptOrigin(h.position, h.geometricNormal);
        direction = L;
        bsdfPdfOfRay = pdf;
    }

    return radiance;
}

[shader("compute")]
RT_ENTRY_POINT
[numthreads(8, 8, 1)]
void pathTrace(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= push.width || id.y >= push.height)
        return;

    uint index = id.y * push.width + id.x;
    float4 sum = push.sampleIndex == 0 ? float4(0.0, 0.0, 0.0, 0.0) : push.accum[index];
    if ((push.flags & PT_ADD_SAMPLE) != 0)
    {
        float3 radiance = ptTrace(id.xy);

        // A sample that is not a number (a degenerate triangle, an overflow) counts as black. One that is too bright for the clamp (a firefly) is brought down to it, keeping its color.
        if (isnan(radiance.x + radiance.y + radiance.z) || isinf(radiance.x + radiance.y + radiance.z))
            radiance = float3(0.0, 0.0, 0.0);

        if (push.clampLuminance > 0.0)
        {
            float exposed = bsdfLuminance(radiance) * sceneExposure(FRAME);
            if (exposed > push.clampLuminance)
                radiance *= push.clampLuminance / exposed;
        }

        sum += float4(radiance, 1.0);
        push.accum[index] = sum;
    }

    float3 average = sum.rgb / max(sum.a, 1.0);
    gStorage[push.output][id.xy] = float4(finiteColor(average * sceneExposure(FRAME)), 1.0);
}
