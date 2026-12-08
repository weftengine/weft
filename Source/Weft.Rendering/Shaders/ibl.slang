// What image-based lighting is made of an environment cube map: its mips (for the captured sky), the specular radiance prefiltered by GGX roughness into a cube's mips (Karis 2013, with the
// filtered importance sampling of Colbert and Krivanek 2007), and the irradiance as nine spherical harmonic coefficients (Ramamoorthi and Hanrahan 2001). The DFG table that completes the
// split sum is dfg.slang's. Weft.Rendering/IblMath.cs is the twin on the CPU; SkyRenderer.cs dispatches these.
#include "environment.slang"

#ifdef WEFT_METAL
#define gIblOutput gStorage
#else
#pragma warning(push)
#pragma warning(disable: 39001)
[[vk::binding(2, 0)]] [format("rgba16f")] RWTexture2D<float4> gIblOutput[256];
#pragma warning(pop)
#endif

struct IblPush
{
    float4* irradiance;       // projectSh: the nine coefficients
    uint output;              // the face being written, in gIblOutput
    uint source;              // downsampleFace: the same face one level up (2D); else the environment (a cube with its mips)
    uint samplerIndex;        // linear with mips, clamped
    uint face;
    uint size;                // of the face written; projectSh: the side of the faces summed over
    uint sourceSize;          // of the environment's first level
    uint sampleCount;
    float roughness;
    float lod;                // projectSh: the environment's level whose faces are `size`
    uint unused;
};
[[vk::push_constant]] ConstantBuffer<IblPush> push PUSH_SLOT;

[shader("compute")] [numthreads(8, 8, 1)]
void downsampleFace(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= push.size || id.y >= push.size)
        return;

    int2 from = int2(id.xy) * 2;
    float4 sum = gTextures[push.source].Load(int3(from, 0))
        + gTextures[push.source].Load(int3(from + int2(1, 0), 0))
        + gTextures[push.source].Load(int3(from + int2(0, 1), 0))
        + gTextures[push.source].Load(int3(from + int2(1, 1), 0));
    gIblOutput[push.output][id.xy] = sum * 0.25;
}

// One face of one mip of the prefiltered environment: the radiance a GGX lobe of this roughness sees around a direction, with the view along the normal (the split-sum approximation).
[shader("compute")] [numthreads(8, 8, 1)]
void prefilterFace(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= push.size || id.y >= push.size)
        return;

    float3 N = texelDirection(push.face, id.xy, push.size);
    if (push.roughness <= 0.0)
    {
        // A mirror sees the environment itself, from the level that matches this face's texels.
        float lod = max(log2(float(push.sourceSize) / float(push.size)), 0.0);
        gIblOutput[push.output][id.xy] = float4(gCubes[push.source].SampleLevel(gSamplers[push.samplerIndex], N, lod).rgb, 1.0);
        return;
    }

    float alpha = max(push.roughness * push.roughness, BSDF_MIN_ALPHA);
    float3 up = abs(N.z) < 0.999 ? float3(0.0, 0.0, 1.0) : float3(1.0, 0.0, 0.0);
    float3 tangent = normalize(cross(up, N));
    float3 bitangent = cross(N, tangent);
    float texelSolidAngle = 4.0 * PI / (6.0 * float(push.sourceSize) * float(push.sourceSize));

    float3 sum = float3(0.0, 0.0, 0.0);
    float weight = 0.0;
    for (uint i = 0; i < push.sampleCount; i++)
    {
        float2 xi = float2((float(i) + 0.5) / float(push.sampleCount), float(reversebits(i)) * 2.3283064365386963e-10);
        float3 h = bsdfImportanceSampleGgx(xi, alpha);
        float3 H = tangent * h.x + bitangent * h.y + N * h.z;
        float3 L = 2.0 * h.z * H - N;                 // V = N, so VoH = NoH = h.z
        float NoL = dot(N, L);
        if (NoL <= 0.0)
            continue;

        // The pdf of L is D NoH / (4 VoH) = D / 4: the sample reads the level whose texels cover about the solid angle it stands for (IblMath.SampleLod).
        float pdf = bsdfDistributionGgx(h.z, alpha) * 0.25;
        float sampleSolidAngle = 1.0 / (float(push.sampleCount) * max(pdf, 1e-6));
        float lod = max(0.5 * log2(sampleSolidAngle / texelSolidAngle) + 1.0, 0.0);
        sum += gCubes[push.source].SampleLevel(gSamplers[push.samplerIndex], L, lod).rgb * NoL;
        weight += NoL;
    }

    gIblOutput[push.output][id.xy] = float4(sum / max(weight, 1e-6), 1.0);
}

static const uint SH_THREADS = 64;
groupshared float3 gSh[SH_THREADS * 9];

// The irradiance over pi as nine coefficients (IblMath.ProjectSh): every texel of one level of the environment, weighted by its solid angle and projected on the basis; the threads sum their
// share, then thread 0 adds the sums and convolves with the cosine lobe.
[shader("compute")] [numthreads(SH_THREADS, 1, 1)]
void projectSh(uint index : SV_GroupIndex)
{
    float3 sum[9];
    for (uint i = 0; i < 9; i++)
        sum[i] = float3(0.0, 0.0, 0.0);

    uint size = push.size;
    uint count = 6 * size * size;
    for (uint t = index; t < count; t += SH_THREADS)
    {
        uint face = t / (size * size);
        uint2 texel = uint2(t % size, (t / size) % size);
        float2 st = (float2(texel) + 0.5) / float(size) * 2.0 - 1.0;
        float distance2 = 1.0 + dot(st, st);
        // The texel's solid angle: its area on the face (4 / size^2) over the cube of its distance.
        float solidAngle = 4.0 / (float(size) * float(size) * distance2 * sqrt(distance2));
        float3 direction = normalize(cubeDirection(face, st.x, st.y));
        float3 light = gCubes[push.source].SampleLevel(gSamplers[push.samplerIndex], direction, push.lod).rgb * solidAngle;
        float basis[9];
        shBasis(direction, basis);
        for (uint i = 0; i < 9; i++)
            sum[i] += light * basis[i];
    }

    for (uint i = 0; i < 9; i++)
        gSh[index * 9 + i] = sum[i];

    GroupMemoryBarrierWithGroupSync();
    if (index != 0)
        return;

    for (uint i = 0; i < 9; i++)
    {
        float3 total = float3(0.0, 0.0, 0.0);
        for (uint thread = 0; thread < SH_THREADS; thread++)
            total += gSh[thread * 9 + i];

        float cosineFactor = i == 0 ? 1.0 : (i < 4 ? 2.0 / 3.0 : 0.25);
        push.irradiance[i] = float4(total * cosineFactor, 0.0);
    }
}
