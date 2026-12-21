# Texture streaming

World textures (the textures of models and of materials) are not uploaded whole. Each one starts as its small mip levels, gains the levels the camera can use as it gets close, and loses its top levels
when the GPU memory set aside for textures is full. Nothing about this is visible to a game's scripts but the picture, a memory setting and a line in the overlay; this page is how it is done.
For what a game maker sees, read [Texture streaming](../../manual/graphics/texture-streaming.md).

The code is `TextureStreamer` (the streamer), `TextureStreamPolicy` (the numbers, with no GPU in them) and `TextureDemand` (what the frame asks for), all internal to `Weft.Rendering`.

## Levels and residency

Levels are numbered as in the file: level 0 is the largest, so a smaller number is a finer level. A streamed texture holds the levels from its **resident top** to the last, in one image.

- **The tail** is always resident: the levels whose larger side is at most 128 texels, and never fewer than the last four levels (all of them when the texture has fewer). The tail of a 4096 x 4096 texture is levels 5 to 12.
- **The cap** is the finest level the texture may ever reach: what `graphics.texture_quality` and the texture's LOD bias skip (`GpuTextureUpload.MipsToSkip`). A texture whose tail starts at the cap has nothing to stream and is uploaded whole, as before.
- **The target** is the finest level the frames ask for lately, between the cap and the tail.

A texture is made with its tail only: a small image, uploaded at once. Everything above the tail arrives later, while the game runs. A texture is **not streamed** when it is a user interface texture (`WtexGroup.Ui`),
when its sampler does not filter between mip levels (nearest filtering, or no mip maps: a level is the whole texture for it), or when it is all tail. Cube maps, the sky and environment maps, render targets
and the DFG table are never `TextureData` of a model or a material, so they never come here. A renderer made with `TextureStreaming = false` uploads every texture of the models and materials it makes whole, the old way:
a dev switch like `RenderSettings.CullDraws`, and what the editor's thumbnail renderer and a headless screenshot (without `--overlay`) use, so that an image drawn once has every texture in full.

The sampler needs nothing from the streamer: a shader asks for a level from the derivatives of the coordinates times the size of the image it reads, so a texture whose image has only its tail is read blurry, and the same shader code reads the finer levels once they are in the image.

## From a request to a level on the GPU

1. **Demand.** Each frame the renderer asks `TextureStreamer.Request(texture, top)` for the finest level each streamed texture of the placed models could be sampled at (below). `Request` is the one way detail is asked for: the finest request of a frame counts.
2. **Target.** At the start of the next pump the requests become targets (`TextureStreamPolicy.Settle`): a finer level than the target is taken at once; a coarser one only when it is two or more levels coarser (one level of margin) and the target has not been needed for `DropDelayFrames` (30) ticks, and then the target lands one level finer than what is asked. A texture nobody has asked for in `GraceFrames` (120) ticks counts as unneeded: it wants nothing but its tail.
3. **Plan.** `TextureStreamPolicy.Plan` turns the targets and the budget into the level each texture should have (below).
4. **Read.** For a texture that has less than planned, a job per missing level goes to a small fixed pool of worker threads (two, background threads, a bounded queue; they stop when the streamer is disposed). A worker calls `ITextureSource.ReadLevel` and puts the bytes in a completion queue. The coarsest missing level is asked for first, the texture that lacks the most first.
5. **Upload.** On the render thread, in `Pump`, which `SceneRenderer.RenderSource` calls after it has gathered the frame and before it records any pass, the levels that were read are sent: up to `MaxUploadBytesPerFrame` (8 MiB, a field the tests set) bytes of texels a frame, the texture that lacks the most first. A level bigger than the cap is sent alone, in a frame that sends nothing else (the staging memory grows for it).
   For a texture, the pump makes **a new image** with the levels from the new top, with the levels the old image has that are still wanted copied on the GPU (`CommandRecorder.CopyImage`), the new levels copied from the frame's staging buffer (`CopyBufferToImage`), and the barriers the RHI needs. The staging buffer is the streamer's own, one per frame in flight (host-visible memory, not the frame's arena, which is 4 MiB and has the frame's other data).
6. **Slot.** The new image gets a **new bindless slot**, and the old slot is not touched (below). The slot the materials read is written into their buffers by copies in the same command buffer.
7. **Retire.** The old image and its slot are freed when the frame that recorded the swap has finished (`Frame.Defer`).

### Why a new slot, and how the materials follow

`BindlessHeap` is a descriptor set with update-after-bind and update-unused-while-pending: an entry may be written while a command buffer is pending, but only if that command buffer does not use the entry. A frame in
flight that samples a texture does, so writing the new image over the texture's slot while the previous frame runs is not allowed (the driver may read the descriptor halfway through the write). The streamer never does it: a replaced
image takes a **new slot**, and what holds the slot, the `GpuMaterial` records in the material buffers (`Textures0` to `Textures3`), is updated on the **GPU timeline**: a `CopyBuffer` of four bytes per reference, recorded in the frame's command buffer after a buffer barrier
that waits for the frames before to be done reading the buffer (in submission order) and before the frame's own shaders read it. A frame submitted before sees the old slot and the old image, which is still valid until it has finished; the next one sees the new.
Each streamed texture knows where its slot is written (`StreamedTexture.AddReference`: the buffer and the byte offset; a model registers every texture slot of every material it has, a `GpuMaterialResource` its one).
The patch area of a frame's staging buffer holds 16 384 slots; a texture with more references than are left waits for the next frame.

A texture is replaced at most once a frame. The old image is moved to the transfer-source state in the same command buffer, so a barrier waits for the earlier frame's reads; after the swap it is never read again by a frame recorded later.

Metal does not need the barriers (the encoders are chained), writes bindless entries into an argument buffer the same way (a new entry, never an overwrite), and has a new `CopyImage` (`weft_mtl_blit_encoder_copy_texture_to_texture`). It has not been run.

### One frame loop

Only the frames of one frame loop are pumped: a frame of another loop that draws streamed textures could still be running when the frame that replaced them has finished, and nothing would tell the streamer. A renderer that draws on a second loop
of the device (the editor's thumbnails) sets `TextureStreaming = false`. The renderers of one loop (the editor's viewport and the game view in it) share the device's streamer: `TextureStreamerLease`, like `GeometryPoolLease`.

## The budget

`TextureStreamer.BudgetBytes` (0 = default) is what the streamed textures may take; the default is half of `GraphicsDevice.DeviceLocalBytes` (the device-local heaps of a Vulkan GPU from VMA's memory
properties, Metal's recommended working set; 1 GiB when the API does not say). `graphics.texture_budget_mb` sets it, live. It counts the resident levels of streamed textures only (not models' other buffers, shadow maps, render targets, nor textures that are not streamed),
and not the old image of a texture for the frames in flight that retire it.

`TextureStreamPolicy.Plan` decides, from each texture's resident top, target, tail, cap and the tick it was last needed:

1. Each texture keeps the finer of what it has and what is wanted. If all of that fits, that is the plan.
2. Otherwise **detail beyond the target** goes first: the texture with the most levels beyond its target loses one, then the next; of two with the same, the one needed longer ago. A texture that nobody asks for has the tail as its target, so the models that are not placed any more lose their detail first.
3. Otherwise **wanted detail** goes: the texture whose top level takes the most bytes loses it, then again (the textures end at about the same level, the biggest first).
4. No texture goes below its tail. If the tails alone do not fit, they stay and `TextureStreamStats.OverBudget` is true.

The budget is a ceiling, not a goal: step 3 can leave some of it empty. The plan is made again when a target, the budget, the set of textures or a resident level changes, and every 16 ticks.

When the plan says a texture has more than planned, the pump makes a smaller image from the old one (a GPU copy of the levels that stay, no upload) the same way.

## Demand: the CPU's estimate

Placements are known on the CPU (the GPU decides what is drawn, but every placement is gathered first), so the estimate is geometric. `TextureDemand.Request` goes through the placements of the frame; for each mesh instance in front of the camera
(a frustum test of its box with a 1.5 margin, so that a turn of the camera finds the textures there) it takes the distance to the box and, for each streamed texture of the material it is drawn with (the placement's override or the model's own):

- the **texel density**: how many texels of level 0 cover a world unit of the surface. `UvDensity` measures it once, when the model is made: the square root of the mesh's area in texture coordinates over its area in space (per set of coordinates; scaled by the node's matrix and, in the frame, by the placement's scale), times the larger side of the texture and the scale of the material's texture transform. A texture that tiles needs a finer level than one that does not, and this sees it.
- the **pixels per world unit** at that distance: `viewport height / (2 d tan(fov / 2))`.
- the finest level: `floor(log2(texels per pixel)) - 1` (`TextureStreamPolicy.WantedTop`; the one level finer than the pixel size is what the GPU's anisotropic filtering takes on a surface seen at a slant), clamped to the cap and the tail.

A mesh with no area in texture coordinates asks for its tail. The estimate is conservative (a box, not the visible part) and does not know occlusion: the GPU's feedback, a later step, replaces it behind the same `Request`.

## Sources of levels

A level's bytes come from an `ITextureSource` (`ReadLevel(level)`, called on a worker thread). The only one today is `TextureDataSource`: a `TextureData` whose levels are in memory already (a slice of its buffer when it is packed, as a cooked game's file gives it, else the level's array).
Every texture of a model or a material reaches the renderer as a `TextureData`, decoded by `ContentLoader` with all its levels (a portable UASTC texture is transcoded as a whole by libktx at load, a cooked one is read from the file's bytes), so today the streamer saves **GPU memory and upload time**, not CPU memory or disk reads, and the workers have next to nothing to do.
A source that reads a level from a file when it is asked for (a chunk `MIP<n>` of a `.wtex`, with `WtexFile.ReadLevel`, which decodes the zstd block of that level) needs a texture whose header is read without its levels: that is the next thing the loader has to give, together with a per-level transcode for portable textures. The streamer needs only the interface.
A source that fails (`ReadLevel` throws) is logged once; the texture stays as it is and is not tried again.

## Blocking, and tests

- `TextureStreamer.FlushAll()` (`SceneRenderer.FlushTextures()`): waits for the device, wants every texture at its cap, reads all the levels the budget allows and sends them in immediate submissions, without the per-frame cap. Call it between frames.
- `WaitForWorkers(timeout)` waits on a signal until the workers have read what they were asked; tests use it and `FlushAll`, never a delay.
- `TextureStreamer.MaxUploadBytesPerFrame`, `GraceFrames`, `DropDelayFrames` and `BudgetBytes` are public fields and properties of an internal class, set by the tests.

## Stats

`TextureStreamer.Stats` (`SceneRenderer.TextureStats`, also in `RenderStats.Textures`): resident bytes, budget, textures, textures below their target, bytes sent by the last frame, levels read or waiting, and whether the budget is over.
The profiler plots `Streamed textures (MB)` and `Texture upload (KB)`, and the pump is a GPU section named `Texture streaming`. The dev overlay shows one line: `textures: 412 / 8192 MB, 3 of 91 below target, +2048 KB, 4 queued`.

## What is not done

- **Virtual textures** (a page table and a physical cache of tiles) are not part of this: they pay off for terrain and huge unique textures, and wait for the terrain work.
- Meshes are not streamed (their indices are in the geometry pool, their vertices in a buffer a model owns).
- **Sparse residency** is not used: it is not portable to Metal, and a new image of the levels that are resident is simple and costs one GPU copy of what the texture already has.
- No texture is read from disk or a pack lazily yet (above).
- The 8 MiB cap counts texels; one level that is bigger goes alone.
