# Graphics

`Weft.Graphics` is the portable GPU abstraction layer (RHI) used by `Weft.Rendering`, `Weft.DevTools`, and `Weft.Content`. Primary types: `GraphicsDevice`, `GpuBuffer`, `GpuImage`, `ImageView`, `GpuSampler`, `Pipeline`, `CommandRecorder`, `BindlessHeap`, `ImmediateContext`, `Swapchain`, and `FrameLoop`, backed by `Weft.Graphics.Vulkan` (primary) and `Weft.Graphics.Metal` (untested). See [Rendering](rendering.md) for the higher-level pipeline.

## Backend seam and device creation

Every public RHI type is an abstract class implemented by sealed backend classes. `BackendSeamTests` enforces via reflection that no `Weft.Native.Vulkan` type leaks into public signatures outside `Weft.Graphics.Vulkan`.

| Portable (`Weft.Graphics`) | Vulkan (`Weft.Graphics.Vulkan`) | Metal (`Weft.Graphics.Metal`) |
| --- | --- | --- |
| `GraphicsDevice` | `VulkanDevice` (instance, physical device, queue, VMA, surface) | `MetalDevice` (`MTLDevice`, `MTLResidencySet` via `Native/metal_c`) |
| `GpuBuffer` | `VulkanBuffer` (VMA + `VkDeviceAddress`) | `MTLBuffer` (shared for upload/readback, private for device-local; `gpuAddress`) |
| `GpuImage`, `ImageView`, `GpuSampler` | `VulkanImage`, `VulkanImageView`, `VulkanSampler` | `MTLTexture`, `MTLSamplerState` (format-mapped in C shim) |
| `Pipeline` | `VulkanPipeline` (shared layout) | `MTLRenderPipelineState` / `MTLComputePipelineState` (compiled from MSL) |
| `CommandRecorder` | `VulkanCommandRecorder` (`vkCmdPipelineBarrier2`, dynamic rendering) | `MTLCommandBuffer` (on-demand render/compute/blit encoders chained by `MTLFence`) |
| `BindlessHeap` | `VulkanBindlessHeap` (descriptor set 0) | Single argument buffer of 8 B `gpuResourceID` runs |
| `ImmediateContext` | `VulkanImmediateContext` (thread-safe staging + fence) | Thread-safe command submission + wait |
| `Swapchain`, `FrameLoop` | `VulkanSwapchain`, `VulkanFrameLoop` (timeline semaphore + timestamps) | `CAMetalLayer` + `MTLSharedEvent` timeline |

- **Portable enums:** `PixelFormat` (in `Weft.Core.Graphics`; numeric values match `VkFormat` / KTX2), `BufferUsage`, `ImageUsage`, `SampleCount`, `CullMode`, `FrontFace`, `CompareOp`, `PrimitiveTopology`, `Filter`, `MipmapMode`, `AddressMode`, `IndexFormat`, and `ShaderCode` (tagged with `ShaderBackend`; devices reject mismatched backends).
- **Device selection:** `GraphicsDevice.Create(options)` / `TryCreate` / `EnumerateDevices`. Default backend (`GraphicsDevice.DefaultBackend`) is Metal on macOS, Vulkan elsewhere (`WEFT_GRAPHICS=vulkan|metal` overrides). Capabilities (`SupportsBc`, `SupportsAstc`, `SupportsAnisotropy`, `MaxSamplerAnisotropy`, `SupportsRayQuery`, `SupportsDrawIndirectCount`, `SupportsSamplerFilterMinMax`, `DeviceLocalBytes`) and `ValidationErrorCount`/`TakeValidationErrors()` are portable.
- **Direct3D 12:** Not planned (Vulkan 1.3 covers Windows/Linux/Steam Deck; HLSL lacks buffer device-address pointers, though `ShaderBundle` reserves a DXIL slot).

```csharp
using var window = new Window("My game", 1280, 720, WindowOptions.Resizable | GraphicsDevice.RequiredWindowOptions());
using var device = GraphicsDevice.Create(new GraphicsDeviceOptions { Window = window }); // omit Window for headless
using var swapchain = device.CreateSwapchain(vsync: true);
using var loop = device.CreateFrameLoop(swapchain);
```

`device.CreateSwapchain(otherWindow, vsync: false)` makes one for another window, with its own frame loop. Let one window alone wait for the display: every window that does makes the thread wait once more per frame.

## Vulkan and Metal backend notes

### Vulkan (`Weft.Graphics.Vulkan`)

- **Instance & validation:** Requests Vulkan 1.3; enables Khronos validation when installed, except in a program compiled ahead of time (the shipped runtime); `WEFT_VULKAN_VALIDATION=0` disables it, `=1` enables and requires it and portability enumeration on macOS (MoltenVK).
- **Baseline requirements:** Vulkan 1.3 with dynamic rendering, `synchronization2`, `maintenance4`, buffer device addresses, timeline semaphores, descriptor indexing (runtime arrays, partially bound, update-after-bind, non-uniform indexing), `drawIndirectFirstInstance`, `shaderInt64`, `shaderStorageImageExtendedFormats`, and a graphics+compute(+present) queue.
- **Priority:** Discrete > integrated > virtual > software (`PreferredDeviceName` or `WEFT_GPU=<substr>` overrides). Owns VMA (with `bufferDeviceAddress`) and sets debug object names for RenderDoc/validation.

### Metal (`Weft.Graphics.Metal`)

**Status: written, never run on a GPU ([Help wanted](../../contributing/help-wanted.md); see [Metal on a Mac](metal.md)).** Compiles on macOS CI with `xcrun metal -c` validating all shaders, but GitHub runners lack Metal 3 GPUs.

- **Requirements:** macOS 15+, Metal 3, tier 2 argument buffers (Apple silicon / 2017+ Intel Macs). Accessed via opaque C shim `Native/metal_c` (`Weft.Native.Metal`).
- **Key architectural differences:**
  - **Residency:** Every buffer and texture is registered in a single `MTLResidencySet` (requires macOS 15) committed before submission because address/argument-buffer usage is invisible to Metal's hazard tracker.
  - **Hazards:** Encoders chain sequentially via one `MTLFence` of the device, across command buffers; image layouts do not exist, so `Barrier` does nothing (a change of encoder is the boundary, and the dispatches of one encoder run in order).
  - **Unimplemented:** GPU timings (`FrameLoop.Timings` empty), binary archive shader cache, ray queries (`SupportsRayQuery = false`).

## Resources, memory, and barriers

- **Buffers (`GpuBuffer`):** Allocated via VMA with persistent `buffer.Address` (device address pushed via push constants; no buffer descriptors). `MemoryKind`: `DeviceLocal` (staged copy), `Upload` (persistently mapped CPU→GPU), `Readback` (GPU→CPU). Uninitialized on allocation.
- **Images (`GpuImage`):** Owns a full-resource default view (depth aspect for depth-stencil) and creates subresource views (`CreateView`) per mip/layer.
- **Immediate transfers:** `UploadBuffer`, `UploadImage`, `ReadBuffer`, `ReadImage`, and `device.Immediate.Submit(...)` use synchronous staging/fences—intended for loading, tools, and tests, never per-frame work.
- **Barriers:** `ImageState` and `BufferState` abstract layout/stage/access (`ResourceStates.Describe`). `CommandRecorder.Barriers` batches transitions into one `vkCmdPipelineBarrier2`. `recorder.Label(name)` marks RenderDoc scopes.

## The bindless heap

All pipelines share one fixed layout: **descriptor set 0** (`device.Bindless`) + **128 bytes of push constants**.

- **Slots:** `AddSampledImage`/`RemoveSampledImage`, `AddStorageImage` (any 2D mip/layer view), and `AddSampler`. Slot `0` of sampled images and samplers holds a white texel and linear-repeat sampler; storage slot `0` is reserved (`0` = none).
- **In-flight mutation invariant:** Descriptors are `UPDATE_AFTER_BIND` / `UPDATE_UNUSED_WHILE_PENDING`, so slots referenced by pending command buffers **must never be overwritten**. Replacements allocate a new slot and retire the old one via `Frame.Defer` (see [Texture streaming](texture-streaming.md)).

| Slang (`common.slang`) | Vulkan Binding | Metal Argument Buffer Run | Reads / Writes |
| --- | --- | --- | --- |
| `gTextures[i]` (`Texture2D<float4>`) | Set 0, binding 0 (aliased) | 16,384 × 2D | 2D / depth views |
| `gCubes[i]` (`TextureCube<float4>`) | Set 0, binding 0 (aliased) | 16,384 × Cube | 6-layer cube views |
| `gArrays[i]` (`Texture2DArray<float4>`) | Set 0, binding 0 (aliased) | 16,384 × 2D-Array | 2D-array views |
| `gVolumes[i]` (`Texture3D<float4>`) | Set 0, binding 0 (aliased) | 16,384 × 3D | 3D volume views |
| `gUintTextures[i]` (`Texture2D<uint>`) | Set 0, binding 0 (aliased) | 16,384 × Uint2D | Unsigned-integer views (`Load` only) |
| `gSamplers[i]` | Set 0, binding 1 | 256 × Samplers | Samplers |
| `gStorage[i]` (`RWTexture2D<float4>`) | Set 0, binding 2 | 256 × Storage | 2D / single-mip / single-face storage views |

Because Metal cannot alias descriptor arrays, `MetalBindlessHeap` writes a sampled texture's `gpuResourceID` into the same index of every sampled run (`MetalBindlessHeap.Members` is validated against Slang MSL output by `BindlessTests`).

## Shaders and pipelines

Shaders are written in Slang with row-major matrices, targeting Vulkan 1.3 (SPIR-V 1.6) and Metal (MSL source). Shipped games never load `ShaderCompiler`—they load precompiled `.wshd` artifacts produced by `Weft.Runtime --import` (`ShaderImporter` / `ShaderBundle`).

- **`ShaderCompiler` & cache:** Serialized process-wide (Slang's global session is not thread-safe). `ShaderCache` stores SPIR-V bundles keyed by source hash, options, Slang version, module path, and all imported dependency hashes.
- **`ShaderBundle` (`.wshd`):** Stores variants (defined via `.wimp`), SPIR-V reflection JSON, and per-backend entry-point code (both SPIR-V and MSL required at import; DXIL reserved). Enforces `ShaderAbi.Version` (currently `2`) so stale game/mod shaders fail cleanly instead of crashing drivers.
- **Cross-backend Slang rules (`MetalShaderTests`):** Buffers are device pointers (`Foo*` in push constants → `device Foo*` in MSL). On Metal (`WEFT_METAL`), push constants pin to `: register(b0)` (`PUSH_SLOT`, `setBytes`) and `ParameterBlock<BindlessResources> gBindless` pins to `: register(b1)` (`BINDLESS_SLOT`). Vulkan never sees `register(b*)` annotations (which alter SPIR-V bindings). No other resources are bound directly.
- **Pipelines:** Vertex pulling only (no vertex input state), reverse-Z depth (`GreaterOrEqual`, clear `0`), blend modes (`Opaque`, `Alpha`, `Premultiplied`, `Additive`), dynamic rendering (`BeginRendering`/`EndRendering`). Compute thread-group sizes come from Slang reflection on Metal.

### Fill, clear and indirect calls

| `CommandRecorder` Call | Behavior | Required State |
| --- | --- | --- |
| `FillBuffer(buf, val, off, size)` | Sets 4-byte-aligned range to 32-bit pattern (`WholeSize` = remainder) | `TransferDestination` |
| `ClearImage` / `ClearDepthImage` | Clears color/depth mip/layer ranges outside a render pass | `TransferDestination` |
| `DispatchIndirect(buf, off)` | Compute dispatch from `DispatchIndirectCommand` | `IndirectRead` |
| `DrawIndexedIndirect(buf, off, count, stride)` | Issues `count` 20 B `DrawIndexedIndirectCommand`s (`instanceCount == 0` = no-op) | `IndirectRead` |
| `DrawIndexedIndirectCount(buf, off, cntBuf, cntOff, max, stride)` | Indirect draw with GPU-written draw count (requires `SupportsDrawIndirectCount`) | `IndirectRead` |

- **Optional capabilities:** `SupportsDrawIndirectCount` (Vulkan `drawIndirectCount`; fallback zeroes unused indirect commands) and `SupportsSamplerFilterMinMax` (Vulkan `samplerFilterMinmax` for `SamplerReduction.Min`/`Max`). Both throw if called when unsupported.
- **Metal recorder differences (untested):** `ClearImage`/`ClearDepthImage` run per-mip/layer render passes (require attachment usage; no 3D clear); `FillBuffer` is 1-byte blit fill (all 4 pattern bytes must match, e.g. `0` or `0xFFFFFFFF`); `DrawIndexedIndirect` loops per command; `SupportsDrawIndirectCount` and `SupportsSamplerFilterMinMax` are `false`.

## Swapchain and frame loop

- **`Swapchain`:** UNORM format (`B8G8R8A8` or `R8G8B8A8`; shaders encode sRGB so ImGui draws directly), FIFO (vsync) or mailbox/immediate, per-image present semaphores. Recreates on resize/out-of-date/suboptimal; skips the frames of a minimized window or a surface without an area (`BeginFrame()` returns `null`; the caller should then sleep a little, as nothing waits for the screen).
- **`FrameLoop`:** 2 frames in flight synchronized by one **timeline semaphore** (works headless without a swapchain). Per slot: command pool/buffer, persistently mapped upload arena (`frame.Allocate(size)`; 4 MB, and it grows when a frame needs more), timestamp queries (`frame.Scope(name)` → `loop.Timings`), acquire semaphore, and deferred disposal queue (`frame.Defer(resource)`).

## Tests

- **Seam & shaders (`Weft.Graphics.Tests`, `Weft.Rendering.Shaders.Tests`):** `BackendSeamTests`, `BindlessTests`, `MetalShaderTests` (`AppleCompilesEveryEngineShaderToMetal` runs `xcrun metal -c` on macOS CI).
- **GPU (`Weft.Graphics.Tests`):** Shared device failing on any validation error; skipped without GPU unless `WEFT_REQUIRE_VULKAN=1` or `WEFT_REQUIRE_METAL=1` (`WEFT_GPU=<name>` selects device; `WEFT_WINDOW_TESTS=1` enables window tests; `MetalBackendTests` covers Metal).
