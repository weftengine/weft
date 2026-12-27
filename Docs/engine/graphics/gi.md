# Global illumination (probe volumes)

Dynamic diffuse global illumination (DDGI, Majercik et al. 2019/2021) computes multi-bounce indirect diffuse lighting from ray-traced light probe grids defined by [`GiVolume`](../../manual/graphics/global-illumination.md) components. Primary code: `GlobalIllumination.cs` (math/atlases), `SceneRendererGi.cs` (graph passes), and shaders `gi.slang`, `gi_rays.slang`, `gi_trace.slang`, `gi_blend.slang`, `gi_borders.slang`, `gi_relocate.slang`, `gi_probes.slang`, and `rt_lighting.slang`.

Requires [`GraphicsDevice.SupportsRayQuery`](ray-tracing.md#requirements) and `RenderSettings.Gi == GiMode.Ddgi` (player setting `graphics.gi`, default on). Without ray query support, volumes are ignored with a one-time log warning and rendering matches `GiMode.Off` bit-for-bit. The path tracer ignores GI volumes.

## Component and volume selection

`GiVolume` is an axis-aligned box (`Size` metres) centered on an entity's `Transform` position (rotation and scale are ignored; gizmo drawn by `EditorHelpers.DrawGiVolume`). Zero-initialized fields resolve to defaults (`GiVolume.Default`):

| Field | `0` Default | Bounds / Notes |
| --- | --- | --- |
| `Size` | `10 × 5 × 10` m | Per-axis `0` uses that axis's default |
| `ProbeSpacing` | `1.5` m | `0.05`–`100` m |
| `RaysPerProbe` | `128` | `32`–`256` |
| `Hysteresis` | `0.97` | `0`–`0.999` |
| `NormalBias`, `ViewBias` | `0.25 × spacing` | `0`–`2` (fraction of spacing) |
| `Priority` | `0` | Higher wins on overlap |
| `Disabled` | `false` (enabled) | Inverted so zero-init is active |

- **Probe grid:** `ceil(size / spacing) + 1` probes per axis (min `2`), probe `(0, 0, 0)` at box min corner. Limits: `GiMath.MaxProbesPerAxis = 64`, `GiMath.MaxProbes = 32768`; oversized volumes automatically coarsen spacing iteratively and log one warning.
- **Active volume limit:** At most `GiMath.MaxVolumes = 4` enabled volumes nearest the camera (tie-break by `Priority`, then discovery order). Inactive volumes free their atlases via deferred disposal and restart from scratch upon re-entry.
- **Reset triggers:** Moving a volume by `> 1 mm` or changing its size/spacing resets its probes and sets `GiVolumeFlags.FirstSweep` (drops history for one full sweep for instant convergence).

## GPU atlases and data layouts

Each active volume owns `GiVolumeState` with two persistent imported textures (octahedral tiles laid out in `ceil(sqrt(probes))` columns, index `x + countX * (y + countY * z)`) and one probe-state buffer:

| Resource | Format / Stride | Layout & Encoding |
| --- | --- | --- |
| Irradiance atlas | `RGBA16F` (`8 B/texel`) | `8×8` interior + `1 px` octahedral border (`10×10` tile). Cosine-weighted mean radiance (`irradiance / π`), gamma-encoded to power `1/5`; alpha stores consecutive large-change streak (`±3`). |
| Distance atlas | `RG16F` (`4 B/texel`) | `16×16` interior + `1 px` border (`18×18` tile). Mean distance and mean squared distance (Chebyshev moments), clamped to `1.5 × spacing`. Requires `shaderStorageImageExtendedFormats` on Vulkan. |
| Probe data buffer | `float4` (`16 B/probe`) | Device-local (`GpuGiVolume.Misc.yz`). `xyz` = relocation offset (m); `w`: `0` = active, `-1` = fresh (drop history on next blend), `≥ 1` = inactive (`w - 1` updates since classification). |
| Ray buffer | `float4` (`16 B/ray`) | Transient graph buffer sized `rays × updatedProbes × 16 B`. Holds `(radiance.rgb, signedDistance)`. |

- **Memory:** `~2.1 KB/probe` for atlases (`GiMath.AtlasBytes`) + `16 B/probe` probe data (`~7.5 MB` for 3,588 probes). Storage images bind at `(2, 0)` as `[format("rgba16f")]` and `[format("rg16f")]` arrays.
- **`GpuFrameData` (608 B):** `GiVolumes` (offset `592`, device address of `GpuGiVolume` array; **never null**—points to frame data when empty to prevent llvmpipe null-load crashes), `GiCount` (`600`), flags (`604`, `GiFrameFlags.NoVisibility`).
- **`GpuGiVolume` (112 B):** Camera-relative origin, spacing, probe counts, tiles/row, biases (m), hysteresis, max distance, atlas bindless indices/sizes, frame probe slice, flags, sampler, and probe-data pointer (`giProbeData()` casts inline; no shader stores buffer pointers in local variables).

## Pass pipeline and update schedule

Passes execute after TLAS build and sky passes, before *Cull lights*:

| Pass | Shader / Type | Action |
| --- | --- | --- |
| 1. *GI clear* | Transfer | First frame of a new volume only; zeroes atlases and probe data. |
| 2. *GI trace* | `gi_trace.slang` | 1 thread/ray, 1 dispatch/volume. Traces spherical Fibonacci rays with frame-hashed Shoemake quaternion rotation from `gridPos + offset`. |
| 3. *GI blend irradiance / distance* | `gi_blend.slang` | 1 workgroup/probe, 1 thread/texel. Integrates ray buffer into interior texels; skips inactive probes, discards history for fresh / first-sweep probes. |
| 4. *GI borders* | `gi_borders.slang` | Copies octahedral wrap-around border texels for bilinear filtering. |
| 5. *GI relocate* | `gi_relocate.slang` | 1 thread/probe. Updates offsets and active/inactive state **after** blending so trace and blend observe identical probe state; new offsets take effect next frame. |
| 6. *GI probe states* | `gi_relocate.slang` (`giCountProbes`) | 1 thread/probe. Counts the active, inactive and moved probes; the three counters go to a per-slot readback buffer for async `GiStats` (`ProbesActive`, `ProbesInactive`, `ProbesRelocated`). |
| 7. *GI probes* (debug) | `gi_probes.slang` | Optional (`GiDebugProbes` / `GiDebugInactive`). *Clear* → *Gather* (atomic indirect args) → instanced sphere draw **post-TAA** against read-only scene depth so probes stay out of TAA history. |

- **Update budget (`GiMath.PlanUpdates`):** `RenderSettings.GiProbesPerFrame` (default `4096`, max `8192`) is split across active volumes; sweep length is `ceil(total / budget)` frames, updating consecutive probe ranges round-robin. Inactive probes retain their sweep slot (threads exit immediately without tracing).

## Ray shading, blending, and relocation

### Trace results (`gi_trace.slang`, `rt_lighting.slang`)

- **Miss:** Returns sky (`rtSky`: environment or hemisphere fallback) with large distance.
- **Backface hit (single-sided):** Returns radiance `0` and distance `-0.2 * d` (negative sign excludes ray from irradiance blend; shortened distance prevents light leaking).
- **Front hit (`rtHitRadiance`, shared with [ray-traced reflections](ray-tracing.md#ray-traced-reflections)):** Emission + sun (with shadow ray if shadowed) + one importance-sampled local light (`rtLightWeight`, shadowed if `Light.spot.z >= 0`) + recursive diffuse ambient from **this volume's previous-frame atlas** (enabling infinite multi-bounce at 1 frame/bounce lag). Texture LOD uses a ray cone sized to one ray's solid angle.

### Blending rules (`gi_blend.slang`)

- **Irradiance:** Cosine weight `max(0, cos θ)`, skipping negative-distance rays, encoded to power `1/5` and blended with `Hysteresis`. Fast-reaction override (`GiMath.Streak`): if any channel shifts by `> 0.25 * max(storedMax, 1.0)` in the same direction for `GiMath.ChangeFrames` (`3`) consecutive updates (tracked in texel alpha), history is discarded—reacting to switched lights in 3 frames while suppressing single-frame sun/noise flicker.
- **Distance:** Narrow lobe `cos^50 θ`, storing mean `d` and `d^2` (using `abs(d)` clamped to `1.5 × spacing`) with standard hysteresis.

### Relocation and classification (`gi_relocate.slang`)

Evaluated strictly in priority order (`SceneRenderer.GiNoRelocation` disables for testing):

1. **Inside geometry:** `> 25%` (`BackfaceFraction`) backface hits → shift along nearest backface direction to `hit + 0.1 * spacing` (`MinFrontSpacings`). If offset stays within `±0.45 * spacing` (`MaxOffsetSpacings`) per axis, move and mark **fresh**; else mark **inactive**.
2. **Too close to front face:** Nearest front hit `< 0.1 * spacing` → push directly away to `0.1 * spacing` (clamped to `±0.45 * spacing`).
3. **Empty space:** Nearest hit (front or back) `> 2.0 * spacing` (`FarSpacings`) → mark **inactive** (conservative cell-free variant of Majercik 2021).
4. **Recheck:** Inactive probes trace `RecheckRays` (every `max(rays / 32, 1)`-th ray = 32 rays at 128) every 16th update (`RecheckUpdates`); if clear, they reactivate as **fresh**.

## Forward sampling and specular approximation

`giIrradiance(frame, position, N, V, fallback)` in `gi.slang` replaces diffuse ambient in `forward.slang` and reflection hits, layering active volumes from lowest to highest priority:

1. **Bias:** Offset sample point by `N * NormalBias + V * ViewBias`.
2. **Probe weighting:** Trilinear weight uses **unrelocated grid positions** (prevents pops on relocation); facing (`((dot(toProbe, N) + 1) / 2)^2 + 0.2`) and Chebyshev visibility (`(var / (var + (d - mean)^2))^3`) use **relocated positions**. Weights `< 0.2` are crushed (`w^3 / 0.04`). Inactive probes are zeroed branchlessly via select; all 8 probe records are fetched before sampling. If all 8 are inactive, the volume falls through to the layer below.
3. **Outward edge fade (critical invariant):** Volume weight is `1.0` everywhere inside the box and fades to `0` over **one spacing outside** the faces: `saturate(min(inside) / spacing + 1)`, sampling clamped to the grid. Fading *inside* the box causes severe feedback blowup (30×–1250× over-brightening in Sponza) because interior rays sample bright open-sky fallback near walls and accumulate it recursively. Volumes must extend past all surfaces they light.
4. **Specular scaling:** `giSpecularScale` multiplies environment/clearcoat specular by `min(1, luma(probeIrradiance) / luma(envIrradiance))`, suppressing bright sky reflections indoors (hemisphere-averaged approximation).
5. **AO note:** GTAO/RT AO and material AO still multiply ambient, slightly deepening contact creases.

## Performance and limits

Measured on RTX 4080 SUPER (1920×1080, Sponza, 3,588 probes × 128 rays = 459k rays/frame, 7.5 MB atlases):

| Pass | Time (ms) | Notes |
| --- | --- | --- |
| GI trace / blend irr / blend dist / borders / relocate | `0.24 / 0.02 / 0.06 / 0.01 / 0.02` | Nearly resolution-independent (`0.35 ms` total) |
| Forward delta (with vs. without GI) | `+0.63` (`3.91` vs. `3.28`) | Dominated by up to 16 texture fetches/pixel; pre-fetched probe data & single octahedral normal encode cut delta by 55% |
| Build TLAS / Debug probes | `0.09` / `0.05` | TLAS shared with other RT features |

**Limitations:**
- Thin walls (`< 0.5 × spacing`) can leak faint light or produce dark halos where all 8 probes are occluded.
- Double-sided geometry registers as front-facing, so probes inside double-sided solids are not classified as inside geometry.
- Volumes are static AABBs (no camera scrolling or rotation).
- Only opaque and alpha-masked instances are traced; custom material graphs are not executed on ray hits; no directional specular from probes.
- Metal has no ray queries (`SupportsRayQuery = false`); non-RT shaders compile to MSL but are untested on hardware.

## Tests

- **GPU (`Weft.Rendering.RayTracing.Tests`):** `GlobalIlluminationTests` and `GlobalIlluminationProbesTests` (Cornell color bleed, sky/emission accuracy, path-tracer comparison within 0.75–1.25×, light-switch streak vs. stability, thin-wall Chebyshev occlusion, budget sweeps, relocation/reactivation, debug visualization, unsupported-GPU fallback).
- **CPU / Host / Editor:** `GlobalIlluminationMathTests`, `LayoutAndMathTests` (`GpuFrameData` 608 B, `GpuGiVolume` 112 B), `ShaderCompilationTests`, `MetalShaderTests`, `GiVolumeScriptTests`, `GiVolumeGizmoTests`.
