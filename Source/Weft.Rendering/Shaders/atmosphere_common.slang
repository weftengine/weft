// The Earth's atmosphere (Hillaire, "A Scalable and Production Ready Sky and Atmosphere Rendering Technique", 2020): what the air takes and scatters, the rays through it, and the mappings of the
// tables. Weft.Rendering/AtmosphereMath.cs is the twin on the CPU; Docs/manual/graphics/sky-and-ibl.md has the maths. Lengths are in km, altitudes above the ground, mu the cosine of an angle
// from straight up. Everything near the ground works with the altitude, not the radius: a radius of 6360 km in a float is only precise to half a metre.
#pragma once

#include "common.slang"

static const float ATMOSPHERE_GROUND = 6360.0;                       // the planet's radius
static const float ATMOSPHERE_HEIGHT = 100.0;                        // there is no air above this altitude
static const float3 RAYLEIGH_SCATTERING = float3(5.802e-3, 13.558e-3, 33.1e-3);
static const float RAYLEIGH_SCALE_HEIGHT = 8.0;
static const float MIE_SCATTERING = 3.996e-3;
static const float MIE_ABSORPTION = 4.40e-3;
static const float MIE_SCALE_HEIGHT = 1.2;
static const float MIE_G = 0.8;
static const float3 OZONE_ABSORPTION = float3(0.650e-3, 1.881e-3, 0.085e-3);
static const float OZONE_CENTRE = 25.0;
static const float OZONE_HALF_WIDTH = 15.0;
static const float SUN_ANGULAR_RADIUS = 0.004675;

static const uint TRANSMITTANCE_STEPS = 40;
static const uint2 TRANSMITTANCE_SIZE = uint2(256, 64);              // SkyRenderer.TransmittanceWidth and Height
static const uint MULTI_SCATTERING_SIZE = 32;
static const uint2 SKY_VIEW_SIZE = uint2(192, 108);

struct Medium
{
    float3 rayleighScattering;
    float mieScattering;
    float3 scattering;        // both
    float3 extinction;        // scattered and absorbed
};

Medium sampleMedium(float altitude)
{
    float rayleigh = exp(-altitude / RAYLEIGH_SCALE_HEIGHT);
    float mie = exp(-altitude / MIE_SCALE_HEIGHT);
    float ozone = max(0.0, 1.0 - abs(altitude - OZONE_CENTRE) / OZONE_HALF_WIDTH);
    Medium medium;
    medium.rayleighScattering = RAYLEIGH_SCATTERING * rayleigh;
    medium.mieScattering = MIE_SCATTERING * mie;
    medium.scattering = medium.rayleighScattering + medium.mieScattering;
    medium.extinction = medium.rayleighScattering + (MIE_SCATTERING + MIE_ABSORPTION) * mie + OZONE_ABSORPTION * ozone;
    return medium;
}

float rayleighPhase(float cosine)
{
    return 3.0 / (16.0 * PI) * (1.0 + cosine * cosine);
}

// Cornette and Shanks.
float miePhase(float cosine)
{
    float g2 = MIE_G * MIE_G;
    float denominator = max(1.0 + g2 - 2.0 * MIE_G * cosine, 1e-4);
    return 3.0 / (8.0 * PI) * (1.0 - g2) * (1.0 + cosine * cosine) / ((2.0 + g2) * denominator * sqrt(denominator));
}

float horizonTerm(float altitude)
{
    return altitude * (2.0 * ATMOSPHERE_GROUND + altitude);          // r^2 - R^2
}

float horizonCosine(float altitude)
{
    return -sqrt(horizonTerm(altitude)) / (ATMOSPHERE_GROUND + altitude);
}

bool hitsGround(float altitude, float mu)
{
    float r = ATMOSPHERE_GROUND + altitude;
    return mu < 0.0 && r * r * mu * mu - horizonTerm(altitude) >= 0.0;
}

float distanceToGround(float altitude, float mu)
{
    float r = ATMOSPHERE_GROUND + altitude;
    return max(0.0, -r * mu - sqrt(max(r * r * mu * mu - horizonTerm(altitude), 0.0)));
}

float distanceToTop(float altitude, float mu)
{
    float r = ATMOSPHERE_GROUND + altitude;
    float discriminant = r * r * mu * mu + (ATMOSPHERE_HEIGHT - altitude) * (2.0 * ATMOSPHERE_GROUND + ATMOSPHERE_HEIGHT + altitude);
    return max(0.0, -r * mu + sqrt(max(discriminant, 0.0)));
}

float altitudeAlong(float altitude, float mu, float distance)
{
    float r = ATMOSPHERE_GROUND + altitude;
    float squared = horizonTerm(altitude) + distance * distance + 2.0 * r * mu * distance;
    return squared / (sqrt(ATMOSPHERE_GROUND * ATMOSPHERE_GROUND + squared) + ATMOSPHERE_GROUND);
}

// A table's texel i of n holds the value i / (n - 1), so the coordinate is stretched to the texel centres.
float2 tableUv(float2 unit, float2 size)
{
    return (saturate(unit) * (size - 1.0) + 0.5) / size;
}

// ---- The transmittance table (Bruneton's mapping) ----------------------------------------------------------------------------------

float2 transmittanceUv(float altitude, float mu)
{
    float horizon = sqrt(horizonTerm(ATMOSPHERE_HEIGHT));
    float rho = sqrt(horizonTerm(altitude));
    float shortest = ATMOSPHERE_HEIGHT - altitude;
    float longest = rho + horizon;
    return float2(saturate((distanceToTop(altitude, mu) - shortest) / (longest - shortest)), saturate(rho / horizon));
}

void transmittanceRay(float2 uv, out float altitude, out float mu)
{
    float horizon = sqrt(horizonTerm(ATMOSPHERE_HEIGHT));
    float rho = horizon * uv.y;
    altitude = rho * rho / (sqrt(rho * rho + ATMOSPHERE_GROUND * ATMOSPHERE_GROUND) + ATMOSPHERE_GROUND);
    float shortest = ATMOSPHERE_HEIGHT - altitude;
    float longest = rho + horizon;
    float distance = shortest + uv.x * (longest - shortest);
    mu = distance <= 0.0 ? 1.0 : (horizon * horizon - rho * rho - distance * distance) / (2.0 * (ATMOSPHERE_GROUND + altitude) * distance);
    mu = clamp(mu, -1.0, 1.0);
}

float3 integrateTransmittance(float altitude, float mu)
{
    float length_ = distanceToTop(altitude, mu);
    float3 depth = float3(0.0, 0.0, 0.0);
    float from = 0.0;
    for (uint i = 0; i < TRANSMITTANCE_STEPS; i++)
    {
        float t = float(i + 1) / float(TRANSMITTANCE_STEPS);
        float to = length_ * t * t;                                  // shorter steps near the start, where the haze is
        depth += sampleMedium(altitudeAlong(altitude, mu, 0.5 * (from + to))).extinction * (to - from);
        from = to;
    }

    return exp(-depth);
}

// What the light of a ray at mu has left, as the table holds it (a ray under the horizon is read as one along it).
float3 sunDiskTransmittance(uint table, uint samplerIndex, float altitude, float mu)
{
    float2 uv = tableUv(transmittanceUv(altitude, max(mu, horizonCosine(altitude) + 1e-4)), float2(TRANSMITTANCE_SIZE));
    return gTextures[table].SampleLevel(gSamplers[samplerIndex], uv, 0).rgb;
}

// What the sun's light has left at an altitude, with the sun at mu: the table's value, times the part of the disk above the horizon (AtmosphereMath.SunlightAt).
float3 sunTransmittance(uint table, uint samplerIndex, float altitude, float mu)
{
    float horizon = horizonCosine(altitude);
    float sine = sin(SUN_ANGULAR_RADIUS);
    float visible = smoothstep(horizon - sine, horizon + sine, mu);
    if (visible <= 0.0)
        return float3(0.0, 0.0, 0.0);

    return sunDiskTransmittance(table, samplerIndex, altitude, mu) * visible;
}

// ---- The sky-view table ------------------------------------------------------------------------------------------------------------

// u: the angle around from the sun (dense near it); v: the angle from straight up, the horizon in the middle and most texels near it (AtmosphereMath.SkyViewUv).
float2 skyViewUv(float altitude, float zenithAngle, float azimuth)
{
    float horizon = acos(horizonCosine(altitude));
    float v = zenithAngle <= horizon
        ? 0.5 * (1.0 - sqrt(max(0.0, 1.0 - zenithAngle / horizon)))
        : 0.5 + 0.5 * sqrt(saturate((zenithAngle - horizon) / (PI - horizon)));
    return float2(sqrt(saturate(azimuth / PI)), v);
}

void skyViewDirection(float altitude, float2 uv, out float zenithAngle, out float azimuth)
{
    float horizon = acos(horizonCosine(altitude));
    if (uv.y <= 0.5)
    {
        float s = 1.0 - 2.0 * uv.y;
        zenithAngle = horizon * (1.0 - s * s);
    }
    else
    {
        float s = 2.0 * uv.y - 1.0;
        zenithAngle = horizon + s * s * (PI - horizon);
    }

    azimuth = uv.x * uv.x * PI;
}

// The sky seen in a world direction, for a sun of unit illuminance above the air (without the sun's disk).
float3 sampleSkyView(uint table, uint samplerIndex, float altitude, float3 direction, float3 toSun)
{
    float zenithAngle = acos(clamp(direction.y, -1.0, 1.0));
    float2 around = direction.xz;
    float2 sunAround = toSun.xz;
    float lengths = length(around) * length(sunAround);
    float azimuth = lengths > 1e-6 ? acos(clamp(dot(around, sunAround) / lengths, -1.0, 1.0)) : 0.0;
    float2 uv = tableUv(skyViewUv(altitude, zenithAngle, azimuth), float2(SKY_VIEW_SIZE));
    return gTextures[table].SampleLevel(gSamplers[samplerIndex], uv, 0).rgb;
}
