# Model streaming

A model that is not loaded yet never stalls a frame, and a model nobody has drawn for a while gives its GPU memory back when the device is under pressure. The code is `ModelLibrary` (the states, the workers, the budget),
`GpuModel` (what a model takes, and how it is freed without stopping the frame loop) and `RenderWorld` (the one caller that draws). For what a game maker sees, read [Model streaming](../../manual/graphics/model-streaming.md).

## States

Each model of the library (an id handed out by path) is in one `ModelState`:

| State | Meaning |
| --- | --- |
| `Unloaded` | Nobody has asked for it (or there is no renderer). |
| `Loading` | A worker is reading and decoding the file (`ContentLoader.LoadModel`: the file, the meshes, the textures' decode). |
| `Decoded` | The `ModelData` is read and waits for the render thread to make the `GpuModel`. |
| `Ready` | The `GpuModel` exists. Models made in code (`Add`) are Ready from the start. |
| `Failed` | The file did not load: logged once, never tried again until `Reload`. |
| `Evicted` | Like `Unloaded`, but it was on the GPU and was given back. Its box, parts, material names and animation data are kept (copied from the `GpuModel`), so picking and the inspector keep working. |

`ModelLibrary.Stats` counts the models in each state (kept up to date at each transition), the bytes on the GPU, the budget, the loads in flight and the evictions so far.

## Blocking and non-blocking callers

- `ModelLibrary.Find(id)` never waits. It returns the `GpuModel` when the model is Ready; otherwise it starts the load (once) and returns null. It also records that the model was asked for in this frame (`LastUsedFrame`), which is what keeps it from being given back.
  The caller that draws leaves the entity out of the frame. `RenderWorld` is that caller.
- `ModelLibrary.FindBlocking(id)` is the old behaviour, for a caller that needs the mesh now: a load in flight is waited for (when no worker has started it, the job is taken over and the model read on the calling thread, so it is never read twice), a
  reload in flight is finished, and the model is made before it returns.
- `RenderWorld.WaitForModels` makes the gather use `FindBlocking`. It is set by `WorldView` for a picture to keep (`Weft.Runtime --headless --screenshot` without `--overlay`) and by the tests that compare images, whose meaning is the
  same as before. With `--overlay` the screenshot run is non-blocking, and before its last frame it waits for the reads in flight (`WaitForLoads`).
- Nothing else in `Source/` calls `Find`: the editor picks with `BoundsOf` and `PartsOf` (which read the file themselves when the model is not on the GPU, without decoding its textures (`ContentOptions.SkipTextures`), or use what a worker has decoded; physics asks for a model's bounds the same way on the first frame, so a big model costs its meshes there, not its pictures), and its thumbnails and previews make their own `GpuModel`s on their own renderer.

## Workers

Two background threads (`Model loading n`), started by the first load after `Attach` and stopped by `Detach` and `Dispose` (which join them: a read in flight is finished and thrown away, so no thread outlives the library). A worker takes the job
whose model was asked for most recently, reads it, and puts the result in a queue. `ContentLoader` is safe for this (its import indexes are read and refreshed under a lock; `AssetDatabase` has its own). A job has three states
(queued, running, cancelled) changed by compare-and-swap, so a reload, a removal or `FindBlocking` can cancel a job a worker has not started, and a result whose job is no longer the entry's current one (a newer reload, a removal, a detach) is dropped
when it is taken.

## Creating on the render thread

`ModelLibrary.BeginFrame` runs at the start of each gather (`RenderWorld.Gather`): it takes the results, makes up to `MaxModelCreationsPerFrame` (default 1) `GpuModel`s, the most recently asked for first, and stops early once a frame has spent
`CreationBudgetMilliseconds` (default 4) on it, except that the first model of a frame is always made, however big. The `ModelData` is let go as soon as its `GpuModel` exists. Making a `GpuModel` is what it always was (buffers, the pool range, the
immediate upload of the vertices and the textures' tails), so it is done on the render thread, never on a worker.

## Eviction

`GpuModel.GpuBytes` is its vertex, skin vertex and material buffers and its range of the geometry pool (the textures are the texture streamer's). The library keeps their sum. `GeometryBudgetBytes` (the setting `graphics.model_budget_mb`; 0 is a quarter
of `GraphicsDevice.DeviceLocalBytes`, a quarter of 1 GiB when the API does not say) is the ceiling. When the sum is over it, `BeginFrame` gives back models, the one undrawn longest first, until it is under. A model is a candidate only when:

- it has a path (a model made in code is never given back),
- it has gone undrawn for `EvictAfterFrames` frames (default 300; never fewer than 2, so that a model asked for in this frame or the last is never given back),
- no load of it is in flight and no decoded data waits for it.

The budget is a ceiling: when everything over it is in use, the models stay and `Stats.OverBudget` is true.

### Freeing without a stall

`GpuModel.Dispose` waits for the device. An eviction in the middle of the frame loop must not, so `GpuModel.Retire(retire)` is used: the texture streamer stops managing the model's textures at once (`TextureStreamer.Release(texture, retire)`: the budget, the
stream ids and the pump forget them), and what a frame in flight may still read (the buffers, the pool range, the model's own images and slots, the streamed textures' images and slots) is handed to `retire`. The library puts these in `SceneGather.Retired`, and
`SceneRenderer` passes each to `Frame.Defer` right after the gather: they are freed when the frame that gathered them has finished, and the frames before it (in submission order) have by then. The pool range is returned to the allocator in the same step, so it is
not reused while a frame in flight may read it. `Remove`, `Detach` and `Dispose` keep the blocking path, as they are not part of the frame loop.

## Reload and hot reload

`Reload(path)` clears what was cached from the file and starts a background load under the same id. The model that is Ready stays drawn; the load's result is made like a new model, and the swap is a pointer replacement in the entry on the render thread: the old
`GpuModel` is retired as above, so the frame that swaps is the first to draw the new one and no frame has neither. A reload of a model that is not on the GPU only forgets what was cached; the next draw reads the new file. A file that does not load logs, and the old
model stays. A second `Reload` while one is in flight replaces its job. `Remove(id)` while a load is in flight drops the result.

## Failure

A file that does not load is logged once (the error of the worker, or of `FindBlocking`), the model goes to `Failed`, `Find` returns null and nothing is read again until `Reload`.

## Stats and tests

`ModelLibrary.Stats` is in `RenderStats.Models` (filled by the gather) and the overlay shows `models: 12 ready (38 / 2048 MB), 2 loading, 2 evicted, 0 failed`. The profiler plots `Model GPU memory (MB)`, `Model loads in flight` and `Model evictions`.
The tests (`ModelStreamingTests`) hold the workers with events (`ModelLibrary.WorkerHook`, a test-only hook run on the worker before a read) and wait for them with `WaitForLoads`; they never sleep.

## What is not done

- The granularity is the whole model: a model is on the GPU or it is not. Streaming a model's clusters or levels of detail belongs to the cluster-based geometry track.
- A read cannot be cancelled once a worker has started it (`ContentLoader` has no cancellation): `Detach` waits for it.
- The library draws on one renderer at a time (`Attach`).
- Metal has not run any of this (nothing in it is specific to the API: the deferred release is `Frame.Defer`).
