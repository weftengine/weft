# Ray-traced reflections and ambient occlusion

On a graphics card that can trace rays (any NVIDIA RTX, AMD RDNA 2 or later, and Intel Arc), two more parts of the picture can be made by rays instead of by tricks with the pictures the renderer already has:

* **Ray-traced reflections.** A smooth surface (a polished floor, a metal, a window) reflects **the scene**: what is behind the camera, off screen, or hidden from a screen-space method is in the mirror. Without them a surface reflects only the sky or the environment map, and
  the reflection has no objects in it.
* **Ray-traced ambient occlusion.** The dark of creases and contacts (the foot of a column, under a bench) is found by asking, from each pixel, how much of the sky around it something blocks nearby. It sees what the depth buffer cannot: what is off screen or behind another surface, and things thinner than a pixel.

Both are off by default, and a player who has the hardware turns them on. Without the hardware they do nothing and the picture is the one of [Sky and image-based lighting](sky-and-ibl.md) (the environment's reflections) and [Post-processing](post-processing.md) (GTAO). They use the same
structures as [ray-traced shadows](ray-traced-shadows.md) and the [path tracer](path-tracer.md), so with one of those on, the structures are built anyway.

## Turning them on

The player's settings are `graphics.ray_traced_reflections` and `graphics.ray_traced_ao` (see [Settings](../settings/index.md)):

```lua
settings:set("graphics.ray_traced_reflections", true)   -- takes effect at once, when the card can trace rays
settings:set("graphics.ray_traced_ao", true)
settings:set("graphics.ray_traced_ao", false)           -- GTAO again, when graphics.gtao is on
```

The dev overlay (F1) has a *Ray-traced reflections* and a *Ray-traced AO* checkbox when the card supports them. The log says `Ray tracing: available` or `Ray tracing: not available (<reason>)` at start, and, once, which settings were turned on and ignored when the card cannot.

A program that makes its own `RenderSettings` sets the same, and a few more:

| `RenderSettings` | Default | Meaning |
| --- | --- | --- |
| `RayTracedReflections` | `false` | Trace the reflections of smooth surfaces. |
| `RayTracedReflectionsMaxRoughness` | `0.5` | Surfaces rougher than this keep the environment's reflection. Between 0.7 times this and this, the two fade into each other. |
| `RayTracedAo` | `false` | Make the ambient occlusion with rays. |
| `RayTracedAoRays` | `1` | Rays per pixel and frame (1 to 8). |

Each needs `GraphicsDevice.SupportsRayQuery` and is ignored on a device that does not have it (with one log line that names it).

## What changes

**Reflections.** Where a surface's roughness is under the limit, the light its specular lobe reflects is the one a ray finds: the ray starts at the pixel, goes the way the lobe sends it (straight along the mirror direction for a perfectly smooth surface, spread for a rougher one), and what it hits is lit with the sun,
one of the lights, and the light of the sky. A ray that hits nothing sees the sky or the environment map. A rougher surface keeps the environment's reflection, which is soft anyway, so a floor does not become noisy for nothing.

* A polished floor shows the columns, the people and the lamps that stand on it, whether the camera sees them or not.
* A glossy metal shows its surroundings, an alpha-cut-out leaf in a mirror shows its holes.
* The reflection is made for the **base layer** only: a [clearcoat](materials.md) and an anisotropic surface keep the environment's reflection.

**Ambient occlusion.** The AO image the surfaces are darkened with comes from rays instead of from the depth buffer. `GtaoRadius` (0.75 m by default) is how far a ray looks and `GtaoStrength` how dark the result is, as for GTAO, whose smoothing filter is applied to it. The rays are cast
whether `graphics.gtao` is on or not: turning ray-traced occlusion on is asking for occlusion.

## Hardware, and what happens without

Both need ray queries, the same as [ray-traced shadows](ray-traced-shadows.md). On a card without them, or on a Mac (the Metal path has no ray tracing yet), the settings stay off in the picture and
nothing else changes: the environment's reflections are drawn, and GTAO runs if `graphics.gtao` is on. The game does not need to check anything.

## Cost

Measured on an NVIDIA RTX 4080 SUPER at 1920 by 1080, flying through the demo's atrium (about 4.8 ms of GPU time a frame with everything off, temporal anti-aliasing on, an average of 600 frames):

| What is on | Forward pass | The other passes it adds or takes away | GPU time of the frame |
| --- | --- | --- | --- |
| nothing | 2.87 ms | | 4.76 ms |
| reflections | 4.29 ms | structures for rays: 0.09 ms | 6.18 ms |
| ambient occlusion | 2.80 ms | "RT AO" 0.24 ms instead of GTAO's 0.26 ms, structures 0.09 ms | 4.75 ms |
| reflections, ambient occlusion and ray-traced shadows | 4.40 ms | "RT AO" 0.22 ms, structures 0.09 ms; the four shadow cascades (1.04 ms) are gone | 5.30 ms |

The reflections are in the forward pass, so their cost is the pixels of smooth surfaces and the lights in the scene (a reflected point is lit by one light, picked among all of them). **It grows with the share of the screen that is smooth**: a scene of
polished floors costs more than this one, whose stone is rough. The occlusion costs about what GTAO does at one ray per pixel, and grows with `RayTracedAoRays`. The structures cost memory (see [Ray tracing](../../engine/graphics/ray-tracing.md)).

## Noise

A reflection of a rough surface and the occlusion are made with **one ray per pixel and frame**, and one ray is a noisy answer. [Temporal anti-aliasing](post-processing.md) (on by default) averages the frames and the noise goes away; the occlusion is also filtered by GTAO's smoothing.
**Without it the picture is grainy**: the reflection of a surface of roughness 0.3 flickers, and the occlusion shows a fixed pattern of dots. Raise `RayTracedAoRays` (up to 8) for a smoother occlusion without TAA; the reflection has no such setting, and a game
that has no TAA should leave the limit at a low roughness, where the lobe is narrow and the noise small. A perfectly smooth surface is exact.

## Limits

* **One bounce.** What a reflection shows is lit directly (by the sun and one light) and by the sky's light, but it does not reflect in turn: a mirror facing a mirror shows the second one as a diffuse surface. The ambient light of the thing seen has no occlusion of its own, so the inside of a room seen in a
  mirror is as bright as one that is open to the sky.
* **See-through surfaces are not in the reflections.** A blended (see-through) surface does not appear in a reflection, and what is behind it does. The surface itself is reflected as it is drawn.
* **Cut-outs** (leaves, fences) are in the reflection with their holes, by the alpha of their base color texture. A [material graph](materials.md) or a [custom shader](custom-material-shaders.md) is not run for what a ray hits: it is lit from its ordinary material.
* **No denoiser and no half-resolution** trace in this version: the cost is the full-resolution one above.
* The occlusion's rays have the length `GtaoRadius`: a crease wider than it is not darkened, and an object closer than it counts whole, at any distance within.
* The debug view *Ambient occlusion* shows the ray-traced image when it is on.

How it works is in [Engine development: Ray tracing](../../engine/graphics/ray-tracing.md#ray-traced-reflections).
