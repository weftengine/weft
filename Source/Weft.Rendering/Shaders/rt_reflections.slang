// Ray-traced reflections (Docs/engine/graphics/ray-tracing.md): the specular light of the forward pass's ambient term, traced instead of read from the prefiltered environment. Included by forward.slang in its WEFT_RT
// variant, which is the one the renderer draws with when ray-traced shadows or reflections are on.
//
// One ray per pixel and frame: a direction drawn from the GGX distribution of the visible normals of the surface's base specular lobe (bsdf.slang's bsdfSampleVisibleNormal, the sampling the path tracer uses), with
// the pixel and frame noise of the ray-traced shadows (rtNoise2), traced for its nearest hit. What the ray hits is shaded here, once (one bounce, no second reflection): the emission, the sun and one local light
// with a shadow ray each, and the diffuse light of the environment. A ray that hits nothing sees the environment. The result is the radiance the specular lobe reflects, and takes the place of the prefiltered
// environment's lookup (rtReflectionWeight says how much of it, by roughness).
#pragma once

#include "rt_material.slang"
#include "rt_shadows.slang"
#include "environment.slang"

static const uint RT_REFLECT_SUN_SHADOW = 1;      // FrameData::rayReflections.z: the sun casts a shadow on what a reflection shows
static const uint RT_REFLECT_LOCAL_SHADOW = 2;    // the local lights that have a shadow (Light::spot.z not negative) cast it on what a reflection shows

// How far a reflected ray goes: past it the surface is the environment's.
static const float RT_REFLECT_RAY_END = 1.0e4;

// The salts that make the numbers of the reflection's direction and of its light pick differ from the shadows'.
static const uint RT_REFLECT_SALT_DIRECTION = 7;
static const uint RT_REFLECT_SALT_LIGHT = 11;

// The share of the traced radiance in the specular term of a surface of this roughness (the rest is the prefiltered environment): all of it for a surface smoother than 0.7 times the roughness above which reflections
// are not traced (FrameData::rayReflections.y), then falling linearly to none at that roughness, so that there is no edge.
float rtReflectionWeight(FrameData* frame, float roughness)
{
    float limit = frame->rayReflections.y;
    return saturate((limit - roughness) / max(0.3 * limit, 1e-4));
}

// The radiance a ray that hits nothing sees: the environment at its sharpest, or the flat sky and ground colors the forward pass lights by when the scene has no environment.
float3 rtReflectionSky(FrameData* frame, float3 direction)
{
    if (frame->environment.w != 0)
        return environmentRadiance(frame, direction, 0.0);

    return lerp(frame->ambientGround.rgb, frame->ambientSky.rgb, direction.y * 0.5 + 0.5);
}

// The direction of the reflection ray: the viewer's direction `V` mirrored about a normal of the surface's base lobe drawn from the visible normals of its GGX distribution (alpha, the surface's, in the frame of `N`).
// A direction that goes under the surface's own triangle (`faceNormal`, on the viewer's side) is replaced by the mirror direction, and that, if it too is under it, by the mirror about the triangle.
float3 rtReflectionDirection(FrameData* frame, uint2 pixel, float3 N, float3 V, float alpha, float3 faceNormal)
{
    float3 mirror = reflect(-V, N);
    float3 t;
    float3 b;
    bsdfBasis(N, t, b);
    float3 local = float3(dot(V, t), dot(V, b), max(dot(V, N), 1e-3));
    float3 h = bsdfSampleVisibleNormal(local, alpha, alpha, rtNoise2(pixel, frame->counts.z, RT_REFLECT_SALT_DIRECTION));
    float3 l = 2.0 * dot(local, h) * h - local;
    float3 direction = normalize(t * l.x + b * l.y + N * l.z);
    if (!(l.z > 0.0) || dot(direction, faceNormal) <= 0.0)
        direction = mirror;

    if (dot(direction, faceNormal) <= 0.0)
        direction = reflect(-V, faceNormal);

    return direction;
}

// The light a point of the scene sends toward where the ray came from, in cd/m2 (before the exposure): the surface's emission, the sun and one local light, each with the BSDF and a shadow ray that is traced when the
// light casts a shadow, and the diffuse light of the environment (its irradiance, or the two-color hemisphere). One bounce: no light that reached the point after bouncing, no reflection in what is seen. A light
// is picked among the frame's lights with the probability of what it brings here (rtLightWeight) and its light scaled by the inverse of that, as the path tracer picks them.
float3 rtShadeReflected(FrameData* frame, uint2 pixel, RtSurface h, RtShading s, float3 V)
{
    if (s.unlit)
    {
        // An unlit color is display-referred (the forward pass shows it as it is), and the exposure that follows would change it: it is brought back by the exposure's inverse.
        return s.baseColor / max(sceneExposure(frame), 1e-6);
    }

    float NoV = max(dot(s.N, V), 1e-4);
    float NoVc = max(dot(s.Nc, V), 1e-4);
    BsdfEnergy energy = bsdfEnergy(s.surface, sampleBsdfLookups(frame->dfg, s.surface, NoV, NoVc), true);
    float3 radiance = s.emissive * (1.0 - energy.coatAlbedo);
    float3 origin = rtShadowOrigin(h.position, h.geometricNormal, length(h.position));
    uint flags = uint(frame->rayReflections.z);

    // The sun: its one direction, with a shadow ray (the sun's disc is not sampled: a reflection is not the place of a penumbra).
    float3 toSun = frame->sunDirection.xyz;
    if (dot(toSun, h.geometricNormal) > 0.0)
    {
        float3 lit = evaluateLight(toSun, frame->sunColor.rgb, s.N, s.Nc, V, s.surface, energy, frame->dfg);
        if (bsdfMax3(lit) > 0.0 && ((flags & RT_REFLECT_SUN_SHADOW) == 0 || !traceAnyHit(frame->tlas, origin, toSun, 0.0, 1.0e5, RT_SHADOW_MASK, (uint64_t)frame->instances)))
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
        float target = rtNoise2(pixel, frame->counts.z, RT_REFLECT_SALT_LIGHT).x * sum;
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
            bool shadowed = light.spot.z >= 0.0 && (flags & RT_REFLECT_LOCAL_SHADOW) != 0
                && traceAnyHit(frame->tlas, origin, L, 0.0, max(distance - max(0.01, distance * 1e-3), 0.0), RT_SHADOW_MASK, (uint64_t)frame->instances);
            if (bsdfMax3(lit) > 0.0 && !shadowed)
                radiance += lit * (sum / pickedWeight);
        }
    }

    // The light from everywhere on the diffuse lobes (no specular: nothing is reflected twice, and the point has no occlusion of its own).
    float3 black = float3(0.0, 0.0, 0.0);
    if (frame->environment.w != 0)
    {
        radiance += bsdfImageBased(s.surface, energy, environmentIrradiance(frame, s.N), black, black, 1.0, 0.0, 0.0);
    }
    else
    {
        float3 diffuseRadiance = lerp(frame->ambientGround.rgb, frame->ambientSky.rgb, s.N.y * 0.5 + 0.5);
        radiance += bsdfAmbient(s.surface, energy, diffuseRadiance, black, black, 1.0, 0.0, 0.0);
    }

    return radiance;
}

// The radiance the specular lobe of a surface reflects toward the viewer, from one traced ray: the ray from `position` (offset off the triangle `faceNormal`, by the distance the shadows use) along a direction drawn
// from the lobe. Blended surfaces are not in the structure's mask for this ray (they are not seen), masked ones are cut out by their alpha. `viewDepth` is the distance along the view's axis, `V` the unit vector to
// the viewer and `alpha` the lobe's GGX alpha.
float3 rtReflectionRadiance(FrameData* frame, uint2 pixel, float3 position, float3 faceNormal, float3 N, float3 V, float alpha, float viewDepth)
{
    float3 direction = rtReflectionDirection(frame, pixel, N, V, alpha, faceNormal);
    float3 origin = rtShadowOrigin(position, faceNormal, viewDepth);
    RtHit hit = traceClosest(frame->tlas, origin, direction, 0.0, RT_REFLECT_RAY_END, RT_SHADOW_MASK, (uint64_t)frame->instances);
    if (!hit.hit)
        return rtReflectionSky(frame, direction);

    // The ray's cone (the footprint of a pixel on what it hits, as the path tracer measures it) sets the level of the textures read.
    float spread = 2.0 * frame->screen.w / abs(frame->projScale.y);
    RtSurface h = rtLoadHit(frame, hit, direction, spread * (length(position) + hit.t));
    RtShading s = rtShade(frame, h);
    float3 radiance = rtShadeReflected(frame, pixel, h, s, -direction);

    // A radiance that is not a number (a degenerate triangle) is dark: it would spread through the later passes.
    float total = radiance.x + radiance.y + radiance.z;
    return (isnan(total) || isinf(total)) ? float3(0.0, 0.0, 0.0) : radiance;
}
