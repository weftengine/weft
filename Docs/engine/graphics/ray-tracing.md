# Ray tracing

The renderer can build acceleration structures of the frame's meshes, so that a shader can ask what a ray hits (a ray query). It is a foundation: **nothing drawn in a frame uses it yet** (no reflections, shadows or
occlusion from rays), so turning it on only costs the builds. It is off by default, never required, and a game maker has no switch for it yet. The code is `RayTracingScene` (what is built and when), the RHI's
`AccelerationStructure` (in [Graphics](graphics.md)) and the shaders `tlas_instances.slang`, `rt.slang` and `rt_trace.slang`.

## Requirements

A Vulkan device that lists `VK_KHR_acceleration_structure`, `VK_KHR_ray_query` and `VK_KHR_deferred_host_operations` and reports the `accelerationStructure` and `rayQuery` features. Then
`GraphicsDevice.SupportsRayQuery` is true, and the device logs one line at start: `Ray tracing: available (acceleration structures and ray queries)`, or `Ray tracing: not available (<reason>)` with the reason (turned off,
or the missing extension or feature). Nothing else depends on it: without support the flag is false, `RenderSettings.RayTracing` is ignored (a warning is logged once), the buffers do not take the structure usage flags and
`CreateBlas` and `CreateTlas` throw `NotSupportedException`.

`GraphicsDeviceOptions.AllowRayQuery = false`, or the environment variable `WEFT_RAY_QUERY=0`, turns the feature off on a GPU that has it (to try the path without it).

**Metal** has no ray tracing here: `SupportsRayQuery` is false (`MTLAccelerationStructure` is not written; see [Help wanted](../../contributing/help-wanted.md)). The shaders are written so that the Metal shading language they compile
to is accepted by the Slang compiler (a test compiles it), but neither Apple's compiler nor a Mac has run it.

## The setting

`RenderSettings.RayTracing` is a `RayTracingMode`: `Off` (the default) or `On`. The structures are built in a frame only when it is `On` **and** the device supports ray queries. When it is `Off` there are no passes and no
resources: the graph and the memory are what they were. Turning it off frees the top-level structures at once; the bottom-level ones stay with their models until the model is freed.

## What is built, and when

**A bottom-level structure (BLAS) per mesh node of a model.** `GpuModel` owns them and builds each lazily, the first frame the node is drawn with ray tracing on (`RayTracingScene.BlasAddress`). Two nodes with the same
first index, vertex offset, index count and opacity share one. The geometry is the model's own buffers, not a copy: the vertex buffer (positions are the first three floats of the 56-byte vertex) and the model's range of
the geometry pool's index buffer, both read through their device addresses. The BLAS is freed with the model (`GpuModel.FreeResources`, deferred until the GPU is done with it, like the buffers).

* The geometry is **opaque** when the node's class is opaque, and not opaque (candidates are offered to the shader) for the masked and blended classes, so a shader can cut them out with the material's alpha.
* A **per-frame budget** of triangles (`RayTracingScene.DefaultTrianglesPerFrame`, 2^20) bounds the builds of a frame; the first mesh of a frame is always built, so a mesh larger than the budget still gets its turn. A mesh
  over the budget is *deferred*: its instance has no BLAS this frame and is built in a later one. Loading a big scene therefore spreads the builds over frames.
* **Skinned instances are not in the structure** in this version (their vertices are rewritten every frame; a per-frame rebuild is not done). They have no BLAS and are inactive in the top-level structure.

**A top-level structure (TLAS) every frame.** One per frame in flight, with room for every instance of the frame (a power of two, at least 256; made again when too small or four times too large, the old one freed once the GPU
is done with it). It holds **every** instance of the frame, not only the ones the camera sees: a ray may leave the view. The passes, in the graph:

1. *Build BLAS* (only when a mesh was built this frame): one batched command for all of them, with the scratch memory of a transient buffer.
2. *TLAS instances*: a compute pass (`tlas_instances.slang`, one thread per instance) turns the frame's `GpuInstance` records into the 64-byte instance records of the structure.
3. *Build TLAS*: the structure is built from those records. It begins with a global acceleration structure barrier, because the TLAS refers to the BLASes by address (those of this frame's *Build BLAS* and those of earlier frames).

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

`GpuInstance` grew to 224 bytes for this: `Blas` (the bottom-level structure's device address, 0 for none) at offset 208, and a pad. `LayoutAndMathTests` and `common.slang`'s `Instance` agree.

## From a shader

**The handle is the structure's device address.** `SceneRenderer` keeps the frame's TLAS (`RayTracingStructure(slot)`) and a pass pushes `AccelerationStructure.Address` (a `uint64`) with its other
pointers; the shader makes the structure with `RaytracingAccelerationStructure(address)` (SPIR-V's `OpConvertUToAccelerationStructureKHR`). No descriptor is needed, and the bindless layout does not change. Metal cannot
convert an address, so there (once it is written) the structure is a member of the bindless block: `common.slang` adds `tlas` to `BindlessResources` only in the Metal build of a shader that defines `WEFT_RAY_TRACING`, and `rt.slang`, which
defines it, must be included before `common.slang` (it includes it itself). `rtStructure(address)` hides the difference.

`rt.slang` has the helpers:

* `traceClosest(tlas, origin, direction, tMin, tMax, mask)` returns an `RtHit` (`hit`, `instance`, `primitive`, `barycentrics`, `t`, `frontFace`), the nearest hit of an instance whose mask has a bit in `mask`.
* `traceAnyHit(...)` is the same ray, ending the search at the first hit: it answers whether anything is in the way (shadows).
* `rtAcceptCandidate(instance, primitive, barycentrics)` is the extension point for alpha testing: a candidate on a non-opaque surface is offered to it, and a pass that cuts out masked surfaces reads the material at
  the barycentrics and compares the alpha with the cutoff. It accepts everything now.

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

## Limits

* Metal: not written (see above).
* Skinned instances are missing from the structure.
* The BLAS of a mesh is never rebuilt or compacted; a model that is reloaded is a new model.
* A BLAS is one per mesh node, with its own buffer (no pooling of the small ones).
* Nothing in the frame consumes the structure yet: the first users (shadows, reflections, ambient occlusion by rays) come later, and the manual gets a page when there is something to see.
