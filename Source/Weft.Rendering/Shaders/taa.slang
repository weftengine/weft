// Temporal Anti-Aliasing: camera-relative depth reprojection with 3x3 closest-depth velocity dilation,
// 5-tap Catmull-Rom bicubic history sampling, YCoCg variance clipping, and Karis luminance-weighted blending.
#include "common.slang"

#ifdef WEFT_METAL
#define gTaaOutput gStorage
#else
[[vk::binding(2, 0)]] [format("rgba16f")] RWTexture2D<float4> gTaaOutput[256];
#endif

struct TaaPush
{
    float4x4 prevViewProj;
    float4 cameraDelta;       // xyz: camera position delta (current - previous) in camera-relative units; w: blend factor
    FrameData* frame;
    uint currentTexture;
    uint historyTexture;
    uint depthTexture;
    uint outputStorage;
    uint debugCopyStorage;
    uint linearSampler;
    uint width;
    uint height;
    uint historyValid;
    uint unused0;
};
[[vk::push_constant]] ConstantBuffer<TaaPush> push PUSH_SLOT;

float3 taaSanitize(float3 color)
{
    float3 clean = float3(isnan(color.x) ? 0.0 : color.x, isnan(color.y) ? 0.0 : color.y, isnan(color.z) ? 0.0 : color.z);
    return clamp(clean, float3(0.0, 0.0, 0.0), float3(65504.0, 65504.0, 65504.0));
}

float3 rgbToYCoCg(float3 rgb)
{
    float y = 0.25 * rgb.r + 0.5 * rgb.g + 0.25 * rgb.b;
    float co = 0.5 * rgb.r - 0.5 * rgb.b;
    float cg = -0.25 * rgb.r + 0.5 * rgb.g - 0.25 * rgb.b;
    return float3(y, co, cg);
}

float3 yCoCgToRgb(float3 ycocg)
{
    float tmp = ycocg.x - ycocg.z;
    return float3(tmp + ycocg.y, ycocg.x + ycocg.z, tmp - ycocg.y);
}

float3 sampleHistoryCatmullRom(float2 uv, float2 texSize, float2 invSize)
{
    float2 samplePos = uv * texSize;
    float2 tc = floor(samplePos - 0.5) + 0.5;
    float2 f = samplePos - tc;
    float2 f2 = f * f;
    float2 f3 = f2 * f;

    float2 w0 = f2 - 0.5 * (f3 + f);
    float2 w1 = 1.5 * f3 - 2.5 * f2 + 1.0;
    float2 w3 = 0.5 * (f3 - f2);
    float2 w2 = 1.0 - w0 - w1 - w3;

    float2 w12 = w1 + w2;
    float2 tc0 = clamp((tc - 1.0) * invSize, invSize * 0.5, 1.0 - invSize * 0.5);
    float2 tc3 = clamp((tc + 2.0) * invSize, invSize * 0.5, 1.0 - invSize * 0.5);
    float2 tc12 = clamp((tc + w2 / max(w12, float2(1e-6, 1e-6))) * invSize, invSize * 0.5, 1.0 - invSize * 0.5);

    float wTop = w12.x * w0.y;
    float wLeft = w0.x * w12.y;
    float wCenter = w12.x * w12.y;
    float wRight = w3.x * w12.y;
    float wBottom = w12.x * w3.y;

    float3 cTop = taaSanitize(gTextures[push.historyTexture].SampleLevel(gSamplers[push.linearSampler], float2(tc12.x, tc0.y), 0).rgb);
    float3 cLeft = taaSanitize(gTextures[push.historyTexture].SampleLevel(gSamplers[push.linearSampler], float2(tc0.x, tc12.y), 0).rgb);
    float3 cCenter = taaSanitize(gTextures[push.historyTexture].SampleLevel(gSamplers[push.linearSampler], float2(tc12.x, tc12.y), 0).rgb);
    float3 cRight = taaSanitize(gTextures[push.historyTexture].SampleLevel(gSamplers[push.linearSampler], float2(tc3.x, tc12.y), 0).rgb);
    float3 cBottom = taaSanitize(gTextures[push.historyTexture].SampleLevel(gSamplers[push.linearSampler], float2(tc12.x, tc3.y), 0).rgb);

    float wSum = wTop + wLeft + wCenter + wRight + wBottom;
    float3 result = (cTop * wTop + cLeft * wLeft + cCenter * wCenter + cRight * wRight + cBottom * wBottom) / max(wSum, 1e-6);
    return max(result, float3(0.0, 0.0, 0.0));
}

[shader("compute")] [numthreads(8, 8, 1)]
void resolveTaa(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= push.width || id.y >= push.height)
        return;

    int2 pixel = int2(id.xy);
    float4 currentTexel = gTextures[push.currentTexture].Load(int3(pixel, 0));
    float3 current = taaSanitize(currentTexel.rgb);
    float outAlpha = currentTexel.a;

    if (push.historyValid == 0)
    {
        float4 initial = float4(current, outAlpha);
        gTaaOutput[push.outputStorage][id.xy] = initial;
        if (push.debugCopyStorage != 0)
            gTaaOutput[push.debugCopyStorage][id.xy] = initial;
        return;
    }

    float3 m1 = float3(0.0, 0.0, 0.0);
    float3 m2 = float3(0.0, 0.0, 0.0);
    int2 maxPixel = int2(int(push.width) - 1, int(push.height) - 1);
    float closestDepth = -1.0;
    int2 closestPixel = pixel;

    for (int dy = -1; dy <= 1; dy++)
    {
        for (int dx = -1; dx <= 1; dx++)
        {
            int2 p = clamp(pixel + int2(dx, dy), int2(0, 0), maxPixel);
            float3 s = taaSanitize(gTextures[push.currentTexture].Load(int3(p, 0)).rgb);
            float3 ycocg = rgbToYCoCg(s);
            m1 += ycocg;
            m2 += ycocg * ycocg;

            float d = gTextures[push.depthTexture].Load(int3(p, 0)).x;
            if (d > closestDepth)
            {
                closestDepth = d;
                closestPixel = p;
            }
        }
    }

    FrameData* frame = push.frame;
    float2 texSize = float2(push.width, push.height);
    float2 invSize = 1.0 / texSize;
    float2 currUv = (float2(pixel) + 0.5) * invSize;
    float2 closestUv = (float2(closestPixel) + 0.5) * invSize;
    float2 unjitteredNdc = closestUv * 2.0 - 1.0 - frame->jitter.xy;

    float4 prevClip;
    if (closestDepth > 0.0)
    {
        float viewDist = frame->clusterParams.x / closestDepth;
        float3 viewPos = float3(unjitteredNdc.x * viewDist / frame->projScale.x, unjitteredNdc.y * viewDist / frame->projScale.y, -viewDist);
        float3 relWorldCurr = mul(frame->view, float4(viewPos, 0.0)).xyz;
        float3 relWorldPrev = relWorldCurr + push.cameraDelta.xyz;
        prevClip = mul(float4(relWorldPrev, 1.0), push.prevViewProj);
    }
    else
    {
        float3 viewDir = float3(unjitteredNdc.x / frame->projScale.x, unjitteredNdc.y / frame->projScale.y, -1.0);
        float3 worldDir = mul(frame->view, float4(viewDir, 0.0)).xyz;
        prevClip = mul(float4(worldDir, 0.0), push.prevViewProj);
    }

    bool validReproj = prevClip.w > 1e-6;
    float2 prevUv = currUv;
    if (validReproj)
    {
        float2 prevUnjitteredNdc = prevClip.xy / prevClip.w;
        float2 prevClosestUv = (prevUnjitteredNdc + frame->jitter.xy) * 0.5 + 0.5;
        float2 velocityUv = closestUv - prevClosestUv;
        prevUv = currUv - velocityUv;
        validReproj = prevUv.x >= 0.0 && prevUv.x <= 1.0 && prevUv.y >= 0.0 && prevUv.y <= 1.0;
    }

    float3 resolved = current;
    if (validReproj)
    {
        float3 history = sampleHistoryCatmullRom(prevUv, texSize, invSize);
        float3 mu = m1 / 9.0;
        float3 sigma = sqrt(max(m2 / 9.0 - mu * mu, float3(0.0, 0.0, 0.0)));
        float3 boxMin = mu - 1.25 * sigma;
        float3 boxMax = mu + 1.25 * sigma;
        float3 historyYCoCg = clamp(rgbToYCoCg(history), boxMin, boxMax);
        float3 clampedHistory = max(yCoCgToRgb(historyYCoCg), float3(0.0, 0.0, 0.0));

        float lumaCurr = dot(current, float3(0.2126, 0.7152, 0.0722));
        float lumaHist = dot(clampedHistory, float3(0.2126, 0.7152, 0.0722));
        float wCurr = 1.0 / (1.0 + lumaCurr);
        float wHist = 1.0 / (1.0 + lumaHist);
        float alpha = clamp(push.cameraDelta.w, 0.01, 1.0);
        float denom = max(wCurr * alpha + wHist * (1.0 - alpha), 1e-6);
        resolved = taaSanitize((current * (wCurr * alpha) + clampedHistory * (wHist * (1.0 - alpha))) / denom);
    }

    float4 finalTexel = float4(resolved, outAlpha);
    gTaaOutput[push.outputStorage][id.xy] = finalTexel;
    if (push.debugCopyStorage != 0)
        gTaaOutput[push.debugCopyStorage][id.xy] = finalTexel;
}
