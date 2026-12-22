// The light a point of the scene sends back along a ray, as every pass that shades what a ray hit asks for it (Docs/engine/graphics/ray-tracing.md and gi.md): the forward pass's ray-traced reflections (rt_reflections.slang)
// and the light probes' rays (gi_trace.slang). One bounce of direct light with the BSDF and a shadow ray each, and the diffuse light that arrives from everywhere else, which the caller brings.
#pragma once

#include "rt_material.slang"
#include "rt_shadows.slang"

static const uint RT_LIGHT_SUN_SHADOW = 1;      // the sun casts a shadow on what the ray hit: a shadow ray is traced toward it
static const uint RT_LIGHT_LOCAL_SHADOW = 2;    // the local lights that have a shadow (Light::spot.z not negative) cast it

// What a hit sends back toward where the ray came from (`V`, the unit vector to it), in cd/m2 before the exposure: the emission, the sun and one local light, each with the BSDF and a shadow ray when the light casts
// one (`flags`), and the diffuse light that reaches the point from everywhere else, `diffuseIrradiance` (the irradiance over pi: the environment's, a light probe volume's, or the hemisphere's). A light is picked among the
// frame's lights with the probability of what it brings (rtLightWeight) and its light scaled by the inverse of that, as the path tracer picks them; `lightPick` in [0, 1) says which. An unlit surface sends its color times
// `unlitScale` and reflects nothing.
float3 rtHitRadiance(FrameData* frame, float lightPick, RtSurface h, RtShading s, float3 V, uint flags, float3 diffuseIrradiance, float unlitScale)
{
    if (s.unlit)
        return s.baseColor * unlitScale;

    float NoV = max(dot(s.N, V), 1e-4);
    float NoVc = max(dot(s.Nc, V), 1e-4);
    BsdfEnergy energy = bsdfEnergy(s.surface, sampleBsdfLookups(frame->dfg, s.surface, NoV, NoVc), true);
    float3 radiance = s.emissive * (1.0 - energy.coatAlbedo);
    float3 origin = rtShadowOrigin(h.position, h.geometricNormal, length(h.position));

    // The sun: its one direction, with a shadow ray (the sun's disc is not sampled: a bounce is not the place of a penumbra).
    float3 toSun = frame->sunDirection.xyz;
    if (dot(toSun, h.geometricNormal) > 0.0)
    {
        float3 lit = evaluateLight(toSun, frame->sunColor.rgb, s.N, s.Nc, V, s.surface, energy, frame->dfg);
        if (bsdfMax3(lit) > 0.0 && ((flags & RT_LIGHT_SUN_SHADOW) == 0 || !traceAnyHit(frame->tlas, origin, toSun, 0.0, 1.0e5, RT_SHADOW_MASK, (uint64_t)frame->instances)))
            radiance += lit;
    }

    // One local light, picked by what it brings.
    uint lightCount = frame->counts.x;
    float sum = 0.0;
    for (uint i = 0; i < lightCount; i++)
    {
        sum += rtLightWeight(frame->lights[i], h.position, h.geometricNormal);
    }

    if (sum > 0.0)
    {
        float target = lightPick * sum;
        float running = 0.0;
        uint picked = 0;
        float pickedWeight = 0.0;
        for (uint j = 0; j < lightCount; j++)
        {
            float weight = rtLightWeight(frame->lights[j], h.position, h.geometricNormal);
            if (weight > 0.0)
            {
                picked = j;
                pickedWeight = weight;
                running += weight;
                if (running >= target)
                    break;
            }
        }

        Light light = frame->lights[picked];
        float3 L;
        float distance;
        float3 illuminance = rtLightIlluminance(light, h.position, L, distance);
        if (dot(L, h.geometricNormal) > 0.0)
        {
            float3 lit = evaluateLight(L, illuminance, s.N, s.Nc, V, s.surface, energy, frame->dfg);
            bool shadowed = light.spot.z >= 0.0 && (flags & RT_LIGHT_LOCAL_SHADOW) != 0
                && traceAnyHit(frame->tlas, origin, L, 0.0, max(distance - max(0.01, distance * 1e-3), 0.0), RT_SHADOW_MASK, (uint64_t)frame->instances);
            if (bsdfMax3(lit) > 0.0 && !shadowed)
                radiance += lit * (sum / pickedWeight);
        }
    }

    // The light from everywhere on the diffuse lobes (no specular: nothing is reflected twice, and the point has no occlusion of its own).
    float3 black = float3(0.0, 0.0, 0.0);
    radiance += bsdfImageBased(s.surface, energy, diffuseIrradiance, black, black, 1.0, 0.0, 0.0);
    return radiance;
}

// The irradiance over pi the environment gives a point whose normal is `N` (what the sky lights it with when nothing else does): the environment's, or the hemisphere's two colors when the scene has none.
float3 rtEnvironmentIrradiance(FrameData* frame, float3 N)
{
    if (frame->environment.w != 0)
        return environmentIrradiance(frame, N);

    return lerp(frame->ambientGround.rgb, frame->ambientSky.rgb, N.y * 0.5 + 0.5);
}
