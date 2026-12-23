# Global illumination (probe volumes)

Dynamic diffuse global illumination (DDGI, after Majercik et al., "Dynamic Diffuse Global Illumination with Ray-Traced Irradiance Fields", 2019): a [`GiVolume`](../../manual/graphics/global-illumination.md) is a box with a regular grid of light probes in it. Every frame some of the probes trace rays against the scene's [acceleration structures](ray-tracing.md), shade what the rays hit, and fold the result into two atlas textures. The forward pass reads the atlases where it used to read the environment's irradiance, so the diffuse ambient light of a surface inside a volume is the light that bounced to it, indoors and under the sky alike, and follows a light that is switched on or a door that opens.

It needs a device that supports ray queries ([`GraphicsDevice.SupportsRayQuery`](ray-tracing.md#requirements)). Without one the volumes are ignored, with a line in the log (the same one-time warning that names the other ray settings), and the frame is the one without them, bit for bit.
The code is `GlobalIllumination.cs` (the component's arithmetic and the atlases), `SceneRendererGi.cs` (the passes) and the shaders `gi.slang`, `gi_rays.slang`, `gi_trace.slang`, `gi_blend.slang`, `gi_borders.slang`, `gi_relocate.slang`, `gi_probes.slang` and `rt_lighting.slang`.

## The settings

* `RenderSettings.Gi` is a `GiMode`: `Ddgi` (the default) or `Off`. The player setting is `graphics.gi` (default true) and the dev overlay has a *Global illumination* checkbox where the card supports ray queries. The setting only matters where a scene has a volume: with none there are no passes and no resources.
* `RenderSettings.GiProbesPerFrame` (default 4096, at most 8192) is how many probes are updated in a frame, over all the volumes.
* The dev overlay has two more checkboxes under it, *GI probes* and *GI probes: inactive ones too* (`RenderSettings.GiDebugProbes`, `GiDebugInactive`), which draw the probes (see [The probe visualisation](#the-probe-visualisation)), and a line with how many probes are active, inactive and moved.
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

**The probe data** is a third buffer, `probes * 16` bytes, a `float4` for each probe (device local, with the address in `GpuGiVolume.Misc.yz`; the record stays 112 bytes): `xyz` is the offset of the probe from its place in the grid, in metres, and `w` its state: 0 is **active**, a negative value (-1) is **fresh** (active, and the next blend keeps nothing of what the probe's tiles hold: set for a probe that was moved or that became active again), and a value of 1 or more is **inactive**, `w - 1` being the number of updates since it was classified. The buffer starts at zero (every probe active, in its place) with the atlases, and again when a volume starts over. It adds 16 bytes a probe to the memory (`GiVolumeState.ProbeDataBytes`).

The borders are copies of the other side of the octahedron (`gi_borders.slang`), so that the bilinear filter finds the right texels at the map's edges.

## The passes

In the frame, after the acceleration structure is built and the sky's passes, before *Cull lights*:

1. *GI clear* (a transfer pass, only on the frame a volume's atlases are made): the atlases start black.
2. *GI trace* (`gi_trace.slang`, one thread a ray): reads the structure, writes the ray buffer (`float4`, 16 bytes a ray: radiance and distance). One dispatch a volume.
3. *GI blend irradiance* and *GI blend distance* (`gi_blend.slang`, one workgroup a probe, a thread a texel): each texel of the probe's tile weighs the probe's rays by how close their directions are to the texel's, and blends the result with what the texel held. An inactive probe is skipped (its tiles keep what they held), and a fresh one keeps no history.
4. *GI borders* (`gi_borders.slang`): fills the borders of both atlases for the probes that were updated.
5. *GI relocate* (`gi_relocate.slang`, a thread a probe): reads the probe's rays and writes its new offset and state into the probe data (see [Relocation and classification](#relocation-and-classification)). It runs **after** the blends so that the trace and the blends of a frame see the same state; a probe's new place is used from the next frame's trace on.
6. *GI probe states* (a transfer pass, one a frame): copies the probe data into a buffer of the frame's slot, which the CPU reads a few frames later for the counts of `GiStats` (`ProbesActive`, `ProbesInactive`, `ProbesRelocated`, -1 before the first one).
7. With *GI probes* on: *GI probes clear*, *GI probes gather* and *GI probes*, after the anti-aliasing, where the debug draw is (see below).

The ray buffer is a transient buffer of the graph, `rays * probes this frame * 16` bytes. The atlases are imported images; after the frame they are in the shader-read state, and the *Forward* pass reads each active volume's pair as sampled images.

**The probes of a frame.** `GiMath.PlanUpdates` shares the budget: with `total` probes in the active volumes and a budget of `b`, the sweep takes `ceil(total / b)` frames and every volume updates `ceil(probes / ceil(total / b))` consecutive probes a frame, from a cursor that comes round; every probe is updated once per sweep (an inactive probe takes its place in the sweep: its threads return at once and its rays are not traced, so the budget is not given to the active ones in its stead). With the budget over the total (the default budget is 4096) the whole volume is updated every frame. A volume's *first sweep* (since it was made or moved) keeps nothing of what the atlas held (`GiVolumeFlags.FirstSweep`), so the first frames converge at once.

**The rays.** The directions are a spherical Fibonacci set of `RaysPerProbe` points, turned every frame by the same random rotation for every probe (Shoemake's uniform quaternion from a hash of the frame number), so that the blend finds the directions again from the frame number alone.

**What a ray brings back** (`float4`, radiance and distance):

* a **miss**: the sky, as a reflection ray that misses sees it (`rtSky`: the environment, or the hemisphere's two colours), with a distance too large to matter;
* the **back of a surface** that is drawn on one side only (`INSTANCE_DOUBLE_SIDED` clear): the probe is inside geometry. Radiance 0, and the distance shortened to 0.2 and made negative: the sign tells the blends to leave the ray out of the irradiance, and the shortened distance keeps the probe from lighting what it cannot see;
* otherwise the **light the hit sends back** (`rtHitRadiance` in `rt_lighting.slang`, the code the forward pass's [ray-traced reflections](ray-tracing.md#ray-traced-reflections) share): the emission, the sun with a shadow ray (when the sun casts shadows), **one** local light picked by what it brings (`rtLightWeight`, its light scaled by the inverse of the pick's probability, with a shadow ray when the light has a shadow: `Light.spot.z` not negative, so without ray-traced shadows a light that has no tile in the shadow atlas is not shadowed in a probe's ray), and the diffuse light that reaches the hit from everywhere else: **this volume's own irradiance at the hit**, read as the forward pass reads it (the previous frames' atlas), which is the whole of it inside the box and fades into the environment's irradiance over one spacing outside the faces (see the edge below). That last term is what makes the light bounce more than once: each frame adds a bounce, so the sum is the series of all the bounces, with the lag of one frame a bounce. An unlit material sends back its colour as it is.

A probe is traced from its place in the grid **plus its offset**. A probe that is inactive traces no ray at all, except the few of a recheck.

A ray's texture level of detail comes from a cone as wide as the share of the sphere one ray stands for.

## The blend

*Irradiance.* The weight of a ray for a texel is `max(0, cos)` of the angle between the texel's direction and the ray's; the texel is `sum(w * radiance) / sum(w)`, which is the cosine-weighted mean radiance, the irradiance over pi. Rays that hit a back face (negative distance) are left out of the sum and the weights. The result is encoded to the power of 1/5 and blended with the texel's old value by the volume's hysteresis, **unless it changed by a large amount three frames in a row, the same way** (`GiMath.Streak`): then the old value is dropped. A change is large when a channel moves by more than 0.25 of the stored value's largest channel, or of 1 when that is smaller (`GiMath.ChangeThreshold`, `GiMath.IsLargeChange`): in that encoded space, about three times the light or a quarter of it. The texel's alpha counts the large changes in a row, positive for brighter and negative for darker (`GiMath.ChangeFrames` = 3). A light that is switched on is seen in three frames instead of in a hundred; a light switched off fades at the hysteresis's pace (with the light of the room bouncing off the walls in the probes' own rays, the fading is a little faster than the hysteresis alone says). The test once was a single frame's change of 0.25 in the encoded space, absolute: in a hall lit by the sun, the probes that see a little of the sunlit floor through a few of their rays changed that much now and then from noise alone, showed that frame's raw value, and the picture flickered. Noise goes one way and then the other, and a switched-on light keeps going the same way, so the count of frames in one direction tells them apart.

*Distance.* The weight is `cos^50` (a narrow lobe: the distance of what is in that direction), the texel gets the mean distance and the mean of its square, the distances clamped to 1.5 spacings (the absolute value for a back face), and the same hysteresis.

## What the forward pass does with it

`giIrradiance(frame, position, N, V, fallback)` in `gi.slang` replaces the diffuse ambient term of `forward.slang` (the environment's irradiance, or the two-colour hemisphere) and, in the same way, the hit's ambient term of the reflections. Per volume (in priority order, the lowest first, each laid over the result of the one before by its edge weight, starting from `fallback`):

1. The point is moved from the surface along the normal and toward the viewer (`NormalBias` and `ViewBias` times the spacing), so a surface does not read probes that are behind it.
2. The eight probes around the biased point are weighed by the trilinear weight (of the grid: relocation does not change the weights' geometry, so the light does not jump when a probe moves), by a smooth backface weight `((dot(toProbe, N) + 1) / 2)^2 + 0.2` (a probe behind the surface counts less, not nothing), and by **Chebyshev's visibility**: the probe's mean distance in the direction of the point and the variance of it say how likely the point is not hidden from the probe, `variance / (variance + (distance - mean)^2)`, cubed. A probe that is almost certainly hiding must not light the point through a thin weight: weights under 0.2 are made much smaller (`w^3 / 0.04`). The facing and the visibility use the probe's **relocated** position. An inactive probe has the weight 0 (the loop reads every probe's data first and then samples, with the weight set to 0 by a select rather than a branch: a branch there cost more than the work it skipped), and if all eight are inactive the volume gives nothing at the point (it falls back to what is below it, as outside). The weights are normalised by their sum.
3. The result is the irradiance over pi of the normal, read from each probe's irradiance atlas (bilinear, so the octahedron's border texels matter) and decoded from the power of 1/5.
4. **Edge:** the volume's light is whole inside the box and fades into what is outside it (the lower layer, or the environment) over **one spacing outside** the faces: `saturate(min(inside) / spacing + 1)`, where `inside` is the distance to each face, negative outside, and the probes are looked up at the point clamped into the grid. A surface on a face gets the volume's light whole. **The surfaces a volume should light must be inside it or within a spacing of its faces**, and a volume should reach past the walls it lights: a surface farther outside gets the environment's irradiance, which under an open sky is far brighter than the room behind the wall (see [Why some surfaces were far too bright](#why-some-surfaces-were-far-too-bright)).

The specular light still comes from the environment (and from the reflections' rays when those are on), but inside a volume it is scaled by what the probes say of the sky: `giSpecularScale` (gi.slang) is the luminance of the probes' irradiance over that of the open environment's at the same normal, at most 1, and the environment's specular light (and the clearcoat's) is multiplied by it before the traced reflection is blended in. Inside a closed building the probes see walls and little sky, so a floor no longer reflects the bright sky the prefiltered environment holds; under the open sky the two irradiances agree and the reflection is whole. It is an approximation: the specular lobe looks one way and the irradiance is the whole hemisphere, so a surface that sees the sky through one window reflects it as dimly toward the window as away from it. Specular light from the probes themselves (radiance per direction) is not done.

**Ambient occlusion counts twice, a little.** GTAO (or the ray-traced AO) and the material's occlusion multiply the ambient light as they always did; the probes already see the surroundings, so occlusion near creases is counted both by the probes and by the AO image. The effect is a deeper contact shadow, not a wrong colour; turn `Gtao` down for a volume-lit scene if it shows.

## Relocation and classification

After Majercik et al. 2021. A probe that sits in a wall or on a surface sees only the back of it or nothing but a few centimetres of it, and holds nothing or a smear; moving it a little fixes that, and a probe that cannot be fixed is not worth tracing. *GI relocate* looks at the rays a probe traced this frame (their distances, and whether they hit a front or a back face) and decides, in this order (`gi_relocate.slang`; the constants are in `GiMath` and in `gi.slang`, and a test checks that they agree):

1. **Inside geometry.** More than `BackfaceFraction` (25%) of the rays that were traced hit a back face: the probe is in a solid. It is moved along the direction of its nearest back face, to the far side of it plus `MinFrontSpacings` (0.1 spacing). If that offset is within `MaxOffsetSpacings` (0.45 spacing) on every axis the probe is moved (and made fresh); if it is not, the solid is too thick for the probe to get out of it and it is **inactive**.
2. **Too near a surface.** Otherwise, if the nearest front face is nearer than 0.1 spacing, the probe is moved straight away from it by what is missing (the offset clamped to 0.45 spacing).
3. **Nothing near.** If the nearest hit of either kind is farther than `FarSpacings` (2) spacings the probe has no surface to light and is inactive. (The paper tests for no hit within the spacing along the faces of the probe's cell; this one is a conservative variant of it that needs no cell, and is documented here as a deviation.)

An offset changes only when a rule fires, so a probe that has settled does not move again: there is no separate freezing step, and the offset does not wander. A probe may move at most 0.45 spacing from its grid point, so the probes keep their order and the trilinear weights stay the grid's.

**Inactive probes.** The tiles of an inactive probe keep what they held, the forward pass gives it the weight 0 and the trace and the blends skip it. Every 16th update (`RecheckUpdates`; the 17th counting the one that classified it) it traces every `max(rays / 32, 1)`-th of its rays (`RecheckRays`, 32 for the default 128), the rules above run on those, and a probe that is clear of geometry (a door that opened, a block that was moved away) becomes active again, **fresh**, and is traced fully from the next update. A volume that starts over resets all the states.

**Test hook.** `SceneRenderer.GiNoRelocation` skips the pass (every probe stays active in its place); the tests use it for the comparison against no relocation.

## The probe visualisation

*GI probes* in the dev overlay (`RenderSettings.GiDebugProbes`) draws each active probe of the active volumes as a sphere (12 segments by 8 rings, 0.06 spacing in radius, at the probe's place with its offset), shaded with **what the probe holds**: the irradiance of the sphere's normal, read from the atlas, times the scene's exposure, so it is what a white diffuse surface there would send back. A probe that was moved has a magenta rim. With *inactive ones too* (`GiDebugInactive`) the inactive probes are drawn as flat grey spheres of half that radius at their grid points.

*GI probes gather* (`gi_probes.slang`) walks the probes with atomics, writes two lists of indices and the arguments of two indirect draws; *GI probes* draws the spheres with the depth of the scene (read-only, tested), instanced from the list, the vertices made from the vertex number and one index buffer made on the CPU. It draws over the picture that is shown, where the debug draw is: **after** the anti-aliasing, which therefore keeps a copy of the image of the frame for the temporal history (the probes are not smeared by it and do not become part of it). With the checkbox off, nothing is added: no pass and no buffers (`GiVolumeState.EnsureVisualisation` makes them when it is first on).

## The editor gizmo

A selected entity with a `GiVolume` is outlined in the editor's viewport (`EditorHelpers.DrawGiVolume`) with the box the volume covers: `GiVolume.BoxSize()` (the size with the defaults of a side left at 0) centred on the entity's position, axis-aligned whatever the entity's rotation and scale. It is drawn with the other helpers (the *Helpers* toggle of the viewport), in the selection's colour (brighter for the active entity).

## Why some surfaces were far too bright

In the demo's Sponza hall compared with the path tracer (`--path-trace`), the picture with the volume had shaded patches **7 to 20 times too bright** (up to hundreds of times in dark corners) and, on the whole, was brighter than the reference (mean 0.0145 against 0.0088 at the first view, 0.0409 against 0.0314 at the second). The relocation and classification did not change it, so it was not the probes' placement. There were two causes, both at the volume's **edge**, where the first version blended into the environment's irradiance (the open sky's, large) over the last spacing **inside** the faces:

1. A surface that a probe's rays hit within that band was shaded with the environment's irradiance instead of the probes' light, and the probe stored it: the sky's light was fed back into the probes as if the walls had received it (the infinite bounce adds it up each frame). The side regions of a view along the hall, near the camera, were 30 to 150 times too bright.
2. The forward pass shaded the surfaces in that band the same way: the wall in front of a camera that faces the end of the hall (a lion relief) was 500 to 1250 times too bright.

Moving the fade **outward** (whole inside the box, fading over one spacing outside) fixed both together (the two alone fix only half each): the ratios to the path tracer are about 1 in those places (the means 0.0124 against 0.0088, and 0.0354 against 0.0314). A volume larger in x (48 x 17 x 16, then 48 x 17 x 24 with another phase of probes) gave the same: 0.0093 and 0.0089 against 0.0088. What is left is a surface **outside** the volume's reach: the far gate's wall of the first view lies beyond the box and a spacing, so it takes the open environment's irradiance and is about 47 times too bright; the volume must extend past the surfaces it is meant to light. The path tracer also draws that gate dark, which may be a fault of its own and was not investigated.

## Costs

Measured on an RTX 4080 SUPER at 1920 x 1080, headed, 900 frames, with the Sponza hall of the demo and one 32 x 17 x 16 m volume at 1.5 m (23 x 13 x 12 = 3588 probes, 128 rays each, updated every frame: 459264 rays a frame, atlases 7.5 MB, the probe data 57 KB), at a view along the hall:

| Pass | Before (A1) ms | Now ms |
| --- | --- | --- |
| GI trace | 0.26 | 0.24 |
| GI blend irradiance | 0.02 | 0.02 |
| GI blend distance | 0.09 | 0.06 |
| GI borders | 0.01 | 0.01 |
| GI relocate | | 0.02 |
| GI probe states | | 0.00 |
| Forward, with the volume | 4.67 | 3.91 |
| Forward, without it | 3.28 | 3.28 |
| Build TLAS (the structures, which GI also asks for) | 0.09 | 0.09 |

With the volume 2255 of the 3588 probes are active, 1333 are inactive (inside the walls and the floor, or with nothing within two spacings) and 584 have been moved. The forward pass's extra cost fell from 1.39 to 0.63 ms (about 55%), by (1) the probes that are inactive and the points whose eight probes are all inactive costing nothing, (2) the probes' octahedral coordinates of the normal being worked out once instead of for each of the eight, and (3) every read of the probe data coming before the texture samples, with no branch around them. The probes' passes are cheap and nearly independent of the screen; the cost is the forward pass, which reads up to sixteen texture samples (two for each of eight probes) a pixel. A volume is also a memory cost (2.1 KB a probe and 16 bytes of probe data) and a build of the acceleration structures every frame (`RayTracing` on, as for the other ray users). Make the spacing coarser or the volume smaller before the rays fewer. A spacing coarser than the geometry's detail (thin walls, small rooms) leaks. The visualisation costs 0.05 ms with the inactive probes drawn.

## Limits

* Relocation moves a probe by at most 0.45 spacing, and a probe that cannot get out of geometry that thick is inactive. A thin wall that two probes' sides both see still leaks light where the probes are further apart than the wall is thick: the visibility test (Chebyshev) is what protects, and it is soft (faint light on the dark side of thin walls, dark halos where a point's neighbouring probes are all hiding). A wall at least half the spacing thick leaks the least.
* An inactive probe keeps its sweep's place and its threads still start (they return at once), so the probe budget is counted over all the probes, active or not; the budget is not given to the active ones in their stead. The rays of an inactive probe are not traced, so the cost falls, not the dispatch.
* A surface hit on the back that is drawn on both sides counts as a front hit: a double-sided thin wall does not make the probes inside it inactive by its back faces, only by the distances (a probe inside a double-sided solid is not classified as inside it).
* A volume is an axis-aligned box that **does not scroll** with the camera and is **not rotated** by the entity's rotation. It must reach past the surfaces it should light (see above).
* The specular light does not come from the probes: the environment's is only scaled by the share of the sky they see (above).
* Only opaque and alpha-masked instances are traced (blended surfaces are not in the structure's mask); the hit's material is read like the reflections' (the base layer; a custom material function and graphs are not run).
* The hit's own light is one bounce direct (sun, one local light) plus the probes' last frame: no second shadow ray for the bounce, no specular at the hit.
* Metal has no ray queries here, so no volumes; the shaders compile to Metal shading language (a test checks it, for those that are not ray tracing), and no Mac has run them.
* The path tracer ignores volumes.

## Tests

`GlobalIlluminationTests` (GPU, skipped without ray queries except the last two; they run on the software Vulkan driver of CI, the volumes small and the frames few): colour bleeding in a Cornell-like room (the floor beside the red wall gains red, beside the green wall green, and without GI the floor is white); a uniform sky and an emissive room give the ground and the floor exactly the light the environment or the walls' emission say; the light a volume adds to a room measured against the path tracer (below); a light switched off fades, one switched on fills the room again, and a small change is followed at the hysteresis's pace; the probes of a courtyard lit by the sun through a slatted roof hold still from frame to frame (under 1% of the texels move by a fifth in one frame); a dark room next to a lit one beyond a thin wall gets no light through it, and with the test-only `SceneRenderer.GiNoVisibility` the lit room's probes shine through; each probe updated once in `ceil(total / budget)` frames with the probes that hold light counted in the atlas; a volume over the limits getting a larger spacing with one warning, and at most four active volumes; a scene with no volume, with a disabled one or with the setting off having no GI pass; and a device without ray queries ignoring GI with one log line and drawing the frame as it does with the setting off. `GlobalIlluminationProbesTests` (the same class, in its own file): a probe inside a column is moved out of it within 0.45 spacing and stays there; the path between two glowing walls whose probes are inside them is lit once the probes are moved out and dark without relocation (the floor's luminance 0.12 to 0.22, under 0.4 times that without); a probe deep in a block is inactive, is not blended into any more, and is active again (and holds light) 16 updates after the block goes; the probes inside a thin wall are moved out or inactive and the dark room beside it stays dark; without relocation every probe stays active where it is; the visualisation draws one sphere for each active probe (read back from the draw's arguments) and adds nothing when off. `GiVolumeGizmoTests` (Editor): the box of a selected volume is the size, centred on the entity whatever its rotation and scale, none when it is not selected. `GlobalIlluminationMathTests` covers the counts, the limits, the atlas sizes, the selection and layering of volumes and the budget; `GiVolumeScriptTests` (Host) the component through Luau and a scene; `ShaderCompilationTests` and `MetalShaderTests` compile the shaders; `LayoutAndMathTests` pins `GpuFrameData` (now 608 bytes: `GiVolumes` at 592, `GiCount` at 600, the flag bits at 604), `GpuGiVolume` (112) and the push structures (32 each, 48 for the probes').

**Against the path tracer.** In the Cornell-like room (a point light under a white ceiling, the walls 0.75 white and the front open), the light the probes add to the picture (picture with GI minus picture without) is compared with what the path tracer finds after the first bounce (8 bounces minus 1) at six points of the floor and the back wall: the probes give 1.05 to 1.14 times the path tracer's value (the test asserts 0.75 to 1.25). The probes slightly overshoot: their ambient at a hit is read through the same trilinear and bias rules as the forward pass, which smear a little light into corners.

## Shaders in numbers

* The frame record (`GpuFrameData`, 608 bytes) has `GiVolumes` (the device address of the volumes' records, `GpuGiVolume`, 112 bytes each; **never null**, since llvmpipe loads the first record before it checks the count, so without volumes it points at the frame record itself), `GiCount` and the flag bits (`GiFrameFlags.NoVisibility`).
* `GpuGiVolume`: the origin (camera-relative, the box's minimum corner) and the spacing; the probe counts and the number of tiles in a row; the biases (in metres), the hysteresis and the longest distance; the bindless indices and size of each atlas; the first probe this frame, the probes, the rays and the flags; the sampler and the address of the probe data (`Misc.yz`, read where used by `giProbeData(volume, probe)`, an inline pointer cast: no shader keeps a buffer pointer in a variable).
* Storage images are bound at binding (2, 0) as `[format("rgba16f")]` and `[format("rg16f")]` arrays; the second needs the device feature `shaderStorageImageExtendedFormats`, which the Vulkan device now enables where it is supported.
