# Path tracer

An unbiased-intent progressive Monte Carlo reference renderer built on hardware [ray queries](ray-tracing.md). When `RenderSettings.PathTracing` is enabled, `SceneRendererPathTracer.cs` (`AddPathTracerPass`) replaces raster lighting passes with a single compute pass (`pathtrace.slang`, `[numthreads(8, 8, 1)]`) that traces one path per pixel per frame into a running radiance sum. Authoring/CLI usage: [Path tracer](../../manual/graphics/path-tracer.md).

## Settings and CLI

| `RenderSettings` | Default | Range / Notes |
| --- | --- | --- |
| `PathTracing` | `false` | Requires `GraphicsDevice.SupportsRayQuery`; otherwise ignored with a one-time warning and forward rendering runs. |
| `PathTracerSamples` | `4096` | `1`–`2^24`. Stops accumulating at target and outputs the average. |
| `PathTracerMaxBounces` | `8` | `0`–`64` scatterings (`0` = emission/sky, `1` = direct, `n` = `n - 1` indirect bounces). |
| `PathTracerClamp` | `0` | `0` = unclamped; clamps per-sample luminance in exposed units before accumulation. |
| `PathTracerBsdfOnly` (internal) | `false` | Disables direct light NEE so the sun is sampled via BSDF only (MIS verification). |

- **Batch offscreen mode:** `Weft.Runtime --headless --screenshot <file> --path-trace <samples>` (`RuntimeLoop.Offscreen`) disables texture streaming, steps up to 8 warmup frames, waits for `session.Models.WaitForLoads`, freezes world simulation, and renders until `RenderStats.PathTracerSamples` reaches target (bounded by `--frames`, default `samples + 32`). Exits with code `1` if ray queries are unsupported.

## Frame graph and accumulation buffer

Active pass sequence: *Skinning* → *Build BLAS* → *Update skinned BLAS* → *TLAS instances* → *Build TLAS* → ***Path tracer*** → *Luminance histogram* → *Resolve exposure* → *Bloom* → *Tonemap* → debug draw / UI. Cull, depth prepass (except a cleared depth buffer if debug draw requires it), shadow maps, clusters, GTAO, GI, forward, TAA, and sky passes are omitted.

- **Push constants (`GpuPathTracePush`, 80 B):** Frame data address, accumulation buffer address, HDR storage image index, dimensions, `sampleIndex`, `maxBounces`, flags (`PT_ADD_SAMPLE`, `PT_BSDF_ONLY`, `PT_SUN_SHADOWS`, `PT_SKY_ATMOSPHERE`, `PT_SKY_MAP`, `PT_NO_SCENE`), clamp, sun angular radius, and sky parameters.
- **Accumulation buffer:** Device-local `GpuBuffer` (`16 B/pixel`: `rgb` = radiance sum in `cd/m²` **without exposure**, `a` = sample count), accessed by device address and imported into the render graph in shader-read state to serialize consecutive frames. Exposure (`sceneExposure`) is applied only when writing the average to the RGBA16F HDR image so auto-exposure changes never reset accumulation. Created lazily on first path-traced frame; deferred-freed on first non-path-traced frame.
- **Reset hash (`PathTraceHash`):** 64-bit hash checked by `PlanPathTracerSample` each frame; any change resets `sampleIndex` to `0`. Covers target size, camera (view, unjittered projection, position), instance count/transforms/buffers/flags/BLAS state, unique `GpuModel.Id` & `GpuMaterialResource.Id` (prevents address-reuse aliasing), skinned joint matrices, lights, sun, ambient, sky, and bounces/sun size/clamp/strategy. **Excludes** `PathTracerSamples` target and texture/model streaming updates.

## Path integration (`pathtrace.slang`)

Each thread (`ptTrace(pixel)`) jitters the camera ray across the pixel using integer-exact R2 sequence shifted by pixel hash (progressive AA) and steps up to `PathTracerMaxBounces + 1` vertices using stateless PCG hashing (`ptRandAt(pixel, sample, bounce, dim)` with fixed dimensions per bounce for deterministic runs):

1. **Trace (`ptClosest`):** `traceClosest` with per-(pixel, sample, bounce, ray-kind) `ptSeed`. Camera rays skip up to 8 single-sided backfaces; secondary rays treat all surfaces as solid. Misses add `ptEscape` (atmosphere LUT, environment cube, or hemisphere fallback) and terminate.
2. **Hit & material (`rtLoadHit`, `rtShade` in `rt_material.slang`):** Interpolates vertex attributes, computes ray-cone texture LOD, and builds `BsdfSurface` with full glTF extensions (`specular`, `ior`, `anisotropy`, `clearcoat`, `sheen`) and multiple-scattering `BsdfEnergy`. Unlit materials emit their base color; emission adds `throughput * emission`.
3. **Next-event estimation (`ptDirectLight`, when `bounce < MaxBounces`):**
   - **Sun:** Uniform cone sampling over `SunAngularDiameter` with shadow ray (`PT_SUN_SHADOWS`), combined with BSDF sky-escape disc hits (`sunColor / solidAngle`) via **power-heuristic MIS** (`pdf_sun² / (pdf_sun² + pdf_bsdf²)`).
   - **Local lights:** Picks 1 light proportional to `rtLightWeight` (windowed inverse-square illuminance × hemisphere cosine), samples the cone of `SourceRadius` (shadow ray unless `Spot.z < 0`), and divides `evaluateLight` by pick probability (`O(lights)` per vertex; cluster grid unused).
4. **BSDF scattering (`bsdf.slang` / `BsdfMath`):** Picks a lobe by albedo-weighted luminance (`diffuse`, `specular`, `clearcoat`, `sheen`). Diffuse/sheen use cosine hemisphere sampling; specular/clearcoat use GGX visible-normal sampling (Heitz 2018, isotropic or anisotropic). Evaluates mixture PDF so `value * cos / pdf` is unified across lobes.
5. **Termination & safety:** After 3 scatterings, Russian roulette survives with probability `clamp(maxChannel(throughput), 0.05, 1.0)`. Non-finite samples contribute black; output passes through `finiteColor` before bloom.

### Ray cones and stochastic transparency

- **Ray cones (Akenine-Möller et al. 2019):** Starts at `2 * tan(fovY / 2) / height` and grows by `spread * t`; `lod = log2(coneWidth / |n·d|) + 0.5 * log2(uvArea * texelArea / worldArea)` sampled via `SampleLevel` against the **resident** view dimensions (the path tracer does not request mips from the texture streamer).
- **Stochastic transparency (`rtAcceptCandidate` in `rt.slang`):** With non-zero `seed`, blended candidates are accepted with probability equal to alpha via a hash of `(seed, instance, primitive)`, converging to alpha blending over samples; masked surfaces remain alpha-tested.

## Limits

- **No environment/emitter importance sampling:** Sky and emissive meshes are found only via BSDF scattering (noisy interiors and small emitters).
- **Linear light loop:** Evaluates all scene lights per vertex (`O(lights)`, no cluster grid).
- **Unimplemented material/medium features:** Ignores material AO textures, custom material graphs/shaders (renders base material), shadow maps, and refractive glass (blended surfaces are stochastic cut-outs, not transmissive media).
- **Approximations & bias:** `PathTracerMaxBounces` truncates long paths dark; post-bounce ray cone spread stays fixed at camera spread (slightly over-sharp reflections).
- **Metal:** Compiles to MSL (`ShaderCompilationTests`), untested on hardware, and Metal lacks ray queries.

## Tests

- **GPU (`Weft.Rendering.RayTracing.Tests`):** `PathTracerTests` (white furnace within 3%, Lambertian sun parity with forward within 1%, point-light falloff/penumbra, blended/masked alpha, reset hash triggers, NEE vs. BSDF-only MIS agreement, multi-bounce, unsupported-GPU fallback).
- **CPU / Shaders / Runtime:** `BsdfSamplingTests` (PDF integration and solid-angle chi-square across all lobes), `ShaderCompilationTests`, `LayoutAndMathTests` (`GpuPathTracePush` 80 B), runtime `--path-trace` CLI tests.
