// The directions a probe's rays have (Docs/engine/graphics/gi.md): a spherical Fibonacci set of the volume's rays-per-probe points, turned by a random rotation that changes every frame and is the same for all the probes of
// the frame. The trace and the blend passes both need them (the blend weighs each ray by how close its direction is to a texel's), so both ask the same functions, with the same frame number.
#pragma once

static const float GI_PI = 3.14159265358979;

uint giHash(uint v)
{
    v ^= v >> 16u;
    v *= 0x7feb352du;
    v ^= v >> 15u;
    v *= 0x846ca68bu;
    v ^= v >> 16u;
    return v;
}

// A number in [0, 1) from two integers.
float giHashUnit(uint a, uint b)
{
    return float(giHash(a * 0x9E3779B1u + giHash(b)) >> 8u) * (1.0 / 16777216.0);
}

// The i-th of n points that are evenly spread over the sphere (the golden angle about the axis, the height by the index).
float3 giSphericalFibonacci(uint i, uint n)
{
    float phi = 2.0 * GI_PI * frac(float(i) * 0.6180339887498949);
    float cosTheta = 1.0 - (2.0 * float(i) + 1.0) / float(n);
    float sinTheta = sqrt(saturate(1.0 - cosTheta * cosTheta));
    return float3(cos(phi) * sinTheta, sin(phi) * sinTheta, cosTheta);
}

// A rotation of the frame, as a unit quaternion (x, y, z, w) uniform over the rotations (Shoemake's), from the frame's number.
float4 giFrameRotation(uint frameIndex)
{
    float u1 = giHashUnit(frameIndex, 1u);
    float a = sqrt(1.0 - u1);
    float b = sqrt(u1);
    float t2 = 2.0 * GI_PI * giHashUnit(frameIndex, 2u);
    float t3 = 2.0 * GI_PI * giHashUnit(frameIndex, 3u);
    return float4(a * sin(t2), a * cos(t2), b * sin(t3), b * cos(t3));
}

float3 giRotate(float4 q, float3 v)
{
    float3 t = 2.0 * cross(q.xyz, v);
    return v + q.w * t + cross(q.xyz, t);
}

// The direction of ray `ray` of `rays`, with the rotation of the frame (giFrameRotation).
float3 giRayDirection(uint ray, uint rays, float4 rotation)
{
    return giRotate(rotation, giSphericalFibonacci(ray, rays));
}
