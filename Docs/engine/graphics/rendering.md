# Rendering

`Weft.Rendering` builds a Forward+ pipeline, per-frame render graph, GPU-driven culling, and dev overlay on top of [Graphics](graphics.md). Primary types: `RenderGraph`, `TransientPool`, `ShaderLibrary`, `SceneRenderer`, `RenderScene`, `GeometryPool`, and `DepthPyramid`.

Related subsystems: [Texture streaming](texture-streaming.md), [Model streaming](model-streaming.md), [Cluster LOD](cluster-lod.md), [Ray tracing](ray-tracing.md), [Path tracer](path-tracer.md), [Global illumination](gi.md), and [Particles](particles.md). Game-facing usage: [Models, lights and cameras](../../manual/graphics/models-lights-cameras.md) and [Debug drawing](../../manual/graphics/debug-drawing.md).

## The render graph

`RenderGraph` models a frame as a DAG of passes over images and buffers, rebuilt each frame over a persistent `TransientPool`. `new RenderGraph()` (no device) supports compile-only unit testing.

```csharp
using var pool = new TransientPool(device);

void RenderFrame(Frame frame, Backbuffer back)
{
    var graph = new RenderGraph(device, pool);
    ImageHandle backbuffer = graph.ImportBackbuffer(back); // Undefined -> Present
    ImageHandle hdr = graph.CreateImage("HDR color", new ImageDescription(
        PixelFormat.R16G16B16A16Sfloat, back.Width, back.Height,
        ImageUsage.ColorAttachment | ImageUsage.Sampled));

    graph.AddPass("Scene", PassType.Graphics, pass => {
        pass.WriteColor(hdr, clear: new Vector4(0, 0, 0, 1));
        pass.Execute(ctx => DrawScene(ctx.Recorder));
    });
    graph.AddPass("Tonemap", PassType.Graphics, pass => {
        pass.ReadSampled(hdr);
        pass.WriteColor(backbuffer, clear: Vector4.Zero);
        pass.Execute(ctx => Tonemap(ctx.Recorder, ctx.Image(hdr).SampledIndex));
    });
    graph.Execute(frame);
}
```

### Declarations, compilation, and transients

- **Accesses (`PassBuilder`):** Images: `ReadSampled`, `WriteColor`, `WriteDepth`, `ReadDepth`, `WriteStorage`, `ReadWriteStorage`, `CopyFrom`, `CopyTo`. Buffers: `Read`, `Write`, `ReadWrite`, `ReadIndirect`, `CopyFrom`, `CopyTo`. Full writes discard prior contents (allowing dead-writer culling and uninitialized transients); read-writes preserve them. Use `NoCull()` for side-effect passes. Dynamic rendering begins/ends automatically for graphics passes (reverse-Z depth clears to `0`).
- **Subresource tracking:** Image accesses take an optional `SubresourceRange` (`Mip`, `Layer`, `Of`, `Mips`, `Layers`; `uint.MaxValue` = remaining). Per-mip/layer tracking allows single-image mip-chain/cubemap generation and minimal barriers; multi-mip attachments require an explicit single-mip range.
- **`Compile()` stages (pure, no GPU, populates `graph.Plan`):**
  1. **Culling:** Backward walk from outputs (backbuffer and `output: true` imports). Full overwrites prune earlier writers; partial subresource writes do not.
  2. **Validation (`RenderGraphException`):** Rejects uninitialized subresource reads, conflicting same-subresource uses in one pass, out-of-range subresources, mismatched attachment mip sizes, or attachments in compute passes.
  3. **Aliasing:** Non-overlapping transients with matching descriptions (buffers: size + usage) alias one GPU resource.
  4. **Barriers:** Emits one batched barrier per pass; consecutive identical reads emit none, any use after a write does. Imports exit in their declared final state.
- **Execution:** Live passes run inside `frame.Scope(name)`. `PassContext.Image(h, [range])` resolves image, view, mip dimensions, and bindless `SampledIndex`/`StorageIndex` (2D storage views for `RWTexture2D`; see [the bindless heap](graphics.md#the-bindless-heap)); `ctx.Buffer(h)` returns `GpuBuffer`.
- **`TransientPool` invariants:** One set per frame in flight (zero steady-state allocations). Resources unused for 8 frames free; any frame allocating a new transient also frees all unused transients that frame (preventing viewport resizes from exhausting the 256 storage-image slots). Transient views/slots persist with the image; imported subresource views are destroyed when the frame slot restarts. Limits: no MSAA transients, 2D-slice storage views only, single queue.

## Shader loading: `ShaderLibrary`

`SceneRenderer` resolves shaders via `ShaderLibrary` (default `ShaderLibrary.Standard(cacheDirectory)` mounting `Shaders` as `shaders://`; mods use `mod://id/...`). `Load()` reads precompiled `.wshd` artifacts from `imported/` without Slang, falling back to runtime compilation in development builds.

### Rebuilding pipelines when a shader changes

`ShaderLibrary.NotifyChanged(paths)` (`HotReloader.ShadersChanged` / `VfsWatcher`) raises `ModulesChanged` for loaded modules matching a changed file or its `CompiledShader.Dependencies`. `SceneRenderer` and `ImGuiRenderer` group pipelines in `ReloadablePipelines<T>` (eager) and `OnDemandPipelines<T>` (lazy: RT/GI/path tracing) managed via `IPipelineGroup`:

1. **Off-thread build:** Compiles and builds pipelines on a background thread while current pipelines keep rendering; concurrent edits queue one follow-up build.
2. **Frame-boundary swap:** `Render` / `AddPasses` calls `Apply(frame)` first so a frame never mixes old and new pipelines.
3. **Deferred disposal:** Replaced pipelines free via `frame.Defer` when the frame slot cycles.
4. **Error isolation:** Failed compiles keep existing pipelines, expose errors in `ShaderLibrary.Errors` (dev overlay), and rebuild all previously seen target formats once fixed.

## Forward+ pipeline

`SceneRenderer` draws a `RenderScene` with a `Camera` and `RenderSettings` (driven per-frame by world `PostProcess` via `RenderWorld.ApplyPostProcess` / `ResetPostProcess`).

### Pass order

| Stage | Passes | Conditions / Notes |
| --- | --- | --- |
| 1. Setup & RT | Skinning → *Build BLAS* → *Update skinned BLAS* → *TLAS instances* → *Build TLAS* | RT passes only when `RayTracing` or any ray feature is active and supported ([Ray tracing](ray-tracing.md)) |
| 2. Cull Phase 1 | *Clear draw counts* → *Cull* → *Read draw counts* | Single dispatch across camera, cascades, and local shadow lights |
| 3. Shadows | *Shadow cascade 0–3* → *Local shadows* | Active shadow casters when not using RT shadows ([Shadows](../../manual/graphics/shadows.md)) |
| 4. Depth & Hi-Z | *Depth prepass* → *Depth pyramid 0–N* → *Cull occluded* → *Read draw counts* → *Depth prepass 2* → *Final depth pyramid 0–N* | Reverse-Z D32; Phase 2 runs when `OcclusionCulling` is on and a previous pyramid exists |
| 5. Particles Sim | *Particles upload* → *reset* → *simulate* → *emit* → *draw args* → *sort* → *counts* | Only when effects play ([Particles](particles.md)) |
| 6. Lighting Prep | *Build clusters* → *GI passes* → *Cull lights* → *GTAO / RT AO* → *GTAO denoise* | Clusters rebuild on projection change; GI requires active `GiVolume` ([GI](gi.md)) |
| 7. Shading | *Forward* (opaque/masked, sky, fog over the background, blended far-to-near) → *TAA* → *Particles* | RGBA16F HDR with exposure; particles draw post-TAA to stay out of history |
| 8. Post-process | *Luminance histogram* → *Resolve exposure* → *Bloom* → *Tonemap* | GT7 or Khronos PBR Neutral + sRGB ([Post-processing](../../manual/graphics/post-processing.md), [Tone mapping](../../manual/graphics/tone-mapping.md)) |

### Conventions, clusters, and shading

- **Spaces & depth:** Right-handed, `+Y` up, camera down `-Z` at yaw `0`, row-major row-vector matrices (`System.Numerics`), CCW front faces (projection flips Y for Vulkan), reverse-Z infinite far (`1` near, `0` far, `GreaterOrEqual`).
- **Camera-relative double precision:** `Camera.Position` and `RenderScene.Origin` are `Double3`. Instance translations `(placement - camera.Position) + offset`, lights, and blend sort distances subtract in `double` before narrowing to `float`; `Camera.View` is rotation-only and `GpuFrameData.CameraPosition` is `0` (identical rendering at 10,000 km).
- **One view per renderer:** `SceneRenderer.Render` is called once a frame (a second call throws): its instance buffers, TAA history, depth pyramid and exposure are those of one view. A split screen or a minimap has its own `SceneRenderer`.
- **Cluster grid:** `16 × 9` screen tiles × `24` exponential depth slices (`Near` to `ClusterFar`), per frame slot, rebuilt on projection change. Compute assigns up to **64 lights/cluster** in fixed-size lists (no atomics/clear; `ClusterGrid` is the CPU twin). A frame has at most **1,024 point and spot lights**: past that, those that reach into the view and then those closest to the camera are kept (`SceneRenderer.LimitLights`, logged once).
- **BSDF & lighting:** Cook-Torrance GGX with multiple-scattering energy compensation (`bsdf.slang`; [Materials](../../manual/graphics/materials.md)), photometric point/spot lights (candela, windowed inverse-square, sphere-culled), directional sun (lux), sky IBL / two-color ambient. Debug views: `ClusterLights`, `SingleScattering`, `ShadowCascades`, `AmbientOcclusion`, `Clusters`.
- **Fog and haze (`fog.slang`, CPU twin `FogMath`):** `Fog` is packed into `GpuFrameData.Fog0`–`Fog2` relative to the camera's height. The density is constant below a height and exponential above it, so the optical depth along a ray has a closed form: no pass, no marching. Every shader that ends a camera ray calls it (forward, terrain, particles per corner, the hits of reflections, the path tracer's first segment); `fog_background.slang` blends the fog over the sky or the clear colour at the far plane, before the blended draws. The haze uses the atmosphere's Rayleigh and Mie coefficients and is left out for the sky, which has them already.

## GPU-driven culling and occlusion

Opaque and masked draws cull on the GPU in one multi-view pass. Blended and non-indexed draws (`GpuInstance.NoRange`) are SIMD frustum-culled (`FrustumCulling`), sorted far-to-near, and drawn directly by CPU in *Forward* only (no shadows).

### Multi-view indirect culling (`cull.slang`)

- **Ranges (`DrawRanges`):** CPU partitions instances by `(bucket, geometry-pool block)` with exact capacity so the GPU cannot overflow. Uploads `GpuCullRange` and `GpuCullView` (96 B) to the frame arena.
- **Views:** `0` = camera (5 unjittered frustum planes, `Frustum.Intersects`), `1..4` = sun cascades (`ShadowMath.IntersectsOrtho`), `5..` = local shadow lights (`ShadowMath.IntersectsSphere`; 1 view serves all 6 point-light faces or 1 spot tile), plus a final view for Phase 2 occlusion survivors. View `v` writes commands at `v * total + firstCommand(r)` and counters at `v * rangeCount + r`.
- **Buffers & budget:** Transient command (`20 B × views × total`) and counter (`4 B × views × ranges + 4 B` occluded) buffers round up to powers of two (min 64 / 16). The camera's views and the cascades always get theirs, whatever the scene; local shadow lights (closest first) get what is left of `DrawRanges.MaxCommands` (`2 Mi` = `40 MiB`, `DrawRanges.LocalViewBudget`), and lights that get none are logged once.
- **Execution:** Dispatches `(instances / 64) × views` groups plus cluster chunks ([How the renderer draws them](cluster-lod.md#how-the-renderer-draws-them)). Skinned instances are never culled. Survivors atomically append `DrawIndexedIndirectCommand(IndexCount, 1, FirstIndex, 0, FirstInstance = instanceId)`.
- **Instance lookup & fallback:** Shaders (`depth.slang`, `forward.slang`, `shadow.slang`) read `SV_VulkanInstanceID` (SPIR-V `InstanceIndex` / MSL `[[instance_id]]`, preserving `firstInstance`; requires Vulkan `drawIndirectFirstInstance`). Passes issue `DrawIndexedIndirectCount` in `BufferState.IndirectRead`, falling back to `DrawIndexedIndirect` over full zeroed capacity when `!SupportsDrawIndirectCount` (Metal untested; Vulkan fallback tested via `UseDrawIndirectCount = false`).
- **Async stats:** Counter readback copies to per-slot host buffers read 2 frames later (`LastStats.Draws`, `Culled`, `Occluded`, `ShadowDraws`); `ReadExactStats()` stalls for exact readback.

### Two-phase Hi-Z occlusion culling

Controlled by `RenderSettings.OcclusionCulling` (default on; off if `CullDraws = false`). Keeps only the previous frame's `DepthPyramid` (no per-object history):

1. **Phase 1 (*Cull*):** Frustum survivors test against the previous frame's pyramid (`GpuCullData.ViewProj` + `double` `CameraDelta`). Hidden instances write `1` to a per-instance mark buffer; survivors render in *Depth prepass*.
2. **Phase 1 pyramid (*Depth pyramid 0–N*):** Built via `hiz.slang` (`hizFromDepth`, then 2×2 min `hizDownsample`).
3. **Phase 2 (*Cull occluded*):** Re-tests marked instances against **this frame's** pyramid/camera. False rejections emit into the occlusion view and render in *Depth prepass 2* (loading depth); *Forward* renders view 0 + occlusion view. True rejections increment `Occluded`.
4. **Final pyramid:** Built from combined depth for next frame. Resizes, camera cuts, and first frames require no invalidation (Phase 2 recovers false rejections).

- **Pyramid & test (`DepthPyramid`, `OcclusionMath`, `hiddenByPyramid`):** Persistent `R32Sfloat` mip chain (~5.3 MiB at 1080p; 32-bit avoids false occlusion from 16-bit rounding). Level 0 is the largest power of two ≤ depth dimensions (`1920×1080 → 1024×1024`), sampling the full intersecting depth footprint (up to 3×3) so upper mips are exact 2×2 reverse-Z minimums. Projected 8-corner AABB rect expands by 1 depth pixel per side (covering TAA jitter), selects mip `ceil(log2(maxSizeInLevel0))` (≤ 2×2 texels), and hides iff `nearest * 1.002 < farthest`. Near-plane-crossing boxes (`w < near`), skinned meshes, and `NoRange` draws are never occluded. Metal compiles to MSL (`MetalShaderTests`), untested on hardware.

## GPU layouts and geometry pool

`GpuFrameData` (`common.slang` / `GpuStructs.cs`, 16-byte aligned members) carries matrices, screen info, sun, and buffer addresses for instances, lights, clusters, TLAS, and GI.

### `GpuInstance` (224 bytes)

| Offset | Field | Purpose |
| --- | --- | --- |
| `0`, `64` | `World`, `NormalMatrix` | Camera-relative transform and `transpose(inverse(World))` |
| `128`, `144` | `BoxCenter`, `BoxExtents` | Camera-relative world-aligned culling AABB |
| `160`, `168` | `Vertices`, `Materials` | Device addresses (model/skinned vertices, model/override materials) |
| `176`, `180` | `VertexOffset`, `Material` | Base vertex offset and material index |
| `184`, `188` | `FirstIndex`, `IndexCount` | Index range within geometry pool block |
| `192`, `196`, `200` | `Flags`, `Bucket`, `Range` | `GpuInstanceFlags` (`Mask`, `Blend`, `DoubleSided`, `Skinned`, `Clustered`, `NoShadow`, `MirroredSkin`), bucket, cull range (`NoRange`) |
| `208`, `216` | `Blas`, `Indices` | BLAS device address and index range address (`0` when RT off) |

- **Mirrored meshes:** A transform with a negative determinant (a negative scale of the entity or of a glTF node, or joints that mirror) turns the winding over on the screen. Such draws have buckets of their own, drawn with the same pipelines and the front face turned over (`CommandRecorder.SetFrontFace`, dynamic state); shaders turn the bitangent with `handedness(matrix)` (`common.slang`).
- **Buckets & push constants:** `DrawBuckets.BucketOf(class, mirrored, doubleSided, customShader) = (customShader * 12) + (class * 4) + (mirrored * 2) + doubleSided`. `GpuDrawPush` (8 B frame address; 16 B with cluster debug command offset), `GpuShadowPush` (16 B: frame + VP address). Vertex shaders pass instance index as a `nointerpolation` interpolant for `loadMaterial`.
- **`GeometryPool`:** Device-shared (`DeviceShared<GeometryPool>`) chained index buffers managed by coalescing first-fit `RangeAllocator`s (vertices stay per model). First block is `4 Mi` indices (`16 MiB`), doubling up to `16 Mi` (`64 MiB`), or exact-sized for larger models. Blocks are immutable once allocated (never resized while in flight); overflow chains a new block and empty blocks stay cached. Passes rebind the index buffer only on block changes.

## Tests

- **CPU (`Weft.Rendering.Tests`):** `LayoutAndMathTests` (render graph planner, struct layouts, buckets), `RangeAllocatorTests`, `OcclusionMathTests`.
- **GPU (`Weft.Rendering.Tests`):** `GeometryPoolTests`, `ForwardPlusTests` (clusters, BSDF furnace/DFG, 10,000 km precision, `Golden/forward_plus.png` via `WEFT_UPDATE_GOLDEN=1`), `CullingTests`, `GpuCullingTests`, `GpuShadowCullingTests`, `GpuOcclusionCullingTests` (including `!UseDrawIndirectCount`), `FogTests`.
