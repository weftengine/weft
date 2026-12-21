# Rendering

The renderer is built on [Graphics](graphics.md): a render graph, the Forward+ lighting pipeline and the dev overlay.

## The render graph

A frame's rendering is a graph of **passes** over **images and buffers**. A pass says how it uses each resource; the graph works out what
runs, where the memory comes from, and every barrier. You build a new graph every frame (it is cheap); the memory persists in a pool.

```csharp
using var pool = new TransientPool(device);                       // lives as long as the renderer

void RenderFrame(Frame frame, Backbuffer back)
{
    var graph = new RenderGraph(device, pool);
    ImageHandle backbuffer = graph.ImportBackbuffer(back);        // starts undefined, ends ready to present
    ImageHandle hdr = graph.CreateImage("HDR color", new ImageDescription(PixelFormat.R16G16B16A16Sfloat, back.Width, back.Height,
        ImageUsage.ColorAttachment | ImageUsage.Sampled));

    graph.AddPass("Scene", PassType.Graphics, pass =>
    {
        pass.WriteColor(hdr, clear: new Vector4(0, 0, 0, 1));     // the graph begins and ends the rendering
        pass.Execute(ctx => DrawScene(ctx.Recorder));
    });
    graph.AddPass("Tonemap", PassType.Graphics, pass =>
    {
        pass.ReadSampled(hdr);
        pass.WriteColor(backbuffer, clear: Vector4.Zero);
        pass.Execute(ctx => Tonemap(ctx.Recorder, ctx.Image(hdr).SampledIndex));    // the bindless index to read it by
    });
    graph.Execute(frame);
}
```

**Declaring.** `AddPass(name, type, setup)` runs `setup` immediately; it declares uses on the `PassBuilder` and sets the callback that records
the commands (`pass.Execute`). Images: `ReadSampled`, `WriteColor`, `WriteDepth`, `ReadDepth`, `WriteStorage`, `ReadWriteStorage`, `CopyFrom`,
`CopyTo`. Buffers: `Read`, `Write`, `ReadWrite`, `ReadIndirect` (the arguments of an indirect dispatch or draw), `CopyFrom`, `CopyTo`. The difference between *write* and *read-write* matters: a write
replaces everything (so whatever wrote it earlier is no longer needed, and a fresh transient can be written first), a read-write needs the
previous contents. Attachments are begun and ended by the graph for graphics passes, with clear (give a value) or load (give none); depth is
reverse-Z, so its default clear is 0. A pass the graph cannot see the effect of calls `NoCull()`.

**Mips and layers.** Every image method takes an optional `SubresourceRange` (`SubresourceRange.Mip(2)`, `Layer(3)`, `Of(mip, layer)`, `Mips(1)`, `Layers(0, 2)`; a count of `uint.MaxValue` means all that remain). Without one a
pass uses the whole image; with one, only that part, and the graph keeps a state for each mip level and layer. So one pass can read level *n* while it writes level *n+1* of the same image, a mip chain or a
cube map is built a level or a face at a time, and the barrier in front of a pass moves only the parts it uses (a whole image in one state is still one barrier). A transient may have several mips and layers
(`ImageDescription.MipLevels`, `ArrayLayers`, `Cube`; not multisampling); an attachment is one mip level, so a range is required for an image with several.

```csharp
ImageHandle chain = graph.CreateImage("Bloom", new ImageDescription(PixelFormat.R16G16B16A16Sfloat, w, h, ImageUsage.Storage | ImageUsage.Sampled, MipLevels: 6));
for (uint mip = 1; mip < 6; mip++)
{
    uint level = mip;
    graph.AddPass($"Down {level}", PassType.Compute, pass =>
    {
        pass.ReadSampled(chain, SubresourceRange.Mip(level - 1));
        pass.WriteStorage(chain, SubresourceRange.Mip(level));
        pass.Execute(ctx =>
        {
            ResolvedImage source = ctx.Image(chain, SubresourceRange.Mip(level - 1));      // a view of that level alone
            ResolvedImage target = ctx.Image(chain, SubresourceRange.Mip(level));
            Downsample(ctx.Recorder, source.SampledIndex, target.StorageIndex, target.Width, target.Height);
        });
    });
}
```

**Compiling** (`graph.Compile()`, done by `Execute` if you did not) is pure and needs no GPU:

1. *Culling.* Walking back from the outputs (the backbuffer, and imports marked `output: true`), a pass runs only if it writes something that
   is needed; what it reads becomes needed. A pass that overwrites a resource completely (all its mips and layers) makes earlier writers of it unneeded; one that writes a part of it does not.
2. *Validation.* A read of something no earlier pass wrote is a `RenderGraphException` (for an image, every mip and layer the read covers must have been written), as are one part of a resource used two ways in a pass,
   a range outside the image, attachments of different sizes (an attachment is the size of its mip level), and attachments in a compute pass.
3. *Memory.* Transients whose lifetimes do not overlap and whose descriptions are equal share one image (buffers: equal size and usage).
4. *Barriers.* In front of each pass, one batched barrier brings each resource from its last state to the one the pass declared. Reading a
   resource again in the same state needs none; anything after a write does, even in the same state. Imported resources leave in the state
   you gave (`Present` for the backbuffer). `graph.Plan` describes the result (`ToString()` prints it for the dev overlay); `PassPlan.ImageBarriers` lists the image rectangles (mips and layers, before and after) of each pass.

**Executing.** Each live pass runs inside `frame.Scope(name)`, so it is a RenderDoc label and a GPU timer. `PassContext` resolves handles:
`ctx.Image(h)` gives the `VkImage`, view, size and, for transients created with `Sampled` / `Storage` usage, the **bindless index** to read or
write it by; `ctx.Image(h, range)` gives the same for a part of the image: a view of just those mips and layers, the bindless indices for that view, and the size of its first mip (the indices exist when the image has the
`Sampled` / `Storage` usage, and a storage view is a 2D view, which `RWTexture2D` in `common.slang` reads: see [the bindless heap](graphics.md#the-bindless-heap)). `ctx.Buffer(h)` gives the `GpuBuffer` (use `.Address` in push constants).

**Transients** come from `TransientPool`, one set per frame in flight, so a steady-state frame allocates nothing; resources unused for eight
frames are freed, and so are all the ones a graph leaves unused in a frame in which it had to make a new one (a viewport dragged to a new size every frame would otherwise keep the images of every size it passed through
for eight frames, and their bindless entries: there are only 256 storage images). A transient image with `Sampled` or `Storage` usage keeps its bindless slot for as long as it lives, and so do the
views of its parts that passes asked for (made the first time and kept with the image). The views of a part of an *imported* image are made per frame and destroyed when the same frame slot next starts a graph, after the GPU
has finished with them. Limits: transients have no multisampling, a storage view of a cube or array is read as `RWTexture2D` (one face or layer at a time), and everything runs on the one queue.

`new RenderGraph()` without a device can only be compiled, which is how the planner is unit tested.

## Where shaders come from: `ShaderLibrary`

Renderers get their shaders from a `ShaderLibrary` (`SceneRenderer(device, shaders)`; the default is `ShaderLibrary.Standard(cacheDirectory)`, the `Shaders` folder next to the
program mounted as `shaders://`). `Load("shaders://forward.slang")` takes the compiled artifact when the folder was imported (`imported/forward.slang.wshd`, made by
`Weft.Runtime --import`, which `./build.sh aot` runs on the published programs) and never touches the Slang compiler. A module without an artifact is compiled (development), if the
compiler library is there; if it is not, the error says to import the folder. A mod's shaders are loaded the same way from `mod://id/…` and its own `imported/`.

### Rebuilding pipelines when a shader changes

`ShaderLibrary.NotifyChanged(paths)` takes the virtual paths of changed files (`HotReloader.ShadersChanged` reports them, or a `VfsWatcher` over the shaders' folders) and raises `ModulesChanged` with the modules it
had loaded that are one of those files or were made from one (the files a compile read are in `CompiledShader.Dependencies`, the artifact's in the index), so an edit to `common.slang` reaches every shader that imports it.
`SceneRenderer` and `ImGuiRenderer` keep their pipelines in `ReloadablePipelines<T>` groups, one per shader module (the two cluster shaders are one group), and only the groups that use a changed module are rebuilt:

1. **Off the render thread.** The change starts a build on another thread: the module is compiled through the library and the pipelines are made (pipeline creation needs no external synchronization). The frame is not
   held up; the renderer keeps drawing with the pipelines it has. Changes that arrive during a build start one more right after it.
2. **Swapped at a frame boundary.** `Render` (or `AddPasses`) calls `Apply(frame)` first: if a build has finished, its pipelines become the current ones there, so a frame never mixes old and new.
3. **Destroyed when the GPU is done.** The old pipelines go through `frame.Defer`, which frees them when that frame's slot comes round again, after the frames that used them have completed. The tests record several frames
   without waiting, rebuild in the middle, and the validation layer must stay silent (it does not when the old pipelines are destroyed at once).
4. **A shader that does not compile changes nothing.** The old pipelines stay, the error (file, line, message) is logged and held in `ShaderLibrary.Errors` for the dev overlay, and the next edit that compiles clears it.
   Pipelines that are made lazily per target format are made again for the formats already seen, in the same build.

The runtime's `--watch` mounts the shaders' source folders when it runs from the repository, and the viewer's `--watch` does the same, so saving a `.slang` file changes the picture of the running program.

## Forward+

`SceneRenderer` draws a `RenderScene` (a `ModelData` on the GPU) with a `Camera`, using a render graph it builds every frame.

```csharp
using var renderer = new SceneRenderer(device, cacheDirectory: shaderCache);     // loads the shaders in <program>/Shaders (compiled ahead of time, else compiled now)
using RenderScene scene = renderer.CreateScene(GltfLoader.Load("Sponza.gltf", options));
var camera = new Camera { Position = new Vector3(0, 2, 8) };
camera.LookAt(Vector3.Zero);

Frame frame = loop.BeginFrame()!;
renderer.Render(frame, scene, camera, RenderTarget.Window(frame.Backbuffer!.Value), new RenderSettings { Tonemapper = Tonemapper.Gt7, ExposureMode = ExposureMode.Auto });
loop.EndFrame(frame);
```

**The frame.** *Shadow cascade 0–3* and *Local shadows* (when shadow-casting lights are active) → *Depth prepass* (opaque and alpha-masked geometry into a reverse-Z D32 image) → *Build clusters* (only when the projection changed)
→ *Cull lights* → *GTAO* and *GTAO denoise* (when `RenderSettings.Gtao` is enabled) → *Forward* (PBR into an RGBA16F image, opaque and masked, then blended surfaces far to near, depth-tested against the
prepass; the camera's exposure is applied here) → *TAA* (when `RenderSettings.Taa` is enabled) → *Luminance histogram* and *Resolve exposure* (auto-exposure only) → *Bloom downsample/upsample* (when `RenderSettings.Bloom` is enabled) → *Tonemap* (the GT7 or the Khronos PBR Neutral tone mapper, and the sRGB transfer function,
into the target). See [Shadows](../../manual/graphics/shadows.md) for the cascaded directional and local shadow atlas passes, [Post-processing](../../manual/graphics/post-processing.md) for GTAO, TAA and bloom, and [Exposure and tone mapping](../../manual/graphics/tone-mapping.md) for light units and exposure. A world's `PostProcess` component sets the effects, the exposure and the tone mapper on the `RenderSettings` each frame (`RenderWorld.ApplyPostProcess`; `RenderWorld.ResetPostProcess` puts the defaults back when the component is gone). `renderer.LastPlan` is
the graph and `LastStats` the draw, shadow draw, light and cluster counts.

**Clusters.** The view is cut into 16 x 9 cells over the screen and 24 slices in depth, spaced exponentially between the camera's `Near` and
`ClusterFar` (a slice is thin close to the camera and long far away, so every cell holds a similar amount of space as seen from the eye).
A compute shader builds each cluster's view-space box; another tests every light's sphere against every box and keeps at most 64 lights
per cluster in a fixed-size list, so there are no atomics and nothing to clear. The forward shader finds the pixel's cluster from its screen
position and depth and loops over only those lights. `ClusterGrid` has the same arithmetic on the CPU. A cluster's bounds are per
frame-in-flight and are rebuilt only when the projection changes. Spot lights are culled by their bounding sphere (the cone is applied when shading).

**Lighting.** glTF metallic-roughness materials with Cook-Torrance GGX (the one BSDF of `bsdf.slang`, with multiple-scattering energy compensation: see [Materials](../../manual/graphics/materials.md)): Smith visibility, Schlick Fresnel, Lambert diffuse, base color,
metallic-roughness, normal, occlusion and emissive textures with `KHR_texture_transform`, alpha mask and blend, double-sided, and unlit.
Lights are point and spot (`RenderScene.Lights`, editable every frame; light is photometric, see [Exposure and tone mapping](../../manual/graphics/tone-mapping.md); intensity is candela, falling off as the inverse square and reaching
zero exactly at the light's radius, which is its glTF `range` or where it fades below a faint threshold) plus one directional sun
(`SunDirection`, `SunColor`, in lux), with [cascaded and local atlas shadows](../../manual/graphics/shadows.md) when enabled. The light from every other direction is that of the [sky](../../manual/graphics/sky-and-ibl.md) (image-based lighting) in a world that has a `SkyEnvironment`, and a two-colour ambient otherwise.
`RenderSettings.Debug = DebugView.ClusterLights` tints each pixel by its cluster's light count (dark: none; blue to red: one to eight or more); `DebugView.SingleScattering` shades without the energy compensation; `DebugView.ShadowCascades` tints pixels by their active directional cascade; `DebugView.AmbientOcclusion` shows the GTAO factor.

**Conventions.** Right-handed, +Y up, a camera looking down -Z at yaw 0. Reverse-Z with an infinite far plane: depth 1 at the near plane, 0
at infinity, compare greater-or-equal. The projection flips y (Vulkan's normalized y points down), which keeps the image and so the winding:
front faces are counter-clockwise, as in glTF. Matrices are row-major and used with row vectors, as in `System.Numerics`.

**Culling.** Before the passes are recorded, every draw's bounds (the mesh's box carried to the camera's axes, written each frame into six float arrays together with the instance) are tested against the camera's view volume
(`Frustum`: left, right, bottom, top and the near plane; the far plane is at infinity) with SIMD, and only the draws inside go into the depth and forward passes. It is exact for the planes, so
it never drops a draw that touches the view and may keep one near a corner that is not visible. `LastStats.Culled` counts what was left out, `RenderSettings.CullDraws = false` turns it off to compare
(`CullingTests` requires the same picture either way, and that a camera turned away culls everything). The measurements and the instruction set shipped games are built for are in [Profiling and SIMD](../core/profiling.md).
The per-pass lists of draws are reused from frame to frame instead of allocated.

**A double-precision world, rendered camera-relative.** `Camera.Position` and `RenderScene.Origin` are `Double3` (see [Math](../core/math.md)): `renderer.CreateScene(model, at: new Double3(5_000_000, 0, 2_000_000))`
puts a model 5 000 km out, and the model's own coordinates (instances, lights, bounds) stay relative to that origin. Nothing on the GPU is in world coordinates. Each frame:

- `Camera.View` has the camera at the origin (rotation only; `camera.WorldToView(point)` takes a world point there, subtracting in double first);
- the renderer writes the frame slot's instance records with their translation `(placement position - camera.Position) + offset`, subtracted in `double` and then narrowed, so a scene
  10 000 km away is as precise as one at the origin (the instance buffer is per frame in flight, like the cluster buffers, and grows when a frame needs more; the matrices' linear part is stored once at load);
- lights and the blend sort are moved the same way, and `GpuFrameData.CameraPosition` is zero, which the shaders (that subtract it from a surface position) need no change for.

`ForwardPlusTests.TheSceneLooksTheSameFarFromTheWorldsOrigin` renders the golden scene at the origin, at 100 km and at 10 000 km and requires the same picture.

**Data for the shaders.** One `GpuFrameData` per frame (in the frame's upload arena) holds the matrices, the screen, the sun, and the
addresses of the instance (rewritten every frame), light and cluster buffers. `Shaders/common.slang` is the Slang side of `GpuStructs.cs`; the structs use only 16-byte aligned members (and the vertex is twelve explicit
floats) so that every layout rule agrees, and tests pin the sizes and offsets.

**The instance record.** A draw is one `GpuInstance` (208 bytes, `Instance` in `common.slang`), written every frame for each mesh instance; it carries all the draw needs, so that a pass pushes only its number and a compute shader can read the same records.

| Offset | Field | Meaning |
|---|---|---|
| 0, 64 | `World`, `NormalMatrix` | the placement's matrices, camera-relative translation; `transpose(inverse(World))` for normals |
| 128 | `BoxCenter` (xyz) | the mesh instance's box, relative to the camera, oriented like the world: what culling tests |
| 144 | `BoxExtents` (xyz) | the box's half sizes along the world's axes |
| 160 | `Vertices` | device address of the vertices: the model's, or for a skinned mesh instance this frame's skinned buffer |
| 168 | `Materials` | device address of the materials: the model's, or the override's |
| 176 | `VertexOffset` | added to `SV_VertexID` (the index) to find the vertex |
| 180 | `Material` | index in `Materials` |
| 184, 188 | `FirstIndex`, `IndexCount` | the draw's indices in the geometry pool's index buffer (counted from the start of its block) |
| 192 | `Flags` | `GpuInstanceFlags`: `Mask`, `Blend`, `DoubleSided`, `Skinned` (none of the first two: opaque) |
| 196 | `Bucket` | the pipeline state as one number, see below |
| 200 | two pads | |

`DrawBuckets.BucketOf(class, doubleSided, customShader)` is the only place that numbers the pipeline states: `(customShader * 6) + (class * 2) + doubleSided`, with class opaque, mask, blend and `customShader` 0 for the engine's own
shaders, else 1 plus the shader's order among the custom shaders the frame meets. The CPU still picks the pipelines and sorts (`Draw` keeps the class, the cull mode and the custom pipelines); the bucket is what a GPU pass will group by.
A pass's push constants are the frame's address and the instance number (`GpuDrawPush`, 16 bytes; the shadow passes add the address of their view-projection matrix, `GpuShadowPush`, 24 bytes). The vertex shader reads the record,
and passes its number to the fragment shader as a constant (`nointerpolation`) interpolant: `loadMaterial(frame, instance)` reads the material through it. That is one interpolant, where the material's address would take two and its index a
second load anyway; custom material shaders see no change (they are handed a `Material`).

**The geometry pool.** The indices of every model are in `GeometryPool`'s device buffers, not in one buffer per model: a model takes a range when it is made (`IndexRange`: a buffer, a first index, a count) and gives it back in
`GpuModel.Dispose`, and `ModelNode.FirstIndex` is counted from the start of the buffer, so a draw is `DrawIndexed(indexCount, 1, firstIndex)` and a pass binds the index buffer once (again only when a draw is in another block).
The pool is one per device, shared by its renderers (`GeometryPoolLease`; a model made by one renderer can be drawn by another), destroyed with the last. Each buffer (a *block*) has a `RangeAllocator`: first fit over a free
list sorted by position, merging a freed range with its neighbours (freeing twice or outside the block is an error). Vertices stay per model, addressed from the record.

*Growth.* A block is never resized or replaced: a buffer that was bound by a command buffer (one being recorded, or one in flight) must stay valid whatever is loaded meanwhile, and replacing it would need a wait for the GPU and a copy, at a moment
(a model loading in the middle of a frame) when neither is safe. So when no block has room the pool *chains* another: the first is 4 Mi indices (16 MiB), each next one twice the last up to 16 Mi (64 MiB), and a model
that is bigger than that gets a block of exactly its size. A game of ordinary size has one block; with several, a pass rebinds when its next draw is in another one. A block that becomes entirely free is kept, since a model
loaded again takes the same range. `UploadBuffer` leaves the range in `BufferState.VertexIndexRead`.

**Tests.** The planner, the math, the structs' layout, the bucket numbering and the pool's allocator run without a GPU (`LayoutAndMathTests`, `RangeAllocatorTests`). On a GPU: the pool's blocks, and a frame of two models in different ranges with one disposed and its range reused (`GeometryPoolTests`), a GPU-vs-CPU comparison of the light lists of all 3456 clusters (every
light that is inside by a margin must be listed, every listed light inside by a margin), the sky tone-mapped exactly like the CPU twin,
lights brighten what they should and nothing beyond their radius, spot cones, the sun, alpha mask and blend, double-sided surfaces, the
heatmap, the 64-light cap, 600 lights, the BSDF (a white furnace, the DFG table against its CPU twin, the renderer against the BSDF's twin: see [Materials](../../manual/graphics/materials.md)), and a golden image rendered by the software rasterizer (`Golden/forward_plus.png`;
`WEFT_UPDATE_GOLDEN=1` rewrites it). The discrete GPU matches it to a mean of 0.02 out of 255.

A game draws entities: models, lights and a camera. That is [Models, lights and cameras](../../manual/graphics/models-lights-cameras.md); [Debug drawing](../../manual/graphics/debug-drawing.md) draws lines and shapes over the picture.
