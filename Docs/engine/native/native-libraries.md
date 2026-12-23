# Native libraries

What is bound and how to use it. Where each library comes from and how it was built is in `ThirdParty/README.md`.

## Luau (`Weft.Native.Luau`)

The VM, the compiler and the native code generator in one library, plus our layer over them, `Native/luau/weft_luau.h`.
Luau is built with `LUA_USE_LONGJMP`: **an error is a longjmp to the nearest protected call, and a longjmp must never cross a
managed frame.** So the binding leaves out what raises an error on input a script controls: `lua_error`, `lua_call`, the
`luaL_check*`/`luaL_opt*` family, `lua_gettable`/`lua_getfield` and the other calls that run metamethods, `lua_yield`, and
`lua_pushcclosurek`. What is bound can raise only on a programming error (writing to a read-only table, pushing without
`Checkstack`) or when memory runs out, and the layer deals with that one.

```csharp
State* state = Lua.NewVm(memoryLimit: 64 * 1024 * 1024);          // allocator, interrupt and accounting installed
Lua.LuaLOpenlibs(state);
Lua.PushManagedFunction(state, &Add, name, 0);                       // [UnmanagedCallersOnly] static int Add(State*)
Lua.Rawsetfield(state, Lua.Globalsindex, name);
if (Lua.LoadSource(state, chunk, source, size, 0) == CallResult.Ok)  // compiles, loads, native code for --!native chunks
    result = Lua.ProtectedCall(state, 0, 1, budgetMilliseconds);     // traceback on errors, time budget, memory errors
Lua.CloseVm(state);
```

- **A managed function** returns its number of results, or `Lua.Raise` with the error value on top of the stack; the wrapper
  turns that into `lua_error` once managed code has returned. Its own upvalues start at index 2 (`Globalsindex - 2`).
- **Memory:** `NewVm` takes a hard limit (`SetMemoryLimit` changes it: set it after the libraries are open). An allocation over it
  fails, and Luau raises the memory error, only while Luau code is the topmost thing running. One made by a managed function, or by
  the host outside a call, is never refused (nothing could catch the error, or it would unwind managed code); the error is raised
  when the managed function returns.
  `SetCategoryLimit` is a soft limit for a memory category (`Setmemcat`), raised at the next call or loop iteration, which is
  how each script owner gets its own cap in one VM.
- **Time:** the budget of `ProtectedCall`/`ProtectedResume` (or `SetTimeBudget`) is armed by the outermost call. Once it has
  passed every call and loop iteration raises, so `pcall` in a script cannot swallow it. A long native function (`string.rep`)
  is not interrupted.
- **Bytecode** from `LuauCompile` is freed with `Lua.Free`: it comes from the library's C runtime, which is not
  necessarily the caller's. `LoadSource` keeps it inside the library.
- **Native code** (`--!native`, `Luau::CodeGen`) is on where the machine supports it (x64 and arm64); `NativeEnabled` says. It
  needs executable memory: a macOS app that is signed with the hardened runtime needs the `allow-jit` entitlement.
- One state belongs to one thread at a time.

## Vulkan Memory Allocator (`Weft.Native.Vma`)

VMA suballocates GPU memory. Its binding is `Vma` (functions) plus `Allocator`, `Allocation`, `Pool`… (the opaque structs
behind VMA's handles; you only hold pointers to them).

```csharp
var functions = new VulkanFunctions { VkGetInstanceProcAddr = …, VkGetDeviceProcAddr = … };
var info = new AllocatorCreateInfo
{
    PhysicalDevice = physicalDevice, Device = device, Instance = instance,
    VulkanApiVersion = Vk.ApiVersion13, PVulkanFunctions = &functions,
};
Allocator* allocator;
Vma.CreateAllocator(&info, &allocator);
```

The library is built without static Vulkan functions: it loads the rest through the two pointers you pass, so it works with
whatever Vulkan loader the process uses. Flag typedefs are the `*FlagBits` enums (`AllocationCreateFlagBits`), already
`[Flags]`.

`VirtualBlock` needs no GPU: it hands out offsets from a range (used for sub-allocating our own buffers, and in tests).

## meshoptimizer (`Weft.Native.Meshopt`)

Mesh processing: vertex deduplication, vertex cache / overdraw / vertex fetch optimization, simplification, meshlets and
quantization. The binding is `Meshopt` and keeps the C spelling of the parameters. The content loader runs every mesh
through it at import: `GenerateVertexRemap` → `RemapIndexBuffer`/`RemapVertexBuffer` → `OptimizeVertexCache` →
`OptimizeVertexFetch`.

```csharp
nuint unique = Meshopt.GenerateVertexRemap(remap, indices, indexCount, vertices, vertexCount, vertexSize);
Meshopt.RemapIndexBuffer(indices, indices, indexCount, remap);
Meshopt.OptimizeVertexCache(indices, indices, indexCount, unique);
```

## zstd (`Weft.Native.Zstd`)

Compression, for packs and for libktx's KTX 2 supercompression. The binding is `Zstd` and covers the stable API of `zstd.h` and `zstd_errors.h`: one-shot
`Compress`/`Decompress` (with `CompressBound` and `GetFrameContentSize` to size the buffers), streaming through `CompressStream2`/`DecompressStream` with
`InBuffer`/`OutBuffer`, contexts (`CreateCCtx`, `CCtxSetParameter`), and dictionaries (`CreateCDict`/`CreateDDict`). Functions that fail return a size that
`IsError` recognizes; `GetErrorName` and `GetErrorCode` say what happened. The library is built with worker threads, so `CParameter.NbWorkers` compresses on several
threads.

```csharp
byte[] frame = new byte[(int)Zstd.CompressBound((nuint)data.Length)];
nuint size = Zstd.Compress(target, (nuint)frame.Length, source, (nuint)data.Length, 3);
if (Zstd.IsError(size) != 0) throw new InvalidDataException(Marshal.PtrToStringUTF8((IntPtr)Zstd.GetErrorName(size)));
```

`Zstd.ContentSizeUnknown` and `ContentSizeError` are what `GetFrameContentSize` returns for a frame that does not say its size and for non-frames.
libktx links this library (they have to sit next to each other, which the build arranges), so a zstd-compressed KTX 2 file is inflated by the same code.

## FreeType (`Weft.Native.FreeType`)

Font rasterization, for the dev tools' text now (Dear ImGui's FreeType loader) and for RmlUi's. The binding is class `FT` over the public headers of the
modules we build: loading a face (`NewMemoryFace`, `NewFace`), sizes, glyph loading and rendering (`LoadChar`, `RenderGlyph`, with the `Load…` flags and the `RenderMode`
enum: anti-aliased, light, monochrome, LCD and signed distance fields), outlines, strokes, glyph and bitmap helpers, variable fonts (`ftmm`) and colour tables. The names
drop the `FT_` prefix (`FT_Init_FreeType` is `FT.InitFreeType`); `FT_Library` is `LibraryRec*` and `FT_Face` is `FtFaceRec*`; a C `long` is `CLong`.

```csharp
LibraryRec* library;
FT.InitFreeType(&library);
FtFaceRec* face;
fixed (byte* font = fontBytes)   // the face reads this memory for as long as it lives: keep it pinned (or in native memory)
{
    FT.NewMemoryFace(library, font, new CLong(fontBytes.Length), new CLong(0), &face);
    FT.SetPixelSizes(face, 0, 16);
    FT.LoadChar(face, new CULong('A'), FT.LoadRender);
    Bitmap bitmap = face->Glyph->Bitmap;               // Rows, Width, Pitch, Buffer: 8-bit coverage
}
```

Every function returns an `FT_Error`: zero is success. The modules are TrueType and OpenType (`tt`, `cff`, `sfnt`), Type 1, CID and Type 42, the PostScript helpers, the auto-hinter, and the
smooth, monochrome and SDF renderers; zlib is FreeType's own copy (WOFF 1 fonts and `.gz` files). Left out: the bitmap and Windows fonts, PFR, the SVG and colour-PNG
glyphs, WOFF 2 (brotli) and HarfBuzz; `ThirdParty/README.md` lists them and how the library is configured (`Native/freetype/weft_ftoption.h`, `weft_ftmodule.h`).
FreeType is used under the **FreeType License** (BSD-style, with a credit clause: a game that ships the library says so in its credits, see `Legal/THIRD_PARTY_NOTICES.md`).
Dear ImGui's font atlas is rasterized by it: `cimgui` links this library (they sit next to each other) and ImGui makes it the default font loader.
`FreeTypeSmokeTests` renders a glyph of a font loaded from memory through every renderer, and the common binding tests check the entry points and struct sizes.

## cgltf (`Weft.Native.Cgltf`)

A glTF 2.0 parser (`.gltf` and `.glb`). `Cgltf.Parse` reads a file from memory and `Cgltf.ParseFile` from a path; both give a
`Data*` that owns the parsed document and that you release with `Cgltf.Free`. `Cgltf.LoadBuffers` reads the binary buffers
(external files and data URIs), `Cgltf.Validate` checks the document, and `Cgltf.AccessorUnpackFloats` /
`AccessorReadIndex` read accessor data whatever its component type.

```csharp
var options = new Options();
Data* data;
if (Cgltf.Parse(&options, bytes, size, &data) == Result.Success && Cgltf.LoadBuffers(&options, data, path) == Result.Success)
{
    Accessor* positions = data->Meshes[0].Primitives[0].Attributes[0].Data;
    Cgltf.AccessorUnpackFloats(positions, destination, floatCount);
}
Cgltf.Free(data);
```

The names are the C names without `cgltf_`; its booleans are plain `int`s.

!!! warning "Keep the parsed memory alive"
    For a `.glb` cgltf's buffers, and for any file its strings, point into the memory you passed to `Parse`, so that memory has to stay
    valid until `Free`. Pinning a managed array only for the call works under CoreCLR by luck (the array does not move) and breaks under
    NativeAOT. `GltfLoader` copies the file into native memory and frees it after `Free`.

## stb_image (`Weft.Native.Stb`)

Decodes the common image formats (PNG, JPEG, BMP, TGA, GIF, PSD, HDR, PIC, PNM) from memory. The class is `Stbi`.

```csharp
int width, height, channelsInFile;
byte* pixels = Stbi.LoadFromMemory(data, length, &width, &height, &channelsInFile, Stbi.RgbAlpha);
if (pixels == null) throw new InvalidDataException(Marshal.PtrToStringUTF8((IntPtr)Stbi.FailureReason()));
// …upload width * height * 4 bytes…
Stbi.ImageFree(pixels);
```

Asking for `Stbi.RgbAlpha` always gives four 8-bit channels, whatever the file has. `Stbi.InfoFromMemory` reads the size without
decoding. There is no file API: read the bytes through the engine's file system first.

## libktx (`Weft.Native.Ktx`)

Reads KTX 1 and KTX 2 textures, and writes KTX 2 with the Basis Universal encoder. Basis Universal data (ETC1S/BasisLZ and UASTC) is transcoded to whatever the GPU supports. The asset importer
encodes UASTC with `ktxTexture2_CompressBasisEx` and supercompresses it with `ktxTexture2_DeflateZstd` (`BasisEncoder`, [Asset import](../../manual/assets/import.md#texture-settings)); the game only loads, but the encoder is
in the same library (libktx is 2.1 MB on Linux with it; a shipped game never calls the encoder). Not built: the ASTC encoder (UASTC is transcoded to ASTC instead), and the OpenGL/Vulkan upload (the renderer uploads the bytes itself).

```csharp
Texture2* texture;
Ktx.Texture2CreateFromMemory(bytes, size, TextureCreateFlagBits.LoadImageData, &texture);
if (Ktx.Texture2NeedsTranscoding(texture))
{
    // BC7 on desktop GPUs, ASTC 4x4 on mobile and Apple, RGBA8 as the fallback that always works.
    Ktx.Texture2TranscodeBasis(texture, TranscodeFmt.TtfBc7Rgba, 0);
}
nuint offset;
Ktx.Texture2GetImageOffset(texture, level, layer, face, &offset);   // texture->PData + offset: that level's bytes, texture->VkFormat: their format
Ktx.Texture2Destroy(texture);
```

Names are the C names without `ktx`, with the `_` after `Texture2` dropped (`Texture2CreateFromMemory`); enums lose `_e`.

## Slang (`Weft.Native.Slang`)

The shader compiler. Slang's own API is C++ and COM, so the binding is over a small C API of ours (`Native/slang_c`) that compiles Slang
source to SPIR-V for Vulkan 1.3 (SPIR-V 1.6, row-major matrices, entry points keep their names). The compiler library ships with the
game: shaders compile at run time, and a mod can bring its own `.slang` files.

```csharp
Session* session;
var desc = new SessionDesc { SearchPaths = paths, SearchPathCount = pathCount, Optimization = 1 };
Slang.SessionCreate(&desc, &session);

Result* result;
Slang.Compile(session, moduleName, path, source, null, 0, &result);   // entry points: all the module defines
if (Slang.ResultStatus(result) < 0) Log.Error("Shaders", Marshal.PtrToStringUTF8((IntPtr)Slang.ResultDiagnostics(result)));
byte* spirv = (byte*)Slang.ResultSpirv(result, 0, &size);              // entry point 0
Slang.ResultDestroy(result);
```

Passing `source = null` loads `<moduleName>.slang` from the search paths. Besides the code, a result carries the diagnostics (warnings too), the
program's reflection as Slang's JSON, and the files the compile read, which is what a shader cache keys on.

## Jolt Physics (`Weft.Native.Jolt`)

Jolt Physics, behind **our own C API**, `Native/jolt/weft_jolt.h` (about 100 functions, written for what the engine needs; no third-party wrapper), in one shared library, `jolt`. The binding is a class `Jolt`
(`Jolt.WorldCreate`, `Jolt.BodyCreate`) with structs that keep their `Aj` prefix (`AjBodyDesc`, `AjVec3`, `AjWorld*`) because `BodyDesc`, `VehicleDesc` and `World` are the engine's own names for other things.
[Physics](../../manual/physics/physics.md) is the engine's use of it; this is the raw binding.

The API is handles and plain structs: a **world** owns its job system, temp allocator, collision layer filters and event queue; **shapes** are reference counted (`ShapeBox`, `ShapeMesh`, `ShapeStaticCompound`,
`MutableCompound`… each returns one reference that `ShapeRelease` gives back); **bodies** are made from an `AjBodyDesc` (layers, mask, motion, mass, damping, sensor, events, bullet) and are 32-bit ids; there are
queries (`Raycast`, `CastSphere`, `OverlapSphere`, `OverlapBox`, with a layer mask and an ignored body, filtered natively; and the [full form](#jolt-queries) below), a **character** (`CharacterCreate`, `CharacterStep`), **vehicles** (`VehicleCreate` from a flat
`AjVehicleDesc`, then `VehicleSetGearbox`, `VehicleDriveWheeled`, `VehicleGetWheelState`…) a **drawbar** joint and general **constraints** (`ConstraintCreate` for a fixed, point, hinge, slider, distance, cone, swing-twist or six-DOF joint from world-space frames, then `ConstraintSetLimits`, `ConstraintSetMotor`,
`ConstraintGetState`…: see [Joints](../hosting/physics-components.md#joints)). Nothing throws; functions that can fail return false or null.

How it is built decides what the binding means, so these are fixed in `Native/jolt/CMakeLists.txt`:

- **Double precision** (`JPH_DOUBLE_PRECISION`): `AjRVec3` is three doubles, and so are the positions in every call (`BodyGetPose`, `Raycast`, `AjEvent.Position`). Rotations, scales, velocities and everything else
  are floats. It is the physics side of the double world (see [Math](../core/math.md)).
- **Cross-platform determinism** (`JPH_CROSS_PLATFORM_DETERMINISTIC`): the same inputs give the same results on Windows, Linux and macOS, on any CPU and with any number of threads (no fused multiply-add, strict float
  contraction). It costs about 8% of the simulation. `Tests/Weft.Native.Tests/JoltSmokeTests` simulates a pile of bodies and compares the bits of their final positions with a recorded hash; it was the same on SSE 4.2 and
  AVX2 builds, with 1, 2 and 7 threads, and before and after the move from JoltC to our own API.
- **32-bit object layers** (`JPH_OBJECT_LAYER_BITS=32`): the low 16 bits are a body's group (its 14 layers, plus a marker for static and one for sensor bodies, which only choose the broad phase tree), the high 16 its
  mask. Two bodies collide when each is in a layer the other's mask holds; static bodies never collide with each other.
- **Instruction set:** SSE 4.2 (the engine's x86-64-v2 baseline). `cmake -DWEFT_JOLT_AVX2=ON` builds for AVX2, BMI, LZCNT and F16C, any CPU since Haswell, and Jolt's code is then faster; the library picks its
  instruction set when it is built, there is no run-time dispatch. FMA is never used.
- No C++ exceptions and no RTTI, as Jolt does not use them, and none may cross managed frames. No GPU compute, no profiler, no assertions in Release. The debug renderer is compiled in: `aj_world_draw_debug` collects what it draws (see [Physics](../../manual/physics/physics.md#debug-drawing)).

```csharp
Jolt.Init();                                                     // registers Jolt's types; Jolt.Shutdown() at the end
var desc = new AjWorldDesc { MaxBodies = 10240, MaxBodyPairs = 65536, MaxContactConstraints = 20480, TempBufferBytes = 32 << 20, Threads = 4, EventCapacity = 4096,
                             VelocitySteps = 10, PositionSteps = 2, Gravity = new AjVec3 { Y = -9.81f } };
AjWorld* world = Jolt.WorldCreate(&desc);
AjShape* ball = Jolt.ShapeSphere(0.5f);
uint body = Jolt.BodyCreate(world, &bodyDesc);                   // bodyDesc.Shape = ball
Jolt.WorldUpdate(world, 1f / 60);                                // one collision step
```

**Events.** Jolt calls its contact and activation listeners on its worker threads, inside `WorldUpdate`, where managed code must not run. The world's listeners only append to a queue in native memory (a mutex, and a
fixed capacity: what does not fit is counted, `EventsDropped`), and `EventsTake` copies them out after the update:

- `ContactAdded`: two bodies started touching; the point (a double position), normal and depth are the first contact point's. `ContactRemoved`: they stopped (also when one of them goes to sleep: Jolt ends the contacts of a sleeping body).
- `BodyActivated` and `BodyDeactivated`.
- Only bodies that ask are reported (`AjBodyDesc.Events`); a **sensor** always reports its contacts, with `Jolt.EventSensor` in the flags. The `UserData` of a body is yours, whole, and comes back in the event.
- `IgnorePair(a, b)` makes two bodies pass through each other (a truck and its trailer) until `AllowPair`; the world's contact validation looks the pair up only while some pair is ignored.

<a id="jolt-queries"></a>**Queries.** Besides the four short ones, the full form takes an `AjQueryFilter` (a null pointer is "everything"): `Mask` (layers), `Flags` (`Jolt.QueryTriggers`: sensors are hit too; `Jolt.QueryBackFaces`: the back of mesh and height field
triangles count) and `Ignore`/`IgnoreCount` (any number of bodies to pass through). The answers are `AjQueryHit` structs (the body, Jolt's sub shape id, `Fraction` of the direction's length, `Penetration`, a double `Point` on the hit body and the
`Normal` pointing out of it):

| Function | Does |
|---|---|
| `RaycastAll` | every surface a ray crosses, nearest first; a body is hit once for each surface (a mesh the ray goes in and out of gives several) |
| `CastShape`, `CastShapeAll` | any `AjShape*` swept from a position and rotation along a direction: the first hit, or the nearest hit of each body, nearest first |
| `OverlapShape` | the bodies a shape overlaps at a pose, one hit each with the deepest contact, deepest first |
| `ClosestPoint` | the nearest point of one body's shape to a point within a range, with its normal, distance and whether the point is inside |
| `CollidePoint` | the bodies whose shape contains a point, each once |

The list functions write at most `capacity` hits and **return how many there are in all**, so a call with capacity 0 sizes the buffer and a result above the capacity says the list was cut. `ShapeDrawDebug` adds a shape's outline at a pose to the debug
collector (what `PhysicsWorld.DebugQueries` draws with). A cast whose shape starts inside something is reported at fraction 0 with the real contact (Jolt's deepest point), and shapes are not scaled: a scaled shape is an `AjShape` made with `ShapeScaled`.
Back faces are off by default here, unlike `Raycast`, which has always returned them; set the flag to get the same.

A step that needs more working memory than `TempBufferBytes` allocates from the heap instead of failing.

## V-HACD (`Weft.Native.Vhacd`)

Approximate convex decomposition: a triangle mesh in, a few convex hulls out, which is how a concave model gets a collision shape a dynamic body can have (Jolt has no decomposition, and its triangle mesh shape is static only).
V-HACD 4.1 is one header, built into a small shared library of its own, `vhacd`, behind a C API of ours (`Native/vhacd/weft_vhacd.h`, class `Vhacd`). It is separate from `jolt` because its only user is the model importer, which
should not need physics to be loaded, and a game never calls it.

| Function | Does |
|---|---|
| `DefaultSettings()` | the engine's defaults: 16 hulls, resolution 100000, 64 points a hull, 1 percent volume error, depth 10, shrink wrap, flood fill, edge length 2 |
| `Decompose(vertices, vertexCount, indices, triangleCount, &settings)` | the hulls of a mesh (floats `x y z`, three indices a triangle); null for input that is not a mesh (fewer than 4 vertices, an index past them, a number that is not finite, a setting out of range) or a mesh with no volume |
| `ConvexHull(vertices, vertexCount, maxVertices)` | the one convex hull of some points (V-HACD's QuickHull), keeping at most `maxVertices` of them |
| `ResultHullCount`, `HullVertexCount`, `HullVertices`, `HullVolume`, `ResultFree` | read a result (the points are owned by it) and give it back |

```csharp
VhSettings settings = Vhacd.DefaultSettings();
settings.MaxHulls = 8;
VhResult* result = Vhacd.Decompose(points, vertexCount, indices, triangleCount, &settings);
for (uint h = 0; h < Vhacd.ResultHullCount(result); h++)
{
    float* hull = Vhacd.HullVertices(result, h);          // HullVertexCount(result, h) points of three floats
}
Vhacd.ResultFree(result);
```

The decomposition runs on one thread (V-HACD's own worker pool is off) and the library is built with strict floating point (no fused multiply-add), so the same mesh and settings give the same hulls on a machine and between
runs; the importer relies on this for stable artifacts. Nothing throws across the boundary (an out-of-memory is a null result). `Weft.Content` calls it from `ModelCollision.Bake`
([Content](../content/loading.md#collision-shapes)); `Tests/Weft.Native.Tests/VhacdSmokeTests` decomposes an L-shaped solid (at least two hulls, together within a few percent of its volume), checks the hull's volume and the refusals.

## Recast Navigation (`Weft.Native.Recast`)

Navigation meshes baked from triangles, path queries on them, crowds of agents and a tile cache for obstacles that come and go. Recast, Detour, DetourCrowd and DetourTileCache (version 1.6.0, zlib) are built from source into one shared library,
`recast`, behind a C API of ours (`Native/recast/weft_recast.h`, class `Recast`, the `nv_` prefix stripped; the types keep `Nv`). Unlike `vhacd`, games ship it: the runtime loads navmeshes and answers queries, and bakes when a game asks for it.
The header does not include a Recast header, so what the bindings generator reads is plain C: handles, structs of ints and floats, `NvStatus` codes (zero or positive worked, negative did not), no callbacks, no exceptions.
Coordinates are metres, Y up; tile `(tx, ty)` is column `tx` along X and `ty` along Z.

**The grid.** An `NvBakeConfig` (`BakeConfigDefault()` fills it) fixes the voxel size, the agent, the region and polygon sizes, the tile size in cells and the world box that is baked. The box is cut into square tiles (`BakeGrid` says how many, `BakeTileBounds` where one is).
`BakeTile(&config, &geometry, volumes, count, tx, ty, &status)` builds one tile from triangles in world space (`NvGeometry`: vertices, indices, an area per triangle: 0 is a wall, 1 to 63 walkable) and box volumes that set an area (`NvAreaVolume`: area 0 cuts a hole, and the agent
keeps its radius from it as from a wall). It returns Detour's tile data as a blob, or null with `Empty` when nothing in the tile is walkable. It reads no shared state, so tiles bake on worker threads at the same time and one tile can be baked again alone.
`config.AreaFlags[area]` are the flags a polygon of that area gets for queries (`FlagWalk` on every walkable area by default).

**The navmesh.** `NavmeshDesc(&config, layersPerTile)` gives the description of a mesh for a config, `NavmeshCreate` makes it, `NavmeshAddTile(mesh, bytes, size)` copies a tile in (checking that it is tile data of this version and that its size adds up; a tile at the same place is
replaced) and `NavmeshRemoveTile` takes one out. `NavmeshGetTiles` lists the tiles, `NavmeshGetTriangles` (the whole mesh or one tile) gives the triangles of the polygons with their area for debug drawing, and `NavmeshEdgeCount` / `NavmeshGetEdges` the edges of the polygons (`NvDebugEdge`: two points and `EdgeBorder` for an edge of the walkable ground, `EdgePortal` for one on a tile border, 0 for one shared with another polygon). `NavmeshSerialize` writes the mesh as one blob and
`NavmeshDeserialize` reads it back, verifying everything; the layout is ours, little-endian, in tile order (so the same tiles give the same bytes whatever order they were added in):

| Offset | Content |
|---|---|
| 0 | magic `NVMS` (the bytes `4E 56 4D 53`), `u32` version (1) |
| 8 | `f32` origin x, y, z; `f32` tile width, tile height; `u32` max tiles, max polygons per tile |
| 36 | `u32` tile count, then for each tile (layer, then z, then x): `u32` size and Detour's tile data of that size |

The tile data itself is Detour's (`DT_NAVMESH_VERSION`, no pointers, 4-byte aligned arrays), which is the same on every little-endian platform; the `.wnav` file that the navigation library writes is this blob in a container of its own.

**Queries.** `QueryCreate(mesh, maxNodes, maxPathPolygons)` makes a query object; one is used by one thread at a time, and the mesh must outlive it. An `NvFilter` (`FilterDefault()`) has include and exclude flags and a cost for each of the 64 areas.

| Function | Does |
|---|---|
| `QueryNearestPoint(query, &filter, position, halfExtents, &point, &ref)` | the point of the mesh nearest to a position, within a box |
| `QueryFindPath(query, &filter, start, end, halfExtents, points, capacity, &count)` | the pulled-tight path as points; `Partial` when it ends short of the goal (unreachable, cut), then it leads to the nearest point reached |
| `QueryIsReachable(...)` | whether a walkable path exists |
| `QueryRaycast(...)` | walks a segment on the mesh: whether it hits an edge, where (`T` 0 to 1) and the wall's normal |
| `QuerySeed`, `QueryRandomPoint`, `QueryRandomPointAround` | random points drawn from a generator the caller seeds: the same seed gives the same points |
| `QueryAreaAt` | the area of the ground at a position |

**Crowds.** `CrowdCreate(mesh, maxAgents, maxAgentRadius)` makes a `dtCrowd`; `CrowdAddAgent(crowd, position, &params)` returns an index (`AgentParamsDefault()` fills the parameters: radius, height, acceleration, speed, separation, the update flags `AgentAnticipateTurns`,
`AgentObstacleAvoidance`, `AgentSeparation`, `AgentOptimizeVis`, `AgentOptimizeTopo`, the avoidance slot and the filter). `CrowdSetTarget`, `CrowdSetVelocity`, `CrowdResetTarget`, `CrowdUpdate(crowd, dt)` (a fixed step of 1/30 to 1/60 s) and `CrowdGetAgent`
(position, velocity, state, target state, partial, distance to the target) drive them. The avoidance slots 0 to 3 hold four presets, `AvoidancePreset(0..3)`: the same weights (velocity bias 0.4, desired-velocity weight 2, current-velocity 0.75, side 0.75, time of impact 2.5,
horizon 2.5 s, grid 33) and more adaptive samples with quality (divisions 5, 5, 7, 9; rings 2, 2, 2, 3; depth 1, 2, 3, 4). `CrowdSetAvoidance` replaces a slot (0 to 7) and `CrowdSetFilter` one of the 16 filters that agents pick by `FilterType`.
`CrowdGetCorners(crowd, agent, out, capacity)` gives the corners of the path an agent is following now (the count is the answer, as many as fit are written). The crowd moves agents on the mesh only; the caller moves the entity from `CrowdGetAgent`.

**Adaptive divisions are odd.** Detour's `dtObstacleAvoidanceQuery::sampleVelocityAdaptive` leaves one sample of its pattern array uninitialised when `adaptiveDivs` is even, so the avoidance of a crowd with an even number depends on what the allocator
held: the same crowd moved differently from run to run (found with a memory sanitizer harness). `CrowdSetAvoidance` therefore turns an even `AdaptiveDivs` into the next odd number (one less at the limit of 32), and the presets use 5, 5, 7, 9 divisions.

**The tile cache.** `TilecacheCreate(&config, maxLayers, maxObstacles)` holds the *layers* of tiles: `BakeTileLayers` builds the layers of a tile (one for each walkable level) from the same input as `BakeTile`, `TilecacheAddLayer` stores them and
`TilecacheBuildTile(cache, mesh, tx, ty)` builds the mesh's tiles from them (so the mesh needs `layersPerTile` of 2 or 3 in its description). Then `TilecacheAddCylinder` and `TilecacheAddBox` (turned about Y) cut obstacles out of the ground and `TilecacheRemoveObstacle` takes
them away; the requests wait until `TilecacheUpdate(cache, mesh, maxTiles, &upToDate)` rebuilds the tiles they touch (`maxTiles` of them at most, zero for all, so that the work can be spread over frames). Things to know: an obstacle touches at most 8 tiles; at most 64 requests wait
between updates (`ErrFull`: update first); a layer that is added after an obstacle is not cut by it until the obstacle is added again, so layers go first; and the tile cache keeps its layers uncompressed (a compressor of our own that copies: the layers are a byte a cell for height,
area and connection, and a compression library would be one more dependency for no need).

**Build and determinism.** One shared library from `Native/recast/CMakeLists.txt` with strict floating point (`-ffp-contract=off`, `-ffp-model=precise` on Clang, `-mfpmath=sse` on x86, `/fp:precise` on MSVC), `NDEBUG` outside Debug. The bake uses no random numbers and
its tiles do not depend on each other, so the same triangles and settings bake the same bytes every time and in any order of tiles; `Tests/Weft.Native.Tests/RecastSmokeTests` checks it twice and on four threads at once. Identity between operating systems is intended (the same flags, no
platform-specific code in the build) but is not checked in CI: a stored hash would differ with a compiler's math library (the slope test uses a cosine). Nothing throws across the boundary: an out-of-memory is a status or a null.

`Tests/Weft.Native.Tests/RecastSmokeTests` bakes a 20 by 20 m plane with a 4 by 4 by 2 m box into a tiled mesh and finds a path from one side to the other (it exists, goes round the box, is longer than the straight line), cuts a hole with an area-0 volume, changes the path with area
costs and flags, saves and loads the mesh (the same polygons, the same path, the same bytes), bakes the same bytes twice and on several threads, walks a crowd agent to a target (and two head on past each other), puts a box obstacle in the tile cache on the straight line so that the next path goes round it, lists the polygon edges and the corners of an agent's path, and checks that a crowd with an even number of avoidance divisions moves the same way twice.

## Tracy (`Weft.Native.Tracy`)

The client of the Tracy frame profiler ([Profiling with Tracy](../core/tracy.md)). Tracy's client is C++ source that is compiled into the program that is profiled, so it is built from the vendored source (`ThirdParty/tracy`, version 0.15.1) into a small
shared library of its own, `weft_tracy`, behind a C API of ours (`Native/tracy/weft_tracy.h`, class `Tracy`, the `tr_` prefix stripped). It is built with Tracy's on-demand mode (nothing is recorded or sent until a viewer connects), on
localhost only, with no call stacks, sampling, code transfer or frame images, and with manual lifetime and delayed initialization (the client starts on a thread of its own, so loading the library costs well under a millisecond).

| Function | Does |
|---|---|
| `Enabled()`, `Connected()`, `ClientVersion()` | whether the library is a profiling build (0 when built with `-DWEFT_TRACY=OFF`, which keeps every entry point as a no-op) and starts the client; whether a viewer is connected; the client's version (1501 is 0.15.1) |
| `Site(name, nameLength, file, line, function, color)`, `Name(name, nameLength)` | register a place for zones, or a name for plots and frame sets, once: the handles are never freed |
| `ZoneBegin(site)`, `ZoneEnd(zone)`, `ZoneText`, `ZoneValue` | a zone, as a small `TrZone` struct passed by value |
| `FrameMark()`, `FrameMarkNamed(name)`, `Plot(name, value)`, `PlotConfig`, `Message`, `AppInfo`, `ThreadName` | frames, plots, timeline events and names |
| `GpuContext(gpuTime, period, name)`, `GpuZoneBegin(context, site, query, ticks)`, `GpuZoneEnd(context, query, ticks)` | a GPU timeline from timestamps the caller read back (a custom context); begin and end are separate calls, in the order the stamps were taken, so zones nest |

`Weft.Core.Diagnostics.Profiler` wraps these for the engine; nothing else calls them. A missing library is the normal case of a shipped game (the exporter leaves it out), so the wrapper treats a library that does not load as "profiling off".
`Tests/Weft.Native.Tests/TracySmokeTests` checks the build mode, the version, and that every call is safe with nobody connected.

## RmlUi (`Weft.Native.RmlUi`)

RmlUi 6.3 (HTML and CSS style game UI), behind **our own C API**, `Native/rmlui/weft_rmlui.h` (85 functions), in one shared library, `rmlui`. RmlUi's own API is C++ with inheritance, templates and ownership by `unique_ptr`,
which a C# program cannot call, so everything goes through handles and plain structs. RmlUi is compiled into the library as a static one would be (`RMLUI_STATIC_LIB`, hidden symbols): the library exports what the header declares and nothing
else. Its font engine is FreeType, our own `freetype` library (it has to sit next to this one). The binding is a class `Rml` (`Rml.ContextCreate`, `Rml.ElementAppendChild`) with `Ar`-prefixed structs (`ArHost`, `ArVertex`, `ArRect`).
[UI](../../manual/ui/index.md) is the engine's use of it; this is the raw binding.

- **The host.** RmlUi needs a few things from its host, and `ArHost` is how it gets them: a table of function pointers (a C# program fills it with `[UnmanagedCallersOnly]` methods). *Drawing*: RmlUi compiles geometry
  (`ArVertex` lists, 20 bytes each, with the alpha already multiplied into the color) and asks for it to be drawn with a translation and a texture, under a scissor rectangle and a transform; textures come from `load_texture` (an
  image path) or `generate_texture` (RGBA pixels, for font atlases). *System*: time, a log, the mouse cursor, the clipboard. *Files*: `read_file` hands over a whole file to the library (`ar_sink_write`), which serves RmlUi's
  reads and seeks from memory, so every document, stylesheet and font is read through whatever file system the host has. Any function may be NULL; its work is then skipped (no drawing, no files).
- **Elements are handles**, 64 bits with a generation, not pointers. A slot watches its element with RmlUi's observer pointer, so a handle to an element that has been destroyed (it was in a document that was unloaded,
  or in a branch someone destroyed) answers "not alive" and every call refuses it; a released slot that is used again does not answer to the old handle. An element made with `DocumentCreateElement` or `DocumentCreateText` is
  owned by its handle until `ElementAppendChild` or `ElementInsertBefore` puts it in a tree (RmlUi's `ElementPtr` rule), `ElementRemoveChild` gives it back, `ElementDestroy` ends it. Handles that calls return are the caller's
  to `ElementRelease`; so are the ones an event gives (`EventTarget`, `EventCurrent`).
- **Events.** `ElementAddListener(element, "click", capture)` returns a token, and every event reaches the host's one `on_event(user, token, event)` synchronously, with the type, target, current element, phase and the event's
  parameters (`EventGetString`, `EventGetNumber`: `mouse_x`, `key_identifier`, `value`...), and `EventStopPropagation`. A listener dies with its element or at `ElementRemoveListener`; the only place one is freed is RmlUi's `OnDetach`.
- **Text results** (`ElementGetId`, `TextGet`...) are written into a caller's buffer with the length the whole text needs, like `snprintf`; `-1` is "no such thing".
- **Input** is `ContextMouseMove`, `ContextMouseButton`, `ContextMouseWheel`, `ContextKey` (`ArKey` is RmlUi's key list, its values checked at compile time) and `ContextText`; each returns false when a document consumed the input.
- **Scripts in documents.** Every document is an `ArDocument`, so that `<script>` and `<script src>` reach the host (`load_inline_script`, `load_external_script`, with a document id that is the same for every call about the document
  until `document_closed`) and `on*` attributes become listeners whose code the host compiles (`compile_inline_handler`, when the first event comes: the attribute is read before the element is in its document). RmlUi runs the
  scripts of a document when its `<head>` is read, before the body.
- **Data models.** `DataModelCreate`, `DataModelBind` (a top-level variable, by `ref` and `ArDataKind`), `DataModelBindEvent` (for `data-event-*`), `DataModelDirty`, `DataModelIsDirty` and `DataModelRemove`. The values stay the
  host's: RmlUi asks `data_get`, `data_set`, `data_size` and `data_child` with the refs the host gave out, so one `VariableDefinition` per kind serves every variable. `ArVariant` carries the value (nil, bool, integer, double, string).
- **A base stylesheet.** RmlUi has no user-agent stylesheet: a `div` is `display: inline` and ignores its width and height until a stylesheet says `div { display: block }`. `SetBaseStyle` gives it one, put under the rules of every
  document loaded afterwards (in its head, so the text the body makes already has a font); the tests of this binding that do not set one write the rule themselves.
- **Fonts** are copied (`LoadFont` keeps its own copy until after shutdown, which RmlUi requires of the memory).
- **Effects.** The host gets what RmlUi 6 asks of a render interface beyond geometry: `enable_clip_mask` and `render_to_clip_mask` (an `ArClipOperation`, geometry and translation), layers (`push_layer`, `composite_layers` with the
  filter handles and a blend mode, `pop_layer`), `save_layer_as_texture` and `save_layer_as_mask_image`, filters (`compile_filter` gets an `ArFilterDesc`: a blur, a drop shadow, or a 4x5 color matrix that opacity, brightness,
  contrast, invert, grayscale, sepia, saturate and hue-rotate are turned into) and shaders (`compile_shader` gets an `ArShaderDesc`: a linear, radial or conic gradient with its stops), with `render_shader` and the matching releases.
  Every callback is optional: one left null is a feature RmlUi then draws without. `backdrop-filter` is not forwarded.

```csharp
var host = new ArHost { Size = (uint)sizeof(ArHost), User = state, CompileGeometry = &CompileGeometry, RenderGeometry = &RenderGeometry, /* ... */ ReadFile = &ReadFile, OnEvent = &OnEvent };
Rml.Initialize(&host);                                           // once; Rml.Shutdown() at the end
ArContext* context = Rml.ContextCreate(name, 1280, 720);
ulong document = Rml.ContextLoadDocumentText(context, rml, url);
Rml.DocumentShow(document);
Rml.ContextUpdate(context);                                      // layout and animations
Rml.ContextRender(context);                                      // calls host.RenderGeometry for what is visible
```

`Tests/Weft.Native.Tests/RmlUiSmokeTests` runs all of it against a recording host: layout in pixels, the geometry and its colors, text with a real font, building and editing a tree (and what a stale handle does), listeners
(bubbling, capture, stopping, removal, parameters), clicking by pointer position, files and stylesheets through the host, images, added stylesheets, typing into a text field, the debugger, resizing.

## ImGuizmo, ImPlot and imnodes

Dear ImGui add-ons for the dev tools and the editor: ImGuizmo (3D manipulation gizmos and a view cube), ImPlot (plots) and imnodes (node editors). All three use ImGui's C++ API and its context, and the symbols of ImGui are
hidden in `cimgui`, so they are compiled **into the `cimgui` library** (`Native/imgui/CMakeLists.txt`), each with **a C API of ours** over it (`weft_imguizmo.h`, `weft_implot.h`, `weft_imnodes.h`: plain
functions over floats, ints and opaque handles, no C++ types, no `cimguizmo` / `cimplot` / `cimnodes`). Three binding projects are generated from those headers, all on the library name `cimgui`:
`Weft.Native.ImGuizmo` (class `Gizmo`, functions `Gizmo.Manipulate`, `Gizmo.ViewManipulate`...), `Weft.Native.ImPlot` (class `Plot`: `Plot.BeginPlot`, `Plot.PlotLineF`...) and `Weft.Native.ImNodes`
(class `Nodes`: `Nodes.BeginNode`, `Nodes.Link`...). Their enums are checked against the library's own at compile time (`static_assert`s in the shims).

- **They act on ImGui's current context**, which is in the same library: make ImGui's context current, create an ImPlot and an imnodes context (`Plot.CreateContext`, `Nodes.CreateContext`), and make those current too.
  `ImGuiHost` does all of that.
- **ImPlot's templates** are exported as `_f` (float) and `_d` (double) functions: `Plot.PlotLineF(label, values, count, xScale, xStart, spec)` and `Plot.PlotLineXyD(label, xs, ys, count, spec)`, and the same for shaded areas
  (`PlotShadedBetweenF` is an area between two lines), bars and scatter. `AplotSpec` is the look of an item; `Plot.DefaultSpec` fills it with automatic colors.
- **ImGuizmo's** matrices are 16 floats, column-major; `Gizmo.Manipulate` changes the object's matrix in place and can give the change since the drag began (`deltaMatrix`).
- **imnodes'** ids are the caller's integers: nodes, attributes (pins) and links each have their own.
- The library exports exactly the three headers and ImGui's `cimgui.h`: `nm -D libcimgui.so | grep -c _Z` is 0, no C++ symbol of ImGui, ImPlot or imnodes leaks.
- Tests: the three bindings are in `NativeBindingTests` (every entry point resolves; they have no struct of a known size but ImPlot's `AplotSpec`), and `Tests/Weft.DevTools.Tests/ImGuiExtensionTests` runs a headless frame through each.

## OpenAL Soft (`Weft.Native.OpenAL`)

OpenAL 1.1 with OpenAL Soft's extensions, through its C API with no shim: class `OpenAL`. OpenAL Soft is LGPL, so it is its own shared library beside the program (see `Legal/THIRD_PARTY_NOTICES.md`); [Audio](../../manual/audio/index.md) is built on it.

- Names keep the C names with the first letter in capitals: `alGenBuffers` is `OpenAL.AlGenBuffers`, `alcOpenDevice` is `OpenAL.AlcOpenDevice`, `AL_SOURCE_RELATIVE` is `OpenAL.AlSourceRelative`. The extensions OpenAL Soft exports as
  plain functions are bound too (`AL_ALEXT_PROTOTYPES`): EFX effects, filters and auxiliary slots (`AlGenEffects`, `AlFilterf`), and `ALC_SOFT_loopback` (`AlcLoopbackOpenDeviceSOFT`, `AlcRenderSamplesSOFT`), which renders to memory
  with no sound card.
- Left out: the direct-context variants (`...Direct`), EAX, the debug extension, the functions the header declares that the library does not export, and the effect parameters' default, minimum and maximum (float macros).
- Every call can leave an error that is read with `AlGetError` / `AlcGetError`; the audio system checks them where a failure matters.

```csharp
ALCdevice* device = OpenAL.AlcLoopbackOpenDeviceSOFT(null);          // or AlcOpenDevice(null) for the speakers
int[] attributes = [OpenAL.AlcFormatChannelsSoft, OpenAL.AlcStereoSoft, OpenAL.AlcFormatTypeSoft, OpenAL.AlcFloatSoft, OpenAL.AlcFrequency, 48000, 0];
fixed (int* a = attributes) { context = OpenAL.AlcCreateContext(device, a); }
OpenAL.AlcMakeContextCurrent(context);
// ... buffers, sources, then, once per update on a loopback device:
OpenAL.AlcRenderSamplesSOFT(device, mix, 1024);
```

## Audio decoders (`Weft.Native.AudioDecode`)

WAV, FLAC, Ogg Vorbis and MP3 behind four functions of ours (`Native/audio_decode/weft_audio.h`, built from dr_libs and stb_vorbis): `Open` takes a whole file in memory and tells the format from its first bytes, `Read` gives interleaved 32-bit float
samples at the file's channel count and sample rate, `Rewind` starts over, `Close` ends it. The memory must stay valid until `Close`. The files come from the engine's file system, so the decoders never touch the disk.

```csharp
AaInfo info;
AaDecoder* decoder = AudioDecode.Open(bytes, (nuint)length, &info);   // null if it is not audio we can read
ulong frames = AudioDecode.Read(decoder, samples, 4096);              // 0 at the end
AudioDecode.Close(decoder);
```

## GameNetworkingSockets (`Weft.Native.Net`)

Valve's GameNetworkingSockets behind our own small C API (`Native/net/weft_net.h`, shim `weft_net`), class `Net`: GNS's flat C API takes C++ references and structs packed differently by platform, which the shim's compiler lays out
instead. A host owns a listen socket and connections (GNS's handles, as `uint`); `Poll` returns what happened as `AnEvent`s (`Incoming`, `Connected`, `Message`, `Disconnected`), whose message bytes and strings stay valid until the
next `Poll`, so managed code never runs inside a GNS callback or on one of its threads. [Network](../../manual/network/network.md) is built on it; `Tests/Weft.Network.Tests` is its test. Without `libGameNetworkingSockets` next to it the shim does not
load (`NativeLibraries.TryLoad` fails) and networking is off.

```csharp
Net.Init(error, size);                       // counted: every Init needs a Shutdown
AnHost* host = Net.HostCreate();
ushort port; Net.Listen(host, 27020, &port);
uint connection = Net.Connect(host, "127.0.0.1:27020"u8);
AnEvent* events = ...; int n = Net.Poll(host, events, 256);   // once a frame
Net.Send(host, connection, bytes, length, reliable: true, lane: 0);
```

## Steamworks (`Weft.Native.Steam`)

Valve's flat C API (`steam_api.dll` / `libsteam_api.so` / `libsteam_api.dylib`), class `Steam`. The three libraries are Valve's `redistributable_bin`, committed unchanged (Git LFS, `ThirdParty/steamworks/lib`); the SDK
headers are not (Valve's agreement lets us distribute only the redistributables), so the *bindings* are generated code and committed, and the headers are needed only to regenerate them (`./build.sh sdk steam <zip>`, then
`./build.sh bindings steam`). Without the library `NativeLibraries.TryLoad` fails and [Steam](../../manual/network/steam.md) is off.

The headers are C++, and the bindings are generated from what Valve publishes for other languages instead: `steam_api.json` (interfaces, structs, enums, constants) plus the `S_API` function declarations in
`steam_api_flat.h`, `steam_api.h` and `steam_api_common.h`, with libclang measuring the structs (`"kind": "steam"`, `SteamApiParser`).

- **Interfaces are opaque pointers.** `Steam.SteamUserV023()` returns an `ISteamUser*` that Steam owns; its methods take it first (`Steam.UserGetSteamID(user)`, the flat API's `SteamAPI_ISteamUser_GetSteamID`).
  Only the interfaces in `steam.json` are bound (user, friends, utils, apps, user stats, remote storage, UGC, screenshots, timeline); networking, matchmaking, Steam Input and the game server API are left out.
- **Callbacks use manual dispatch** (`ManualDispatchInit`, `ManualDispatchRunFrame`, `ManualDispatchGetNextCallback` into a `CallbackMsg`, `ManualDispatchGetAPICallResult`), so nothing runs on Steam's threads.
  Every callback struct has its id as a constant (`Steam.GameOverlayActivatedId`).
- **Packing.** Valve packs its callback structs to 4 bytes on Linux and macOS and to 8 on Windows, and a few structs are `#pragma pack(4)` or `(2)` on every system. The structs that depend on the system say
  `Pack = SteamPack.Callback`, a constant chosen when the project is built (`WEFT_STEAM_PACK8` for a Windows build), and the layout test checks the size clang computes for both packings
  (`SteamLayout.CallbackPackSizes`). Build the binding for the operating system it runs on.
- Names lose Valve's Hungarian prefixes (`m_unAppID` is `AppID`, `m_eResult` is `Result`); `_t` and the `E`/`I` prefixes of enums and interfaces stay as Valve writes them.
- Constants that are plain numbers (or `a * b`, `a + b`) are bound; strings and macros are skipped (`Bin/bindings/steam.skipped.txt`).

```csharp
byte* message = stackalloc byte[1024];
if (Steam.InitFlat(message) == ESteamAPIInitResult.OK)       // Steam client running, steam_appid.txt next to the program in development
{
    Steam.ManualDispatchInit();
    ISteamUser* user = Steam.SteamUserV023();
    ulong id = Steam.UserGetSteamID(user);
}
```
