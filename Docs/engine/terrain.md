# Terrain

`.wter` terrains are a heightmap, painted layers and holes in one square, described by a small XML document and PNG maps. This page is how the engine holds them and ties them to physics; what a game maker writes is in
[Terrain](../manual/terrain/terrain.md).

## Where things live

| What | Where |
|---|---|
| The document (`TerrainAsset`, `terrain.xsd`, the `AssetFormats.Terrain` row) | `Weft.Content/Terrain` |
| The 16-bit grey PNG codec (`Png16`) and the map naming (`TerrainMaps`) | `Weft.Content/Terrain` |
| The ground in memory (`TerrainData`) | `Weft.Content/Terrain` |
| The `Terrain` component and `TerrainLibrary` (ids, loading, reloading, the `terrain` Luau global) | `Weft.Rendering/Terrain` |
| The static body of a terrain (`TerrainPhysics`) | `Weft.Host` |
| The level selection (`TerrainSelector`), the GPU maps (`GpuTerrain`), the drawing (`SceneRendererTerrain`) | `Weft.Rendering/Terrain`, `Weft.Rendering` |
| The ray tracing tiles and colour map (`TerrainRayTracing`, `SceneRendererTerrainRayTracing`, `terrain_colormap.slang`) | `Weft.Rendering` |
| The brushes, strokes and undo records (`TerrainBrush`, `TerrainStroke`, `TerrainEdit`), heightmap import (`TerrainHeightmaps`) | `Weft.Content/Terrain` |
| The editor's tool (`TerrainTool`, `TerrainRows`, `ViewportPanel`) | `Weft.Editor` |
| The terrain shader (`terrain.slang`, with `forward_common.slang` shared with the mesh forward pass) | `Weft.Rendering/Shaders` |

The data is in `Weft.Content`, with no graphics and no physics, so that tools, tests and the renderer read the same object. `TerrainLibrary` hands out a `uint` id for each `.wter` path (what the component stores, and a scene
saves as the path), keeps a revision that goes up when the file or one of its maps or materials changes, and is what a renderer polls. `TerrainPhysics` lives in `Weft.Host` because `Weft.Physics` does not know content.

## The document

`TerrainAsset.Parse` reads text or cooked (`WXMB`) XML, checks it against `terrain.xsd`, then the rules a schema cannot say: `samples` is a power of two plus one, `minHeight` is below `maxHeight`, a map path is relative and a
PNG, a layer's material is a `.wmat`. Every failure is a `ContentException` that names the file and line. `ToXml` writes it back leaving out attributes that have their default, so a document reads back to the same text.
`AssetFormats.Terrain` is an authored format (the `uid` is in the root element), cooked like the other XML formats, and its `AssetType` is `terrain`, which is what asset pickers and `RegisterAssetType` use.

## TerrainData

`TerrainData` holds the heights as a `ushort[]` (row `z`, column `x` at `z * Samples + x`; 0 is `minHeight`, 65535 is `maxHeight`) and the optional splat and holes maps (`TerrainMap`: RGBA or one channel, any size).
Terrain space is metres from the -x/-z corner, so row 0 is the -z edge. `Load` reads the maps through the virtual file system and names the file in every error (a missing map, a heightmap of the wrong size, a PNG that is
not 16-bit grey and not 8-bit either); `Save` writes only the maps that changed, so a tool that edited the heights does not rewrite the splat map.

- `HeightAt` is bilinear between the four heights around the point and clamps outside the terrain; `NormalAt` is the gradient of that surface. `TerrainLibrary` is what answers "no ground" outside every terrain.
- `Weights` samples each splat map bilinearly (pixel centres half a pixel in, so a 2-pixel map blends across the middle), zeroes the layers the document does not have, and divides by the sum; no weight left means layer 0.
  `LayerAt` is the largest, the lowest layer on a tie.
- `IsHole` reads the holes map at the pixel that holds the point. `IsHoleSample` asks the map at a height sample's own position: that is the question physics asks, because a height field cuts holes a sample at a time.

### The quadtree

A tree of minimum and maximum heights sits over the grid: leaves are 32 by 32 quads that share their border samples (a leaf covers samples `x*32` to `x*32+32` inclusive), each level above joins 2 by 2, up to one root.
`samples - 1` is a power of two of at least 128, so there are at least 4 leaves a side. `NodeBounds` gives a node's box in metres. The tree is what a renderer culls and levels by and what `Raycast` descends.

`SetHeights` copies a rectangle in, recomputes only the leaves that hold one of its samples (both sides of a border) and their ancestors, grows `DirtyHeights` (the rectangle a GPU upload needs; `TakeDirtyHeights` empties it) and
counts a `Revision`. `SetSplat` and `SetHoles` do the same for their maps without a tree.

### Rays

`Raycast` walks the tree front to back, skipping nodes whose box the ray misses or enters after the nearest hit, and tests the two triangles of each cell of the leaves it reaches (Möller-Trumbore, no culling: a ray from
under the ground hits it too). The triangles are the ones Jolt makes of a height field, so the same ray gives the same answer from the tree and from physics (see below); a triangle with a hole sample for a corner does not exist.
The tests compare it with a brute-force test of every triangle over thousands of random rays.

## PNG16

`Png16` encodes and decodes 16-bit greyscale PNG: the encoder picks the best of the five PNG row filters for each row (the one with the smallest sum of absolute differences), and the decoder undoes all five, checks every chunk's
CRC, refuses interlaced and non-grey files, a stream that ends early or has more than the image, and sizes over 16384 a side. Tests decode files written by another encoder (Python's zlib) with each filter type.

## Physics

`TerrainPhysics.Apply` runs once a frame before the physics step. For each `Terrain` component it asks the library for the data and keeps one static body with the entity's position (`PhysicsWorld.AddBodyAt`: a body placed
by position alone, since a terrain ignores rotation and scale). It makes the body again when the asset id, the library's revision, the position, the layer or the physics material changed, and removes it when the component
goes, is disabled, or its file does not load. In-memory edits (`TerrainData.Revision`) do not rebuild it by themselves: a tool calls `Invalidate(entity)` when an edit ends.

`CreateShape` builds `PhysicsShape.HeightField`: heights in metres (the height field's origin is the corner), spacing `CellSize`. Things worth knowing about the Jolt height field:

- A sample at `float.MaxValue` is a hole, and a triangle is dropped if any of its three corners is one. The two corners of the diagonal both have to be non-hole for either triangle of the cell to exist.
- A cell is split from `(x, z)` to `(x+1, z+1)`; the two triangles are `(x,z) (x,z+1) (x+1,z+1)` and `(x,z) (x+1,z+1) (x+1,z)`. `TerrainData.Raycast` uses the same.
- Jolt rounds the number of samples up to a multiple of its block size (2) and pads with no collision, so `2^n + 1` is fine: the extra row and column are holes nobody can reach.
- The height array is a `float[]` made for the call: 8193 by 8193 is 268 MB for a moment.

`SceneCollision` (the editor's copy of the scene for a navigation bake) makes its own `TerrainPhysics`, so a bake sees the ground. `ScriptSession` creates one for the game, hot-reloads a terrain when its `.wter`, a map it names or a
material it uses changes, and installs the `terrain` global.

## Drawing

A terrain is drawn as a **CDLOD** quadtree of square patches: a patch is one instance of a single 32 by 32 quad grid (6144 indices, `Index16`), placed and scaled by a 16-byte node record (`GpuTerrainNode`: origin, level, edge flags),
and the vertex shader reads its height from the heightmap. One `DrawIndexed` per terrain and view draws every patch. A terrain needs no mesh of its own, only its maps.

### GPU data

`GpuTerrain` holds the maps of one `TerrainData`: heights as `R16Unorm` (the data's own `ushort` values, so a sample on the GPU is the sample on the CPU), the splat maps as `RGBA8` (one or two) and the holes as `R8`. Normals are not
stored: the shader takes them from the heights with central differences, a vertex spacing of the patch apart, so the shading follows the level that is drawn. `SceneRenderer` makes a `GpuTerrain` the first frame it sees a `TerrainData` and
frees it (through `frame.Defer`) the first frame no terrain uses it.

Uploads go through a staging buffer, once for a new map and then only for what changed. `TerrainData` counts a revision for each map (`HeightsRevision`, `SplatRevision`, `HolesRevision`) and keeps the last 256 height edits;
`HeightsChangedSince(revision)` answers with the union of the rectangles edited since (empty if none, `null` when the log no longer reaches back that far). `GpuTerrain.Update` copies that rectangle with
`ImageRegion` (which has an offset for this) when it is less than half of the map and re-uploads the whole map otherwise. Metal has no copy to a part of a texture, so `GraphicsDevice.SupportsImageRegionOffsets` is false there
and the whole map is copied; the splat and holes maps are small and always copied whole.

### Selection

`TerrainSelector.Select` runs on the CPU, per terrain and per view (the camera, then each shadow cascade), and writes the nodes to draw. Level 0 is the finest (a 32 quad leaf of the data's quadtree) and the levels double up to the
root. A node is split in four while its level is above 0, the distance from the camera to its box is under `Range(level - 1)` and the box is visible; `Range(level) = RangeScale * NodeSize(level)` with a `RangeScale` of 5. A node's box
is the tree's minimum and maximum heights, so a steep hill is split earlier than a plain. Then a balance pass (a queue) splits any node that has a neighbour more than one level finer, so neighbours differ by at most one level.

Two things hide the seams. The vertex **morphs**: over the last 30% of a level's band (`MorphZone`) a vertex that the parent grid does not have slides in height to the interpolation of its two neighbours, so at the range where
a node is replaced by its parent the two surfaces are the same. And each node carries **edge flags** (per side, whether the neighbour is coarser or finer) so that the vertices along an edge that meets a coarser patch are the
coarser patch's. With a correct selection the flags change nothing; they are what keeps the sides together when the morph ranges and the selection disagree (a test sets ranges twice as long as the selector's and shows a crack
without them). The morph is in height only, so a vertex never slides sideways. A node taller than about 0.7 of its range (a 400 m cliff in a 1 km terrain) can pop by the difference of its two levels' surfaces: the pop is
bounded, not zero.

The cap is `DefaultMaxNodes` (2048) per view. When the selection is over it, `RangeScale` shrinks by 0.8 until it fits; the result is `Capped`, logged once per terrain (`Log.Warn("Terrain", ...)`), and the dev overlay says
"capped". The shadow cascades use the camera view's final `RangeScale`, so the ground in a cascade is the same surface as the camera sees (a different level would shift the shadow's edge by the height difference); they
cull nodes against the cascade's box instead of the camera's frustum.

### Passes

| Pass | What |
|---|---|
| Depth prepass (the first) | `terrainDepthVs` (and `terrainHolesFs` for a terrain with holes). It is in the first prepass so that the **occlusion pyramid** that the second phase of the cluster culling reads has the ground in it: a model behind a hill is culled. |
| Depth prepass 2 | No terrain: the pyramid is built from the first. |
| Shadow cascade N | `terrainShadowVs`; the cascade's depth range includes the corners of each terrain's box (`TerrainMaxLightZ`), so a hill outside the view still casts. |
| Local shadows | `terrainShadowVs` into each tile of a spot or point light's shadow atlas, with the patches that touch the light's sphere (`TerrainCull.ForSphere`, one selection per light, with the camera's ranges). |
| Forward | `terrainForwardVs` and `terrainForwardFs`, after the mesh draws and before the sky. Its pipelines are made on demand, and a second set with `WEFT_RT` for the frames that trace rays. |

The vertex code of the three kinds produces the same positions to the bit (the same height read, the same morph, camera-relative with `cameraPosition = 0`), so the forward pass's ordinary depth test agrees with the prepass's depth. Everything is
camera-relative, like the meshes: the node origins are written as the terrain's offset from the camera in double precision, rounded once to `float`; a terrain 10 000 km from the origin draws like one next to it (a test compares the two
pictures: bit-identical with shadows off; with shadows on the cascades' texel snap is anchored to the world, which moves a few edge pixels by one step of 8 bits).

One record per terrain and view (`GpuTerrainDraw`, 288 bytes, in the frame's upload arena) holds the map indices, the layers, the sizes and the morph; `GpuTerrainPush` (40 bytes) has the pointers to it, to the nodes and to the
view's matrices. `LayoutAndMathTests` pins both sizes and the offsets `terrain.slang` reads.

### Material

`terrain.slang` shades with `forward_common.slang`, the lighting that `forward.slang` ends with now (`shadeForward`: the sun with its cascades, local lights with their shadow tiles, ambient, reflections, ray-traced
shadows), so a terrain is lit exactly like a mesh. What the terrain adds is how it gets the material:

1. The splat maps give 4 or 8 weights. The **four strongest** are kept and renormalized (a fifth layer shows only where it is among the top four).
2. Each of the four layers samples base colour, normal and metallic-roughness at `position / tiling`. The texture indexes come from the layer's `.wmat`, and the `TextureStreamer` is asked for them by `TextureDemand.RequestTerrains`
   (the pixel density is `tiling` against the texture's size, and the distance is that of the nearest point of the terrain's box).
3. The base colours are mixed by the weights; the normals by the **whiteout blend** with the terrain's own normal; roughness and metal by the weights.
4. A hole is a `discard` at its pixel in the depth, shadow and forward passes alike.

The four samples take the same derivatives (the flow is uniform), so the layers' mips are right. The indexes themselves may differ inside a wave, and are used without `NonUniformResourceIndex` (Slang's capability check refuses
it in the entry points the tests compile, and the mesh forward pass is written the same way). On hardware that needs the index marked non-uniform, a wave that crosses two different layers could sample the wrong texture; this has
not been seen on the RTX or on lavapipe, and has not been run on AMD.

### Cost

On an RTX 4080 SUPER (Release, 1920 by 1080, a 1 km terrain with 1025 heights and 91 patches in view, 1024 by 1024 textures with mips, four cascades, frames 300 to 400 after warming the clocks):

| | Selection (CPU, camera and 4 cascades) | Forward | Whole frame (GPU) |
|---|---|---|---|
| Empty scene | | | 0.04 ms |
| 1 layer | 0.24 to 0.4 ms | 0.29 ms | 0.46 ms |
| 4 layers | | 0.92 ms | 1.12 ms (prepass 0.02, cascades 0.007 to 0.055) |
| 8 layers (top 4 of 8) | | 1.08 ms | 1.27 ms |

A cold GPU clock doubles or triples the forward figure, so measure after the first second. The cost is almost all in the forward pass, in the four layers' texture samples.

### Editing

`TerrainStroke` changes a `TerrainData` dab by dab (`SetHeights`, `SetSplat`, `SetHoles`), so the renderer sees each change as a dirty rectangle, and records the 64-sample tiles it touches before and after, deflated when
that is smaller (`TerrainEdit`, the undo step). `TerrainTool` places dabs a quarter radius apart along the drag, picks with `TerrainData.Raycast(..., throughHoles: true)`, and at the end of a stroke puts one command in
the history and calls `TerrainPhysics.Invalidate` once. Unsaved ground is held by `TerrainLibrary` and handed to the next session when playing starts or stops (`Preload`); `TerrainLibrary.Save` remembers a fingerprint of
what it wrote, so the hot reloader does not read the editor's own files back.

## Ray tracing

While a frame traces rays (`PrepareRayTracing`), `TerrainRayTracing` keeps for each `TerrainData` a coarse mesh: every `Step`th sample (2, more past 2049 samples so that there are at most 1024 quads a side), cut into
tiles of 64 by 64 quads with a bottom-level structure each. A tile's vertices are its own (positions from the tile's corner, normals by central differences a step apart, the terrain's UV) and a triangle whose middle is in a
hole is left out. Each tile is an instance of the top-level structure, appended after the meshes' instances, so **no hit shader knows about terrains**: `rtLoadHit` and `rtShade` read a tile like a mesh. Its material is one
per terrain, reading two 512 by 512 images that `terrain_colormap.slang` bakes from the splat maps and each layer's coarsest texture level times its factors (base colour, `RGBA16F`; roughness and metalness, `RGBA8`).
The colour map is baked when the splat maps or layer materials change, and every 64 frames (a streamed layer texture may have arrived).

An edit marks the tiles whose vertices or normals read the changed rectangle (holes have no record of what changed, so each tile keeps a hash of the pixels over it); those are built again, within the frame's triangle
budget (`RayTracingScene`, shared with the meshes: a 1 km terrain takes two frames), and the old structures are freed with the frame. A tile still waiting shows what it was. The copies to the GPU are recorded into the frame,
with no wait. `RayTracingStats` counts `TerrainTiles` and `TerrainBlasBuilt`. A terrain with `NoShadows` carries `INSTANCE_NO_SHADOW`, which gives it a mask bit the shadow rays do not look for.

On an RTX 4080 SUPER (Release, a 1 km terrain of 2049 heights, 256 tiles, 2 million triangles): building everything takes about 65 ms over two frames (most of it on the CPU, making the vertices), the structures take
148 MB (plus about 85 MB of vertex and index buffers), and an edit adds under 1 ms a frame for 1 to 4 tiles.

### Limits

- The ground rays see is coarse: ray-traced shadows can differ from the raster surface by about a step, and a saw-tooth can show along a shadow that grazes a slope. Colour is 512 pixels over the whole terrain.
- A terrain with `NoShadows` still blocks light in the path tracer, and the tiles take memory on every ray tracing frame whether or not anything near is visible.
- No triplanar mapping, and no virtual texturing: layer textures are ordinary streamed textures.
- Metal re-uploads a whole map on an edit (above); the Metal source of `terrain.slang` is compiled by the tests only where the Metal compiler exists.

## Tests

`Weft.Content.Tests` (`TerrainAssetTests`, `Png16Tests`, `TerrainDataTests`, the importer and packer tests), `Weft.Host.Tests` (`TerrainSessionTests`: a ball on a slope, a hole, hot reload, the navigation bake, the Luau
queries), `Weft.Physics.Tests` (`AddBodyAt`, the hole value of a height field) and `Weft.Editor.Tests` (`TerrainEditorTests`). The drawing is tested in `Weft.Rendering.Tests`: `TerrainSelectorTests` compares the selection with a brute-force
twin (every leaf once, balance, morph continuity, culling, the cap) and checks that the vertices of neighbours meet; `TerrainRayTracingTests` (the ray-traced shadow against the shadow maps', a hole, the path tracer and the probes seeing the ground's colour, edits building only their tiles, a spot light's shadow tile), `GpuTerrainTests` renders pictures (a layer at weight 1 and half, a hole, a hill's shadow, a box hidden behind a ridge, a
terrain 10 000 km away, an edit that uploads only its rectangle, the maps freed); `RenderWorldTerrainTests` goes from a `Terrain` component to the picture; `LayoutAndMathTests` and `ShaderCompilationTests` pin the structs and compile the shader.
