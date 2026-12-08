// Reading an environment: which way a cube's faces look, the prefiltered radiance by roughness and the irradiance from its nine spherical harmonic coefficients. Weft.Rendering/IblMath.cs is
// the twin on the CPU.
#pragma once

#include "common.slang"

// The direction through the point (s, t) of a face, each -1 to 1, faces in the GPU's order (CubeMap.Direction).
float3 cubeDirection(uint face, float s, float t)
{
    switch (face)
    {
    case 0: return float3(1.0, -t, -s);
    case 1: return float3(-1.0, -t, s);
    case 2: return float3(s, 1.0, t);
    case 3: return float3(s, -1.0, -t);
    case 4: return float3(s, -t, 1.0);
    default: return float3(-s, -t, -1.0);
    }
}

float3 texelDirection(uint face, uint2 texel, uint size)
{
    float2 st = (float2(texel) + 0.5) / float(size) * 2.0 - 1.0;
    return normalize(cubeDirection(face, st.x, st.y));
}

void shBasis(float3 n, out float basis[9])
{
    basis[0] = 0.282095;
    basis[1] = 0.488603 * n.y;
    basis[2] = 0.488603 * n.z;
    basis[3] = 0.488603 * n.x;
    basis[4] = 1.092548 * n.x * n.y;
    basis[5] = 1.092548 * n.y * n.z;
    basis[6] = 0.315392 * (3.0 * n.z * n.z - 1.0);
    basis[7] = 1.092548 * n.x * n.z;
    basis[8] = 0.546274 * (n.x * n.x - n.y * n.y);
}

// A world direction in the environment's own frame: the environment is turned about +Y by the angle whose cosine and sine are given, so a lookup turns the other way.
float3 environmentDirection(FrameData* frame, float3 direction)
{
    float c = frame->environmentRotation.x;
    float s = frame->environmentRotation.y;
    return float3(direction.x * c - direction.z * s, direction.y, direction.x * s + direction.z * c);
}

// The irradiance over pi on a surface facing n: for a uniform environment, its radiance (IblMath.EvaluateSh).
float3 environmentIrradiance(FrameData* frame, float3 n)
{
    float basis[9];
    shBasis(environmentDirection(frame, n), basis);
    float3 sum = float3(0.0, 0.0, 0.0);
    for (uint i = 0; i < 9; i++)
        sum += frame->irradiance[i].rgb * basis[i];

    return max(sum, float3(0.0, 0.0, 0.0)) * frame->environmentScale.rgb;
}

// What a surface of this roughness sees in the direction it mostly reflects: the prefiltered mip for the roughness (IblMath.MipForRoughness).
float3 environmentRadiance(FrameData* frame, float3 direction, float roughness)
{
    float mip = saturate(roughness) * float(frame->environment.z - 1);
    return gCubes[frame->environment.x].SampleLevel(gSamplers[frame->environment.y], environmentDirection(frame, direction), mip).rgb * frame->environmentScale.rgb;
}
