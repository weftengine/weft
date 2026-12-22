# Ray-traced shadows

On a graphics card that can trace rays (any NVIDIA RTX, AMD RDNA 2 or later, and Intel Arc), the engine can draw shadows by asking, for every lit pixel, whether something is between it and the light. That is a **ray-traced
shadow**. It has no shadow map: no resolution to choose, no bias, no limit of lights that cast, and the shadow's edge is sharp where the light is a point and soft where it is large.

It is off by default, and a player who has the hardware turns it on. Without the hardware it does nothing and the shadow maps of [Shadows](shadows.md) are drawn. The same hardware draws [ray-traced reflections and ambient occlusion](ray-traced-reflections.md) and the [path tracer](path-tracer.md), a reference picture of the scene's light.

## Turning it on

The player's setting is `graphics.ray_traced_shadows` (see [Settings](../settings/index.md)):

```lua
settings:set("graphics.ray_traced_shadows", true)    -- takes effect at once, when the card can trace rays
settings:set("graphics.ray_traced_shadows", false)   -- the shadow maps again
```

The dev overlay (F1) has a *Ray-traced shadows* checkbox when the card supports it. `graphics.shadows` stays the master switch: with shadows off there are none, ray-traced or not. The log says `Ray tracing: available` or
`Ray tracing: not available (<reason>)` at start.

## What changes

* **The sun's shadow is soft where it should be.** The sun is a disc of 0.53 degrees in the sky, so a shadow is sharp close to the thing that casts it and blurs with the distance. Cascade seams and the distance limit
  of `ShadowDistance` are gone.
* **Every light that casts, casts.** A point light costs six shadow maps in the atlas and the atlas holds a few; with rays there is no limit but the time. `CastsShadows` on a `Light` is still the choice.
* **A light has a size.** `SourceRadius` on a `Light` (meters, 0 by default) is the radius of the lamp. A point light of radius 0 has a hard shadow; a lamp of 0.2 m has a penumbra that widens with the distance to what casts it.
  It does nothing in the shadow-map path.
* **Skinned characters cast right**, from their pose in the frame.
* **A cut-out surface casts the shadow of what is solid**: leaves, fences and grids (an alpha-masked material with a base color texture) cast the shape of their texels.

What does not cast: a blended (see-through) surface, as with shadow maps.

## The sun's size and the noise

`RenderSettings.SunAngularDiameter` (degrees, 0.53 by default, up to 20) is the width of the sun's penumbra; 0 makes a hard shadow. A shadow is sampled with a few random rays per pixel, and a soft edge is therefore
noisy: [temporal anti-aliasing](post-processing.md) (on by default) averages the noise over frames and the edge is smooth. Without it, raise `RenderSettings.RayTracedShadowSamples` (1 to 8 rays per pixel and light, 1 by default).

```lua
-- a large light with a soft shadow, in a scene
light.SourceRadius = 0.3
```

## Limits

* A material whose alpha is made by a [material graph](materials.md) or by a [custom shader](custom-material-shaders.md) cuts its holes by the *base color texture's alpha* in the shadow, not by the graph's alpha.
* The debug view *Shadow cascades* shows nothing (there are no cascades).
* The structures cost memory (the size of the meshes, a few times over) and the frame time grows with the number of lights that cast and the size of the penumbra: the first thing to turn off on a slow card is the number of
  rays, then the setting. How it works is in [Engine development: Ray tracing](../../engine/graphics/ray-tracing.md#ray-traced-shadows).
