// Ray-traced shadows (Docs/engine/graphics/ray-tracing.md): the visibility of the sun and of the local lights from rays traced against the frame's top-level acceleration structure, in place of shadow maps. Included by
// forward.slang in its WEFT_RT variant, which is the one the renderer draws with when ray-traced shadows are on (the pipelines of the variant are made only on a device that can trace rays).
//
// Every ray is traced from the fragment shader (a ray query), one per pixel, light and sample. The direction (the sun's) or the point (a local light's) of a ray is picked from the light's size with a number that
// differs from pixel to pixel and from frame to frame (rtNoise2), so that the shadow's edge, which the rays at a pixel find or miss, is soft once the frames are averaged: by the temporal anti-aliasing, or by
// FrameData::rayShadows.y rays per pixel and light. Without either the picture is noisy where the light is not a point.
#pragma once

#include "rt.slang"

static const uint RT_SHADOW_SUN = 1;       // FrameData::rayShadows.z: the sun's shadow is traced
static const uint RT_SHADOW_LOCAL = 2;     // the shadow of every local light that casts one is traced

// The shadow rays of the opaque and masked surfaces; blended ones do not cast a shadow, as they do not in the shadow maps.
static const uint RT_SHADOW_MASK = RT_MASK_OPAQUE | RT_MASK_MASKED;

// Interleaved gradient noise: a cheap, well spread (blue-noise-like) value in [0, 1) for a pixel.
float rtGradientNoise(float2 pixel)
{
    return frac(52.9829189 * frac(dot(pixel, float2(0.06711056, 0.00583715))));
}

// A pair of numbers in [0, 1) for a ray: the pixel's gradient noise shifted along the R2 low-discrepancy sequence by the number of the sample (the frame's number times the rays per pixel, plus the ray's own),
// so that the pixels differ from each other and a pixel's samples over the frames cover the square evenly. `salt` makes the pairs of two lights differ.
float2 rtNoise2(uint2 pixel, uint sampleNumber, uint salt)
{
    float2 p = float2(pixel);
    float2 start = float2(rtGradientNoise(p + float(salt) * 5.588238), rtGradientNoise(p.yx + 17.0 + float(salt) * 3.1415927));
    // The steps of the sequence are whole numbers of 2^-32, which wrap by themselves: a float product would have nothing left after the point once a session has run for hours.
    uint2 step = sampleNumber * uint2(3242174889u, 2447445414u);
    return frac(start + float2(step >> 8) * (1.0 / 16777216.0));
}

// Two unit vectors that make a right-handed frame with `n` (Duff et al.'s branchless construction).
void rtBasis(float3 n, out float3 t, out float3 b)
{
    float s = n.z >= 0.0 ? 1.0 : -1.0;
    float a = -1.0 / (s + n.z);
    float c = n.x * n.y * a;
    t = float3(1.0 + s * n.x * n.x * a, s * c, -s * n.x);
    b = float3(c, s + n.y * n.y * a, -n.y);
}

// Where a ray starts for a surface point: moved off the surface along the side of the triangle that faces the light, by a distance that grows with the distance from the camera (a position is a float, relative to the camera, so
// it is that much less precise), so that the surface does not hide itself from the light (shadow acne). `faceNormal` is the triangle's own normal, not the interpolated one: a smooth normal on a coarse mesh leaves the
// triangle's plane, and a start offset along it can be under a neighbour.
float3 rtShadowOrigin(float3 position, float3 faceNormal, float viewDepth)
{
    float bias = 0.003 + 0.0004 * viewDepth;
    return position + faceNormal * bias;
}

// The sun's visibility at a point: the share of `rays` rays toward points of the sun's disc (a cone of half angle acos(cosRadius) around `toSun`) that nothing blocks.
float rtSunVisibility(FrameData* frame, uint2 pixel, float3 position, float3 faceNormal, float3 toSun, float viewDepth)
{
    uint rays = max(uint(frame->rayShadows.y), 1u);
    float cosRadius = frame->rayShadows.x;
    float3 t;
    float3 b;
    rtBasis(toSun, t, b);
    float3 origin = rtShadowOrigin(position, faceNormal, viewDepth);
    float lit = 0.0;
    for (uint i = 0; i < rays; i++)
    {
        float2 u = rtNoise2(pixel, frame->counts.z * rays + i, 0u);
        // A direction uniform in the cone's solid angle: its cosine uniform between cos(radius) and 1.
        float cosTheta = lerp(1.0, cosRadius, u.x);
        float sinTheta = sqrt(saturate(1.0 - cosTheta * cosTheta));
        float phi = 2.0 * PI * u.y;
        float3 direction = t * (sinTheta * cos(phi)) + b * (sinTheta * sin(phi)) + toSun * cosTheta;
        if (!traceAnyHit(frame->tlas, origin, direction, 0.0, 1.0e5, RT_SHADOW_MASK, (uint64_t)frame->instances))
            lit += 1.0;
    }

    return lit / float(rays);
}

// A local light's visibility at a point: the share of `rays` rays toward points of the light's source (a disc of the light's radius, `light.spot.w`, facing the point: the silhouette of a sphere) that nothing blocks. A
// light with no radius is a point: its one ray goes to its center. The ray ends a little before the light, so that a mesh the light sits on does not shadow it.
float rtLocalVisibility(FrameData* frame, uint2 pixel, uint lightIndex, float3 lightPosition, float sourceRadius, float3 position, float3 faceNormal, float3 toLight, float viewDepth)
{
    uint rays = sourceRadius > 0.0 ? max(uint(frame->rayShadows.y), 1u) : 1u;
    float3 origin = rtShadowOrigin(position, faceNormal, viewDepth);
    float3 t;
    float3 b;
    rtBasis(toLight, t, b);
    float lit = 0.0;
    for (uint i = 0; i < rays; i++)
    {
        float3 target = lightPosition;
        if (sourceRadius > 0.0)
        {
            float2 u = rtNoise2(pixel, frame->counts.z * rays + i, lightIndex + 1u);
            float radius = sourceRadius * sqrt(u.x);
            float phi = 2.0 * PI * u.y;
            target += t * (radius * cos(phi)) + b * (radius * sin(phi));
        }

        float3 span = target - origin;
        float distance = length(span);
        if (distance < 1e-4)
        {
            lit += 1.0;
            continue;
        }

        float3 direction = span / distance;
        float end = max(distance - max(0.01, distance * 1e-3), 0.0);
        if (!traceAnyHit(frame->tlas, origin, direction, 0.0, end, RT_SHADOW_MASK, (uint64_t)frame->instances))
            lit += 1.0;
    }

    return lit / float(rays);
}
