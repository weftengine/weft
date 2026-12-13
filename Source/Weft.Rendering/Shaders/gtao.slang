// Ground-Truth Ambient Occlusion (Jimenez et al. 2016) and bilateral depth-aware spatial denoise.
// Reconstructs view-space position and normals directly from the reverse-Z depth buffer (near / max(d, 1e-6)),
// marches 3 horizon slice pairs per pixel with interleaved gradient noise, and filters across a 3x3 depth-preserving kernel.
#include "common.slang"

#ifdef WEFT_METAL
#define gGtaoOutput gStorage
#else
[[vk::binding(2, 0)]] [format("rgba8")] RWTexture2D<float4> gGtaoOutput[256];
#endif

struct GtaoPush
{
    FrameData* frame;
    uint depth;
    uint input;
    uint output;
    uint width;
    uint height;
    uint frameIndex;
    float radius;
    float strength;
};
[[vk::push_constant]] ConstantBuffer<GtaoPush> push PUSH_SLOT;

static const uint GTAO_SLICES = 3;
static const uint GTAO_STEPS = 4;

float loadDepth(int2 pixel)
{
    int2 clamped = clamp(pixel, int2(0, 0), int2(int(push.width) - 1, int(push.height) - 1));
    return gTextures[push.depth].Load(int3(clamped, 0)).x;
}

float loadDepthOrZero(int2 pixel)
{
    if (pixel.x < 0 || pixel.y < 0 || pixel.x >= int(push.width) || pixel.y >= int(push.height))
        return 0.0;
    return gTextures[push.depth].Load(int3(pixel, 0)).x;
}

float3 reconstructViewPosition(int2 pixel, float depth)
{
    FrameData* frame = push.frame;
    float2 uv = (float2(pixel) + 0.5) * frame->screen.zw;
    float2 ndc = uv * 2.0 - 1.0 - frame->jitter.xy;
    float viewDist = frame->clusterParams.x / max(depth, 1e-6);
    return float3(ndc.x * viewDist / frame->projScale.x, ndc.y * viewDist / frame->projScale.y, -viewDist);
}

float3 reconstructViewNormal(int2 pixel, float depthCenter, float3 posCenter)
{
    float dL = loadDepthOrZero(pixel + int2(-1, 0));
    float dR = loadDepthOrZero(pixel + int2(1, 0));
    float dU = loadDepthOrZero(pixel + int2(0, -1));
    float dD = loadDepthOrZero(pixel + int2(0, 1));

    float3 dPdx;
    if (dR > 0.0 && (dL <= 0.0 || abs(dR - depthCenter) < abs(depthCenter - dL)))
        dPdx = reconstructViewPosition(pixel + int2(1, 0), dR) - posCenter;
    else if (dL > 0.0)
        dPdx = posCenter - reconstructViewPosition(pixel + int2(-1, 0), dL);
    else
        dPdx = float3(1.0, 0.0, 0.0);

    float3 dPdy;
    if (dD > 0.0 && (dU <= 0.0 || abs(dD - depthCenter) < abs(depthCenter - dU)))
        dPdy = reconstructViewPosition(pixel + int2(0, 1), dD) - posCenter;
    else if (dU > 0.0)
        dPdy = posCenter - reconstructViewPosition(pixel + int2(0, -1), dU);
    else
        dPdy = float3(0.0, -1.0, 0.0);

    float3 crossN = cross(dPdy, dPdx);
    float len2 = dot(crossN, crossN);
    float3 V = normalize(-posCenter);
    if (!(len2 > 1e-18))
        return V;

    float3 N = crossN * rsqrt(len2);
    if (dot(N, V) < 0.0)
        N = -N;
    return N;
}

float interleavedGradientNoise(int2 pixel, uint frameIndex)
{
    float2 p = float2(pixel) + float2(float(frameIndex % 16) * 5.588238, float(frameIndex % 16) * 5.588238);
    return frac(52.9829189 * frac(dot(p, float2(0.06711056, 0.00583715))));
}

float gtaoIntegrateArc(float h, float n)
{
    return 0.25 * (-cos(2.0 * h - n) + cos(n) + 2.0 * h * sin(n));
}

[shader("compute")] [numthreads(8, 8, 1)]
void computeGtao(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= push.width || id.y >= push.height)
        return;

    int2 pixel = int2(id.xy);
    float centerDepth = loadDepth(pixel);
    if (centerDepth <= 0.0)
    {
        gGtaoOutput[push.output][id.xy] = float4(1.0, 1.0, 1.0, 1.0);
        return;
    }

    FrameData* frame = push.frame;
    float3 viewPos = reconstructViewPosition(pixel, centerDepth);
    float viewDist = -viewPos.z;
    float3 V = normalize(-viewPos);
    float3 N = reconstructViewNormal(pixel, centerDepth, viewPos);

    float worldRadius = max(push.radius, 0.05);
    float screenRadius = worldRadius * abs(frame->projScale.y) * 0.5 * float(push.height) / max(viewDist, 1e-4);
    if (screenRadius < 1.25)
    {
        gGtaoOutput[push.output][id.xy] = float4(1.0, 1.0, 1.0, 1.0);
        return;
    }

    float radiusFade = saturate(screenRadius - 1.25);
    screenRadius = min(screenRadius, 64.0);

    float noiseSlice = interleavedGradientNoise(pixel, push.frameIndex);
    float noiseStep = interleavedGradientNoise(pixel + int2(17, 31), push.frameIndex);

    float aoAccum = 0.0;
    float weightAccum = 0.0;
    for (uint s = 0; s < GTAO_SLICES; s++)
    {
        float phi = (float(s) + noiseSlice) * (PI / float(GTAO_SLICES));
        float2 screenDir = float2(cos(phi), sin(phi));
        float3 viewDir = float3(screenDir.x, -screenDir.y, 0.0);

        float3 planeNormal = normalize(cross(viewDir, V));
        float3 sliceTangent = cross(V, planeNormal);
        float3 projN = N - planeNormal * dot(N, planeNormal);
        float projNLen = length(projN);
        float3 projNDir = projNLen > 1e-5 ? (projN / projNLen) : V;

        float cosN = clamp(dot(projNDir, V), 0.0, 1.0);
        float sinN = dot(projNDir, sliceTangent);
        float n = atan2(sinN, cosN);

        float h1Max = max(n + PI * 0.5, 0.0);
        float h2Max = max(PI * 0.5 - n, 0.0);
        float h1 = h1Max;
        float h2 = h2Max;

        for (uint stepIdx = 0; stepIdx < GTAO_STEPS; stepIdx++)
        {
            float t = (float(stepIdx) + 0.25 + 0.5 * noiseStep) / float(GTAO_STEPS);
            float pixelStep = max(t * t * screenRadius, 1.0);
            int2 offset = int2(round(screenDir * pixelStep));
            if (offset.x == 0 && offset.y == 0)
                offset = int2(screenDir.x >= 0.0 ? 1 : -1, 0);

            int2 p1 = pixel + offset;
            if (p1.x >= 0 && p1.y >= 0 && p1.x < int(push.width) && p1.y < int(push.height))
            {
                float d1 = gTextures[push.depth].Load(int3(p1, 0)).x;
                if (d1 > 0.0)
                {
                    float3 ds1 = reconstructViewPosition(p1, d1) - viewPos;
                    float dist1 = length(ds1);
                    if (dist1 > 1e-4 && dist1 < worldRadius)
                    {
                        float w1 = saturate((worldRadius - dist1) / (worldRadius * 0.35 + 1e-4));
                        float angle1 = clamp(acos(clamp(dot(ds1 / dist1, V), -1.0, 1.0)) + 0.015, 0.0, h1Max);
                        h1 = min(h1, lerp(h1Max, angle1, w1));
                    }
                }
            }

            int2 p2 = pixel - offset;
            if (p2.x >= 0 && p2.y >= 0 && p2.x < int(push.width) && p2.y < int(push.height))
            {
                float d2 = gTextures[push.depth].Load(int3(p2, 0)).x;
                if (d2 > 0.0)
                {
                    float3 ds2 = reconstructViewPosition(p2, d2) - viewPos;
                    float dist2 = length(ds2);
                    if (dist2 > 1e-4 && dist2 < worldRadius)
                    {
                        float w2 = saturate((worldRadius - dist2) / (worldRadius * 0.35 + 1e-4));
                        float angle2 = clamp(acos(clamp(dot(ds2 / dist2, V), -1.0, 1.0)) + 0.015, 0.0, h2Max);
                        h2 = min(h2, lerp(h2Max, angle2, w2));
                    }
                }
            }
        }

        h1 = clamp(h1, 0.0, h1Max);
        h2 = clamp(h2, 0.0, h2Max);
        aoAccum += projNLen * (gtaoIntegrateArc(h1, n) + gtaoIntegrateArc(h2, -n));
        weightAccum += projNLen * (gtaoIntegrateArc(h1Max, n) + gtaoIntegrateArc(h2Max, -n));
    }

    float rawAo = weightAccum > 1e-5 ? saturate(aoAccum / weightAccum) : 1.0;
    float ao = lerp(1.0, pow(max(rawAo, 1e-4), max(push.strength, 0.0)), radiusFade);
    gGtaoOutput[push.output][id.xy] = float4(ao, ao, ao, 1.0);
}

[shader("compute")] [numthreads(8, 8, 1)]
void denoiseGtao(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= push.width || id.y >= push.height)
        return;

    int2 pixel = int2(id.xy);
    float centerDepth = loadDepth(pixel);
    float centerAo = gTextures[push.input].Load(int3(pixel, 0)).r;
    if (centerDepth <= 0.0)
    {
        gGtaoOutput[push.output][id.xy] = float4(1.0, 1.0, 1.0, 1.0);
        return;
    }

    float near = push.frame->clusterParams.x;
    float centerDist = near / max(centerDepth, 1e-6);
    float sum = 0.0;
    float weightSum = 0.0;

    for (int dy = -1; dy <= 1; dy++)
    {
        for (int dx = -1; dx <= 1; dx++)
        {
            int2 p = clamp(pixel + int2(dx, dy), int2(0, 0), int2(int(push.width) - 1, int(push.height) - 1));
            float d = gTextures[push.depth].Load(int3(p, 0)).x;
            if (d <= 0.0)
                continue;

            float dist = near / max(d, 1e-6);
            float relDiff = abs(dist - centerDist) / max(centerDist * 0.05, 0.02);
            float wDepth = exp(-relDiff * relDiff * 2.0);
            float wSpatial = (dx == 0 && dy == 0) ? 1.0 : ((dx == 0 || dy == 0) ? 0.75 : 0.5);
            float w = wDepth * wSpatial;
            sum += gTextures[push.input].Load(int3(p, 0)).r * w;
            weightSum += w;
        }
    }

    float filtered = weightSum > 1e-5 ? saturate(sum / weightSum) : centerAo;
    gGtaoOutput[push.output][id.xy] = float4(filtered, filtered, filtered, 1.0);
}
