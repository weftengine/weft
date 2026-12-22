# Global illumination (probe volumes)

Dynamic diffuse global illumination (DDGI, after Majercik et al., "Dynamic Diffuse Global Illumination with Ray-Traced Irradiance Fields", 2019): a [`GiVolume`](../../manual/graphics/global-illumination.md) is a box with a regular grid of light probes in it. Every frame some of the probes trace rays against the scene's [acceleration structures](ray-tracing.md), shade what the rays hit, and fold the result into two atlas textures. The forward pass reads the atlases where it used to read the environment's irradiance, so the diffuse ambient light of a surface inside a volume is the light that bounced to it, indoors and under the sky alike, and follows a light that is switched on or a door that opens.

It needs a device that supports ray queries ([`GraphicsDevice.SupportsRayQuery`](ray-tracing.md#requirements)). Without one the volumes are ignored, with a line in the log (the same one-time warning that names the other ray settings), and the frame is the one without them, bit for bit.
The code is `GlobalIllumination.cs` (the component's arithmetic and the atlases), `SceneRendererGi.cs` (the passes) and the shaders `gi.slang`, `gi_rays.slang`, `gi_trace.slang`, `gi_blend.slang`, `gi_borders.slang` and `rt_lighting.slang`.

## The settings

* `RenderSettings.Gi` is a `GiMode`: `Ddgi` (the default) or `Off`. The player setting is `graphics.gi` (default true) and the dev overlay has a *Global illumination* checkbox where the card supports ray queries. The setting only matters where a scene has a volume: with none there are no passes and no resources.
* `RenderSettings.GiProbesPerFrame` (default 4096, at most 8192) is how many probes are updated in a frame, over all the volumes.
* The path tracer ignores volumes (it is the reference they are compared with).

## The component

`GiVolume` is a `[Component]` struct on an entity that has a `Transform`; the volume is the axis-aligned box of `Size` metres centred on the entity's position (rotation and scale are ignored). Its fields, with their defaults (a scene file leaves out what it does not say, so **0 is the usual value of every field**, and `Disabled` rather than `Enabled` switches a volume off):

| Field | 0 means | Notes |
| --- | --- | --- |
| `Size` | 10 x 5 x 10 m (a side of 0 is that axis's default) | |
| `ProbeSpacing` | 1.5 m | 0.05 to 100 |
| `RaysPerProbe` | 128 | 32 to 256 |
| `Hysteresis` | 0.97 | 0 to 0.999 |
| `NormalBias`, `ViewBias` | 0.25 of the spacing | 0 to 2, see below |
| `Priority` | | higher wins where volumes overlap |
| `Disabled` | the volume is on | |

`GiVolume.Default` holds those values written out (the editor adds a volume with it).

**Probes.** A volume has `ceil(size / spacing) + 1` probes along an axis, at least two. Probe (0, 0, 0) is at the box's minimum corner; the last one is at the maximum corner when the size is a multiple of the spacing. The limits are 64 probes along an axis and 32768 in all (`GiMath.MaxProbesPerAxis`, `MaxProbes`): a volume over them gets a larger spacing, a few percent at a time until it fits, and a warning is logged once, when its probes are made, that says what spacing it got. A 30 x 14 x 14 m volume at 1.5 m is 21 x 11 x 11 = 2541 probes.

**At most four volumes are active** (`GiMath.MaxVolumes`): the enabled ones nearest the camera (the distance to the box; the higher priority, then the one found first, when two are equally near). The others have no atlases: they are freed (once the GPU is done with them) when they stop being active and made again, from nothing, when they become active. A volume is told from one frame to the next by the entity (`RenderWorld`), or by its place in `RenderScene.GiVolumes` (key = index + 1). Moving a volume (more than a millimetre) or changing its size or spacing starts its probes again.

## The atlases

Each active volume has two images, made when it becomes active (`GiVolumeState`); all the probes of a volume share them, one tile each:

* **Irradiance**, RGBA16F: a tile of 8 x 8 texels and a border of one texel (10 x 10) holds the cosine-weighted mean radiance over the sphere of directions, as an octahedral map: for a normal, the light that reaches a point from the hemisphere around it, **divided by pi** (the same convention as `environmentIrradiance`: what a white Lambertian surface sends back). It is stored to the power of 1/5, so that the half float's precision goes where the eye looks, and blended in that encoded space.
* **Distance**, RG16F: a tile of 16 x 16 texels and a border (18 x 18) holds, for each direction, the mean distance to what the probe sees and the mean of its square (the moments Chebyshev's inequality needs), with every distance clamped to 1.5 spacings.

The tiles are laid out in rows of `ceil(sqrt(probes))`, probe (x, y, z) being tile `x + countX * (y + countY * z)`, so that no side is longer than a device's image limit even for 32768 probes (a row of 64 x 64 probes would be 40960 texels wide). The memory is `GiMath.AtlasBytes`: 8 bytes a texel of the irradiance atlas and 4 of the distance atlas, about 2.1 KB a probe (the demo's Sponza volume below, 3588 probes, takes 7.5 MB). Both images have storage, sampled and transfer usage (the transfer ones are for the tests, and a clear).

The borders are copies of the other side of the octahedron (`gi_borders.slang`), so that the bilinear filter finds the right texels at the map's edges.

## The passes

In the frame, after the acceleration structure is built and the sky's passes, before *Cull lights*:

1. *GI clear* (a transfer pass, only on the frame a volume's atlases are made): the atlases start black.
2. *GI trace* (`gi_trace.slang`, one thread a ray): reads the structure, writes the ray buffer (`float4`, 16 bytes a ray: radiance and distance). One dispatch a volume.
3. *GI blend irradiance* and *GI blend distance* (`gi_blend.slang`, one workgroup a probe, a thread a texel): each texel of the probe's tile weighs the probe's rays by how close their directions are to the texel's, and blends the result with what the texel held.
4. *GI borders* (`gi_borders.slang`): fills the borders of both atlases for the probes that were updated.

The ray buffer is a transient buffer of the graph, `rays * probes this frame * 16` bytes. The atlases are imported images; after the frame they are in the shader-read state, and the *Forward* pass reads each active volume's pair as sampled images.

**The probes of a frame.** `GiMath.PlanUpdates` shares the budget: with `total` probes in the active volumes and a budget of `b`, the sweep takes `ceil(total / b)` frames and every volume updates `ceil(probes / ceil(total / b))` consecutive probes a frame, from a cursor that comes round; every probe is updated once per sweep. With the budget over the total (the default budget is 4096) the whole volume is updated every frame. A volume's *first sweep* (since it was made or moved) keeps nothing of what the atlas held (`GiVolumeFlags.FirstSweep`), so the first frames converge at once.

**The rays.** The directions are a spherical Fibonacci set of `RaysPerProbe` points, turned every frame by the same random rotation for every probe (Shoemake's uniform quaternion from a hash of the frame number), so that the blend finds the directions again from the frame number alone.

**What a ray brings back** (`float4`, radiance and distance):

* a **miss**: the sky, as a reflection ray that misses sees it (`rtSky`: the environment, or the hemisphere's two colours), with a distance too large to matter;
* the **back of a surface** that is drawn on one side only (`INSTANCE_DOUBLE_SIDED` clear): the probe is inside geometry. Radiance 0, and the distance shortened to 0.2 and made negative: the sign tells the blends to leave the ray out of the irradiance, and the shortened distance keeps the probe from lighting what it cannot see;
* otherwise the **light the hit sends back** (`rtHitRadiance` in `rt_lighting.slang`, the code the forward pass's [ray-traced reflections](ray-tracing.md#ray-traced-reflections) share): the emission, the sun with a shadow ray (when the sun casts shadows), **one** local light picked by what it brings (`rtLightWeight`, its light scaled by the inverse of the pick's probability, with a shadow ray when the light has a shadow: `Light.spot.z` not negative, so without ray-traced shadows a light that has no tile in the shadow atlas is not shadowed in a probe's ray), and the diffuse light that reaches the hit from everywhere else: **this volume's own irradiance at the hit**, read as the forward pass reads it (the previous frames' atlas), blended into the environment's irradiance within a spacing of the volume's faces. That last term is what makes the light bounce more than once: each frame adds a bounce, so the sum is the series of all the bounces, with the lag of one frame a bounce. An unlit material sends back its colour as it is.

A ray's texture level of detail comes from a cone as wide as the share of the sphere one ray stands for.

## The blend

*Irradiance.* The weight of a ray for a texel is `max(0, cos)` of the angle between the texel's direction and the ray's; the texel is `sum(w * radiance) / sum(w)`, which is the cosine-weighted mean radiance, the irradiance over pi. Rays that hit a back face (negative distance) are left out of the sum and the weights. The result is encoded to the power of 1/5 and blended with the texel's old value by the volume's hysteresis, **unless it changed by more than 0.25 in that encoded space** (`GiMath.ChangeThreshold`): then the old value is dropped. A light that is switched on is seen at once instead of in a hundred frames; a light switched off fades at the hysteresis's pace (with the light of the room bouncing off the walls in the probes' own rays, the fading is a little faster than the hysteresis alone says).

*Distance.* The weight is `cos^50` (a narrow lobe: the distance of what is in that direction), the texel gets the mean distance and the mean of its square, the distances clamped to 1.5 spacings (the absolute value for a back face), and the same hysteresis.

## What the forward pass does with it

`giIrradiance(frame, position, N, V, fallback)` in `gi.slang` replaces the diffuse ambient term of `forward.slang` (the environment's irradiance, or the two-colour hemisphere) and, in the same way, the hit's ambient term of the reflections. Per volume (in priority order, the lowest first, each laid over the result of the one before by its edge weight, starting from `fallback`):

1. The point is moved from the surface along the normal and toward the viewer (`NormalBias` and `ViewBias` times the spacing), so a surface does not read probes that are behind it.
2. The eight probes around the biased point are weighed by the trilinear weight, by a smooth backface weight `((dot(toProbe, N) + 1) / 2)^2 + 0.2` (a probe behind the surface counts less, not nothing), and by **Chebyshev's visibility**: the probe's mean distance in the direction of the point and the variance of it say how likely the point is not hidden from the probe, `variance / (variance + (distance - mean)^2)`, cubed. A probe that is almost certainly hiding must not light the point through a thin weight: weights under 0.2 are made much smaller (`w^3 / 0.04`). The weights are normalised by their sum.
3. The result is the irradiance over pi of the normal, read from each probe's irradiance atlas (bilinear, so the octahedron's border texels matter) and decoded from the power of 1/5.
4. **Edge:** within one spacing of the volume's faces the volume's light fades into what is outside it (the lower layer, or the environment): the weight rises linearly from 0 at the face to 1 a spacing inside. **Surfaces the volume should light must be more than a spacing inside it**; a floor that is on the volume's lower face gets nothing of it.

The specular light still comes from the environment (and from the reflections' rays when those are on), but inside a volume it is scaled by what the probes say of the sky: `giSpecularScale` (gi.slang) is the luminance of the probes' irradiance over that of the open environment's at the same normal, at most 1, and the environment's specular light (and the clearcoat's) is multiplied by it before the traced reflection is blended in. Inside a closed building the probes see walls and little sky, so a floor no longer reflects the bright sky the prefiltered environment holds; under the open sky the two irradiances agree and the reflection is whole. It is an approximation: the specular lobe looks one way and the irradiance is the whole hemisphere, so a surface that sees the sky through one window reflects it as dimly toward the window as away from it. Specular light from the probes themselves (radiance per direction) is not done.

**Ambient occlusion counts twice, a little.** GTAO (or the ray-traced AO) and the material's occlusion multiply the ambient light as they always did; the probes already see the surroundings, so occlusion near creases is counted both by the probes and by the AO image. The effect is a deeper contact shadow, not a wrong colour; turn `Gtao` down for a volume-lit scene if it shows.

## Costs

Measured on an RTX 4080 SUPER at 1920 x 1080, the Sponza hall of the demo with one 32 x 17 x 16 m volume at 1.5 m (23 x 13 x 12 = 3588 probes, 128 rays each, updated every frame: 459264 rays a frame, atlases 7.5 MB), the camera close to a wall:

| Pass | ms |
| --- | --- |
| GI trace | 0.26 |
| GI blend irradiance | 0.02 |
| GI blend distance | 0.09 |
| GI borders | 0.01 |
| Forward, with the volume | 4.77 |
| Forward, without it | 2.95 |
| Build TLAS (the structures, which GI also asks for) | 0.09 |

The probes' passes are cheap and nearly independent of the screen; the cost is in the forward pass, which reads sixteen texture samples (two for each of eight probes) a pixel. A volume is also a memory cost (2.1 KB a probe) and a build of the acceleration structures every frame (`RayTracing` on, as for the other ray users). Make the spacing coarser or the volume smaller before the rays fewer. A spacing coarser than the geometry's detail (thin walls, small rooms) leaks.

## Limits

* **No probe relocation or classification.** A probe that is inside a wall or near a surface is not moved; its rays hit back faces, it holds nothing and the weights ignore it, but a thin wall that two probes' sides both see still leaks light where the probes are further apart than the wall is thick. The visibility test (Chebyshev) is what protects, and it is soft: expect faint light on the dark side of thin walls, and dark halos where a point's neighbouring probes are all hiding. A wall at least half the spacing thick and a volume whose probes do not sit on surfaces leak the least.
* A volume is an axis-aligned box that **does not scroll** with the camera and is **not rotated** by the entity's rotation.
* No probe visualisation and no editor gizmo.
* The specular light does not come from the probes: the environment's is only scaled by the share of the sky they see (above).
* Only opaque and alpha-masked instances are traced (blended surfaces are not in the structure's mask); the hit's material is read like the reflections' (the base layer; a custom material function and graphs are not run).
* The hit's own light is one bounce direct (sun, one local light) plus the probes' last frame: no second shadow ray for the bounce, no specular at the hit.
* Metal has no ray queries here, so no volumes; the shaders compile to Metal shading language (a test checks it), and no Mac has run them.
* The path tracer ignores volumes.

## Tests

`GlobalIlluminationTests` (GPU, skipped without ray queries except the last two; they run on the software Vulkan driver of CI, the volumes small and the frames few): colour bleeding in a Cornell-like room (the floor beside the red wall gains red, beside the green wall green, and without GI the floor is white); a uniform sky and an emissive room give the ground and the floor exactly the light the environment or the walls' emission say; the light a volume adds to a room measured against the path tracer (below); a light switched off fades, one switched on fills the room again, and a small change is followed at the hysteresis's pace; a dark room next to a lit one beyond a thin wall gets no light through it, and with the test-only `SceneRenderer.GiNoVisibility` the lit room's probes shine through; each probe updated once in `ceil(total / budget)` frames with the probes that hold light counted in the atlas; a volume over the limits getting a larger spacing with one warning, and at most four active volumes; a scene with no volume, with a disabled one or with the setting off having no GI pass; and a device without ray queries ignoring GI with one log line and drawing the frame as it does with the setting off. `GlobalIlluminationMathTests` covers the counts, the limits, the atlas sizes, the selection and layering of volumes and the budget; `GiVolumeScriptTests` (Host) the component through Luau and a scene; `ShaderCompilationTests` and `MetalShaderTests` compile the shaders; `LayoutAndMathTests` pins `GpuFrameData` (now 608 bytes: `GiVolumes` at 592, `GiCount` at 600, the flag bits at 604), `GpuGiVolume` (112) and the push structures (32 each).

**Against the path tracer.** In the Cornell-like room (a point light under a white ceiling, the walls 0.75 white and the front open), the light the probes add to the picture (picture with GI minus picture without) is compared with what the path tracer finds after the first bounce (8 bounces minus 1) at six points of the floor and the back wall: the probes give 1.05 to 1.14 times the path tracer's value (the test asserts 0.75 to 1.25). The probes slightly overshoot: their ambient at a hit is read through the same trilinear and bias rules as the forward pass, which smear a little light into corners.

## Shaders in numbers

* The frame record (`GpuFrameData`, 608 bytes) has `GiVolumes` (the device address of the volumes' records, `GpuGiVolume`, 112 bytes each; **never null**, since llvmpipe loads the first record before it checks the count, so without volumes it points at the frame record itself), `GiCount` and the flag bits (`GiFrameFlags.NoVisibility`).
* `GpuGiVolume`: the origin (camera-relative, the box's minimum corner) and the spacing; the probe counts and the number of tiles in a row; the biases (in metres), the hysteresis and the longest distance; the bindless indices and size of each atlas; the first probe this frame, the probes, the rays and the flags; the sampler.
* Storage images are bound at binding (2, 0) as `[format("rgba16f")]` and `[format("rg16f")]` arrays; the second needs the device feature `shaderStorageImageExtendedFormats`, which the Vulkan device now enables where it is supported.
