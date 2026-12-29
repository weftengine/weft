# Navigation

`Weft.Navigation` bakes navigation meshes from Jolt physics geometry and runs pathfinding, crowds, and dynamic obstacles over `Weft.Native.Recast` ([Native libraries](native/native-libraries.md#recast-navigation-weftnativerecast)). For the game-maker guide, see [Navigation](../manual/navigation/navigation.md).

## Architecture

| Type | Responsibility |
|---|---|
| `NavMeshVolume`, `NavArea`, `NavObstacle`, `NavLink`, `NavAgent` | ECS data components (`Components.cs`). |
| `NavBakeSettings` | Resolves zero defaults (`Resolve`), computes effective tile size, validates box bounds. |
| `NavMeshBaker` | Static pipeline: `Gather` (main thread) and `Bake` (worker threads); usable without a session. |
| `NavMeshData` | Immutable managed `.wnav` payload (`Parse`, `ToBytes`), holding static tiles or dynamic tile-cache layers. |
| `NavMeshInstance` | Owns native `NvNavmesh`, `NvQuery`, and (when dynamic) tile cache + `NavCrowd` (disposed before mesh). |
| `NavCrowd` | Managed wrapper around one `dtCrowd` (agent CRUD, targets, `Update`, snapshots, path corners). |
| `NavigationSystem` | `[WeftClass]` exposed as Luau `navigation` (volumes, async bakes, `.wnav` loading, queries, `Baked` signal, `.Agents.cs`, `.Obstacles.cs`, `.Links.cs`, `.Debug.cs`). |

`ScriptSession` creates `NavigationSystem` and calls `Update` **after physics and before ECS world progress** (disposed before `PhysicsWorld`). Standalone scripts may also construct `NavigationSystem.create(world, physics)` without VFS access.

## Baking pipeline

1. **Gather (main thread):** Extracts static (and optional `IncludeKinematic`) triangles intersecting the volume box via `PhysicsWorld.GetBodyTriangles` -> `aj_body_get_triangles` (sensors/dynamic bodies skipped). Converts poses and `NavArea` boxes relative to the volume's `Double3` center *before* casting to `float` (preserving precision millions of meters from origin), then canonically sorts triangles and areas into an immutable `NavBakeInput`.
2. **Tile bake (worker threads):** `BakeTileSize` tightens tile dimensions to minimize box overshoot. Triangles bin into overlapping tiles grown by Recast's border (`ceil(radius / cell) + 3` cells). `Parallel.For` runs lock-free `nv_bake_tile` across up to `NavBakeOptions.MaxThreads` (default `min(cores - 1, 8)`). Cancellation checks between tiles; atomic progress counter updates per tile.
3. **Assembly:** Tiles insert in grid order and serialize as `NVMS`, yielding bit-identical output regardless of thread count or body creation order.

- **Areas & costs:** Walkable area `a` stores query flags `Walk | (1 << a)` for `a` in `1..15` (16-bit flag mask, hence `exclude` supports 1–15). Overlapping `NavArea` boxes apply cuts (area 0) first, then highest area wins. Costs are dynamic per-frame filter values (max across boxes sharing an area), not baked.
- **Runtime async bakes:** `NavigationSystem.Bake` gathers on the main thread and runs `Bake` (and dynamic `NavMeshInstance` creation) on `Task.Run`. `Update` swaps completed instances in, disposes old ones, and emits `Baked`. Re-baking cancels in-flight work; disposal cancels and waits up to 10 s. `BakeOnStart` triggers automatically unless `AutoBake` is false (edit mode).

## Agents and crowds

Each `NavMeshInstance` lazily creates a `NavCrowd` starting at 64 agents and doubling up to 1024 (`GrowCrowd`), re-adding agents in entity-ID order (`AgentOrder`) for bit-level determinism. Each `Update(delta)` runs:

1. `SyncVolumes` and swap completed bakes (relocating agents onto the new crowd).
2. `SyncObstacles` (dynamic volumes).
3. `UpdateAgents(delta)`: reconciles `NavAgent` additions/edits/removals (resolving 0 radius/height from the volume; slots 0–3 map Low..Highest, `None` clears `NV_AGENT_OBSTACLE_AVOIDANCE`), steps the crowd (`<= 1/20 s` substeps, capped at `0.25 s`/frame), and writes changed local `Transform`s.

- **Teleports & arrival:** Entities moved >1 m externally since last write (`Expected`) warp on the crowd. `FaceMovement` slews yaw toward `atan2(vx, vz)` at 720°/s. Arrival triggers when horizontal distance `<= max(radius, 0.1)` m and speed `<= max(0.1, 0.1 * maxSpeed)`, resetting the target and emitting `Arrived` after all writes.
- **Physics interaction:** Dynamic rigidbodies are skipped (logged once); kinematic bodies are driven via `Transform`.

## Obstacles and the tile cache

Dynamic volumes (`NavMeshVolume.Dynamic`) bake tile heightfield layers (`nv_bake_tile_layers`, max 3 layers/tile, max 255 cells/tile) into `.wnav` v2. `NavMeshInstance.CreateDynamic` builds a tile cache (max 1024 obstacles) on the bake worker or load thread; obstacle rebuilds increment `Revision` to invalidate debug caches.

- **`SyncObstacles`:** Tracks `NavObstacle` poses inside each dynamic volume (dirty threshold: >0.1 m position or >3° yaw) and queues add/move (remove+add)/remove `ObstacleOp`s. Shapes extend downward by two cell heights to ensure floor cutting; yaw matches `NavArea`'s Y-rotation convention. Static volumes ignore obstacles (logged once per obstacle).
- **Queue & budget:** Detour caps pending requests at 64 (`NV_ERR_FULL` triggers one `nv_tilecache_update(1)` retry, deferring overflow to next frame; exceeding 1024 obstacles logs an error and drops). Each update executes up to `TilesPerUpdate` (default 4, min 1) `nv_tilecache_update(1)` calls per dynamic volume (`TilesRebuilt` records the max). Rebuilt tiles replace in place; active crowd agents automatically re-plan invalidated corridors.

## Links

`NavLink`s are Detour off-mesh connections that are put into the live mesh, never into a file: a bake knows nothing of them, and links work on static and dynamic volumes alike.

- **`nv_navmesh_set_links`:** Takes the whole set, finds what changed by ID, and puts only the tiles with an end of a changed link in again (`Weave`: the ground is copied, and what Detour's builder adds for connections is added). The tile cache's build callback gives a rebuilt tile the same links. `nv_navmesh_serialize` and `nv_navmesh_poly_count` leave links out, and the same mesh is always the same bytes.
- **`SyncLinks`:** Each `Update` (and `Refresh`, in the editor) resolves both ends and snaps them to the mesh. `WhyNotConnected` says what is wrong with a link that has no ground at an end or reaches past the next tile (Detour connects neighbours only).
- **Crossing:** `Native/recast/patches/0004-connections-by-the-host.patch` makes the crowd hold an agent at a connection until the host ends it, in place of Detour's fixed animation. `UpdateAgents` moves it (`NavLink.PointOn`) with `nv_crowd_place_on_link` and `nv_crowd_leave_link`. A crossing outlives its link, a crowd that grows and a mesh that is replaced. `LinkStarted` and `LinkEnded` are emitted after all writes.
- **Costs:** A link's area takes part in the per-frame area costs with the `NavArea`s, for areas `>= 2`.

## Queries and debug drawing

- **Queries:** Single-threaded per `NavMeshInstance` (2048 nodes, 256 path polys), converting world `Double3` <-> volume-local `float3`. `NearestPoint` clamps Detour hits to the requested extents box. Random queries use the system's owned `System.Random` (`Seed`).
- **`DrawDebug(draw, options)`:** Renders area-colored polygons (cached by revision), edges (white border, dim internal, yellow tile portals) lifted by `Lift` (`0.05` m), 16-segment agent cylinders + velocity arrows, magenta path corners (`NavCrowd.GetCorners`), and orange obstacles. Controlled by `NavigationSystem.DebugDraw` (`WorldView` and `RuntimeLoop`'s **Navigation** toggle) and `NavDebugOptions.Volumes`.

## In the editor

Editor integration lives in `Weft.Editor/Editing` (`NavigationBaker`, `NavigationFit`, `NavigationGizmos`) and `Weft.Editor/Inspector/NavigationRows.cs`:

- **Scratch collision (`ScriptSession.CopyCollision`):** Because edit mode runs neither physics nor navigation, baking clones `World.SaveScene()` (including unsaved edits) into a temporary single-threaded `SceneCollision` physics world, steps by 0, runs `NavigationSystem.Gather(volume, physics)` on the main thread, disposes the scratch world, and bakes asynchronously.
- **`NavigationBaker`:** Serializes per-project bake requests with per-job cancellation and progress polling (discarding results on cancel or `SessionReplacing`). On completion, writes `<scene>.<volume>.wnav` + `.wimp` (new UID, `NoteWritten`), loads/reloads into `NavigationSystem`, and sets `NavMesh` as one undo step (`StaleWarning` checks `NavBakeSettings.Matches`).
- **Viewport display:** `EditorApp.Record` calls `NavigationSystem.Refresh()` and renders meshes/shapes per `GizmoSettings.Navigation` (`Off`/`Selected`/`All`, saved under `editor.navigation`).

## The `.wnav` file

Little-endian binary file (`AssetFormats.NavMesh`, `AssetFormKind.Plain`—committed directly, packed verbatim, indexed via `.wimp` UID, asset type `navmesh`):

| Offset | Field |
|---|---|
| 0 | Magic `WNAV` (`57 4E 41 56`), `u32` version (`1` static, `2` dynamic) |
| 8 | `6 * f32`: agent radius, height, max climb, max slope (deg), cell size, cell height |
| 32 | `i32` tile size (cells) |
| 36 | `3 * f32` box extents `(x, y, z)` |
| 48 | `3 * f64` bake center `(x, y, z)` (informational; placed on volume entity at runtime) |
| 72 | `u32` mesh byte length + `NVMS` payload ([Recast](native/native-libraries.md#recast-navigation-weftnativerecast)); may be `0` in v2 |
| After mesh | *(v2 only)* `u32` layer count, then `count * (u32 size, layer bytes)` for `nv_tilecache_add_layer` |

`NavMeshData.Parse` validates magic, version (`1..2`), lengths, finite settings, and layer framing (`ContentException` on error); `nv_navmesh_deserialize` and `nv_tilecache_add_layer` validate the contents (every index, count, coordinate and cell connection: Detour uses them unchecked, and the file may be a mod's) and refuse the file with `NV_ERR_DATA`. Off-mesh connections are refused: no bake makes them, and links are put in at run time. Static volumes still write v1; mismatched volume settings log a warning once and still load the file.

## Tests

`Tests/Weft.Navigation.Tests` (baking, determinism, precision at 1e6 m, `.wnav` v1/v2, crowds, dynamic obstacles, links, `DrawDebug`), `Tests/Weft.Host.Tests/NavigationScriptTests`, `Tests/Luau/navigation.test.luau`, `Tests/Weft.Native.Tests` (`aj_body_get_triangles`), and `Tests/Weft.Editor.Tests/NavigationEditorTests`.
