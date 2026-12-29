// Fog and the haze of the air (Docs/manual/graphics/fog.md): how much of the light of a point reaches the camera, and the light the air between them sends to the camera. Both are worked out exactly for a density that is the
// same below a height and thins out exponentially above it, so there is no marching, no noise and no pass of its own: whatever shades a pixel calls this. The air is lit by the sun and by the average light of the sky,
// and nothing casts a shadow in it. Weft.Rendering/FogMath.cs is the twin on the CPU and packs the frame's fog (FrameData::fog0 to fog2).
#pragma once

#include "atmosphere_common.slang"

struct FogResult
{
    float3 transmittance;     // what is left of the light of what is seen
    float3 light;             // what the air adds, in cd/m2 (before the exposure)
};

// The relative density at a height.
float fogDensityAt(float h, float k)
{
    return h <= 0.0 ? 1.0 : exp(-k * h);
}

// The mean relative density along a way that starts at height h and ends dy higher: 1 for the part of it below 0, and the integral of e^(-kh) for the part above, from the density at the lower end of that part. (The
// difference of the integrals from 0 to the two ends has no digits left high above the fog.) A way that is nearly level takes the density at its middle.
float fogMeanDensity(float h, float dy, float k)
{
    if (abs(k * dy) < 1e-2)
        return fogDensityAt(h + 0.5 * dy, k);

    float low = min(h, h + dy);
    float high = max(h, h + dy);
    float below = min(high, 0.0) - min(low, 0.0);
    float above = max(high, 0.0) - max(low, 0.0);
    return (below + fogDensityAt(low, k) * (1.0 - exp(-k * above)) / k) / (high - low);
}

// Henyey and Greenstein's phase function: 1 / (4 pi) for g = 0, and more toward the light for a g nearer 1.
float fogPhase(float cosine, float g)
{
    float d = max(1.0 + g * g - 2.0 * g * cosine, 1e-4);
    return (1.0 - g * g) / (4.0 * PI * d * sqrt(d));
}

// The light that comes to a point from everywhere, averaged over all directions, in cd/m2: the first spherical harmonic coefficient of the sky (times its basis, 0.282095), or the middle of the two-colour hemisphere.
float3 fogAmbient(FrameData* frame)
{
    if (frame->environment.w != 0)
        return max(frame->irradiance[0].rgb * 0.282095, float3(0.0, 0.0, 0.0)) * frame->environmentScale.rgb;

    return 0.5 * (frame->ambientSky.rgb + frame->ambientGround.rgb);
}

// The fog and (with `haze`) the haze between a point `from` (relative to the camera) and what is `distance` metres from it in the unit `direction`. What has no distance (the sky) is asked for with FOG_FAR and without the
// haze: the sky's own light has crossed the air already. `travelled` is how far the light goes from `from` to the camera (0 when `from` is the camera): the fog begins at a distance from the camera, also in a mirror.
static const float FOG_FAR = 1.0e7;

FogResult fogBetween(FrameData* frame, float3 from, float3 direction, float distance, bool haze, float travelled = 0.0)
{
    float3 depth = float3(0.0, 0.0, 0.0);
    float3 source = float3(0.0, 0.0, 0.0);
    float3 ambient = fogAmbient(frame);
    float3 sun = frame->sunColor.rgb;
    float cosine = dot(direction, frame->sunDirection.xyz);
    if (frame->fog0.x > 0.0)
    {
        float skipped = clamp(frame->fog0.w - travelled, 0.0, distance);
        float length_ = distance - skipped;
        float begin = frame->fog0.z + from.y + direction.y * skipped;
        float thickness = frame->fog0.x * length_ * fogMeanDensity(begin, direction.y * length_, frame->fog0.y);
        // At most a share of what is seen is hidden: the thickness that hides just as much.
        thickness = -log(1.0 - min(frame->fog1.w * (1.0 - exp(-thickness)), 0.999999));
        depth += thickness;
        // What the phase says is the light that is scattered once. In a fog most of it is scattered many times and comes from everywhere: a thick bank sends back what falls on it as a white surface does (E sin(h) / pi),
        // half of it upward and half downward. It has met the droplets again, so a dark smoke has less of it.
        float3 again = frame->fog1.rgb * (max(frame->sunDirection.y, 0.0) / (2.0 * PI));
        source += thickness * frame->fog1.rgb * (ambient + sun * (fogPhase(cosine, frame->fog2.x) + again));
    }

    if (haze && frame->fog2.y > 0.0)
    {
        // The air of atmosphere_common.slang, whose lengths are in km, as many times as thick as the scene asks for.
        float h = frame->fog2.z + from.y;
        float km = frame->fog2.y * distance * 1e-3;
        float rayleigh = km * fogMeanDensity(h, direction.y * distance, 1e-3 / RAYLEIGH_SCALE_HEIGHT);
        float mie = km * fogMeanDensity(h, direction.y * distance, 1e-3 / MIE_SCALE_HEIGHT);
        depth += RAYLEIGH_SCATTERING * rayleigh + (MIE_SCATTERING + MIE_ABSORPTION) * mie;
        source += RAYLEIGH_SCATTERING * rayleigh * (ambient + sun * rayleighPhase(cosine)) + MIE_SCATTERING * mie * (ambient + sun * miePhase(cosine));
    }

    // The light of each kind of air is in proportion to how much of it there is, all along the way: the integral of what reaches the camera is then (1 - T) / depth of the sum.
    FogResult result;
    result.transmittance = exp(-depth);
    float3 share = select(depth > 1e-4, (1.0 - result.transmittance) / max(depth, 1e-4), 1.0 - 0.5 * depth);
    result.light = source * share;
    return result;
}

bool hasFog(FrameData* frame)
{
    return frame->fog2.w != 0.0;
}

// The colour of a surface at `worldPosition` (relative to the camera), already exposed, as the camera sees it through the air.
float3 applyFog(FrameData* frame, float3 color, float3 worldPosition)
{
    if (!hasFog(frame))
        return color;

    float distance = length(worldPosition);
    FogResult fog = fogBetween(frame, float3(0.0, 0.0, 0.0), worldPosition / max(distance, 1e-6), distance, true);
    return color * fog.transmittance + fog.light * sceneExposure(frame);
}
