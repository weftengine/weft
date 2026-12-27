// Linear-blend GPU compute skinning: transforms base vertices by up to 4 weighted joint matrices into a per-frame skinned vertex buffer.
#include "common.slang"

// Matches Weft.Content.Animation.SkinVertex (24 bytes): 4 uint16 joint indices packed into 2 uints + 4 float weights.
struct SkinVertex
{
    uint j01;
    uint j23;
    float w0;
    float w1;
    float w2;
    float w3;
};

// Matches GpuSkinningPush in GpuStructs.cs (48 bytes).
struct SkinningPush
{
    Vertex* sourceVertices;
    SkinVertex* skinVertices;
    float4x4* jointMatrices;
    Vertex* outputVertices;
    uint sourceOffset;
    uint outputOffset;
    uint vertexCount;
    uint jointCount;
};

[[vk::push_constant]] ConstantBuffer<SkinningPush> push PUSH_SLOT;

// Cofactor (adjugate transpose) of the upper-3x3 of M, so normals transform accurately even under non-uniform bone scaling.
float3x3 cofactor3x3(float4x4 m)
{
    float3 r0 = float3(m[0][0], m[0][1], m[0][2]);
    float3 r1 = float3(m[1][0], m[1][1], m[1][2]);
    float3 r2 = float3(m[2][0], m[2][1], m[2][2]);
    float turned = handedness(m); // the cofactors of a mirroring matrix point inward
    return float3x3(
        cross(r1, r2) * turned,
        cross(r2, r0) * turned,
        cross(r0, r1) * turned);
}

[shader("compute")]
[numthreads(64, 1, 1)]
void skinVertices(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= push.vertexCount)
        return;

    uint srcIdx = push.sourceOffset + id.x;
    Vertex v = push.sourceVertices[srcIdx];
    SkinVertex sv = push.skinVertices[srcIdx];

    float4x4 m = float4x4(
        1, 0, 0, 0,
        0, 1, 0, 0,
        0, 0, 1, 0,
        0, 0, 0, 1);

    float wSum = sv.w0 + sv.w1 + sv.w2 + sv.w3;
    if (push.jointCount > 0 && wSum > 1e-6)
    {
        uint maxJoint = push.jointCount - 1;
        uint j0 = min(sv.j01 & 0xFFFFu, maxJoint);
        uint j1 = min(sv.j01 >> 16, maxJoint);
        uint j2 = min(sv.j23 & 0xFFFFu, maxJoint);
        uint j3 = min(sv.j23 >> 16, maxJoint);

        m = push.jointMatrices[j0] * sv.w0
          + push.jointMatrices[j1] * sv.w1
          + push.jointMatrices[j2] * sv.w2
          + push.jointMatrices[j3] * sv.w3;
    }

    float3 pos = mul(float4(v.px, v.py, v.pz, 1.0), m).xyz;

    float3 nIn = float3(v.nx, v.ny, v.nz);
    float3 nRaw = mul(nIn, cofactor3x3(m));
    float nLenSq = dot(nRaw, nRaw);
    float3 nOut = nLenSq > 1e-24 ? nRaw * rsqrt(nLenSq) : nIn;

    float3 tIn = float3(v.tx, v.ty, v.tz);
    float3x3 m3 = float3x3(
        m[0][0], m[0][1], m[0][2],
        m[1][0], m[1][1], m[1][2],
        m[2][0], m[2][1], m[2][2]);
    float3 tRaw = mul(tIn, m3);
    tRaw -= nOut * dot(nOut, tRaw);
    float tLenSq = dot(tRaw, tRaw);
    float3 tOut = tLenSq > 1e-12 ? tRaw * rsqrt(tLenSq) : tIn;

    Vertex outV = v;
    outV.px = pos.x;
    outV.py = pos.y;
    outV.pz = pos.z;
    outV.nx = nOut.x;
    outV.ny = nOut.y;
    outV.nz = nOut.z;
    outV.tx = tOut.x;
    outV.ty = tOut.y;
    outV.tz = tOut.z;
    outV.tw = v.tw * handedness(m);
    push.outputVertices[push.outputOffset + id.x] = outV;
}
