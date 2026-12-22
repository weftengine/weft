// What the two ambient occlusion passes (gtao.slang, rt_ao.slang) share: the AO image they write and the reading of the depth buffer, the view-space position of a pixel and the normal of its surface reconstructed from
// the depth around it. Included after the pass's own `push` is declared: it must have `frame` (the frame's data), `depth` (the bindless index of the sampled depth), `width` and `height`.
#pragma once

#ifdef WEFT_METAL
#define gGtaoOutput gStorage
#else
[[vk::binding(2, 0)]] [format("rgba8")] RWTexture2D<float4> gGtaoOutput[256];
#endif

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
