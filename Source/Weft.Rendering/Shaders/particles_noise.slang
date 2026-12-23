// The particles' curl noise (Docs/engine/graphics/particles.md): a divergence-free swirling field made from a vector potential of three gradient noises. It reads no resources, so a test can compile it into a shader of its
// own and measure it.
//
// The gradient noise is the lattice kind: every corner of a cell has a gradient (a vector from a hash of the corner's integer coordinates and the potential's number), the value at a point blends the corners' linear ramps
// with a quintic fade (which has zero first and second derivatives at the corners, so the field's own derivatives are continuous). The derivatives are worked out exactly along with the value, so the curl is exact, and
// being a curl of a field whose second derivatives are continuous, its divergence is zero everywhere (up to rounding).
//
// The lattice repeats every NOISE_PERIOD cells in each axis, which is what lets a world space field keep its precision: the emitter's anchor is reduced modulo the period on the CPU, in double precision, and what the
// shader adds to it is only the particle's offset from the anchor.
#pragma once

static const int NOISE_PERIOD = 256;

// A hash of 32 bits (an integer hash of two multiply-xorshift rounds): the lattice's gradients come from it.
uint noiseHash(uint x)
{
    x ^= x >> 16;
    x *= 0x7FEB352Du;
    x ^= x >> 15;
    x *= 0x846CA68Bu;
    x ^= x >> 16;
    return x;
}

// The gradient at a lattice corner of potential `channel`: three numbers from -1 to 1 from ten bits each of one hash.
float3 noiseGradient(int3 corner, uint channel)
{
    uint h = noiseHash(uint(corner.x & (NOISE_PERIOD - 1)) + 0x9E3779B9u * (channel + 1u));
    h = noiseHash(h ^ (uint(corner.y & (NOISE_PERIOD - 1)) + 0x85EBCA6Bu));
    h = noiseHash(h ^ (uint(corner.z & (NOISE_PERIOD - 1)) * 0xC2B2AE35u + 0x27D4EB2Fu));
    return float3(float(h & 1023u), float((h >> 10) & 1023u), float((h >> 20) & 1023u)) * (2.0 / 1023.0) - 1.0;
}

float noiseFade(float t)
{
    return t * t * t * (t * (t * 6.0 - 15.0) + 10.0);
}

float noiseFadeSlope(float t)
{
    float u = t * (1.0 - t);
    return 30.0 * u * u;
}

// The gradients (derivatives with respect to the point, in cells) of the three potentials at `p`, in the rows of the result: row c is the gradient of potential c.
float3x3 noisePotentialGradients(float3 p)
{
    float3 base = floor(p);
    float3 f = p - base;
    int3 cell = int3(base);
    float3 fade = float3(noiseFade(f.x), noiseFade(f.y), noiseFade(f.z));
    float3 slope = float3(noiseFadeSlope(f.x), noiseFadeSlope(f.y), noiseFadeSlope(f.z));

    float3 gradient0 = float3(0.0, 0.0, 0.0);
    float3 gradient1 = float3(0.0, 0.0, 0.0);
    float3 gradient2 = float3(0.0, 0.0, 0.0);
    [ForceUnroll]
    for (uint i = 0; i < 8; i++)
    {
        int3 offset = int3(int(i & 1u), int((i >> 1) & 1u), int((i >> 2) & 1u));
        float3 d = f - float3(offset);
        // The weight of this corner: the product of the fades (1 - fade on the near side of an axis), and its derivative along each axis.
        float3 near = float3(offset.x == 1 ? fade.x : 1.0 - fade.x, offset.y == 1 ? fade.y : 1.0 - fade.y, offset.z == 1 ? fade.z : 1.0 - fade.z);
        float3 nearSlope = float3(offset.x == 1 ? slope.x : -slope.x, offset.y == 1 ? slope.y : -slope.y, offset.z == 1 ? slope.z : -slope.z);
        float weight = near.x * near.y * near.z;
        float3 weightGradient = float3(nearSlope.x * near.y * near.z, near.x * nearSlope.y * near.z, near.x * near.y * nearSlope.z);

        float3 g0 = noiseGradient(cell + offset, 0u);
        float3 g1 = noiseGradient(cell + offset, 1u);
        float3 g2 = noiseGradient(cell + offset, 2u);
        // value = weight * dot(g, d); its gradient = weightGradient * dot(g, d) + weight * g.
        gradient0 += weightGradient * dot(g0, d) + weight * g0;
        gradient1 += weightGradient * dot(g1, d) + weight * g1;
        gradient2 += weightGradient * dot(g2, d) + weight * g2;
    }

    return float3x3(gradient0, gradient1, gradient2);
}

// The curl of the vector potential (noise 0, noise 1, noise 2) at `p`, in cells: a vector whose divergence is zero, about 1 long on average (a particle that follows it swirls and does not gather or thin out).
float3 curlNoise(float3 p)
{
    float3x3 g = noisePotentialGradients(p);
    // curl(psi) = (dpsi_z/dy - dpsi_y/dz, dpsi_x/dz - dpsi_z/dx, dpsi_y/dx - dpsi_x/dy), with psi_c's gradient in row c.
    return float3(g[2][1] - g[1][2], g[0][2] - g[2][0], g[1][0] - g[0][1]);
}
