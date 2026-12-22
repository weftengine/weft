// Global illumination from light probes (Docs/engine/graphics/gi.md): reading the probes of a volume. A GiVolume is a regular grid of probes; each probe keeps, in a tile of two atlases, the irradiance over pi that reaches it
// from every direction (an octahedral map of 8 by 8 texels, RGBA16F, stored to the power of 1 / 5) and the mean and the mean of the square of the distance to what it sees in every direction (16 by 16 texels, RG16F), the
// moments of the Chebyshev test that keeps a probe behind a wall from lighting a surface in front of it. Each tile has a border of one texel, which gi_borders.slang fills so that the sampler's bilinear filter finds the other
// side of the octahedron. The tiles are laid out in rows of GiVolumeRecord::counts.w tiles; probe (x, y, z) is the tile x + countX * (y + countY * z).
//
// giIrradiance is what forward.slang's diffuse ambient light becomes inside a volume: the eight probes around the point, weighed by the trilinear weight, by whether the probe is in front of the surface, and by whether the
// point is visible from the probe (Majercik et al., 2019). The result is the irradiance over pi, as environmentIrradiance's: what a white Lambertian surface that faces the point's normal sends back, in cd/m2 before the exposure.
#pragma once

#include "common.slang"

static const float GI_IRRADIANCE_GAMMA = 5.0;
static const uint GI_IRRADIANCE_TEXELS = 8;      // a probe's tile of the irradiance atlas, without its border (GiMath.IrradianceInterior)
static const uint GI_DISTANCE_TEXELS = 16;       // and of the distance atlas (GiMath.DistanceInterior)
static const uint GI_VOLUME_FIRST_SWEEP = 1;     // GiVolumeRecord::update.w: the probes have not all been updated since the volume was made or moved
static const uint GI_FRAME_NO_VISIBILITY = 1;    // FrameData::giCounts.y: the probes' distance moments are not used (a test)

// A probe's data (a float4 in the volume's probe buffer): xyz is the offset relocation gave it from its place in the grid, in metres, and w its state.
//   w == 0:  active.
//   w < 0:   active, and what its atlas tiles hold is not to be kept by the next blend (it was just made active again, or moved).
//   w >= 1:  inactive (inside geometry it cannot leave, or nothing near it to light): it is not traced, weighs nothing, and w - 1 counts its updates since, to look at it again (GI_RECHECK_UPDATES).
static const float GI_PROBE_FRESH = -1.0;
static const float GI_RECHECK_UPDATES = 16.0;    // GiMath.RecheckUpdates: an inactive probe is looked at again at its 16th update
static const uint GI_RECHECK_RAYS = 32;          // GiMath.RecheckRays
static const float GI_MAX_OFFSET = 0.45;         // GiMath.MaxOffsetSpacings
static const float GI_MIN_FRONT = 0.1;           // GiMath.MinFrontSpacings
static const float GI_BACKFACE_FRACTION = 0.25;  // GiMath.BackfaceFraction
static const float GI_FAR = 2.0;                 // GiMath.FarSpacings

float2 giSignNotZero(float2 v)
{
    return float2(v.x >= 0.0 ? 1.0 : -1.0, v.y >= 0.0 ? 1.0 : -1.0);
}

// A unit vector as a point of the square [-1, 1]^2: the octahedral map, whose lower hemisphere is folded out to the corners.
float2 giOctEncode(float3 n)
{
    float l1 = abs(n.x) + abs(n.y) + abs(n.z);
    float2 p = n.xy / max(l1, 1e-9);
    if (n.z < 0.0)
        p = (1.0 - abs(p.yx)) * giSignNotZero(p);

    return p;
}

float3 giOctDecode(float2 e)
{
    float3 v = float3(e.x, e.y, 1.0 - abs(e.x) - abs(e.y));
    if (v.z < 0.0)
        v.xy = (1.0 - abs(v.yx)) * giSignNotZero(v.xy);

    return normalize(v);
}

uint3 giProbeCoords(uint index, uint3 counts)
{
    uint plane = counts.x * counts.y;
    uint z = index / plane;
    uint rest = index - z * plane;
    uint y = rest / counts.x;
    return uint3(rest - y * counts.x, y, z);
}

uint giProbeIndex(uint3 cell, uint3 counts)
{
    return cell.x + counts.x * (cell.y + counts.y * cell.z);
}

// Where a probe is in the grid, relative to the camera (relocation moves it from there: giProbeData).
float3 giProbePosition(GiVolumeRecord volume, uint probe)
{
    return volume.origin.xyz + float3(giProbeCoords(probe, volume.counts.xyz)) * volume.origin.w;
}

// The device address of a volume's probe data.
uint64_t giProbeDataAddress(GiVolumeRecord volume)
{
    return (uint64_t)volume.misc.y | ((uint64_t)volume.misc.z << 32);
}

float4 giProbeData(GiVolumeRecord volume, uint probe)
{
    return ((float4*)giProbeDataAddress(volume))[probe];
}

void giSetProbeData(GiVolumeRecord volume, uint probe, float4 data)
{
    ((float4*)giProbeDataAddress(volume))[probe] = data;
}

// How many rays out of `rays` an inactive probe traces when it is looked at again: every `stride`-th.
uint giRecheckStride(uint rays)
{
    return max(rays / GI_RECHECK_RAYS, 1u);
}

// The first texel of a probe's tile (its border's corner) in an atlas whose tiles are `tile` texels wide.
uint2 giTileOrigin(uint probe, uint tilesAcross, uint tile)
{
    return uint2((probe % tilesAcross) * tile, (probe / tilesAcross) * tile);
}

// Where, in an atlas of `atlasSize` texels, the direction is in a probe's tile: the octahedral point stretched over the tile's interior, which starts one texel in (the interior's texel centers are at (i + 0.5) / interior).
float2 giAtlasUv(uint probe, uint tilesAcross, uint interior, float3 direction, uint2 atlasSize)
{
    float2 e = giOctEncode(direction) * 0.5 + 0.5;
    float2 texel = float2(giTileOrigin(probe, tilesAcross, interior + 2u)) + 1.0 + e * float(interior);
    return texel / float2(atlasSize);
}

// The octahedral coordinates (0 to 1) of a direction: the same for every probe of the volume, so the forward pass finds them once for the normal.
float2 giOctUv(float3 direction)
{
    return giOctEncode(direction) * 0.5 + 0.5;
}

// The irradiance over pi a probe holds for a normal whose octahedral coordinates are `oct` (the atlas stores it to the power of 1 / GI_IRRADIANCE_GAMMA, and the filter blends the stored values).
float3 giProbeIrradiance(GiVolumeRecord volume, uint probe, float2 oct)
{
    float2 texel = float2(giTileOrigin(probe, volume.counts.w, GI_IRRADIANCE_TEXELS + 2u)) + 1.0 + oct * float(GI_IRRADIANCE_TEXELS);
    float2 uv = texel / float2(volume.irradiance.zw);
    float3 stored = max(gTextures[volume.irradiance.x].SampleLevel(gSamplers[volume.misc.x], uv, 0.0).rgb, float3(0.0, 0.0, 0.0));
    float3 squared = stored * stored;
    return squared * squared * stored;   // the power of GI_IRRADIANCE_GAMMA
}

// The mean distance, and the mean of its square, from a probe to what it sees in a direction.
float2 giProbeDistance(GiVolumeRecord volume, uint probe, float3 direction)
{
    float2 uv = giAtlasUv(probe, volume.counts.w, GI_DISTANCE_TEXELS, direction, volume.distance.zw);
    return gTextures[volume.distance.x].SampleLevel(gSamplers[volume.misc.x], uv, 0.0).rg;
}

// The light of one volume at a point of a surface with the normal `N`, seen from the direction `V` (the unit vector to the viewer): the irradiance over pi in xyz, and in w how much of it counts: 1 inside the box
// the probes span, falling linearly to 0 over one spacing outside its faces, so that the volume's light fades into what is outside it (the environment's, or another volume's). It is also 0 where every probe around the point is inactive
// (nothing near it to be lit, or inside geometry): the point then has the light there is outside the volume.
float4 giVolumeIrradiance(FrameData* frame, uint index, float3 position, float3 N, float3 V)
{
    GiVolumeRecord volume = frame->giVolumes[index];
    float spacing = volume.origin.w;
    float3 counts = float3(volume.counts.xyz);
    float3 extent = (counts - 1.0) * spacing;
    float3 local = position - volume.origin.xyz;
    float3 inside = min(local, extent - local);
    // Full inside the box the probes span, and fading to nothing over one spacing outside its faces (the lookup below is clamped to the grid, so it extends the edge probes' light): a surface the volume is meant to light
    // may stand on a face. Fading inside the faces instead would give the surfaces there the open sky's light, and the probes' rays that hit them would carry it into the room.
    float edge = saturate(min(inside.x, min(inside.y, inside.z)) / spacing + 1.0);
    if (!(edge > 0.0))
        return float4(0.0, 0.0, 0.0, 0.0);

    // The point the probes are looked up from is moved off the surface, toward the side the surface faces and toward the viewer, so that a surface does not read the probes that are behind it.
    float3 biased = position + N * volume.params.x + V * volume.params.y;
    float3 grid = clamp((biased - volume.origin.xyz) / spacing, float3(0.0, 0.0, 0.0), counts - 1.0);
    float3 cell = min(floor(grid), counts - 2.0);
    float3 alpha = grid - cell;
    bool visibility = (frame->giCounts.y & GI_FRAME_NO_VISIBILITY) == 0;
    float2 oct = giOctUv(N);   // the normal's place in every probe's tile is the same

    // All the reads first: the probes' data, then the distance and the irradiance each probe holds, so that none waits for another.
    uint probes[8];
    float4 datas[8];
    float3 probePositions[8];
    float trilinears[8];
    [ForceUnroll]
    for (uint i = 0; i < 8; i++)
    {
        uint3 offset = uint3(i & 1u, (i >> 1u) & 1u, (i >> 2u) & 1u);
        float3 trilinear = lerp(1.0 - alpha, alpha, float3(offset));
        trilinears[i] = trilinear.x * trilinear.y * trilinear.z;
        uint3 probeCell = uint3(cell) + offset;
        probes[i] = giProbeIndex(probeCell, volume.counts.xyz);
        datas[i] = giProbeData(volume, probes[i]);
        // The probe is where relocation put it; the trilinear weights are those of the grid.
        probePositions[i] = volume.origin.xyz + float3(probeCell) * spacing + datas[i].xyz;
    }

    float3 sum = float3(0.0, 0.0, 0.0);
    float weightSum = 0.0;
    bool counted = false;
    [ForceUnroll]
    for (uint i = 0; i < 8; i++)
    {
        float3 probePosition = probePositions[i];
        // A probe behind the surface (seen from the point, on the side the normal does not face) counts less, smoothly.
        float3 toProbe = probePosition - position;
        float3 toProbeUnit = toProbe * rsqrt(max(dot(toProbe, toProbe), 1e-8));
        float facing = (dot(toProbeUnit, N) + 1.0) * 0.5;
        float weight = facing * facing + 0.2;

        // Chebyshev's bound on the probability that the point is not hidden from the probe: the probe saw its surroundings at a mean distance with a variance, and a point beyond the mean is visible with at most that probability.
        if (visibility)
        {
            float3 fromProbe = biased - probePosition;
            float distance = length(fromProbe);
            float2 moments = giProbeDistance(volume, probes[i], fromProbe / max(distance, 1e-6));
            if (distance > moments.x)
            {
                float variance = abs(moments.x * moments.x - moments.y);
                float gap = distance - moments.x;
                float chebyshev = variance / (variance + gap * gap + 1e-9);
                weight *= max(chebyshev * chebyshev * chebyshev, 0.0);
            }
        }

        // Weights that are small are made much smaller (the paper's 0.2): a probe that is almost certainly hiding must not light the point through a thin weight.
        weight = max(weight, 1e-6);
        if (weight < 0.2)
            weight *= weight * weight * (1.0 / 0.04);

        // A probe that is inactive, or that has no say at this point, has no weight.
        bool counts = datas[i].w < 1.0 && trilinears[i] > 0.0;
        weight = counts ? weight * trilinears[i] : 0.0;
        sum += giProbeIrradiance(volume, probes[i], oct) * weight;
        weightSum += weight;
        counted = counted || counts;
    }

    // Every probe around the point inactive: nothing to say (the light outside the volume is the point's). Probes that are all hiding the point leave it dark, as they always did.
    if (!counted)
        return float4(0.0, 0.0, 0.0, 0.0);

    float3 irradiance = weightSum > 1e-9 ? sum / weightSum : float3(0.0, 0.0, 0.0);
    return float4(irradiance, edge);
}

// The diffuse ambient light of a point: the irradiance over pi of the volumes the point is in, each one laid over the one before it (they are in the order of their priority, the lowest first), starting from `fallback`,
// the light there is without volumes (the environment's irradiance, or the hemisphere's colors). Where no volume reaches, it is `fallback` itself.
float3 giIrradiance(FrameData* frame, float3 position, float3 N, float3 V, float3 fallback)
{
    float3 result = fallback;
    for (uint i = 0; i < frame->giCounts.x; i++)
    {
        float4 light = giVolumeIrradiance(frame, i, position, N, V);
        if (light.w > 0.0)
            result = lerp(result, light.rgb, light.w);
    }

    return result;
}

// How much of the environment's specular light a point inside the volumes still sees: the luminance of the probes' irradiance over that of the open environment's (`fallback`, what giIrradiance started
// from), at most 1. The probes know what hides the sky from the point and the prefiltered environment does not, so a gallery under a roof would otherwise reflect a sky it cannot see; this scales the
// environment's specular light by the share of the diffuse light that is left (an approximation: the specular lobe looks one way, the irradiance is the whole hemisphere). Where no volume reaches it is 1.
float giSpecularScale(float3 probes, float3 fallback)
{
    float open = dot(fallback, float3(0.2126, 0.7152, 0.0722));
    if (!(open > 1e-6))
        return 1.0;

    return saturate(dot(probes, float3(0.2126, 0.7152, 0.0722)) / open);
}
