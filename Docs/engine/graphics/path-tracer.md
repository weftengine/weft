# Path tracer

A reference renderer on the [ray queries](ray-tracing.md) of the frame's acceleration structures: `RenderSettings.PathTracing` replaces the frame's lighting passes with **one compute pass**, which traces a path per pixel per
frame and adds its radiance to a running sum. It is the ground truth for the real-time lighting, not a render path for a game: unbiased in intent, noisy by construction, and it starts again whenever the picture changes. The
code is `SceneRendererPathTracer.cs` (the sum, the reset hash, the pipelines), the `Path tracer` pass (`AddPathTracerPass`, which `SceneRenderer.RenderSource` adds instead of the raster passes), and the shaders `pathtrace.slang`, `bsdf.slang` (sampling) and `rt.slang`
(`seed` for blended surfaces). The player-facing side is the [manual page](../../manual/graphics/path-tracer.md).

## The settings

| `RenderSettings` | Default | |
| --- | --- | --- |
| `PathTracing` | `false` | Needs `GraphicsDevice.SupportsRayQuery`; on a device without, the setting is ignored (one warning, the same as `RayTracing` and `RayTracedShadows`) and the forward picture is drawn. |
| `PathTracerSamples` | `4096` | The target of the sum, 1 to 2^24. At the target the pass only writes the average. |
| `PathTracerMaxBounces` | `8` | 0 to 64. |
| `PathTracerClamp` | `0` | 0 for none. Clamps the luminance of a sample, in exposed units, before it is added. |
| `PathTracerBsdfOnly` (internal) | `false` | No direct light sampling: the sun is found by the BSDF's samples alone. A test of the two strategies. |

`RenderStats.PathTracerSamples` is the number of samples the sum holds after the frame (0 when it was not path traced); `SceneRenderer.PathTracerSamples` says the same. The dev overlay has the checkbox and the line
`samples n / target`, and `Weft.Runtime --headless --screenshot <file> --path-trace <samples>` is the batch way (see below).

## The frame

With `PathTracing` on (and a device that can trace), the frame has: skinning, *Build BLAS*, *Update skinned BLAS*, *TLAS instances*, *Build TLAS*, **Path tracer**, then what follows the HDR image as it always does:
*Luminance histogram* and *Resolve exposure* (the auto-exposure meters the picture, with the sky counted), *Bloom*, *Tonemap*, the debug draw and the user interface. There are no cull passes, no depth prepass (a cleared one
is made only when a debug draw needs a depth to test against), no shadow passes, no cluster lights, no GTAO, no forward pass, no TAA and no sky pass. The frame's HDR image gets storage usage, and the pass writes it.

`PathTracePush` (`GpuPathTracePush`, 80 bytes) has the frame data's address, the sum's address, the output image, the size, the number of samples the sum holds (`sampleIndex`), the bounces, the flags
(`PT_ADD_SAMPLE`, `PT_BSDF_ONLY`, `PT_SUN_SHADOWS`, `PT_SKY_ATMOSPHERE`, `PT_SKY_MAP`, `PT_NO_SCENE`), the clamp, the sun's angular radius, and the sky's table or map with the camera's altitude and the sun's direction. The
kernel is `[numthreads(8, 8, 1)]`, one thread a pixel.

## The sum

A `GpuBuffer` of 16 bytes a pixel (rgb: the sum of the samples' radiance in cd/m2, a: their count), which the pass reads and writes through a device address (the deviation from an `RGBA32F` image: no storage format to
require and no barrier of its own; the render graph imports it with a shader-read state like the exposure histogram's, so the passes of consecutive frames are ordered). It holds the radiance **without the exposure**: the average
is written to the HDR image times the exposure the forward pass would apply (`sceneExposure`), so a change of the auto-exposure does not touch the sum, and the tone mapping that follows sees the scale it always does. `PathTracerClamp`
is in exposed units, for the same reason.

The sum is created when the frame is first path traced and let go (deferred until the GPU is done) the first frame that is not. It has a count of its own in every pixel, which only matters at the first sample.

**When it starts again.** `SceneRenderer` computes a 64-bit hash (`PathTraceHash`) while it gathers the frame, and `PlanPathTracerSample` compares it with the last frame's: a different hash starts the sum over (`sampleIndex` 0 writes
the sample instead of adding it). The hash has the target's size, the camera (view, unjittered projection, position), the number of instances and for each its world matrix, vertices, indices, material records, flags and
whether it has a structure, with the *identity* of the model and of the material override (`GpuModel.Id` and `GpuMaterialResource.Id`: two objects that took the same addresses one after the other are not the same scene), the
joint matrices of skinned meshes, the lights, the sun's direction and color, the ambient colors, the sky (environment, scale, rotation), and the settings that change the picture (bounces, the sun's size, the clamp, the
strategy). **Not** in it: the target (raising it goes on from the sum), and the streaming of textures and models (the picture is what it was, only sharper). The sum's samples are numbered from 0 after a reset, and the number
is the one of the random numbers, so a still scene is the same sequence every time.

## A path

`ptTrace(pixel)`: a camera ray (the pixel's centre moved inside the pixel by the R2 sequence of the sample's number, shifted by a hash of the pixel: anti-aliasing for free as the samples add up), then up to
`PathTracerMaxBounces + 1` rays:

1. **Trace** (`ptClosest`: `traceClosest` with a seed, see below). A camera ray skips the back faces of one-sided surfaces (up to 8 times), the other rays take every surface as solid. A miss adds the sky (`ptEscape`) and ends the path.
2. **Hit** (`rtLoadHit`, in `rt_material.slang`, which the forward pass's [ray-traced reflections](ray-tracing.md#ray-traced-reflections) share): the point, normals, tangent and coordinates, interpolated from the triangle through the instance record, and the numbers of the ray-cone level of detail.
3. **Shade** (`rtShade`): the material as `forward.slang` builds it (base color, metallic-roughness, normal map, emission, `KHR_materials_specular`/`ior`/`anisotropy`/`clearcoat`/`sheen`) into a `BsdfSurface`, with the same
   `makeBsdfSurface` and the same energy compensation (`BsdfEnergy`, from the DFG table). An unlit material is an emitter of its base color. Emission is added to the path's radiance times its throughput.
4. **Direct light** (`ptDirectLight`), at every vertex that may still bounce: next event estimation, below.
5. **Next direction**: `bsdfSample`, throughput times `value * cosine / pdf` (`bsdfLit`'s product), Russian roulette once three scatterings are behind the path (survival probability the largest channel of the throughput, at least 0.05 and at most 1; the survivors' throughput is divided by it).

`MaxBounces` counts scatterings: the vertex of the segment `bounce` receives emission, and it samples light and continues only if `bounce < MaxBounces`. So 0 is the emission and the sky seen directly, 1 direct light, and `n` n-1 indirect bounces.

### Light

* **The sun** (illuminance `sunColor`, direction `sunDirection`, angular radius from `SunAngularDiameter`): a direction drawn uniformly in the cone, a shadow ray if the sun casts (`PT_SUN_SHADOWS`), the BSDF times the cosine
  times the illuminance. Paths that escape also see the disc (as `sunColor / solidAngle`, camera rays too), and the two estimates are combined with the **power heuristic**: the NEE sample is weighted by
  `pdf_sun² / (pdf_sun² + pdf_bsdf²)` with `pdf_bsdf = bsdfPdf` of the direction, the escaped path by the opposite. A sun of no size has only the first.
* **Local lights** have no geometry, so a path cannot hit them and there is no second strategy. One light is picked per vertex with a probability proportional to `rtLightWeight` (the luminance of its color times the
  forward pass's falloff, `window² / d²`, with a cosine against the surface's geometric normal that is zero for a light below the horizon and makes room for the lamp's size), then a direction drawn uniformly in the cone of the
  sphere of `SourceRadius` around it (the one direction without a radius), a shadow ray ended at the sphere (skipped for a light that does not cast: `Spot.z < 0`), and the light's illuminance (the same function as the forward
  pass, `evaluateLight`, moved to `common.slang` for this) divided by the pick's probability. The lamp is a source of the same illuminance spread over its disc, so a lamp with a radius lights a plane as the point does and
  only its shadows soften. The weights are two loops over all the lights (O(lights) a vertex; the cluster grid is not used).
* **The sky** is not sampled as a light: it is found by the BSDF's samples that escape (the atmosphere's sky-view table when the scene has a `SkyEnvironment` that draws it, the environment map's cube, else the hemisphere
  ambient colors). A closed room under a bright sky converges slowly for that reason: an environment-map importance sampling is the next step.
* A sample that is not a finite number (a degenerate triangle, an overflow) is added as black, and the average is written through `finiteColor` (no NaN or half-float overflow reaches the bloom).

### Sampling the BSDF

`bsdf.slang` has a section, "Sampling a direction", with `bsdfLobes`, `bsdfSample` and `bsdfPdf` (and `BsdfMath.Lobes`, `TrySample`, `Pdf` in C# as their twins). A lobe is chosen with a probability that follows what it
reflects: diffuse `luminance(diffuseColor * diffuseWeight) * (1 - coatAlbedo) * sheenScale`, specular the same with `specularAlbedo`, the clearcoat `coatAlbedo`, the sheen `luminance(sheenAlbedo) * (1 - coatAlbedo)`;
normalised. The directions: diffuse and sheen by the cosine, specular and clearcoat by the **visible normals** of the GGX distribution (Heitz 2018), isotropic or anisotropic, which keeps a rough lobe seen at a grazing angle from losing
its samples. The density is the mixture's, so every direction has one density whichever lobe produced it, and `value * cosine / pdf` is the weight; a sample that reflects under the horizon is lost, and the density integrates to
the share of samples that are not (the tests check that). The sheen lobe is drawn like the diffuse one, which is not its shape: a rough sheen is noisier than the rest.

### Textures: ray cones

A texture read at a hit has no screen derivatives; the pass uses **ray cones** (Akenine-Moller et al. 2019). The cone starts as one pixel's angle (`2 * tan(fovY/2) / height`), and grows by `spread * t` over a ray's distance
(the spread is constant after a bounce: a rough approximation of the BSDF's spread). The level is `lod = log2(coneWidth / |n.d|) + 0.5 * log2(uvArea * texelArea / worldArea)` (areas of the triangle in texture coordinates and
in the world, the texture's own size and KHR_texture_transform scale added in `rtSample`), `SampleLevel` through the bindless arrays. The texture's size is the size of the **resident** view: the path tracer asks the texture
streamer for nothing, so a streamed texture whose finest levels are not loaded shows its coarser ones, and the sum is not reset when they arrive.

### Transparency

`rtAcceptCandidate(..., seed)` (in `rt.slang`; `traceClosest` and `traceAnyHit` have a trailing `seed`, 0 by default): with a seed, a candidate of a *blended* instance is accepted with the probability of its alpha, from a hash
of the seed, the instance and the primitive: **stochastic transparency**, which averages to the blend. Every trace of the path tracer gives a different seed per pixel, sample, bounce and kind of ray (`ptSeed`); the shadows of the
forward pass give none (a blended surface casts nothing there). Masked surfaces are cut by their alpha as before.

### Random numbers

A PCG hash of the pixel, the sample's number, the bounce and the dimension (`ptRandAt`): no state, so the same path is traced on every run and every device, and a test can say what it will find. The dimensions of a bounce are
fixed (lobe, direction ×2, roulette, light pick, light point ×2, sun ×2). The jitter of the camera ray uses whole-number arithmetic for the R2 sequence, so it stays exact for any sample number.

## The offscreen run

`Weft.Runtime --headless --screenshot <file> --path-trace <samples>` (`RuntimeLoop.Offscreen`): the view's settings get `PathTracing` and the target, texture streaming is off and the frames wait for models. The first
frames (up to 8, fewer when `--frames` is) run the game; then `session.Models.WaitForLoads` and the world stops (no `Progress`, no `Reload`); the loop renders until `RenderStats.PathTracerSamples` reaches the target. `--frames` is the
upper bound; by default samples + 32. It prints `Path traced n of m sample(s) per pixel in f frame(s)`, warns when the target was not reached, and fails with exit code 1 on a device without ray queries.

## Tests

`PathTracerTests` (GPU, skip without ray queries; the average radiance is read back from the sum, in cd/m2): a **white furnace** (a white dielectric and a white metal in a uniform sky are as bright as the sky, within 3%);
a Lambertian plane under the sun has `albedo * E * sin(elevation) / pi` within 1% and the forward pass agrees within a few 8-bit steps; the inverse-square falloff of a point light and the shadow of a slab; `SourceRadius`
widening a penumbra; a blended sheet of alpha 0.5 lets through half the light and alpha 0 all, a masked checker cuts its texels; the sum gains one sample a frame, stops at the target and starts again for each of the camera, the
sun, the lights, the sky, the bounces, the clamp and the sun's size; next event estimation and the BSDF's samples alone agree on the means of a picture; more bounces light a wall that only the ground lights; the setting off
(no pass, no sum); and a device without ray queries (the setting ignored, one log line, the forward picture). `BsdfSamplingTests` (CPU): the lobe probabilities add up, the density integrates to the share of kept
samples, and a chi-square test of the samples against the density over cells of equal solid angle, for rough and smooth dielectrics, metals, an anisotropic metal, a clearcoat and a sheen. `ShaderCompilationTests` compiles `pathtrace.slang`
and checks it for buffer pointers in variables (the check now also finds a structure that holds one), `LayoutAndMathTests` pins `GpuPathTracePush`, and the runtime tests parse `--path-trace` and run one.

## Limits

* No sampling of the environment (the sky found by chance; interiors speckle). No light sampling that uses the cluster grid: a scene with thousands of lights costs a loop of them per vertex.
* Not used: the occlusion texture, material graphs and custom shaders, shadow maps. A material the forward pass draws with a graph is drawn with its plain material. A light's `Range` is the forward pass's window, as it is.
* Emissive surfaces are lit by BSDF samples only (no sampling of emitters): a small bright emitter is noisy.
* One bounce of a transparent surface is one ray: glass does not refract (a blended surface is a stochastic cut-out, not a medium).
* A path counts `PathTracerMaxBounces` scatterings: a long corridor of white walls loses the light of the paths that were cut short (biased dark, as any path-length limit).
* The ray cone's spread after a bounce is the camera's, so a mirror reflecting a detailed texture is sharper than a pixel-footprint filter would make it.
* Metal: the shader compiles to Metal shading language (a test); no Mac has run it, and Metal has no ray queries here.
