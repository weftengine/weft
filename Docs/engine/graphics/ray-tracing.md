# Ray tracing

The renderer can build acceleration structures of the frame's meshes, so that a shader can ask what a ray hits (a ray query). **[Ray-traced shadows](#ray-traced-shadows) are the first user**: with
`RenderSettings.RayTracedShadows` the forward pass traces its shadow rays instead of reading shadow maps. The **[path tracer](path-tracer.md)** is the second (a reference renderer, `RenderSettings.PathTracing`). The third and
fourth are [ray-traced reflections](#ray-traced-reflections) (the forward pass traces the specular light of smooth surfaces) and [ray-traced ambient occlusion](#ray-traced-ambient-occlusion) (a compute pass that makes the AO image); the fifth is [global illumination](gi.md) (light probes that trace rays and give the diffuse ambient light). Nothing else uses the
structures, so `RayTracing = On` alone only costs the builds. It is off by default and never required. The code is `RayTracingScene` (what is built and when), the RHI's
`AccelerationStructure` (in [Graphics](graphics.md)) and the shaders `tlas_instances.slang`, `rt.slang` and `rt_trace.slang`.

## Requirements

A Vulkan device that lists `VK_KHR_acceleration_structure`, `VK_KHR_ray_query` and `VK_KHR_deferred_host_operations` and reports the `accelerationStructure` and `rayQuery` features. Then
`GraphicsDevice.SupportsRayQuery` is true, and the device logs one line at start: `Ray tracing: available (acceleration structures and ray queries)`, or `Ray tracing: not available (<reason>)` with the reason (turned off,
or the missing extension or feature). Nothing else depends on it: without support the flag is false, `RenderSettings.RayTracing`, `RayTracedShadows`, `RayTracedReflections`, `RayTracedAo`, `Gi` (when the scene has a `GiVolume`) and `PathTracing` are ignored (a warning that names the ones that are on is logged once), the buffers do not take the structure usage flags and
`CreateBlas` and `CreateTlas` throw `NotSupportedException`.

`GraphicsDeviceOptions.AllowRayQuery = false`, or the environment variable `WEFT_RAY_QUERY=0`, turns the feature off on a GPU that has it (to try the path without it).

**Metal** has no ray tracing here: `SupportsRayQuery` is false (`MTLAccelerationStructure` is not written; see [Help wanted](../../contributing/help-wanted.md)). The shaders are written so that the Metal shading language they compile
to is accepted by the Slang compiler (a test compiles it), but neither Apple's compiler nor a Mac has run it.

## The setting

`RenderSettings.RayTracing` is a `RayTracingMode`: `Off` (the default) or `On`. The structures are built in a frame only when it is `On` (or `RayTracedShadows`, `RayTracedReflections`, `RayTracedAo` or `PathTracing` is true, or `Gi` is on and the scene has an enabled `GiVolume`, which ask for them too) **and** the device supports ray queries. When it is `Off` there are no passes and no
resources: the graph and the memory are what they were. Turning it off frees the top-level structures at once; the bottom-level ones stay with their models until the model is freed.

## What is built, and when

**A bottom-level structure (BLAS) per mesh node of a model.** `GpuModel` owns them and builds each lazily, the first frame the node is drawn with ray tracing on (`RayTracingScene.BlasAddress`). Two nodes with the same
first index, vertex offset, index count and opacity share one. The geometry is the model's own buffers, not a copy: the vertex buffer (positions are the first three floats of the 56-byte vertex) and the model's range of
the geometry pool's index buffer, both read through their device addresses. The BLAS is freed with the model (`GpuModel.FreeResources`, deferred until the GPU is done with it, like the buffers).

* The geometry is **opaque** when the node's class is opaque, and not opaque (candidates are offered to the shader) for the masked and blended classes, so a shader can cut them out with the material's alpha.
* A **per-frame budget** of triangles (`RayTracingScene.DefaultTrianglesPerFrame`, 2^20) bounds the builds of a frame; the first mesh of a frame is always built, so a mesh larger than the budget still gets its turn. A mesh
  over the budget is *deferred*: its instance has no BLAS this frame and is built in a later one. Loading a big scene therefore spreads the builds over frames.
* **A skinned node has a BLAS of its own per instance**, made with `allowUpdate` (`CreateBlas(geometry, name, allowUpdate: true)`) over the frame's skinned vertices (the skinning pass writes them to a per-frame buffer, which gets the
  structure input usage). Its key is the placement (`Placement.Key`: the entity's id, `ulong.MaxValue` for a `RenderScene`) and the node, so two entities of the same model do not share. The structure is made the first
  frame the node is drawn and **refitted** every frame after (*Update skinned BLAS*: a build in `Update` mode, source and destination the same structure, so the cost is far less than a build and the structure keeps its
  size); it is built again from scratch every 64 frames (`RayTracingScene.SkinnedRebuildInterval`), because refits make the tree worse as the pose drifts from the first one, and when the model, the vertex count or the
  index count changed. A structure that was not asked for in a frame is freed (deferred until the GPU is done with it). The refit is not counted against the triangle budget. `RayTracingStats.BlasUpdated` and `SkinnedBlas` report it.

**A top-level structure (TLAS) every frame.** One per frame in flight, with room for every instance of the frame (a power of two, at least 256; made again when too small or four times too large, the old one freed once the GPU
is done with it). It holds **every** instance of the frame, not only the ones the camera sees: a ray may leave the view. The passes, in the graph:

1. *Build BLAS* (only when a mesh was built this frame): one batched command for all of them, with the scratch memory of a transient buffer.
2. *TLAS instances*: a compute pass (`tlas_instances.slang`, one thread per instance) turns the frame's `GpuInstance` records into the 64-byte instance records of the structure.
3. *Build TLAS*: the structure is built from those records. It begins with a global acceleration structure barrier, because the TLAS refers to the BLASes by address (those of this frame's *Build BLAS* and those of earlier frames).

The passes are added right after *Skinning* and before the cull and the shadow and forward passes (the position is the same with or without ray-traced shadows), and *Update skinned BLAS* comes between *Build BLAS* and
*TLAS instances*. A skinned structure is shared by the frames in flight, so the shaders of the previous frame may still be reading it when the next frame refits it: the barrier before the refit (`AccelerationStructureBarrier(afterShaders: true)`) also waits for the compute, vertex and fragment stages.

`renderer.RayTracingStats` reports the last frame: `BlasBuilt`, `BlasTriangles`, `BlasDeferred`, the TLAS's `TlasInstances` and `TlasActive` (the ones with a BLAS), and `StructureBytes` (all the structures' memory;
`device.AccelerationStructureCount` and `AccelerationStructureBytes` count them on the device).

## The top-level structure's instances

| Field | Value |
| --- | --- |
| transform | the instance's world matrix as the 3x4 rows the structure takes. The engine's matrices are row-vector (`p * M`, the translation in the fourth row), so the structure's rows are the matrix's columns: row 0 = (M11, M21, M31, M41). A mirroring matrix (a negative determinant) sets no flag: a ray query decides the front face in the object's space, where the winding is the mesh's own, so the front of a mirrored instance is still the side its normals face. |
| custom index | the **index of the instance in the frame's `Instance` array** (`common.slang`): from a hit, `instances[customIndex]` gives the vertices, the indices (`FirstIndex`, `IndexCount`), the materials and the flags |
| mask | 1 opaque, 2 masked, 4 blended, 8 skinned (`RT_MASK_*` in `rt.slang`); 0 for an instance without a BLAS, so no ray hits it |
| flags | opaque class: force opaque; masked and blended: force non-opaque; always with the triangle facing cull disabled (the engine draws both sides of a surface that asks for it, and a ray should not depend on that) |
| BLAS address | the instance's `GpuInstance.Blas` (0 for none: the record is made inactive, with a zero address) |

The positions in the frame are **camera-relative** (the world is double precision, the GPU's single), so the transforms are too, and the rays of a pass are in the frame's camera-relative space.

`GpuInstance` grew to 224 bytes for this: `Blas` (the bottom-level structure's device address, 0 for none) at offset 208, and `Indices` at offset 216 (the address of the model's index range, 0 unless ray tracing is on: the shader that alpha-tests a hit reads the
triangle's vertices through it). `LayoutAndMathTests` and `common.slang`'s `Instance` agree.

## From a shader

**The handle is the structure's device address.** `SceneRenderer` keeps the frame's TLAS (`RayTracingStructure(slot)`) and a pass pushes `AccelerationStructure.Address` (a `uint64`) with its other
pointers; the shader makes the structure with `RaytracingAccelerationStructure(address)` (SPIR-V's `OpConvertUToAccelerationStructureKHR`). No descriptor is needed, and the bindless layout does not change. Metal cannot
convert an address, so there (once it is written) the structure is a member of the bindless block: `common.slang` adds `tlas` to `BindlessResources` only in the Metal build of a shader that defines `WEFT_RAY_TRACING`, and `rt.slang`, which
defines it, must be included before `common.slang` (it includes it itself). `rtStructure(address)` hides the difference.

`rt.slang` has the helpers:

* `traceClosest(tlas, origin, direction, tMin, tMax, mask, instances, seed)` returns an `RtHit` (`hit`, `instance`, `primitive`, `barycentrics`, `t`, `frontFace`), the nearest hit of an instance whose mask has a bit in `mask`.
* `traceAnyHit(...)` is the same ray, ending the search at the first hit: it answers whether anything is in the way (shadows).
* `rtAcceptCandidate(instances, instance, primitive, barycentrics, seed)` alpha-tests a candidate on a non-opaque surface: it reads the three vertices (the index through `Instance.indices`), interpolates the UVs at the barycentrics,
  samples the base color texture at mip 0 and compares `baseColorFactor.a * texture.a` with the material's cutoff. It accepts everything when `instances` is 0 (`traceClosest` and `traceAnyHit` take it as a parameter, 0 by
  default), when the instance is not masked, or when the instance has no index address. A non-zero `seed` (the last parameter, 0 by default) also makes a *blended* instance solid with the probability of its alpha
  (a hash of the seed, the instance and the primitive): stochastic transparency, which only the [path tracer](path-tracer.md) asks for.

A shader that traces rays carries `RT_ENTRY_POINT` on its entry point, which names the SPIR-V ray query capability (Slang would add it to the profile with a warning). A ray query is a compute or fragment shader tool:
there are no ray tracing pipelines and no shader binding tables.

`rt_trace.slang` is a small compute shader that traces a buffer of rays and writes the hits: the tests use it, and so can a tool. Every ray tracing shader is in `ShaderCompilationTests` (it compiles to SPIR-V and
Metal shading language) and in `NoShaderKeepsABufferPointerInAVariable` (older SPIR-V validators refuse a function-scope variable that holds a buffer pointer).

One thing to know when writing a trace: reading the committed hit's properties (`CommittedInstanceID` and the like) with no committed hit is undefined, and a software driver crashes on it. `rtCommitted` reads them only
after `CommittedStatus()` says a triangle was hit.

## Memory and barriers

* A structure is a buffer (`BufferUsage.AccelerationStructureStorage`, its size from the driver's build sizes, rounded to 256 bytes) and the structure on it. The scratch memory of a build is a transient buffer of the
  graph, and its address is rounded up to `minAccelerationStructureScratchOffsetAlignment` (`device.AccelerationStructureScratchAlignment`).
* The vertex buffers of models and the geometry pool's blocks get `BufferUsage.AccelerationStructureInput` (usable as build input) only when the device supports ray queries.
* The render graph knows three buffer states for them: `BufferState.AccelerationStructureInput` (read by a build), `AccelerationStructureWrite` (a build writes it) and `AccelerationStructureRead` (a shader traces it).
  The TLAS's *Build TLAS* pass imports it as an output of the graph, so the passes after it see it read.
* Per-frame memory: the 64-byte records (instance count x 64 bytes) and the TLAS (about 64 bytes an instance plus its overhead); the BLASes are the size of the geometry (a few times the index count).

## Tests

`RayTracingTests` (GPU tests; they skip when the device does not support ray queries, which a CI runner's software Vulkan driver may not): rays at one triangle compared with a CPU Moller-Trumbore, misses included; two
instances with a 5 km translation, a non-uniform scale, a rotation and a mirror; the instance records' content; a real `GpuModel` mesh at a non-zero index and vertex offset; opaque against non-opaque candidates and the
masks; freeing a structure gives its memory back; the TLAS built again the next frame after an instance moved; the triangle budget; freeing a model and turning the setting off; the setting off (no passes, no resources);
and a device without support (the setting ignored, one log line). `LayoutAndMathTests` pins the record layouts.

## Ray-traced shadows

`RenderSettings.RayTracedShadows` (default false; the player setting `graphics.ray_traced_shadows`, see the [manual page](../../manual/graphics/ray-traced-shadows.md)) replaces the shadow maps with rays. It needs a device that
supports ray queries and `RenderSettings.Shadows` true; otherwise it does nothing (the first time a frame asks for it on a device without support, one warning is logged and the shadow maps are drawn as if it were off).

**The variant.** `forward.slang` has one ray tracing variant, `WEFT_RT` (`forward.slang.wimp`: `<Variant><Define name="WEFT_RT"/></Variant>`, imported to SPIR-V; it also compiles to Metal shading language, which no Mac has run). It
includes `rt.slang`, `rt_shadows.slang` and `rt_reflections.slang` and its fragment entry carries `RT_ENTRY_POINT`. **One variant serves both features**: a frame draws with it when it traces its shadows, its reflections or both, and
each feature is switched in the frame's data (`GpuFrameData.RayShadows` and `RayReflections`, all zero when off; the shader branches on them), so a material shader has two forward pipelines (plain and ray tracing) and not four.
`SceneRenderer` builds the pipelines the first time a frame needs them (`OnDemandPipelines`, a `ReloadablePipelines` made synchronously: a hitch the first frame, once; a shader that does not build is logged once and not tried again); a device that cannot trace rays never compiles it. With neither feature on the plain shader
is drawn (`SceneRenderer.LastFrameUsedRayForward` says which, for tests). A custom [material shader](../../manual/graphics/custom-material-shaders.md) gets the variant as well (`MaterialShaderPass.ForwardRt`, built in the background and
only on a device with ray queries; the importer's artifact has it as the variant `forwardrt`), so a material with its own function still shades with ray-traced shadows and reflections.

**The frame record.** `GpuFrameData.Tlas` (offset 392) is the device address of this frame's TLAS, written once the frame has added its acceleration structure passes (the slot's structure is made, or made bigger, by then) and read by every pass that traces against it, and `GpuFrameData.RayShadows` (offset 560; the
record is 608 bytes: the reflections added `RayReflections` at 576 and the [probe volumes](gi.md) `GiVolumes` at 592, `GiCount` at 600 and the flag bits at 604) holds `x` the cosine of half the sun's angular diameter, `y` the rays per pixel and light (1 to 8), `z` flag bits (`RayShadowFlags.Sun` = 1, `Local` = 2). The forward pass reads the structure
(`ReadAccelerationStructure`, state `AccelerationStructureRead`), which orders it after *Build TLAS*.

**The sun.** `rtSunVisibility`: a direction chosen uniformly in the cone of the sun's angular radius (`RenderSettings.SunAngularDiameter`, 0.53 degrees by default, 0 to 20) around the direction of the sun, one ray per sample, any-hit,
`tMax` 1e5, masks opaque and masked. The result is the share of samples that reach the sky; with one sample per pixel it is 0 or 1, and the noise is what a penumbra looks like. The noise is the interleaved gradient noise
of the pixel, rotated by the R2 sequence of the frame number (`counts.z`), so successive frames sample different points and TAA averages them. **Without TAA a penumbra is noisy**: raise `RayTracedShadowSamples` (up to 8).

**The ray's origin** is the world position offset along the geometric normal of the face (from the derivatives of the position, turned to face the viewer) by `0.003 + 0.0004 * viewDepth` meters, so a surface does not shadow itself
and the offset stays small close and far. The pixel's own triangle is never missed by more than a millimeter at the distances the engine shades at.

**Local lights.** A point or spot light that casts uses `rtLocalVisibility`: a point on a disc of the light's `sourceRadius` (`Light.SourceRadius`, meters, 0 by default: a point of light with a hard shadow) that faces the
receiver (a sphere would be a little more correct, and the same at a distance), and a ray ended just before the light. There is no atlas, so **every light that casts has a shadow**, however many: the atlas's limit (two
point lights of a 1024 atlas of 256 tiles) is the shadow maps'. A cost: a ray per light and sample per pixel the light reaches, and the cluster list says which lights those are.

**No shadow-map passes.** When the frame traces its shadows there are no *Shadow cascade N* and no *Local shadows* passes, no shadow views in the cull, and `DebugView.ShadowCascades` shows nothing.

**Alpha-tested casters.** The structure's masked instances are not opaque: the query offers each candidate to `rtAcceptCandidate` (above), which cuts out the texels whose alpha is below the cutoff. It uses the base color
**texture** alpha only: a material graph's alpha (which belongs to the pixel's material, not the one the ray hits) is not run, so a graph that cuts holes by something else than the base color's alpha casts a solid shadow.
Blended instances (mask 4) do not cast, as in the shadow maps.

**Skinned casters** are in the structure as described above; their shadow follows the pose of the frame.

**Costs.** The forward pass takes the rays: a ray query per pixel per light in the shader's inner loop, which is cheap for a few lights and meshes of the size of a scene and grows with both. The structures' memory is in
`RayTracingStats.StructureBytes`. The skinned refit is a fraction of a build, a few microseconds a thousand triangles.

**Not done.** Shadows from a blended surface, colored (stained glass) shadows, the soft shadow of an area light that is not a disc, a denoiser (TAA is the only filter), and the Metal path (the shader compiles; no device ran it).

**Tests.** `RayTracedShadowTests` (GPU, skipped without ray queries except the last): the footprint of a box's shadow against the analytic one (the hull of its corners carried along the light) and against the shadow maps away from
the edge; no acne on a plane at a grazing sun; the penumbra width growing with the sun's diameter and the occluder's height; a masked checker against an opaque copy; a blended surface casting nothing; more shadowed point lights
than the atlas holds; `SourceRadius` softening a point light's shadow; a skinned caster whose shadow follows its joint, with the structure refitted and the structure count constant; the setting off on a device with support
(no ray passes); and a device without support (an identical picture with the setting on or off, one log line). `ShaderCompilationTests` compiles the variant (SPIR-V and MSL) and checks it for buffer pointers in variables;
`LayoutAndMathTests` pins `GpuFrameData` and `GpuInstance`.

## Shared hit shading

`rt_material.slang` holds what a hit is made of, for every shader that shades what a ray found: `RtSurface` (the point and the interpolated attributes of the hit, in the frame's camera-relative space) and `rtLoadHit` (the triangle's vertices
read through the instance record, with the ray cone's texture level of detail), `rtSample` and `rtShade` (the material's `BsdfSurface` from the same `Material` record the forward pass reads, with the textures at the cone's level), and the
helpers that weigh the frame's lights (`rtLightIlluminance`, `rtLightWeight`). The functions take the frame's data (`FrameData*`) and read the instance record field by field, as everything that holds pointers must (see above).
`rtSky` (what a ray that misses sees: the environment, or the hemisphere's colours) is there too. `rt_lighting.slang` holds `rtHitRadiance`, the light a hit sends back (emission, the sun and one local light with shadow rays, and a diffuse ambient term the caller brings), which the light probes' rays use and the reflections' `rtShadeReflected` is made of. The [path tracer](path-tracer.md) was the first user of `rt_material.slang`; the forward pass's reflections are the second, the [probes](gi.md) the third, and `PathTracerTests` are the guard that moving the code changed nothing.

## Ray-traced reflections

`RenderSettings.RayTracedReflections` (default false; the player setting `graphics.ray_traced_reflections`, see the [manual page](../../manual/graphics/ray-traced-reflections.md)) replaces the prefiltered environment's lookup in the
specular term of the forward pass's ambient light with the radiance of a ray, for the smooth surfaces. It needs a device that supports ray queries and is ignored otherwise (the same one-time log line names it). It uses the
forward variant above (`rt_reflections.slang`), so it adds no pipeline of its own. `RayTracedReflectionsMaxRoughness` (0.5) is the roughness above which a surface keeps the environment.

**The ray.** Where `forward.slang` finds `specularRadiance`, a surface with a base specular lobe that is not anisotropic (`!bsdfIsAnisotropic`) and a roughness below the limit draws one direction per pixel and frame from the GGX
distribution of visible normals of the lobe (`bsdfSampleVisibleNormal` of `bsdf.slang`, the sampling of the path tracer, in the frame of the shading normal) and reflects the view direction about the normal it picked. The noise is
`rtNoise2` (the interleaved gradient noise of the pixel moved along the R2 sequence by the frame's number), with its own salt, as the shadows have. A direction that goes under the triangle's own plane falls back to the mirror
direction, and that, if it too is under it, to the mirror about the triangle. The origin is offset along the triangle's normal by the shadows' distance (`rtShadowOrigin`). `traceClosest` with mask opaque and masked (the blended
surfaces are **not in the mask: a reflection does not show a see-through surface**, it is not solid there either), `instances` set so that masked surfaces are cut out by their alpha, no seed, `tMax` 1e4.

**The hit.** `rtLoadHit` and `rtShade` give the surface (the ray's cone at the hit is the pixel's footprint at the reflecting point and the distance traveled). The hit's light is, in `rtShadeReflected`:

* the emission (under the clearcoat's dimming), or for an unlit material its color divided by the exposure, so that it is what the unlit color is on screen after the exposure;
* the sun, with the BSDF and one shadow ray (`traceAnyHit`, no cone: a reflection is not the place of a penumbra), when the sun casts a shadow (`RayReflectionFlags.Sun`);
* **one** local light, picked in proportion to `rtLightWeight` (its illuminance's luminance times a cosine, as the path tracer picks) and its light scaled by the inverse of the pick's probability, with a shadow ray when the light has a shadow
  (`Light.spot.z` not negative: a tile in the atlas, or 0 when the shadows are traced) and the flag `RayReflectionFlags.Local` says shadows are on;
* the diffuse light on the hit's diffuse lobes (`bsdfImageBased` with no specular): the [light probes'](gi.md) where the hit is inside a `GiVolume`, else the environment's irradiance, or the two-color hemisphere.

It is a **one-bounce approximation**: no specular at the hit beyond what `evaluateLight` gives the direct lights, no reflection in what is seen, no light that bounced twice, and no occlusion of the hit's own ambient light (a room seen
in a mirror is lit by the sky's irradiance as if it were open). A ray that hits nothing sees the environment at its sharpest (`environmentRadiance(frame, L, 0)`) or the hemisphere's colors.

**Use.** The traced radiance replaces `specularRadiance` in `bsdfImageBased` / `bsdfAmbient` by a weight, `rtReflectionWeight`: 1 below 0.7 times the maximum roughness, falling linearly to 0 at it, so that there is no edge, and the
specular occlusion goes the same way to 1 for the traced part (the ray saw what hides the reflection). At weight 0 the surface is exactly what it was. The **clearcoat's lobe and anisotropic lobes keep the environment**: a coat is
not traced (a later step), and an anisotropic lobe is not isotropic enough for one ray of the isotropic distribution.

**Noise and cost.** One ray per pixel is noisy where the lobe is wide: the sample is one direction of the lobe, so it flickers between what the lobe sees. Temporal anti-aliasing averages the frames; without it a surface of roughness 0.3 shows grain. There is
no denoiser and no half-resolution trace in this step. The ray is traced for every pixel of a smooth surface (a cost that grows with the screen's share of such surfaces, and with the lights, which the pick loops over twice).

## Ray-traced ambient occlusion

`RenderSettings.RayTracedAo` (default false; the player setting `graphics.ray_traced_ao`) makes the AO image with rays. `RayTracedAoRays` (1 to 8, 1 by default) is the rays per pixel and frame; the rays' length is `GtaoRadius` and the
result's strength is `GtaoStrength`, so the same two settings tune either.

**The pass.** When the setting is on, the device supports ray queries and the frame has a top-level structure, a compute pass **"RT AO"** (`rt_ao.slang`, `computeRtAo`) takes the place of GTAO's horizon pass ("GTAO"), whether `Gtao` is on or not;
GTAO's bilateral denoise ("GTAO denoise") follows it unchanged and writes the image the forward pass reads (`postMaps.x`). Without ray queries, or without the setting, GTAO's pass runs when `Gtao` is on, as before (a test checks that the
setting changes nothing on a device without ray queries). The pass declares that it reads the structure (`ReadAccelerationStructure`) and the depth, which orders it after "Build TLAS" and the depth prepass. Its pipeline is made
the first frame that asks for it.

**The rays.** The position and normal of the pixel come from the depth exactly as GTAO has them: `gtao_depth.slang` holds `loadDepth`, `reconstructViewPosition` and `reconstructViewNormal`, which `gtao.slang` and `rt_ao.slang` both include
after declaring a `push` with `frame`, `depth`, `width` and `height` (the AO image's binding is in it too). The point and normal are turned to the camera-relative world with the view matrix (a rotation, so the transpose is the inverse),
`RayTracedAoRays` directions are drawn with a density proportional to the cosine about the normal (so every ray counts the same), noise as above, and each is a `traceAnyHit` with mask opaque and masked (cut-outs are cut out), the origin
offset as for the shadows and `tMax` the radius. The AO is `1 - blocked / rays`, raised to the strength (`pow(max(ao, 1e-4), strength)`, as GTAO applies it). The frame's number is GTAO's too (the TAA's frame index, 0 without TAA, so
the pattern does not flicker without TAA).

**Against GTAO.** The rays see the whole scene: what is off screen, behind a surface or thinner than a pixel occludes. They do not fade by distance inside the radius (a hit anywhere in it counts whole), which GTAO's horizon weights do.
The noise of one ray per pixel is what GTAO's denoise and TAA remove; eight rays are smooth with a still camera.

**Tests.** `RayTracedReflectionTests` (GPU, skipped without ray queries except the last): a mirror that shows a red box behind the camera (the case screen-space reflections cannot do) where the setting off shows the environment; a surface rougher
than the limit that is bit for bit the picture without the setting, one under it that differs, and the limit's effect; a masked checker in the mirror whose holes show what is behind it, against an opaque copy; a mirror that sees
nothing matching the environment's lookup; the AO at a box's foot against the open ground and a ground with no box (about 1); eight rays against one; the forward variant used for reflections alone, shadows alone, both and neither (and
not made when nothing asks); "RT AO" in place of "GTAO" after "Build TLAS" and the depth prepass whatever `Gtao` says; and a device without ray queries (both settings ignored with one log line naming them, the picture and the AO view
identical to the settings off). `ShaderCompilationTests` compiles `rt_ao.slang` and the variant (SPIR-V and MSL; `MetalShaderTests` too), checks them for buffer pointers in variables and that `pathtrace.slang`, the variant and the AO shaders
include the shared modules; `ShaderImportTests` imports the engine's shaders and finds the variant `WEFT_RT=1` in `forward.slang`'s bundle; `LayoutAndMathTests` pins `GpuFrameData` (608 bytes) and `GpuRtAoPush` (48).

## Limits

* Metal: not written (see above).
* Reflections are one bounce and have no denoiser or half-resolution trace; the AO has none either (GTAO's 3x3 filter and TAA only).
* The BLAS of a mesh is never rebuilt or compacted; a model that is reloaded is a new model.
* A BLAS is one per mesh node, with its own buffer (no pooling of the small ones).
* A terrain is in the structure as tiles of a coarse mesh with one low-resolution colour map, not as the surface that is drawn: see [Terrain](../terrain.md#ray-tracing).
* The consumers are the shadows, the reflections, the ambient occlusion, the [light probes](gi.md) and the [path tracer](path-tracer.md); the [global illumination](gi.md) from probes is the fifth.
