# Texture streaming

World textures (models and materials) start with only their coarse mip tail resident, promote finer levels on GPU feedback and frustum prefetch, and demote top levels under a VRAM budget. Primary code (internal to `Weft.Rendering`): `TextureStreamer` (device-shared pump/workers), `TextureStreamPolicy` (pure budgeting/hysteresis math), and `TextureDemand` (CPU frustum estimate). User-facing overview: [Texture streaming](../../manual/graphics/texture-streaming.md).

## Mip levels and residency

Mip `0` is the finest level. Each streamed texture owns one GPU image containing mips `[residentTop .. last]`:

- **Tail (always resident):** All levels with `max(w, h) <= 128` texels, and at least the last 4 levels (e.g., mips `5..12` for a 4096×4096 texture). Uploaded immediately at creation.
- **Cap:** Finest permitted level after `graphics.texture_quality` and LOD bias (`GpuTextureUpload.MipsToSkip`). Textures where `tail <= cap` upload whole.
- **Excluded textures:** `WtexGroup.Ui`, non-mipmapped or nearest-mip samplers, cubemaps/sky/environment maps, render targets, DFG LUTs, and renderers with `TextureStreaming = false` (thumbnails, non-overlay headless screenshots).

Because hardware mip selection scales by the bound image's dimensions, shaders sample streamed textures transparently without streamer-specific UV math.

## Streaming pipeline and synchronization

Each tick in `SceneRenderer.RenderSource` (after scene gather, before pass recording), `TextureStreamer.Pump` drives 7 stages:

1. **Demand:** Combines GPU feedback readback and CPU frustum estimate into per-texture requests (`TextureStreamer.Request(tex, top)`).
2. **Settle (`TextureStreamPolicy.Settle`):** Finer requests apply immediately. Coarser requests wait `DropDelayFrames` (`30`) ticks and require `≥ 2` levels of coarseness (1-level hysteresis margin), settling 1 level finer than requested. Unrequested textures fall back to tail after `GraceFrames` (`120`) ticks (or immediately when marked `FeedbackIdle` by feedback policy).
3. **Budget plan (`TextureStreamPolicy.Plan`):** Computes target resident top per texture (re-planned on state/budget changes and every 16 ticks).
4. **Worker read:** 2 background worker threads pull missing levels via `ITextureSource.ReadLevel(level)` (coarsest missing level first, most-starved texture first). Read errors log once and disable further attempts for that texture.
5. **GPU upload:** Uploads up to `MaxUploadBytesPerFrame` (`8 MiB` texels; single levels exceeding `8 MiB` upload alone) from a dedicated per-frame-slot staging buffer (not the frame arena). Creates a **new `GpuImage`** for the new mip range, GPU-copies retained levels (`CopyImage`), and uploads new levels (`CopyBufferToImage`). Demotions create a smaller image with GPU copies only.
6. **Slot patching (in-flight safety):** Because `BindlessHeap` uses `UPDATE_AFTER_BIND` / `UPDATE_UNUSED_WHILE_PENDING`, overwriting a slot read by an in-flight frame is illegal. The replacement image takes a **new bindless slot**, and all registered material buffer references (`StreamedTexture.AddReference` → `GpuMaterial.Textures0..3`) are patched on the **GPU timeline** via 4-byte `CopyBuffer` commands (capacity: 16,384 patches/frame; textures exceeding remaining patch slots wait a frame) with barriers synchronizing prior and current frames. The materials of a `MaterialLibrary` share one streamed texture per file (`MaterialTextures`), each with its own reference; a material that goes removes its references first (`StreamedTexture.RemoveReferences`).
7. **Deferred retirement:** The old image and bindless slot retire via `Frame.Defer` once the swap frame completes. A texture swaps at most once per frame.

**Single-frame-loop invariant:** `TextureStreamer` is shared per device (`DeviceShared<TextureStreamer>`) across renderers on the **same** frame loop (e.g., editor viewport + game view). Secondary frame loops (editor thumbnails) must disable `TextureStreaming` because their in-flight frames are invisible to the primary loop's `Frame.Defer`.

## Memory budget

`TextureStreamer.BudgetBytes` (`graphics.texture_budget_mb`, live-editable) defaults to `50%` of `GraphicsDevice.DeviceLocalBytes` (`1 GiB` fallback). Counts resident streamed texture mips only (excluding non-streamed textures, geometry, render targets, and retiring old images).

`TextureStreamPolicy.Plan` enforces the ceiling in strict priority order:

1. Start each texture at `min(residentTop, target)`. Stop if total fits within budget.
2. **Trim excess over target:** Repeatedly drop 1 top mip from the texture with the most levels above its target (tie-break: oldest last-needed tick). Unneeded textures (target = tail) lose detail first.
3. **Trim wanted detail:** Repeatedly drop 1 top mip from the texture whose top mip consumes the most bytes.
4. **Tail floor:** Never drop below tail. If tails alone exceed budget, set `TextureStreamStats.OverBudget = true`.

## GPU feedback and CPU demand

### Stream IDs and feedback passes

Engine-shader textures receive dense 1-based IDs (`StreamedTexture.StreamId`; `0` = untracked). Released IDs quarantine for `IdQuarantineFrames` (`8`) ticks before returning to a free list so in-flight frames never alias freed IDs. `GpuMaterial` (784 B) stores `StreamIds0..3` and full level-0 dimensions `StreamSizes0..3` (packed `16-bit W | 16-bit H`) for all 13 texture slots so mip calculation is invariant to current residency.

Each frame allocates a transient `uint[IdCapacity]` feedback buffer:

1. ***Clear texture feedback*** (Transfer): Fills buffer with `0xFFFFFFFF` (`NoFeedback`).
2. ***Forward pass***: `sampleTexture` (`forward.slang`) computes derivatives in uniform control flow for all pixels, then **1 in 16 pixels** (hash of `(pixel, frameIndex)` masked by `FeedbackPixelMask = 15`, `0` in tests) atomically writes `InterlockedMin(feedback[id], floor(lod))` via `FrameData.feedback`.
   - **Anisotropic footprint (`footprintLevel` / `TextureStreamPolicy.FootprintLevel`):** `lod = log2(max(minor, major / 8))` (matching `MaxAnisotropy = 8`), clamped `≥ 0`; zero-width footprints are ignored.
3. ***Read texture feedback*** (Transfer): Copies feedback to a per-slot host readback buffer, processed via `ApplyFeedback` when that slot restarts (~2 frames latency). Active sightings request `value - 1` (1-mip camera-motion margin); multiple renderers on the device merge via `min`.

### Demand policy (`TextureStreamPolicy.Demand`)

| State | Condition | Request |
| --- | --- | --- |
| **Observed** | Feedback saw texture within `FeedbackGraceFrames` (`30`) ticks | Finest feedback level seen in the last 30 ticks (ignores CPU estimate; eliminates sparse-sampling/multi-viewport flicker). |
| **Prefetch** | Not observed; inside widened frustum (`1.5×` margin) for `≤ PrefetchFrames` (`60`) ticks | CPU estimate + `PrefetchSlack` (`2`) levels coarser (covers camera turns without loading occluded walls at full res). Leaving and re-entering view resets the prefetch run. |
| **Idle** | Neither observed nor prefetching | Tail only (`FeedbackIdle` set immediately; first to evict under budget pressure). |

**CPU estimate (`TextureDemand`):** Uses precomputed per-mesh `UvDensity` (`sqrt(uvArea / worldArea)` × node/placement scale × texture dimensions × `KHR_texture_transform` scale) and viewport `pixelsPerWorldUnit` at box distance to compute `floor(log2(texelsPerPixel)) - 1`. Custom material shaders (uninstrumented, `instrumented: false`) rely solely on this estimate.

## Sources, stats, and limits

- **`ITextureSource`:** Currently backed only by `TextureDataSource` (all levels already decoded in CPU memory by `ContentLoader`). Today's streamer saves **VRAM and GPU upload bandwidth**, not RAM or disk I/O; lazy `.wtex` `MIP<n>` reads and per-level UASTC transcoding are pending loader work.
- **Blocking & diagnostics:** `FlushAll()` (`SceneRenderer.FlushTextures()`) stalls and uploads all textures to cap within budget; `WaitForWorkers(timeout)` and `ReadExactFeedback()` support deterministic tests. Stats expose `TextureStreamer.Stats` (`RenderStats.Textures`), Tracy plots (`Streamed textures (MB)`, `Texture upload (KB)`), GPU scope `Texture streaming`, and dev overlay summary.
- **Limits:**
  - Custom material shader reads, depth/shadow passes, reflections, and GI probes do not emit feedback.
  - No virtual texturing or sparse residency (non-portable to Metal).
  - Sparse 1-in-16 feedback means tiny screen-area textures may take several frames to register.
  - Metal (`CopyImage` via `weft_mtl_blit_encoder_copy_texture_to_texture`, argument-buffer slots, `InterlockedMin`) is written and compiles via Slang, but untested on hardware.

## Tests

- **CPU (`Weft.Rendering.Tests`):** `TextureFeedbackPolicyTests` (pure policy: occlusion drop, visible convergence, turn prefetch, anti-oscillation), `TextureStreamPolicy` unit tests (`FootprintLevel`, `Settle`, `Plan`).
- **GPU (`Weft.Rendering.Tests`):** `TextureFeedbackTests` (with `FeedbackPixelMask = 0`), streamer budget/upload/eviction tests using `FlushAll` and `WaitForWorkers`.
