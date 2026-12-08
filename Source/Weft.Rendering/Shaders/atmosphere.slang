// The atmosphere's tables (Hillaire 2020): the transmittance of every ray to space, the light scattered more than once, the sky as the camera sees it, and the cube map of that sky the
// image-based lighting is made from. Everything is for a sun of unit illuminance above the air: the sun's colour and lux multiply when the result is read, so a change of them computes nothing.
// SkyRenderer.cs dispatches these.
#include "atmosphere_common.slang"
#include "environment.slang"

#ifdef WEFT_METAL
#define gSkyOutput gStorage
#else
#pragma warning(push)
#pragma warning(disable: 39001)
[[vk::binding(2, 0)]] [format("rgba16f")] RWTexture2D<float4> gSkyOutput[256];
#pragma warning(pop)
#endif

struct AtmospherePush
{
    uint output;              // the storage image, in gSkyOutput
    uint samplerIndex;        // linear, clamped
    uint transmittance;       // the tables, as sampled images
    uint multiScattering;
    uint skyView;
    uint face;                // captureSky: which face
    uint size;                // captureSky: the faces' side
    float altitude;           // km
    float4 sunDirection;      // toward the sun
    float4 groundAlbedo;
};
[[vk::push_constant]] ConstantBuffer<AtmospherePush> push PUSH_SLOT;

static const uint MULTI_SCATTERING_DIRECTIONS = 8;   // squared
static const uint MULTI_SCATTERING_STEPS = 20;
static const uint SKY_VIEW_STEPS = 32;

[shader("compute")] [numthreads(8, 8, 1)]
void transmittanceTable(uint3 id : SV_DispatchThreadID)
{
    if (any(id.xy >= TRANSMITTANCE_SIZE))
        return;

    float altitude;
    float mu;
    transmittanceRay(float2(id.xy) / float2(TRANSMITTANCE_SIZE - 1), altitude, mu);
    gSkyOutput[push.output][id.xy] = float4(integrateTransmittance(altitude, mu), 1.0);
}

// The light that reaches a point after more than one bounce, per unit of the sun's illuminance: the second bounce gathered from 64 directions, and the further ones as the geometric series the
// second bounce's transfer factor makes (Hillaire section 5.5).
[shader("compute")] [numthreads(8, 8, 1)]
void multiScatteringTable(uint3 id : SV_DispatchThreadID)
{
    if (any(id.xy >= uint2(MULTI_SCATTERING_SIZE, MULTI_SCATTERING_SIZE)))
        return;

    float2 unit = float2(id.xy) / float(MULTI_SCATTERING_SIZE - 1);
    float sunMu = unit.x * 2.0 - 1.0;
    float altitude = clamp(unit.y * ATMOSPHERE_HEIGHT, 0.001, ATMOSPHERE_HEIGHT - 0.001);
    float r = ATMOSPHERE_GROUND + altitude;
    float3 sun = float3(sqrt(max(1.0 - sunMu * sunMu, 0.0)), sunMu, 0.0);

    float3 second = float3(0.0, 0.0, 0.0);
    float3 transfer = float3(0.0, 0.0, 0.0);
    for (uint i = 0; i < MULTI_SCATTERING_DIRECTIONS; i++)
    {
        for (uint j = 0; j < MULTI_SCATTERING_DIRECTIONS; j++)
        {
            // Evenly over the sphere.
            float cosine = 1.0 - 2.0 * (float(i) + 0.5) / float(MULTI_SCATTERING_DIRECTIONS);
            float sine = sqrt(max(1.0 - cosine * cosine, 0.0));
            float phi = 2.0 * PI * (float(j) + 0.5) / float(MULTI_SCATTERING_DIRECTIONS);
            float3 direction = float3(sine * cos(phi), cosine, sine * sin(phi));

            bool ground = hitsGround(altitude, cosine);
            float length_ = ground ? distanceToGround(altitude, cosine) : distanceToTop(altitude, cosine);
            float3 throughput = float3(1.0, 1.0, 1.0);
            float from = 0.0;
            for (uint s = 0; s < MULTI_SCATTERING_STEPS; s++)
            {
                float t = float(s + 1) / float(MULTI_SCATTERING_STEPS);
                float to = length_ * t * t;
                float mid = 0.5 * (from + to);
                float h = clamp(altitudeAlong(altitude, cosine, mid), 0.0, ATMOSPHERE_HEIGHT);
                float localSunMu = clamp((r * sun.y + mid * dot(direction, sun)) / (ATMOSPHERE_GROUND + h), -1.0, 1.0);
                Medium medium = sampleMedium(h);
                float3 passed = exp(-medium.extinction * (to - from));
                float3 extinction = max(medium.extinction, float3(1e-9, 1e-9, 1e-9));
                float3 scattered = medium.scattering * sunTransmittance(push.transmittance, push.samplerIndex, h, localSunMu) / (4.0 * PI);
                second += throughput * (scattered - scattered * passed) / extinction;
                transfer += throughput * (medium.scattering - medium.scattering * passed) / extinction;
                throughput *= passed;
                from = to;
            }

            if (ground)
            {
                float groundSunMu = clamp((r * sun.y + length_ * dot(direction, sun)) / ATMOSPHERE_GROUND, -1.0, 1.0);
                second += throughput * sunTransmittance(push.transmittance, push.samplerIndex, 0.001, groundSunMu) * max(groundSunMu, 0.0) * push.groundAlbedo.rgb / PI;
            }
        }
    }

    float count = float(MULTI_SCATTERING_DIRECTIONS * MULTI_SCATTERING_DIRECTIONS);
    second /= count;
    transfer /= count;
    gSkyOutput[push.output][id.xy] = float4(second / max(1.0 - transfer, float3(1e-3, 1e-3, 1e-3)), 1.0);
}

// The sky from the camera's altitude, by the angle from straight up and the angle around from the sun: the light scattered once toward the camera, plus what the multiple-scattering table
// says arrives by longer ways, and the ground where a ray hits it.
[shader("compute")] [numthreads(8, 8, 1)]
void skyViewTable(uint3 id : SV_DispatchThreadID)
{
    if (any(id.xy >= SKY_VIEW_SIZE))
        return;

    float zenithAngle;
    float azimuth;
    skyViewDirection(push.altitude, float2(id.xy) / float2(SKY_VIEW_SIZE - 1), zenithAngle, azimuth);
    float mu = cos(zenithAngle);
    float3 direction = float3(sin(zenithAngle) * cos(azimuth), mu, sin(zenithAngle) * sin(azimuth));
    float sunMu = clamp(push.sunDirection.y, -1.0, 1.0);
    float3 sun = float3(sqrt(max(1.0 - sunMu * sunMu, 0.0)), sunMu, 0.0);    // the table's frame has the sun in the x-y plane
    float cosine = dot(direction, sun);
    float r = ATMOSPHERE_GROUND + push.altitude;

    // Rows below the horizon of the mapping hit the ground; at the very horizon rounding must not decide it.
    bool ground = zenithAngle > acos(horizonCosine(push.altitude)) + 1e-4;
    float length_ = ground ? distanceToGround(push.altitude, mu) : distanceToTop(push.altitude, mu);

    float3 radiance = float3(0.0, 0.0, 0.0);
    float3 throughput = float3(1.0, 1.0, 1.0);
    float from = 0.0;
    for (uint s = 0; s < SKY_VIEW_STEPS; s++)
    {
        float t = float(s + 1) / float(SKY_VIEW_STEPS);
        float to = length_ * t * t;
        float mid = 0.5 * (from + to);
        float h = clamp(altitudeAlong(push.altitude, mu, mid), 0.0, ATMOSPHERE_HEIGHT);
        float localSunMu = clamp((r * sun.y + mid * cosine) / (ATMOSPHERE_GROUND + h), -1.0, 1.0);
        Medium medium = sampleMedium(h);
        float3 passed = exp(-medium.extinction * (to - from));
        float2 msUv = tableUv(float2(localSunMu * 0.5 + 0.5, h / ATMOSPHERE_HEIGHT), float2(MULTI_SCATTERING_SIZE, MULTI_SCATTERING_SIZE));
        float3 multiple = gTextures[push.multiScattering].SampleLevel(gSamplers[push.samplerIndex], msUv, 0).rgb;
        float3 scattered = sunTransmittance(push.transmittance, push.samplerIndex, h, localSunMu)
                * (medium.rayleighScattering * rayleighPhase(cosine) + medium.mieScattering * miePhase(cosine))
            + multiple * medium.scattering;
        radiance += throughput * (scattered - scattered * passed) / max(medium.extinction, float3(1e-9, 1e-9, 1e-9));
        throughput *= passed;
        from = to;
    }

    if (ground)
    {
        float groundSunMu = clamp((r * sun.y + length_ * cosine) / ATMOSPHERE_GROUND, -1.0, 1.0);
        radiance += throughput * sunTransmittance(push.transmittance, push.samplerIndex, 0.001, groundSunMu) * max(groundSunMu, 0.0) * push.groundAlbedo.rgb / PI;
    }

    gSkyOutput[push.output][id.xy] = float4(radiance, 1.0);
}

// One face of the cube map of the sky, from the sky-view table. The sun's disk is not in it: the sun is the directional light, and would be counted twice.
[shader("compute")] [numthreads(8, 8, 1)]
void captureSky(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= push.size || id.y >= push.size)
        return;

    float3 direction = texelDirection(push.face, id.xy, push.size);
    gSkyOutput[push.output][id.xy] = float4(sampleSkyView(push.skyView, push.samplerIndex, push.altitude, direction, push.sunDirection.xyz), 1.0);
}
