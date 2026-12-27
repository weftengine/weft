# Ray tracing

Hardware ray queries (`VK_KHR_acceleration_structure` + `VK_KHR_ray_query`) build per-frame BLAS/TLAS acceleration structures for five consumers: [ray-traced shadows](#ray-traced-shadows), [ray-traced reflections](#ray-traced-reflections), [ray-traced ambient occlusion](#ray-traced-ambient-occlusion), [global illumination](gi.md), and the [path tracer](path-tracer.md). Primary code: `RayTracingScene` (lifecycle/passes), `AccelerationStructure` ([Graphics](graphics.md)), and shaders `tlas_instances.slang`, `rt.slang`, `rt_trace.slang`, `rt_material.slang`, `rt_lighting.slang`, `rt_shadows.slang`, `rt_reflections.slang`, and `rt_ao.slang`.

## Requirements

- **Vulkan:** Requires `VK_KHR_acceleration_structure`, `VK_KHR_ray_query`, and `VK_KHR_deferred_host_operations` with `accelerationStructure` and `rayQuery` features. Sets `GraphicsDevice.SupportsRayQuery` and logs availability once at startup.
- **Fallback:** When unsupported (or disabled via `GraphicsDeviceOptions.AllowRayQuery = false` / `WEFT_RAY_QUERY=0`), all RT settings are ignored with a single warning, buffers omit acceleration-structure input flags, and `CreateBlas`/`CreateTlas` throw `NotSupportedException`.
- **Metal:** Not implemented (`SupportsRayQuery = false`; see [Help wanted](../../contributing/help-wanted.md)). Shaders compile to MSL via Slang but have not been run on Apple hardware.

## Activation and structure lifecycle

Acceleration structures build only when `SupportsRayQuery` is true and at least one feature is active (`RenderSettings.RayTracing == On`, `RayTracedShadows`, `RayTracedReflections`, `RayTracedAo`, `PathTracing`, or `Gi` with an enabled `GiVolume`). Otherwise, zero passes or resources are allocated. Disabling frees TLASes immediately; static BLASes persist with their `GpuModel` until disposal.

### Bottom-level structures (BLAS)

- **Static meshes:** Owned by `GpuModel` and built lazily on first draw (`RayTracingScene.BlasAddress`). Nodes sharing `(firstIndex, vertexOffset, indexCount, opacity)` share one BLAS. Reads the model's vertex buffer (56 B stride, position at offset 0) and geometry pool index range directly via device addresses. Opaque nodes mark geometry opaque; masked/blended nodes mark non-opaque for shader candidate filtering.
- **Triangle budget:** `RayTracingScene.DefaultTrianglesPerFrame` (`2^20`) caps new BLAS builds per frame (the first mesh always builds so oversized meshes progress; excess meshes defer to subsequent frames).
- **Skinned meshes:** One `allowUpdate` BLAS per `(Placement.Key, node)` over the frame's skinned vertex buffer. Refitted in-place every frame (*Update skinned BLAS*, excluded from triangle budget) and rebuilt from scratch every `64` frames (`SkinnedRebuildInterval`) or on topology change. Unused skinned BLASes free via `Frame.Defer`.

### Top-level structure (TLAS) and pass order

One TLAS per frame in flight, sized to power-of-two capacity (`≥ 256`, resized when full or `4×` oversized), containing **all** frame instances (including off-screen geometry for escaping rays). Passes execute right after *Skinning* and before *Cull*:

1. ***Build BLAS*** (when new static/skinned BLASes are queued): single batched build using a transient scratch buffer aligned to `device.AccelerationStructureScratchAlignment`.
2. ***Update skinned BLAS*** (when skinned BLASes refit): preceded by `AccelerationStructureBarrier(afterShaders: true)` because skinned BLASes are shared across frames in flight and previous-frame shaders may still trace them.
3. ***TLAS instances*** (`tlas_instances.slang`): compute pass converting `GpuInstance` records into 64-byte hardware instance descriptors.
4. ***Build TLAS***: preceded by a global acceleration structure barrier; imported as a graph output so downstream passes (`ReadAccelerationStructure`) synchronize properly.

### TLAS instance record mapping

| Field | Value |
| --- | --- |
| `transform` | Camera-relative `World` transposed to 3×4 row-major (row 0 = `M11, M21, M31, M41`). Mirroring matrices set no flip flag (front-face is evaluated in object space); joints that mirror a skinned mesh do (`INSTANCE_MIRRORED_SKIN`), since its structure holds the skinned vertices. |
| `customIndex` | Index into the frame's `Instance` array (`common.slang`), providing vertices, `Indices`, `Materials`, and `Flags`. |
| `mask` | `1` opaque, `2` masked, `4` blended, `8` skinned (`RT_MASK_*`); `0` when `Blas == 0` (inactive). |
| `flags` | Opaque: `FORCE_OPAQUE`; masked/blended: `FORCE_NO_OPAQUE`; always `TRIANGLE_FACING_CULL_DISABLE`. |
| `accelerationStructureReference` | `GpuInstance.Blas` (`0` disables instance). |

`GpuInstance` (224 B) stores `Blas` at offset `208` and `Indices` (index range device address, `0` when RT off) at `216`. Render graph tracks `BufferState.AccelerationStructureInput`, `AccelerationStructureWrite`, and `AccelerationStructureRead`. Stats live in `renderer.RayTracingStats` and `device.AccelerationStructureCount`/`Bytes`.

## Shader interface (`rt.slang`, `rt_material.slang`, `rt_lighting.slang`)

Passes bind the TLAS by **device address** (`GpuFrameData.Tlas`, offset `392`), converted via `RaytracingAccelerationStructure(address)` (`OpConvertUToAccelerationStructureKHR`) with no bindless layout changes on Vulkan (`rtStructure(address)` abstracts Metal's `BindlessResources.tlas` slot when `WEFT_RAY_TRACING` is defined before `common.slang`). The passes are compute and fragment shaders with ray queries (no RT pipelines or SBTs). A shader that reads a texture of what a ray hit marks the index with `NonUniformResourceIndex`: neighbouring rays hit different materials.

- `traceClosest(tlas, origin, dir, tMin, tMax, mask, instances = 0, seed = 0)` → `RtHit` (`hit`, `instance`, `primitive`, `barycentrics`, `t`, `frontFace`). `rtCommitted` guards committed-hit reads behind `CommittedStatus()` to prevent software-driver crashes on misses.
- `traceAnyHit(...)` → `bool` (terminates on first accepted hit for shadows/AO).
- `rtAcceptCandidate(instances, instance, primitive, barycentrics, seed)`: alpha-tests masked hits against mip 0 of the base-color texture; with non-zero `seed` (path tracer only), applies stochastic transparency to blended hits via hashed alpha.
- **Shared hit shading:** `rt_material.slang` provides `rtLoadHit` (interpolated vertex attributes + ray-cone LOD), `rtSample`/`rtShade` (`BsdfSurface` matching `forward.slang`), `rtSky`, and `rtLightIlluminance`/`rtLightWeight`. `rt_lighting.slang` provides `rtHitRadiance` (emission + shadowed sun + 1 importance-sampled local light + caller-supplied diffuse ambient), shared by reflections and GI probes.
- **SPIR-V invariant:** No function-scope variable may hold a buffer pointer (enforced by `NoShaderKeepsABufferPointerInAVariable`); instance fields are loaded inline from `FrameData*`.

## Ray-traced shadows

`RenderSettings.RayTracedShadows` (`graphics.ray_traced_shadows`, requires `Shadows = true`) replaces shadow maps with inline ray queries in the forward pass. When active, *Shadow cascade 0–3*, *Local shadows*, and shadow cull views are omitted (`DebugView.ShadowCascades` is empty).

- **Unified forward variant (`WEFT_RT`):** `forward.slang` ships one RT variant (`forwardrt` for custom material shaders, `MaterialShaderPass.ForwardRt`) serving both RT shadows and RT reflections via `OnDemandPipelines` (built lazily on first use). Runtime toggles live in `GpuFrameData.RayShadows` (offset `560`: `x = cos(sunRadius)`, `y = samples [1..8]`, `z = Sun|Local` flags) and `RayReflections` (`576`).
- **Ray origin:** Offset along face-forward geometric normal (position derivatives) by `0.003 + 0.0004 * viewDepth` m to avoid self-intersection.
- **Sun (`rtSunVisibility`):** Uniform cone sampling over `SunAngularDiameter` (default `0.53°`, range `0–20°`), `traceAnyHit` (`tMax = 1e5`, opaque + masked), jittered with pixel IGN rotated by frame R2 sequence (filtered by TAA; raise `RayTracedShadowSamples` up to `8` without TAA).
- **Local lights (`rtLocalVisibility`):** Samples a receiver-facing disc of `Light.SourceRadius` (default `0` = hard point shadow) per clustered light reaching the pixel. Removes the shadow-atlas light count cap; cost scales with active lights × samples.
- **Casters:** Masked alpha-testing uses base-color texture alpha only (custom material graphs are not evaluated on hits); blended surfaces cast no shadows; skinned meshes shadow from their refitted pose.

## Ray-traced reflections

`RenderSettings.RayTracedReflections` (`graphics.ray_traced_reflections`) replaces environment specular IBL for smooth isotropic base lobes (`roughness < RayTracedReflectionsMaxRoughness`, default `0.5`) inside the `WEFT_RT` forward pass (`rt_reflections.slang`).

- **Ray generation:** 1 ray/pixel/frame sampled from GGX visible normals (`bsdfSampleVisibleNormal`) using `rtNoise2` (IGN + R2), falling back to mirror reflection if below the geometric plane. Traces opaque + masked (`tMax = 1e4`; blended surfaces are invisible).
- **Hit shading (`rtShadeReflected`):** Emission (or unlit color / exposure) + shadowed sun (hard ray) + 1 importance-sampled local light (`rtLightWeight`, shadowed if `Light.spot.z >= 0`) + diffuse ambient (GI volume if inside, else environment/hemisphere). Misses sample sharp environment (`mip 0`).
- **Blending:** Weight `rtReflectionWeight` is `1.0` below `0.7 × maxRoughness`, fading linearly to `0` at `maxRoughness` (specular occlusion blends to `1.0` alongside it). Clearcoat and anisotropic lobes remain environment-lit.

## Ray-traced ambient occlusion

`RenderSettings.RayTracedAo` (`graphics.ray_traced_ao`) replaces the horizon *GTAO* pass with compute pass ***RT AO*** (`rt_ao.slang`, `computeRtAo`) regardless of `RenderSettings.Gtao`, feeding the existing *GTAO denoise* bilateral filter (`postMaps.x`).

- **Parameters:** Reuses `GtaoRadius` (ray `tMax`) and `GtaoStrength` (`pow(max(ao, 1e-4), strength)`); ray count is `RayTracedAoRays` (`1–8`, default `1`).
- **Sampling:** Reconstructs position and normal from depth via shared `gtao_depth.slang`, transforms to camera-relative world space, and traces cosine-weighted `traceAnyHit` rays (opaque + masked). Uses TAA frame index (`0` when TAA off so pattern stays static). Captures off-screen and thin geometry without distance falloff inside `radius`.

## Limits

- **Metal:** Unimplemented (`SupportsRayQuery = false`).
- **Denoising:** No dedicated RT shadow, reflection, or AO denoiser (relies on TAA + GTAO's 3×3 bilateral filter for AO). Reflections are full-res, single-bounce only (no secondary specular or hit-ambient occlusion).
- **Geometry:** Static BLASes are neither compacted nor pooled across small meshes; blended surfaces do not cast shadows or appear in reflections (path tracer uses stochastic transparency); terrain uses a coarse proxy mesh ([Terrain](../terrain.md#ray-tracing)).

## Tests

- **GPU (`Weft.Rendering.RayTracing.Tests`):** `RayTracingTests` (Möller–Trumbore parity, 5 km/mirrored transforms, budgets, deferred disposal), `RayTracedShadowTests` (analytic footprint, penumbra, `SourceRadius`, masked/blended/skinned casters), `RayTracedReflectionTests` (off-screen reflection, roughness ramp, masked cutouts, RT AO pass substitution, unsupported-GPU fallback).
- **CPU / Shaders:** `LayoutAndMathTests` (`GpuFrameData` 608 B, `GpuInstance` 224 B, `GpuRtAoPush` 48 B), `ShaderCompilationTests`, `MetalShaderTests`, `ShaderImportTests` (`WEFT_RT=1` variant).
