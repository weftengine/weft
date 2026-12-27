# Terrain

`.wter` terrains store a heightmap, splat layers, and holes as an XML descriptor paired with PNG maps, rendered via CDLOD and backed by Jolt height fields. For the game-maker guide, see [Terrain](../manual/terrain/terrain.md).

## Architecture

| Subsystem | Types / Files | Assembly |
|---|---|---|
| Asset & codec | `TerrainAsset`, `terrain.xsd`, `AssetFormats.Terrain`, `Png16`, `TerrainMaps` | `Weft.Content/Terrain` |
| CPU data & editing | `TerrainData`, `TerrainBrush`, `TerrainStroke`, `TerrainEdit`, `TerrainHeightmaps` | `Weft.Content/Terrain` |
| Runtime library & ECS | `Terrain` component, `TerrainLibrary` (Luau `terrain` global, revisions) | `Weft.Rendering/Terrain` |
| Physics bridge | `TerrainPhysics` (kept out of `Weft.Physics` to avoid content dependency) | `Weft.Host` |
| CDLOD & shading | `TerrainSelector`, `GpuTerrain`, `SceneRendererTerrain`, `terrain.slang` | `Weft.Rendering` |
| Ray tracing | `TerrainRayTracing`, `SceneRendererTerrainRayTracing`, `terrain_colormap.slang` | `Weft.Rendering` |
| Editor | `TerrainTool`, `TerrainRows`, `ViewportPanel` | `Weft.Editor` |

`TerrainData` has no graphics or physics dependencies so tools, tests, and runtime share one representation. `TerrainLibrary` assigns `uint` IDs per `.wter` path and increments a revision (`RevisionOf`) whenever the asset or its maps change. A changed layer material only moves `MaterialsRevisionOf`: the ground, its GPU textures and its physics body stay. `Save` writes the maps before the document that names them.

## Asset format and `TerrainData`

- **Document (`TerrainAsset`):** `Parse` reads text or cooked (`WXMB`) XML, validates `terrain.xsd` plus semantic rules (`samples == 2^n + 1`, `minHeight < maxHeight`, relative PNG paths, `.wmat` layer materials), throwing `ContentException` with file/line. `ToXml` omits default attributes; `AssetType` is `terrain`.
- **Memory layout (`TerrainData`):** Heights are `ushort[Samples * Samples]` (`z * Samples + x`, row 0 at `-z`, mapping `0..65535` to `[minHeight, maxHeight]`), with optional RGBA/R8 `TerrainMap` splat and hole maps. `Save` writes only modified maps.
- **Sampling:** `HeightAt` (bilinear, clamped) and `NormalAt` (surface gradient); `TerrainLibrary` reports "no ground" outside bounds. `Weights` samples splats bilinearly at half-pixel centers, zeroes unused layers, and renormalizes (fallback layer 0); `LayerAt` picks the max weight (lowest index on tie). `IsHole` samples by pixel; `IsHoleSample` samples at height vertices for physics.
- **Min/max quadtree:** Leaves span 32×32 quads sharing border samples (`samples - 1 >= 128` power of two -> `>= 4` leaves/side), merged 2×2 to the root. `SetHeights` recomputes touched leaves/ancestors, grows `DirtyHeights`, and increments `Revision`.
- **CPU `Raycast`:** Front-to-back quadtree traversal + double-sided Möller-Trumbore against the same cell triangulation as Jolt, skipping triangles with any hole corner.
- **`Png16`:** Custom 16-bit greyscale PNG codec choosing minimum-SAD row filters on encode and validating CRCs, non-interlaced greyscale format, stream completeness, and dimensions `<= 16384` on decode.

## Physics

`TerrainPhysics.Apply` runs once per frame before stepping, maintaining one static body per `Terrain` via `PhysicsWorld.AddBodyAt` (position only; rotation/scale ignored). Rebuilds occur on asset ID, library revision, position, layer, or material changes; interactive editors call `Invalidate(entity)` when a stroke ends. `SceneCollision` instantiates its own `TerrainPhysics` for navigation bakes.

Jolt `PhysicsShape.HeightField` invariants:

- **Holes:** Encoded as `float.MaxValue`; any triangle with a hole corner is omitted (both diagonal endpoints must be solid for either cell triangle to exist).
- **Triangulation:** Each cell splits along `(x, z)` -> `(x+1, z+1)` into `(x,z)-(x,z+1)-(x+1,z+1)` and `(x,z)-(x+1,z+1)-(x+1,z)`, matching `TerrainData.Raycast`.
- **Padding & memory:** Jolt pads `2^n + 1` up to block size 2 with unreachable hole borders. Creation allocates a transient `float[]` (~268 MB briefly for `8193×8193`).

## Rendering (CDLOD)

Every terrain renders as instanced 32×32 quad patches (`6144` `Index16` indices) driven by 16-byte `GpuTerrainNode` records (`origin`, `level`, `edgeFlags`)—one `DrawIndexed` per terrain and view, with vertex heights fetched from the heightmap.

### GPU maps and incremental uploads

- `GpuTerrain` stores heights (`R16Unorm`), 1–2 splat maps (`RGBA8`), and holes (`R8`). Normals are computed in-shader via central differences at the active patch vertex spacing. Created lazily by `SceneRenderer` and freed via `frame.Defer` when unused.
- `TerrainData` tracks per-map revisions (`HeightsRevision`, `SplatRevision`, `HolesRevision`) and a 256-entry height-edit log (`HeightsChangedSince`). `GpuTerrain.Update` copies only the dirty `ImageRegion` when under half the map; Metal (`SupportsImageRegionOffsets == false`) and small splat/hole maps re-upload whole.

### Patch selection and seam prevention

- `TerrainSelector.Select` traverses the quadtree per terrain and view (camera + each shadow cascade), splitting nodes while `level > 0`, visible, and distance to `[minY, maxY]` box `< Range(level - 1)` where `Range(level) = RangeScale * NodeSize(level)` (`RangeScale = 5`). A queued balance pass enforces a max 1-level difference between neighbors.
- **Vertex morphing:** Over the outer 30% (`MorphZone`) of each level band, odd vertices interpolate vertically toward neighboring parent vertices (height-only, zero lateral slide). Steep cliffs taller than `~0.7 * range` have a bounded pop.
- **Edge flags:** Per-side flags snap boundary vertices to coarser neighbors, preventing cracks if selection and morph ranges diverge.
- **Caps & cascades:** Exceeding `DefaultMaxNodes` (`2048`) shrinks `RangeScale` by `0.8x` until it fits (logs once, flags `Capped` in dev overlay). Shadow cascades reuse the camera's final `RangeScale` and cull against cascade boxes so shadow surfaces match the camera.

### Passes and shading

| Pass | Shaders & role |
|---|---|
| Depth prepass 1 | `terrainDepthVs` (+ `terrainHolesFs` if holes). Populates the occlusion pyramid for cluster culling phase 2. |
| Depth prepass 2 | Skipped (pyramid already built). |
| Shadow cascades | `terrainShadowVs`; cascade Z range expands to terrain corners (`TerrainMaxLightZ`) so off-screen hills cast shadows. |
| Local shadows | `terrainShadowVs` per spot/point atlas tile using `TerrainCull.ForSphere`. |
| Forward | `terrainForwardVs`/`terrainForwardFs` (plus `WEFT_RT` variant), after meshes and before sky. |

- **Precision & buffers:** All passes share identical camera-relative vertex math (`Double3` offset rounded once to `float`; accurate at 10,000 km). Per-view `GpuTerrainDraw` (288 B) lives in the frame upload arena; `GpuTerrainPush` (40 B) passes pointers.
- **Material (`terrain.slang`):** Reuses `forward_common.slang` (`shadeForward`). Keeps and renormalizes the **top 4** splat weights (of 4 or 8), samples base color/normal/metallic-roughness at `position / tiling` (streamed via `TextureDemand.RequestTerrains`), mixes normals via **whiteout blend**, and `discard`s hole pixels across depth, shadow, and forward passes. Texture indices are marked `NonUniformResourceIndex`: the pixels of a wave sample different layers.

### GPU cost (RTX 4080 SUPER, 1080p, 1 km / 1025², 91 patches, 4 cascades, warm clocks)

| Config | CPU selection (cam + 4 cascades) | Forward GPU | Full frame GPU |
|---|---|---|---|
| Empty scene | — | — | 0.04 ms |
| 1 layer | 0.24–0.40 ms | 0.29 ms | 0.46 ms |
| 4 layers | — | 0.92 ms | 1.12 ms (prepass 0.02, cascades 0.007–0.055) |
| 8 layers (top 4) | — | 1.08 ms | 1.27 ms |

### Editing

`TerrainStroke` applies brush dabs (`SetHeights`/`SetSplat`/`SetHoles`) and snapshots deflated 64-sample undo tiles into `TerrainEdit`. `TerrainTool` spaces dabs at `0.25 * radius`, raycasts with `throughHoles: true`, commits one undo command, and calls `TerrainPhysics.Invalidate` on stroke end. `TerrainLibrary` transfers unsaved edits across Play/Stop (`Preload`) and fingerprints saves to suppress redundant hot reloads.

## Ray tracing

During `PrepareRayTracing`, `TerrainRayTracing` builds a coarse triangle mesh per `TerrainData` (stride `Step >= 2`, capped at `<= 1024` quads/side), partitioned into 64×64-quad BLAS tiles (omitting triangles centered in holes). Tiles append as regular TLAS instances so `rtLoadHit`/`rtShade` need no terrain-specific shaders.

- **Baked material:** `terrain_colormap.slang` bakes one 512×512 base-color (`RGBA16F`) and roughness/metalness (`RGBA8`) pair per terrain from splats and coarsest layer mips; rebakes on splat/material change and every 64 frames for newly streamed mips.
- **Updates & cost:** Edits rebuild only touched tiles (hole edits detected by per-tile pixel hash) within the shared `RayTracingScene` triangle budget, recorded without GPU stalls (`RayTracingStats.TerrainTiles`/`TerrainBlasBuilt`). `NoShadows` sets `INSTANCE_NO_SHADOW`. On RTX 4080 SUPER (`2049²`, 256 tiles, 2M tris): initial build ~65 ms over 2 frames, ~148 MB AS + ~85 MB buffers, edits <1 ms/frame (1–4 tiles).
- **Limits:** Ray-traced shadows use the coarse mesh (grazing saw-tooth possible) and 512×512 color; `NoShadows` still blocks path-traced light; tiles stay allocated on all RT frames regardless of visibility; no triplanar mapping or virtual texturing; Metal full-uploads edited maps.

## Tests

`Tests/Weft.Content.Tests` (`TerrainAssetTests`, `Png16Tests`, `TerrainDataTests`), `Tests/Weft.Host.Tests/TerrainSessionTests`, `Tests/Weft.Physics.Tests`, `Tests/Weft.Editor.Tests/TerrainEditorTests`, and `Tests/Weft.Rendering.Tests` (`TerrainSelectorTests`, `GpuTerrainTests`, `RenderWorldTerrainTests`, `LayoutAndMathTests`), `Tests/Weft.Rendering.RayTracing.Tests` (`TerrainRayTracingTests`) and `Tests/Weft.Rendering.Shaders.Tests` (`ShaderCompilationTests`).
