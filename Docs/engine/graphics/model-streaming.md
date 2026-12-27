# Model streaming

`ModelLibrary` loads models asynchronously on background workers so missing meshes never stall a frame, and evicts idle `GpuModel` instances under a VRAM budget without blocking the frame loop. Primary types: `ModelLibrary`, `GpuModel`, and `RenderWorld`. User-facing overview: [Model streaming](../../manual/graphics/model-streaming.md).

## Lifecycle states

Each model path receives an ID tracked by `ModelState` (counts and byte totals exposed in `ModelLibrary.Stats` / `RenderStats.Models`):

| State | Meaning |
| --- | --- |
| `Unloaded` | Not requested (or no renderer attached). |
| `Loading` | Worker running `ContentLoader.LoadModel` (disk I/O, mesh/texture decode). |
| `Decoded` | `ModelData` ready in RAM, awaiting render-thread `GpuModel` creation. |
| `Ready` | Resident `GpuModel` on GPU. Procedural models (`Add`) start `Ready`. |
| `Failed` | Load error logged once; `Find` returns `null` until `Reload`. |
| `Evicted` | GPU resources released under budget; retains cached bounds, parts, material names, and animation data for picking/inspector. |

## Callers, workers, and render-thread creation

- **Non-blocking (`Find(id)`):** Used exclusively by `RenderWorld`. Returns `GpuModel` if `Ready`; otherwise queues one background load and returns `null` (entity skipped that frame), stamping `LastUsedFrame`.
- **Blocking (`FindBlocking(id)`):** Waits for any in-flight load/reload (or cancels and runs an unstarted queued job on the caller thread to avoid duplicate reads) and uploads immediately. Enabled during gather via `RenderWorld.WaitForModels` (non-overlay headless screenshots, image-comparison tests; `--overlay` screenshots stay non-blocking and call `WaitForLoads` before the final frame).
- **Metadata queries:** Editor picking (`BoundsOf`, `PartsOf`) and physics decode geometry only via `ContentOptions.SkipTextures` when not resident (or reuse decoded data). Thumbnails/previews use separate renderers.
- **Workers:** 2 background threads (`Model loading n`, started lazily after `Attach`, joined on `Detach`/`Dispose`) pop the **most recently requested** model first (`ContentLoader`/`AssetDatabase` are internally locked). CAS job states (`queued` / `running` / `cancelled`) cancel unstarted jobs and drop stale completions on reload, removal, or `FindBlocking`.
- **Render-thread upload (`ModelLibrary.BeginFrame`):** Runs at the start of `RenderWorld.Gather`. Creates `GpuModel`s (most recently requested first) up to `MaxModelCreationsPerFrame` (`1`) and `CreationBudgetMilliseconds` (`4 ms`), always completing at least one model per frame so large models progress. Releases `ModelData` immediately.

## Materials

`MaterialLibrary` works the same way on a smaller scale: `Find(id)` starts one read on a worker (two at a time: the `.wmat`, its parents, its shader and its textures) and returns `null` until `BeginFrame` has put the material on the GPU (`CreationBudgetMilliseconds`, `2 ms`, at least one per frame), so the model is drawn with its own material meanwhile. `FindBlocking(id)` and `WaitForLoads` are for pictures to keep. A file that changes during a read makes that read void, and the material is read again. Nothing is evicted.

## Budget eviction and stall-free retirement

- **Budget:** `GeometryBudgetBytes` (`graphics.model_budget_mb`; `0` = `25%` of `GraphicsDevice.DeviceLocalBytes`, fallback `256 MiB`) tracks `GpuModel.GpuBytes` (vertex, skin-vertex, material buffers, and geometry-pool range; textures belong to [Texture streaming](texture-streaming.md)).
- **Eviction (`BeginFrame`):** Evicts least-recently-drawn eligible models until under budget. Eligible iff: file-backed (procedural models never evict), undrawn for `≥ EvictAfterFrames` (`300`, min `2`), and no pending load/decode. If all resident models are active, sets `Stats.OverBudget = true`.
- **Stall-free retirement (`GpuModel.Retire`):** Unlike blocking `GpuModel.Dispose` (`Remove`/`Detach`/`Dispose`), eviction immediately detaches streamed textures from `TextureStreamer` and pushes buffers, pool ranges, images, and bindless slots to `SceneGather.Retired`. `SceneRenderer` passes each to `Frame.Defer` right after gather so memory and pool ranges return only after prior in-flight frames finish.

## Hot reload, limits, and tests

- **Hot reload (`Reload(path)`):** Invalidates cached metadata and loads in the background while the current `Ready` model keeps drawing, then atomically swaps on the render thread and retires the old `GpuModel` (zero blank frames; failures log once and keep the old model).
- **Diagnostics:** Overlay prints ready/loading/evicted/failed counts and MB/budget; Tracy plots `Model GPU memory (MB)`, `Model loads in flight`, and `Model evictions`.
- **Limits:** Whole-model granularity only (no per-cluster geometry streaming); in-flight `ContentLoader` reads cannot be cancelled (`Detach` waits); single attached renderer (`Attach`); Metal untested on hardware.
- **Tests:** `ModelStreamingTests` (`Weft.Rendering.Tests`) uses `ModelLibrary.WorkerHook` events and `WaitForLoads` (no sleeps) to verify transitions, priority, eviction/retirement, and hot reload.
