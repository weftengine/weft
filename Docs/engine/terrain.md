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

## Tests

`Weft.Content.Tests` (`TerrainAssetTests`, `Png16Tests`, `TerrainDataTests`, the importer and packer tests), `Weft.Host.Tests` (`TerrainSessionTests`: a ball on a slope, a hole, hot reload, the navigation bake, the Luau
queries), `Weft.Physics.Tests` (`AddBodyAt`, the hole value of a height field) and `Weft.Editor.Tests` (`TerrainEditorTests`).
