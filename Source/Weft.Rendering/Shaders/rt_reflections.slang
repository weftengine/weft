// Ray-traced reflections (Docs/engine/graphics/ray-tracing.md): the specular light of the forward pass's ambient term, traced instead of read from the prefiltered environment. Included by forward.slang in its WEFT_RT
// variant, which is the one the renderer draws with when ray-traced shadows or reflections are on.
//
// One ray per pixel and frame: a direction drawn from the GGX distribution of the visible normals of the surface's base specular lobe (bsdf.slang's bsdfSampleVisibleNormal, the sampling the path tracer uses), with
// the pixel and frame noise of the ray-traced shadows (rtNoise2), traced for its nearest hit. What the ray hits is shaded here, once (one bounce, no second reflection): the emission, the sun and one local light
// with a shadow ray each, and the diffuse light that reaches the hit from everywhere else: a light probe volume's where the hit is inside one (gi.slang), the environment's elsewhere. A ray that hits nothing sees the environment. The result is the radiance the specular lobe reflects, and takes the place of the prefiltered
// environment's lookup (rtReflectionWeight says how much of it, by roughness).
#pragma once

#include "rt_lighting.slang"
#include "gi.slang"
#include "fog.slang"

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

// The light a point of the scene sends toward where the ray came from, in cd/m2 (before the exposure): rtHitRadiance's emission, sun and one local light with shadow rays, and the diffuse light that reaches the point from everywhere
// else: the irradiance of a light probe volume that holds it (gi.slang), else the environment's (or the two-color hemisphere). One bounce: no specular at the point, no reflection in what is seen. An unlit color is
// display-referred (the forward pass shows it as it is), and the exposure that follows would change it: it is brought back by the exposure's inverse.
float3 rtShadeReflected(FrameData* frame, uint2 pixel, RtSurface h, RtShading s, float3 V)
{
    float pick = rtNoise2(pixel, frame->counts.z, RT_REFLECT_SALT_LIGHT).x;
    float3 irradiance = giIrradiance(frame, h.position, s.N, V, rtEnvironmentIrradiance(frame, s.N));
    return rtHitRadiance(frame, pick, h, s, V, uint(frame->rayReflections.z), irradiance, 1.0 / max(sceneExposure(frame), 1e-6));
}

// The radiance the specular lobe of a surface reflects toward the viewer, from one traced ray: the ray from `position` (offset off the triangle `faceNormal`, by the distance the shadows use) along a direction drawn
// from the lobe. Blended surfaces are not in the structure's mask for this ray (they are not seen), masked ones are cut out by their alpha. `viewDepth` is the distance along the view's axis, `V` the unit vector to
// the viewer and `alpha` the lobe's GGX alpha.
float3 rtReflectionRadiance(FrameData* frame, uint2 pixel, float3 position, float3 faceNormal, float3 N, float3 V, float alpha, float viewDepth)
{
    float3 direction = rtReflectionDirection(frame, pixel, N, V, alpha, faceNormal);
    float3 origin = rtShadowOrigin(position, faceNormal, viewDepth);
    RtHit hit = traceClosest(frame->tlas, origin, direction, 0.0, RT_REFLECT_RAY_END, RT_VISIBLE_MASK, (uint64_t)frame->instances);
    float travelled = length(position);
    if (!hit.hit)
    {
        float3 sky = rtSky(frame, direction);
        if (!hasFog(frame))
            return sky;

        FogResult fog = fogBetween(frame, origin, direction, FOG_FAR, false, travelled);
        return sky * fog.transmittance + fog.light;
    }

    // The ray's cone (the footprint of a pixel on what it hits, as the path tracer measures it) sets the level of the textures read.
    float spread = 2.0 * frame->screen.w / abs(frame->projScale.y);
    RtSurface h = rtLoadHit(frame, hit, direction, spread * (travelled + hit.t));
    RtShading s = rtShade(frame, h);
    float3 radiance = rtShadeReflected(frame, pixel, h, s, -direction);
    if (hasFog(frame))
    {
        // The air between the surface and what it reflects (the forward pass adds the air between the surface and the camera).
        FogResult fog = fogBetween(frame, origin, direction, hit.t, true, travelled);
        radiance = radiance * fog.transmittance + fog.light;
    }

    // A radiance that is not a number (a degenerate triangle) is dark: it would spread through the later passes.
    float total = radiance.x + radiance.y + radiance.z;
    return (isnan(total) || isinf(total)) ? float3(0.0, 0.0, 0.0) : radiance;
}
