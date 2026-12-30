# Native libraries

Raw C\# bindings over third-party libraries and internal C shims. Provenance and build instructions live in `ThirdParty/README.md`. Vendored sources are never edited: what we change is a patch file in `Native/<library>/patches/`, applied to a copy in the build directory (`Native/README.md`).

## Luau (`Weft.Native.Luau`)

Embeds the Luau VM, compiler, and native code generator behind `Native/luau/weft_luau.h` (class `Lua`).

```csharp
State* state = Lua.NewVm(memoryLimit: 64 * 1024 * 1024);
Lua.LuaLOpenlibs(state);
Lua.PushManagedFunction(state, &Add, name, 0);          // [UnmanagedCallersOnly] static int Add(State*)
Lua.Rawsetfield(state, Lua.Globalsindex, name);
if (Lua.LoadSource(state, chunk, source, size, 0) == CallResult.Ok)
    result = Lua.ProtectedCall(state, 0, 1, budgetMs);
Lua.CloseVm(state);
```

- **Longjmp boundary:** Built with `LUA_USE_LONGJMP`; longjmp must never cross a managed frame. Error-raising APIs (`lua_error`, `lua_call`, `luaL_check*`/`opt*`, metamethod table ops, `lua_yield`, `lua_pushcclosurek`) are excluded.
- **Managed callbacks:** Return result count, or `Lua.Raise` with the error on top of the stack (the C wrapper calls `lua_error` after managed return). Upvalues start at index 2 (`Globalsindex - 2`).
- **Memory limits:** Hard `NewVm`/`SetMemoryLimit` caps fail allocations only while Luau is topmost; allocations during managed callbacks or host calls succeed and raise on return. `SetCategoryLimit` enforces per-owner soft caps (`Setmemcat`) at call/loop boundaries, at each one until a collection frees enough or the outermost call returns.
- **Time budget & bytecode:** `ProtectedCall`/`ProtectedResume`/`SetTimeBudget` arm an interrupt watchdog checked on calls and loop back-edges (unswallowable by `pcall`, cannot interrupt long C builtins like `string.rep`). A call inside another has its own budget, but never more than what the outer one has left; when it uses up its own, only it fails. `BeginBudget`/`EndBudget` hold a series of calls (the rows of a system) to one budget. Free `LuauCompile` bytecode with `Lua.Free` (`LoadSource` handles it internally).
- **Codegen & threading:** `--!native` (`Luau::CodeGen`) is active on x64/arm64 (`NativeEnabled`); hardened macOS builds require `allow-jit`. One `State*` per thread.

## Vulkan Memory Allocator (`Weft.Native.Vma`)

Suballocates Vulkan GPU memory via class `Vma` and opaque handle structs (`Allocator`, `Allocation`, `Pool`).

```csharp
var fns = new VulkanFunctions { VkGetInstanceProcAddr = getInst, VkGetDeviceProcAddr = getDev };
var info = new AllocatorCreateInfo { PhysicalDevice = phys, Device = dev, Instance = inst,
    VulkanApiVersion = Vk.ApiVersion13, PVulkanFunctions = &fns };
Allocator* allocator;
Vma.CreateAllocator(&info, &allocator);
```

- **Dynamic Vulkan loading:** Built without static Vulkan imports; loads entry points via the two supplied proc-addr pointers.
- **Flags & virtual blocks:** Flag typedefs map to `[Flags]` `*FlagBits` enums. `VirtualBlock` suballocates offsets without a GPU (used for engine buffers and tests).

## meshoptimizer (`Weft.Native.Meshopt`)

Provides vertex deduplication, cache/overdraw/fetch optimization, simplification, meshlets, and quantization (class `Meshopt`).

```csharp
nuint unique = Meshopt.GenerateVertexRemap(remap, indices, indexCount, vertices, vertexCount, vertexSize);
Meshopt.RemapIndexBuffer(indices, indices, indexCount, remap);
Meshopt.OptimizeVertexCache(indices, indices, indexCount, unique);
```

- **Import pipeline:** The content loader runs `GenerateVertexRemap` -> `RemapIndexBuffer`/`RemapVertexBuffer` -> `OptimizeVertexCache` -> `OptimizeVertexFetch`.
- **Naming:** Keeps C parameter spellings; operates strictly on caller-owned buffers.

## zstd (`Weft.Native.Zstd`)

Compresses and decompresses asset packs and KTX 2 supercompression via the stable `zstd.h`/`zstd_errors.h` API (class `Zstd`).

```csharp
byte[] frame = new byte[(int)Zstd.CompressBound((nuint)data.Length)];
nuint size = Zstd.Compress(dst, (nuint)frame.Length, src, (nuint)data.Length, 3);
if (Zstd.IsError(size) != 0)
    throw new InvalidDataException(Marshal.PtrToStringUTF8((IntPtr)Zstd.GetErrorName(size)));
```

- **API surface:** One-shot (`Compress`/`Decompress`, `CompressBound`, `GetFrameContentSize`), streaming (`CompressStream2`/`DecompressStream`), contexts (`CreateCCtx`), and dictionaries (`CreateCDict`/`CreateDDict`).
- **Errors & threading:** Check failures with `IsError`/`GetErrorName`/`GetErrorCode`; `GetFrameContentSize` returns `ContentSizeUnknown` or `ContentSizeError` on unsized/invalid frames. Built with worker threads (`CParameter.NbWorkers`).
- **Shared dependency:** `libktx` dynamically links this library; keep them adjacent.

## FreeType (`Weft.Native.FreeType`)

Rasterizes fonts for Dear ImGui and RmlUi (class `FT`, `FT_` prefix stripped).

```csharp
LibraryRec* lib; FT.InitFreeType(&lib);
FtFaceRec* face;
fixed (byte* font = fontBytes) { // keep memory pinned/native for the face's lifetime
    FT.NewMemoryFace(lib, font, new CLong(fontBytes.Length), new CLong(0), &face);
    FT.SetPixelSizes(face, 0, 16);
    FT.LoadChar(face, new CULong('A'), FT.LoadRender);
    Bitmap bmp = face->Glyph->Bitmap;
}
```

- **Types & errors:** `FT_Library` is `LibraryRec*`, `FT_Face` is `FtFaceRec*`, C `long` is `CLong`. Zero `FT_Error` indicates success.
- **Included modules:** TrueType/OpenType (`tt`, `cff`, `sfnt`), Type 1/CID/Type 42, PostScript helpers, auto-hinter, variable fonts (`ftmm`), color tables, internal zlib (WOFF 1/`.gz`), and smooth/monochrome/SDF renderers. Excludes bitmap/Windows fonts, PFR, SVG/color-PNG glyphs, WOFF 2, and HarfBuzz (`Native/freetype/weft_ftoption.h`, `weft_ftmodule.h`).
- **Licensing & linkage:** FreeType License requires attribution in shipped game credits (`Legal/THIRD_PARTY_NOTICES.md`). Linked by `cimgui` and `rmlui`.

## cgltf (`Weft.Native.Cgltf`)

Parses glTF 2.0 (`.gltf`/`.glb`) documents and unpacks accessor data (class `Cgltf`, `cgltf_` prefix stripped).

```csharp
var opts = new Options(); Data* data;
if (Cgltf.Parse(&opts, bytes, size, &data) == Result.Success && Cgltf.LoadBuffers(&opts, data, path) == Result.Success) {
    Accessor* pos = data->Meshes[0].Primitives[0].Attributes[0].Data;
    Cgltf.AccessorUnpackFloats(pos, dst, floatCount);
}
Cgltf.Free(data);
```

- **Memory lifetime (critical under NativeAOT):** Parsed `.glb` buffers and all strings point directly into the input buffer passed to `Parse`. Keep that buffer in unmanaged memory until `Cgltf.Free`; short-lived `fixed` pins fail under NativeAOT (`GltfLoader` copies into native memory).
- **Conventions:** Booleans are `int`; release every parsed `Data*` via `Cgltf.Free`.

## ufbx (`Weft.Native.Ufbx`)

Reads FBX (binary and ASCII, versions 3000 to 7700) and OBJ (class `Ufbx`, `ufbx_` prefix stripped).

```csharp
var opts = new LoadOpts { TargetUnitMeters = 1 }; Error error;
Scene* scene = Ufbx.LoadMemory(bytes, size, &opts, &error); // null when it is not readable: error.Description
nuint meshes = scene->Meshes.Count;
Ufbx.FreeScene(scene);
```

- **Memory lifetime:** The scene copies what it needs; the input can be freed after `LoadMemory`. Everything in the scene lives until `Ufbx.FreeScene`, a baked animation until `Ufbx.FreeBakedAnim`.
- **Options:** Structs start at zero, and zero is the default of every field.

## OpenEXR (`Weft.Native.Exr`)

Reads OpenEXR files through our C API, `Native/exr/weft_exr.h` (class `Exr`, `ex_` prefix stripped). `Weft.Content.Environments.OpenExr` is the C# reader over it.

```csharp
int error;
ExFile* file = Exr.Open(bytes, size, &error); // null when it is not readable: Exr.ErrorText(error)
ExPart part;
Exr.Part(file, 0, &part);                     // its windows, compression and channel count
int result = Exr.Read(file, 0, red, green, blue, rgb, floats); // channel numbers; three floats a pixel
Exr.Close(file);
```

- **Memory lifetime:** The file reads from the caller's bytes until `Exr.Close`.
- **What is under it:** OpenEXR's C core (not its C++ library), which reads every compression of the format. Zstandard is the engine's `zstd` library, which sits next to `exr`.
- **Limits:** `Exr.Open` reads headers only. Look at `ExPart.Data` before `Exr.Read`, which holds one block of the file at a time and reads no part with more than 1 GiB of samples.
- **Damaged files:** A block that cannot be read fails with a code; nothing is searched for in a file whose table of blocks is broken. OpenJPH prints nothing (`weft_exr_quiet.cpp`) and its asserts are compiled out.

## stb_image (`Weft.Native.Stb`)

Decodes PNG, JPEG, BMP, TGA, GIF, PSD, HDR, PIC, and PNM images from memory (class `Stbi`).

```csharp
int w, h, ch;
byte* pixels = Stbi.LoadFromMemory(data, len, &w, &h, &ch, Stbi.RgbAlpha);
if (pixels == null) throw new InvalidDataException(Marshal.PtrToStringUTF8((IntPtr)Stbi.FailureReason()));
// upload w * h * 4 bytes...
Stbi.ImageFree(pixels);
```

- **Memory only:** No file I/O API; read bytes via VFS first. `Stbi.InfoFromMemory` queries dimensions without decoding.
- **Ownership:** Passing `Stbi.RgbAlpha` guarantees 4-channel 8-bit output; always free pixels with `Stbi.ImageFree`.

## libktx (`Weft.Native.Ktx`)

Reads KTX 1/2 textures, transcodes Basis Universal (ETC1S/UASTC), and writes Basis/zstd-compressed KTX 2 at import (class `Ktx`, `ktx` prefix and `_e` enum suffix stripped).

```csharp
Texture2* tex;
Ktx.Texture2CreateFromMemory(bytes, size, TextureCreateFlagBits.LoadImageData, &tex);
if (Ktx.Texture2NeedsTranscoding(tex))
    Ktx.Texture2TranscodeBasis(tex, TranscodeFmt.TtfBc7Rgba, 0); // BC7, ASTC 4x4, or RGBA8 fallback
nuint offset;
Ktx.Texture2GetImageOffset(tex, level, layer, face, &offset);
Ktx.Texture2Destroy(tex);
```

- **Build scope:** Includes Basis Universal UASTC encoder (`BasisEncoder`, [Asset import](../../manual/assets/import.md#texture-settings)) and zstd deflate; omits ASTC encoder and GL/Vulkan upload helpers.

## Slang (`Weft.Native.Slang`)

Compiles Slang shaders to SPIR-V 1.6 (Vulkan 1.3, row-major matrices, preserved entry-point names) via `Native/slang_c` (class `Slang`).

```csharp
Session* session;
var desc = new SessionDesc { SearchPaths = paths, SearchPathCount = count, Optimization = 1 };
Slang.SessionCreate(&desc, &session);
Result* res;
Slang.Compile(session, moduleName, path, source, null, 0, &res);
byte* spirv = (byte*)Slang.ResultSpirv(res, 0, &size);
Slang.ResultDestroy(res);
```

- **Runtime & mods:** Ships with the runtime so mods can compile `.slang` modules on demand. Passing `source = null` loads `<moduleName>.slang` from `SearchPaths`.
- **Metadata:** `Result` exposes diagnostics (`ResultStatus < 0`), Slang JSON reflection, and included file paths for cache invalidation.

## Jolt Physics (`Weft.Native.Jolt`)

Wraps Jolt Physics behind a ~100-function C API in `Native/jolt/weft_jolt.h` (class `Jolt`, `Aj`-prefixed structs). Engine integration is documented in [Physics](../../manual/physics/physics.md) and [Physics components](../hosting/physics-components.md#joints).

```csharp
Jolt.Init();
var desc = new AjWorldDesc { MaxBodies = 10240, MaxBodyPairs = 65536, MaxContactConstraints = 20480,
    TempBufferBytes = 32 << 20, Threads = 4, EventCapacity = 4096, VelocitySteps = 10, PositionSteps = 2,
    Gravity = new AjVec3 { Y = -9.81f } };
AjWorld* world = Jolt.WorldCreate(&desc);
AjShape* ball = Jolt.ShapeSphere(0.5f);
uint body = Jolt.BodyCreate(world, &bodyDesc);
Jolt.WorldUpdate(world, 1f / 60);
```

- **Fixed build configuration (`Native/jolt/CMakeLists.txt`):**
  - `JPH_DOUBLE_PRECISION`: `AjRVec3` positions are `double3`; rotations/velocities/scales are `float`.
  - `JPH_CROSS_PLATFORM_DETERMINISTIC`: identical bit-level simulation across OS/CPU/thread counts (~8% cost, no FMA).
  - `JPH_OBJECT_LAYER_BITS=32`: low 16 bits = group (14 layers + static/sensor broadphase markers); high 16 bits = collision mask.
  - Baseline SSE 4.2 (`-DWEFT_JOLT_AVX2=ON` optional); no C++ exceptions, RTTI, or runtime SIMD dispatch; debug renderer compiled in (`aj_world_draw_debug`).
- **Handles & memory:** Shapes are ref-counted (`ShapeRelease`). Bodies are 32-bit IDs. Overflowing `TempBufferBytes` falls back to heap allocation. Nothing throws; failures return false/null.
- **Events:** Worker-thread contact/activation listeners append to a bounded mutex-protected native queue (`EventsDropped` tracks overflow). Drain after `WorldUpdate` via `EventsTake` (`ContactAdded`, `ContactRemoved`, `BodyActivated`, `BodyDeactivated`). Sensors always report (`EventSensor`); other bodies opt in via `AjBodyDesc.Events`. `IgnorePair`/`AllowPair` suppress pair contacts.

<a id="jolt-queries"></a>**Full query API:** Takes `AjQueryFilter*` (null = all; `Mask`, `Flags`: `QueryTriggers`/`QueryBackFaces`, `Ignore` array) and returns `AjQueryHit` structs. List functions write up to `capacity` and return total count (0 capacity sizes buffer). Shapes are unscaled (`ShapeScaled` for scale); initial overlap reports fraction `0` with deepest contact; back faces default off (unlike legacy `Raycast`).

| Function | Behavior |
|---|---|
| `RaycastAll` | All intersected surfaces, nearest first (multiple hits per mesh possible). |
| `CastShape`, `CastShapeAll` | Sweeps any `AjShape*` along direction; first hit or nearest per body. |
| `OverlapShape` | Overlapping bodies at pose, one deepest contact per body, deepest first. |
| `ClosestPoint` | Nearest point on one body within range, with normal, distance, and inside flag. |
| `CollidePoint` | All bodies containing a point, once each. |

## V-HACD (`Weft.Native.Vhacd`)

Computes approximate convex decompositions for dynamic collision meshes behind `Native/vhacd/weft_vhacd.h` (class `Vhacd`). Kept separate from `jolt` because only the model importer calls it.

```csharp
VhSettings settings = Vhacd.DefaultSettings();
settings.MaxHulls = 8;
VhResult* res = Vhacd.Decompose(points, vertexCount, indices, triCount, &settings);
for (uint h = 0; h < Vhacd.ResultHullCount(res); h++)
    float* hull = Vhacd.HullVertices(res, h);
Vhacd.ResultFree(res);
```

- **API:** `DefaultSettings` (16 hulls, 100k resolution, 64 verts/hull, 1% volume error, depth 10), `Decompose`, `ConvexHull` (QuickHull), `ResultHullCount`/`HullVertexCount`/`HullVertices`/`HullVolume`, `ResultFree`.
- **Determinism & errors:** Single-threaded with strict FP (no FMA) for stable import artifacts. Invalid meshes or OOM return null without throwing. Used by `ModelCollision.Bake` ([Content](../content/loading.md#collision-shapes)).

## Recast Navigation (`Weft.Native.Recast`)

Wraps Recast, Detour, DetourCrowd, and DetourTileCache 1.6.0 behind `Native/recast/weft_recast.h` (class `Recast`, `nv_` stripped, `Nv`-prefixed types). Coordinates are meters, Y-up; tiles index `(tx, ty)` along `(X, Z)`.

```csharp
NvBakeConfig cfg = Recast.BakeConfigDefault();
NvStatus st;
NvBlob* tile = Recast.BakeTile(&cfg, &geom, volumes, volCount, tx, ty, &st);
NvNavmesh* mesh = Recast.NavmeshCreate(&desc);
Recast.NavmeshAddTile(mesh, tile->Data, tile->Size);
NvQuery* query = Recast.QueryCreate(mesh, 2048, 256);
```

- **Baking & threading:** `BakeTile` reads no shared state and runs concurrently across worker threads; returns null + `Empty` if unwalkable. Area `0` cuts holes; `1..63` are walkable (`config.AreaFlags` defaults to `FlagWalk`). Built with strict FP (`-ffp-contract=off`, `/fp:precise`); deterministic bytes regardless of tile order.
- **Navmesh & serialization (`NVMS`):** `NavmeshSerialize`/`NavmeshDeserialize` store tiles deterministically in `(layer, z, x)` order (little-endian, validated on load; embedded inside `.wnav` files):

| Offset | Content |
|---|---|
| 0 | Magic `NVMS` (`4E 56 4D 53`), `u32` version (`1`) |
| 8 | `f32` origin `(x, y, z)`, `f32` tile width/height, `u32` max tiles, `u32` max polys/tile |
| 36 | `u32` tile count, then per tile: `u32` size + Detour `DT_NAVMESH_VERSION` tile bytes |

- **Queries:** One `NvQuery*` per thread; navmesh must outlive it. Supports `QueryNearestPoint`, `QueryFindPath` (returns `Partial` if unreachable), `QueryIsReachable`, `QueryRaycast`, seeded `QueryRandomPoint`/`QueryRandomPointAround`, and `QueryAreaAt`, filtered by `NvFilter` (include/exclude flags + 64 area costs).
- **Crowds:** `CrowdCreate`/`CrowdAddAgent`/`CrowdUpdate` drive `dtCrowd` in fixed steps (1/30–1/60 s); caller applies resulting poses. Avoidance slots 0–3 hold `AvoidancePreset(0..3)` (5/5/7/9 divisions). **Caveat:** Detour leaves an avoidance sample uninitialized for even `AdaptiveDivs`, so `CrowdSetAvoidance` forces odd values.
- **Tile cache:** `BakeTileLayers` + `TilecacheAddLayer` + `TilecacheBuildTile` (mesh needs `layersPerTile` 2–3). `TilecacheAddCylinder`/`AddBox`/`RemoveObstacle` queue requests processed incrementally by `TilecacheUpdate(maxTiles)`. Max 8 tiles/obstacle, 64 pending requests (`ErrFull`), uncompressed byte layers; add all layers before obstacles.

- **Links:** `NavmeshSetLinks` puts the whole set of off-mesh connections into a live mesh (only the tiles they touch are put in again; saved bytes never have them), `NavmeshLinkConnected` tells whether both ends have ground. An agent that comes to one is held by the crowd until the caller ends it: `CrowdGetLink`, `CrowdPlaceOnLink`, `CrowdLeaveLink`.

## Tracy (`Weft.Native.Tracy`)

Wraps the vendored Tracy 0.15.1 client (`ThirdParty/tracy`) behind `Native/tracy/weft_tracy.h` (class `Tracy`, `tr_` stripped) for [Profiling with Tracy](../core/tracy.md).

```csharp
if (Tracy.Enabled() != 0) {
    ulong site = Tracy.Site(name, nameLen, file, line, func, color);
    TrZone zone = Tracy.ZoneBegin(site);
    // ... work ...
    Tracy.ZoneEnd(zone);
}
```

- **Build & overhead:** On-demand mode on localhost only; delayed thread init (<1 ms load); call stacks, sampling, code transfer, and frame images disabled. `-DWEFT_TRACY=OFF` compiles all entry points as no-ops.
- **API & lifetime:** `Site`/`Name` handles are registered once and never freed. Supports CPU zones (`TrZone` by value), `FrameMark`/`Plot`/`Message`/`ThreadName`, and custom GPU timestamp contexts (`GpuContext`, `GpuZoneBegin`/`End`).
- **Wrapper:** Called exclusively by `Weft.Core.Diagnostics.Profiler`; a missing library (normal in exported games) disables profiling cleanly.

## RmlUi (`Weft.Native.RmlUi`)

Wraps RmlUi 6.3 behind an 85-function C API in `Native/rmlui/weft_rmlui.h` (class `Rml`, `Ar`-prefixed structs), linked against FreeType with hidden C++ symbols (`RMLUI_STATIC_LIB`). See [UI](../../manual/ui/index.md).

```csharp
var host = new ArHost { Size = (uint)sizeof(ArHost), User = state, CompileGeometry = &CompileGeo,
    RenderGeometry = &RenderGeo, ReadFile = &ReadFile, OnEvent = &OnEvent };
Rml.Initialize(&host);
ArContext* ctx = Rml.ContextCreate(name, 1280, 720);
ulong doc = Rml.ContextLoadDocumentText(ctx, html, url);
Rml.DocumentShow(doc); Rml.ContextUpdate(ctx); Rml.ContextRender(ctx);
```

- **Host callbacks (`ArHost`):** Filled with `[UnmanagedCallersOnly]` pointers for rendering (`ArVertex`, 20 bytes, premultiplied alpha), textures, system services (time, log, cursor, clipboard), VFS `read_file` (`ar_sink_write`), and optional RmlUi 6 effects (clip masks, layers, blur/drop-shadow/4×5 color-matrix filters, gradient shaders; `backdrop-filter` not forwarded). Null callbacks are skipped.
- **Generational handles:** Elements are 64-bit generational handles backed by observer pointers (stale handles safely fail). Created elements are caller-owned until attached (`ElementAppendChild`/`InsertBefore`); release returned/event handles with `ElementRelease`.
- **Events, scripts & data models:** `ElementAddListener` returns a token dispatched synchronously to `on_event`. `<script>`/`on*` route through `ArDocument` callbacks (`<head>` scripts execute before body). Data models (`DataModelCreate`/`Bind`/`Dirty`) store values in host callbacks via `ArVariant`.
- **Documents are HTML:** RmlUi's XML reader is not used. `weft_html.cpp` reads every document, and what is put inside an element, with lexbor, and makes RmlUi's elements from its tree (patch `0007-html-documents` calls it from `Factory::InstanceDocumentStream` and `Element::SetInnerRML`). Styles, style sheets and scripts become the document's header: the scripts of the `<head>` run before the body is built, the others once it is (`Rml::Plugin::OnDocumentLoad`). RmlUi's own inspector goes through the same reader. Pages come from mods, so the parser is fed through limits on size, depth, open formatting tags, attributes and memory.
- **JavaScript in pages:** `weft_js.cpp` runs it with QuickJS-NG, compiled into the same library (`ThirdParty/quickjs`, with `rmlui/quickjs-patches/` so that a script over its time is stopped inside long loops of the engine too). A page that has a JavaScript `<script>` gets its own `JSRuntime`, freed with it; its DOM is written over RmlUi's elements, and it reaches the game only through `game.post` and `game.on`, which carry JSON text (`ar_document_post`, the `weftpost` event). `ar_set_javascript_limits` sets the memory, stack and time limits. No `quickjs-libc`: pages get no files, processes or modules.
- **Text, fonts & base style:** Text getters use `snprintf`-style buffers (`-1` if absent). `LoadFont` copies bytes until shutdown. Call `SetBaseStyle` to provide a user-agent stylesheet (otherwise `div` defaults to `display: inline`).

## ImGuizmo, ImPlot and imnodes

Dear ImGui add-ons compiled directly into `cimgui` (`Native/imgui/CMakeLists.txt`) behind internal C shims (`weft_imguizmo.h`, `weft_implot.h`, `weft_imnodes.h`), exporting zero C++ symbols. Bound as `Weft.Native.ImGuizmo` (`Gizmo`), `Weft.Native.ImPlot` (`Plot`), and `Weft.Native.ImNodes` (`Nodes`).

```csharp
Plot.CreateContext(); Nodes.CreateContext(); // after ImGui context is current
if (Plot.BeginPlot(label, size, 0) != 0) {
    Plot.PlotLineF(series, values, count, 1.0, 0.0, Plot.DefaultSpec());
    Plot.EndPlot();
}
Gizmo.Manipulate(view, proj, operation, mode, matrix, delta, null, null, null);
```

- **Context sharing:** All three operate on `cimgui`'s active ImGui context; `ImGuiHost` creates and binds the ImPlot and imnodes contexts alongside it.
- **Conventions:** ImPlot templates export `_f`/`_d` variants with `AplotSpec` (`Plot.DefaultSpec`). ImGuizmo uses column-major 16-float matrices. imnodes uses caller-managed integer IDs for nodes, pins, and links. Enums are `static_assert`-checked against upstream headers.

## OpenAL Soft (`Weft.Native.OpenAL`)

Direct C bindings to OpenAL 1.1 plus OpenAL Soft extensions (class `OpenAL`) backing [Audio](../../manual/audio/index.md).

```csharp
ALCdevice* dev = OpenAL.AlcLoopbackOpenDeviceSOFT(null); // or AlcOpenDevice(null)
int[] attrs = [OpenAL.AlcFormatChannelsSoft, OpenAL.AlcStereoSoft, OpenAL.AlcFormatTypeSoft,
               OpenAL.AlcFloatSoft, OpenAL.AlcFrequency, 48000, 0];
fixed (int* a = attrs) { ctx = OpenAL.AlcCreateContext(dev, a); }
OpenAL.AlcMakeContextCurrent(ctx);
OpenAL.AlcRenderSamplesSOFT(dev, mix, 1024);
```

- **Scope & naming:** Capitalized C names (`AlGenBuffers`, `AlcOpenDevice`, `AlSourceRelative`). Includes EFX (`AlGenEffects`, `AlFilterf`) and `ALC_SOFT_loopback` for headless mixing; excludes `*Direct`, EAX, debug extension, and float parameter min/max macros.
- **Licensing & errors:** LGPL shared library shipped dynamically beside the binary (`Legal/THIRD_PARTY_NOTICES.md`). Poll errors via `AlGetError`/`AlcGetError`.

## Audio decoders (`Weft.Native.AudioDecode`)

Decodes WAV, FLAC, Ogg Vorbis, and MP3 from memory via a 4-function shim over `dr_libs` and `stb_vorbis` (`Native/audio_decode/weft_audio.h`, class `AudioDecode`).

```csharp
AaInfo info;
AaDecoder* dec = AudioDecode.Open(bytes, (nuint)len, &info); // null if unsupported
ulong frames = AudioDecode.Read(dec, samples, 4096);         // interleaved float32; 0 at EOF
AudioDecode.Close(dec);
```

- **Memory & I/O:** Detects format from magic bytes; outputs interleaved 32-bit floats at source channels/sample rate; supports `Rewind`. Never touches disk—caller must keep input memory alive until `Close`.
- **Damaged files:** Sound files come from mods, so a damaged one is refused (`Open` returns null) or ends early. `stb_vorbis` does not check the sizes a file claims; the checks are patches in `Native/audio_decode/patches/`.

## GameNetworkingSockets (`Weft.Native.Net`)

Wraps Valve's GameNetworkingSockets behind `Native/net/weft_net.h` (shim `weft_net`, class `Net`) to avoid platform-specific C++ struct packing and callbacks. Backs [Network](../../manual/network/network.md).

```csharp
Net.Init(err, size); // ref-counted; pair with Net.Shutdown
AnHost* host = Net.HostCreate();
ushort port; Net.Listen(host, 27020, &port);
uint conn = Net.Connect(host, "127.0.0.1:27020"u8);
int n = Net.Poll(host, events, 256);
Net.Send(host, conn, bytes, len, reliable: true, lane: 0);
```

- **Threading & lifetime:** `Poll` returns `AnEvent` structs (`Incoming`, `Connected`, `Message`, `Disconnected`) on the caller's thread so managed code never runs inside GNS callbacks. Message buffers and strings stay valid only until the next `Poll`.
- **Optional dependency:** Requires `libGameNetworkingSockets` alongside `weft_net`; missing library fails `NativeLibraries.TryLoad` and disables networking.

## Steamworks (`Weft.Native.Steam`)

Direct bindings to Valve's flat C API (`steam_api.dll`/`libsteam_api.so`/`libsteam_api.dylib`, class `Steam`) backing [Steam](../../manual/network/steam.md).

```csharp
byte* msg = stackalloc byte[1024];
if (Steam.InitFlat(msg) == ESteamAPIInitResult.OK) {
    Steam.ManualDispatchInit();
    ISteamUser* user = Steam.SteamUserV023();
    ulong id = Steam.UserGetSteamID(user);
}
```

- **Redistribution & generation:** Only Valve's `redistributable_bin` and committed generated bindings are in the repo; regenerate locally after `./build.sh sdk steam <zip>` via `./build.sh bindings steam` (parsed from `steam_api.json` + flat headers via `SteamApiParser`). Missing library disables Steam cleanly.
- **Interfaces & callbacks:** Versioned getters return Steam-owned opaque pointers (`ISteamUser*`); covers user, friends, utils, apps, user stats, remote storage, UGC, screenshots, and timeline (excludes networking, matchmaking, Steam Input, game server). Always use manual dispatch (`ManualDispatchRunFrame`/`GetNextCallback`/`GetAPICallResult`) so nothing runs on Steam threads.
- **Platform packing:** Callback structs pack to 4 bytes on Linux/macOS and 8 on Windows (`Pack = SteamPack.Callback`, controlled by `WEFT_STEAM_PACK8`); always build for the target OS. A `CSteamID` or `CGameID` field is a `PackedId` (aligned to 1 byte, as the C++ classes are), which converts to and from `ulong`. Hungarian member prefixes are stripped (`m_unAppID` -> `AppID`).

## Tests

`Tests/Weft.Native.Tests` verifies entry-point resolution, clang-matched struct layouts (including both Steamworks packings), and smoke/determinism tests for each library (`FreeTypeSmokeTests`, `JoltSmokeTests`, `VhacdSmokeTests`, `RecastSmokeTests`, `TracySmokeTests`, `RmlUiSmokeTests`); `Tests/Weft.DevTools.Tests/ImGuiExtensionTests` exercises ImPlot, ImGuizmo, and imnodes.
