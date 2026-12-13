// Shadow map evaluation for directional cascades (2D array) and local spot/point shadow atlas (2D).
// Depth uses reverse-Z: closer to light is larger depth, so a fragment is lit when storedDepth <= refDepth.
#pragma once

#include "common.slang"

void bsplineWeights(float f, out float w0, out float w1, out float w2)
{
    float a = 0.5 - f;
    float b = 0.5 + f;
    w0 = 0.5 * a * a;
    w1 = 0.75 - f * f;
    w2 = 0.5 * b * b;
}

float sampleShadowArrayPcf(uint mapIndex, float2 uv, uint cascade, float refDepth, float invSize)
{
    float size = round(1.0 / invSize);
    int maxCoord = int(size) - 1;
    float2 p = uv * size;
    int2 c = int2(floor(p));
    float2 f = p - float2(c) - 0.5;

    float wx0, wx1, wx2;
    float wy0, wy1, wy2;
    bsplineWeights(f.x, wx0, wx1, wx2);
    bsplineWeights(f.y, wy0, wy1, wy2);
    float wx[3] = { wx0, wx1, wx2 };
    float wy[3] = { wy0, wy1, wy2 };

    float sum = 0.0;
    [unroll]
    for (int dy = -1; dy <= 1; dy++)
    {
        int y = clamp(c.y + dy, 0, maxCoord);
        float rowWeight = wy[dy + 1];
        [unroll]
        for (int dx = -1; dx <= 1; dx++)
        {
            int x = clamp(c.x + dx, 0, maxCoord);
            float d = gArrays[mapIndex].Load(int4(x, y, int(cascade), 0)).x;
            float vis = d <= refDepth ? 1.0 : 0.0;
            sum += (wx[dx + 1] * rowWeight) * vis;
        }
    }

    return sum;
}

float sampleShadow2DPcf(uint mapIndex, float2 atlasUv, float4 atlasRect, float refDepth, float invAtlasSize)
{
    float atlasSize = round(1.0 / invAtlasSize);
    int2 tMin = int2(floor(atlasRect.xy * atlasSize + 0.5));
    int2 tMax = tMin + int2(floor(atlasRect.zw * atlasSize + 0.5)) - int2(1, 1);

    float2 p = atlasUv * atlasSize;
    int2 c = int2(floor(p));
    float2 f = p - float2(c) - 0.5;

    float wx0, wx1, wx2;
    float wy0, wy1, wy2;
    bsplineWeights(f.x, wx0, wx1, wx2);
    bsplineWeights(f.y, wy0, wy1, wy2);
    float wx[3] = { wx0, wx1, wx2 };
    float wy[3] = { wy0, wy1, wy2 };

    float sum = 0.0;
    [unroll]
    for (int dy = -1; dy <= 1; dy++)
    {
        int y = clamp(c.y + dy, tMin.y, tMax.y);
        float rowWeight = wy[dy + 1];
        [unroll]
        for (int dx = -1; dx <= 1; dx++)
        {
            int x = clamp(c.x + dx, tMin.x, tMax.x);
            float d = gTextures[mapIndex].Load(int3(x, y, 0)).x;
            float vis = d <= refDepth ? 1.0 : 0.0;
            sum += (wx[dx + 1] * rowWeight) * vis;
        }
    }

    return sum;
}

float sampleDirectionalCascade(FrameData* frame, uint cascadeIndex, float3 worldPos, float3 geometricNormal, float sinAngle, out bool valid)
{
    ShadowCascade cascade = frame->shadowCascades[cascadeIndex];
    float offsetAmount = cascade.params.y * cascade.params.z * (0.25 + 0.75 * sinAngle);
    float3 biasedWorld = worldPos + geometricNormal * offsetAmount;

    float4 clip = mul(float4(biasedWorld, 1.0), cascade.viewProj);
    float2 uv = clip.xy * 0.5 + 0.5;
    float invSize = frame->shadowParams.x;
    float margin = 0.5 * invSize;
    if (uv.x <= margin || uv.x >= 1.0 - margin || uv.y <= margin || uv.y >= 1.0 - margin || clip.z <= 0.0 || clip.z >= 1.0)
    {
        valid = false;
        return 1.0;
    }

    valid = true;
    float refDepth = saturate(clip.z + cascade.params.w);
    return sampleShadowArrayPcf(frame->shadowMaps.x, uv, cascadeIndex, refDepth, invSize);
}

// Evaluates directional sun shadow visibility [0..1] using 4 stabilized cascades with smooth transition blending and far fade.
float evaluateSunShadow(FrameData* frame, float3 worldPos, float3 geometricNormal, float3 toSun, float viewDepth, out uint chosenCascade)
{
    uint cascadeCount = frame->shadowMaps.w;
    chosenCascade = 0;
    if (cascadeCount == 0 || viewDepth > frame->shadowParams.z)
        return 1.0;

    for (uint i = 0; i < cascadeCount - 1; i++)
    {
        if (viewDepth > frame->shadowCascades[i].params.x)
            chosenCascade = i + 1;
    }

    float NoL = saturate(dot(geometricNormal, toSun));
    float sinAngle = sqrt(saturate(1.0 - NoL * NoL));

    bool valid = false;
    float shadow = sampleDirectionalCascade(frame, chosenCascade, worldPos, geometricNormal, sinAngle, valid);

    // Blend the last 10% of each cascade smoothly into the next cascade.
    if (chosenCascade + 1 < cascadeCount)
    {
        float prevSplit = chosenCascade == 0 ? 0.0 : frame->shadowCascades[chosenCascade - 1].params.x;
        float nextSplit = frame->shadowCascades[chosenCascade].params.x;
        float blendStart = lerp(prevSplit, nextSplit, 0.9);
        if (viewDepth > blendStart)
        {
            bool nextValid = false;
            float nextShadow = sampleDirectionalCascade(frame, chosenCascade + 1, worldPos, geometricNormal, sinAngle, nextValid);
            if (nextValid)
            {
                float t = smoothstep(blendStart, nextSplit, viewDepth);
                shadow = valid ? lerp(shadow, nextShadow, t) : nextShadow;
            }
        }
    }

    // Fade out smoothly at the end of the directional shadow range.
    float fadeStart = frame->shadowParams.y;
    float fadeEnd = frame->shadowParams.z;
    if (viewDepth > fadeStart && fadeEnd > fadeStart)
    {
        float fade = smoothstep(fadeStart, fadeEnd, viewDepth);
        shadow = lerp(shadow, 1.0, fade);
    }

    return shadow;
}

// Evaluates local spot or point light shadow visibility [0..1] from the local shadow atlas.
float evaluateLocalShadow(FrameData* frame, Light light, float3 worldPos, float3 geometricNormal, float3 L, float distance)
{
    int baseIndex = int(round(light.spot.z));
    if (baseIndex < 0)
        return 1.0;

    LocalShadow baseShadow = frame->localShadows[baseIndex];
    float NoL = saturate(dot(geometricNormal, L));
    float sinAngle = sqrt(saturate(1.0 - NoL * NoL));
    float offsetAmount = max(distance, 0.05) * baseShadow.params.x * baseShadow.params.y * (0.25 + 0.75 * sinAngle);
    float3 biasedWorld = worldPos + geometricNormal * offsetAmount;

    uint tileIndex = uint(baseIndex);
    if (baseShadow.params.w > 0.5)
    {
        float3 d = biasedWorld - light.positionRadius.xyz;
        float3 ad = abs(d);
        uint face = 0;
        if (ad.x >= ad.y && ad.x >= ad.z)
            face = d.x >= 0.0 ? 0u : 1u;
        else if (ad.y >= ad.z)
            face = d.y >= 0.0 ? 2u : 3u;
        else
            face = d.z >= 0.0 ? 4u : 5u;

        tileIndex = uint(baseIndex) + face;
    }

    LocalShadow tile = frame->localShadows[tileIndex];
    float4 clip = mul(float4(biasedWorld, 1.0), tile.viewProj);
    if (clip.w <= 0.0)
        return 1.0;

    float3 ndc = clip.xyz / clip.w;
    if (ndc.z <= 0.0 || ndc.z >= 1.0 || abs(ndc.x) >= 1.0 || abs(ndc.y) >= 1.0)
        return 1.0;

    float2 localUv = ndc.xy * 0.5 + 0.5;
    float2 atlasUv = tile.atlasRect.xy + localUv * tile.atlasRect.zw;
    float refDepth = saturate(ndc.z + tile.params.z);
    return sampleShadow2DPcf(frame->shadowMaps.y, atlasUv, tile.atlasRect, refDepth, frame->shadowParams.w);
}

float3 cascadeDebugColor(uint cascade)
{
    if (cascade == 0)
        return float3(1.0, 0.2, 0.2);
    if (cascade == 1)
        return float3(0.2, 1.0, 0.2);
    if (cascade == 2)
        return float3(0.2, 0.4, 1.0);
    return float3(1.0, 0.9, 0.2);
}
