# Navigation

`Weft.Navigation` bakes navigation meshes from the physics world and answers path queries on them. It sits on `Core`, `Ecs`, `Physics`, `Content`, `Reflection` and the bindings of Recast
(`Weft.Native.Recast`, see [Native libraries](native/native-libraries.md#recast-navigation-weftnativerecast)). What a game maker does with it is in the [Manual](../manual/navigation/navigation.md);
this page is how it works.

## Pieces

| Type | Is |
|---|---|
| `NavMeshVolume`, `NavArea` | The components: a box that has a mesh, and a box that cuts or marks the ground (`Components.cs`). |
| `NavBakeSettings` | A volume's settings with every 0 replaced by what it stands for (`Resolve`), the effective tile size and the check that the box is not too big. |
| `NavMeshBaker` | `Gather` reads the physics world on the main thread, `Bake` turns that into tiles on worker threads. A static class: the editor and tests use it without a session. |
| `NavMeshData` | A baked mesh as a `.wnav` file holds it (`Parse`, `ToBytes`), with the tile cache's layers when the volume is dynamic. Immutable, no native memory. |
| `NavMeshInstance` | The native navmesh and its query object, made from a `NavMeshData`; one for each volume with a mesh. A dynamic one also owns the tile cache and the volume's crowd (`NavCrowd`), and frees them before the mesh. |
| `NavObstacle`, `NavAgent` | The components of [moving obstacles and agents](#obstacles-and-the-tile-cache) (`Components.cs`). |
| `NavCrowd` | A wrapper of one `dtCrowd`: add, update and remove agents, set and reset a target, `Update`, a snapshot of an agent, the corners of its path. |
| `NavigationSystem` | The `[WeftClass]` that scripts see as `navigation`: volumes, bakes in the background, mesh files, queries, the `Baked` signal, and in partial files `.Agents.cs` (crowds), `.Obstacles.cs` (the tile cache) and `.Debug.cs` (`DrawDebug`, `NavDebugOptions`). |

`ScriptSession` makes one `NavigationSystem` (with the game's files and content loader) and calls `Update` in `Progress` **after the physics step and before the ECS world progresses** (agents are placed by the transform system the frame they move, and walk where the bodies they stand on are); it is disposed before the physics world.
Scripts can also make one of their own with `NavigationSystem.create(world, physics)` (the Luau tests do), which has no files.

## The bake

1. **Gather** (main thread). The settings and the volume's centre are taken; `PhysicsWorld.GetBodyTriangles` is called for each static body (and kinematic ones with `IncludeKinematic`) whose bounds touch the box. It
   calls Jolt's `aj_body_get_triangles`, which collects the leaf shapes of the body (compounds, scaled shapes), walks their triangles in blocks and keeps those that touch the box. The body's transform and the box are made
   relative to the volume's centre **before** they become floats: the physics world is double precision, so a volume a million metres from the origin bakes with the precision of one at the origin (a test checks that the mesh bytes
   match). Sensors and dynamic bodies are not asked. The triangles are then sorted by their nine coordinates, so that the order bodies were made in, and the order Jolt lists them in, cannot change the bake. The `NavArea` boxes
   are made relative to the centre too and put in a fixed order. The result, `NavBakeInput`, holds only managed arrays and is not changed afterwards.
2. **Tiles** (worker threads). The box is cut into square tiles (`BakeTileSize` shrinks the requested tile size so the tiles fill the box with the least overshoot: big triangles are not clipped to the box, so the grid
   decides how far a floor's mesh can reach). Each triangle is put in every tile it touches (its XZ bounds, grown by the tile border Recast needs, `ceil(radius / cell) + 3` cells). `Parallel.For` bakes the tiles with
   `nv_bake_tile`, which reads no shared state, up to `NavBakeOptions.MaxThreads` at once (the default is the processors but one, at most 8). A tile with nothing walkable gives no data.
3. **Put together**. The tiles are added to a navmesh in grid order, whichever finished first, and the mesh is serialized (`NVMS`). The same world and settings therefore give the same bytes on any number of threads;
   `Tests/Weft.Navigation.Tests` compares a serial bake with a parallel one and a bake with the bodies made in the opposite order.

Cancellation is checked between tiles (`OperationCanceledException` after the running ones finish); progress is a counter of finished tiles that any thread may read.

### Areas

A walkable area `a` is baked into the polygons' area field, and their query flags are `Walk` plus the bit `1 << a` for areas 1 to 15. A search excludes an area by putting its bit in the filter's exclude flags: this is why
`exclude` only takes 1 to 15 (the flags are 16 bits, and bit 0 is walking). Costs are not baked: they are the filter's, set from the volume's `NavArea` components each frame (the largest if several boxes use the same area) and from
the options of the call. Where `NavArea` boxes overlap the tile bake applies a cut before everything else, then the higher area wins.

### While the game runs

`NavigationSystem.Bake` calls `Gather` on the main thread and then `Task.Run` for `Bake`. The task holds only the gathered input, so the game can go on and the physics world can change. Each `Update` takes a finished task, makes the
new `NavMeshInstance` and swaps it in (the old one is disposed there: nothing queries it from another thread), and emits `Baked`. A new `Bake` of a volume cancels the one that is running. Disposing the system cancels every bake and waits for
the tasks (10 seconds at most) before it frees the native mesh they build on.

A volume with `BakeOnStart` and no mesh file bakes once when the system first sees it (`AutoBake` is false in a session that only edits, so the editor's scene view does not bake anything).

## Agents and crowds

Each `NavMeshInstance` has one `NavCrowd` (a `dtCrowd`), made when the first agent joins: it starts with 64 agents and, when full, is made again with twice as many (up to 1024) and the agents are added again, in the order of their entity ids, from where they stand
(`GrowCrowd`; an order that does not depend on the order agents were made in is what keeps a crowd repeatable). `Update` runs these steps, with the frame's scaled delta:

1. `SyncVolumes`, then finished bakes are swapped in (an agent whose `state.Mesh` is no longer its volume's mesh joins the new crowd where it stands).
2. `SyncObstacles` (below).
3. `UpdateAgents(delta)`: agents are added, updated (parameters from the `NavAgent`: radius and height from the volume when 0, the avoidance preset slot, `NV_AGENT_OBSTACLE_AVOIDANCE` left out for `None`) and removed to match the components; then the crowd runs in steps of at most 1/20 s (at most 0.25 s of
   them in a frame); then each agent's `Transform` is written (the position relative to its parent, `Transform.From(...InLocalOf...)`, only when it changed, so an idle agent writes nothing) and an entity that was moved by more than 1 m since the last write (`Expected`) is placed again instead. `FaceMovement` turns the yaw toward `atan2(vx, vz)` at 720 degrees a second.
   An agent is *arrived* when it is within max(radius, 0.1) m horizontally and moves at most max(0.1, 0.1 times its top speed); the crowd target is reset, `Walk.Arrived` is kept and the `Arrived` signal is emitted after all agents have been written.

A crowd moves its agents on the mesh only, in the volume's own space: the system turns positions to and from world space as the queries do. The avoidance presets are the C API's (slots 0 to 3 for Low, Medium, High, Highest; `None` uses slot 0 with the avoidance flag off), and `AgentOrder` (the entity id) is the one order everything is done in.
**Determinism**: the same world, the same destinations and the same deltas give the same positions bit for bit (a test runs a scenario several times; it caught that Detour's adaptive avoidance read an uninitialised sample when the number of divisions was even, which the C API now avoids, see [Native libraries](native/native-libraries.md#recast-navigation-weftnativerecast)).

A body that is a dynamic rigid body is not driven (a warning, once); a kinematic body is, because the physics world reads its `Transform`.

## Obstacles and the tile cache

A `NavMeshVolume` with `Dynamic` bakes layers instead of finished tiles: `nv_bake_tile_layers` makes the heightfield layers of every tile (at most 3 for each tile; tiles are at most 255 cells), the `.wnav` v2 stores them, and `NavMeshInstance.CreateDynamic` makes the tile cache (1024 obstacles at most), adds the layers and has it build every tile of the mesh
(`nv_tilecache_build_tile`); the first `Update` after a bake does this on the worker thread, since a runtime bake now makes its `NavMeshInstance` there (`BakeResult(Data, Mesh)`) and the game's thread only swaps it in. A mesh that is loaded from a v2 file does the same
at load. Its `Revision` goes up with every obstacle change, so the cached debug triangles and edges are made again.

`SyncObstacles` runs every `Update`, for each dynamic volume with the `NavObstacle` entities inside its box (the centre's XZ and the shape's height): it compares each obstacle's pose with what it handed to the tile cache (the shape, and a position that differs by more than 0.1 m or a yaw by more than 3 degrees) and queues
`ObstacleOp`s: *add*, *move* (remove, then add) and *remove*. Each is submitted to the cache with `nv_tilecache_add_cylinder` or `_add_box` (the shape is extended downward by two cell heights, because an obstacle that stands exactly on the ground would otherwise not cut it) and `nv_tilecache_remove_obstacle`.
Detour's cache holds 64 requests and only takes a new one when its queue of tile updates is empty: an `NV_ERR_FULL` is answered by one `nv_tilecache_update(maxTiles = 1)` and one retry, and what still does not fit stays queued for the next frame (an obstacle table that is full, 1024, is an error in the log
and the obstacle is dropped). Then `nv_tilecache_update(maxTiles = 1)` is called up to **`TilesPerUpdate`** times (4; at least 1; this is for each volume, so two dynamic volumes rebuild up to eight) until the cache says it is up to date; `TilesRebuilt` is the largest number of calls one volume made.
Yaw is the entity's rotation about Y with the same sign convention as `NavArea`'s box (a test checks it with a box turned 45 degrees). A static volume ignores obstacles; one line in the log for each obstacle says so, once.

Queries, crowds and `DrawDebug` all see the rebuilt tiles: the mesh object is the same, tiles in it are replaced, and agents re-plan when the corridor they follow is invalidated (Detour's own check each update).

## Debug drawing

`DrawDebug(DebugDraw draw, NavDebugOptions? options)` adds to the frame's `DebugDraw`: the triangles of the polygons (`GetTriangles`, cached for a mesh revision, coloured by area), the edges (`GetEdges`: border edges white, edges between polygons dim, tile-border *portal* edges yellow), the agents (a cylinder of 16 segments with four verticals, a yellow arrow for the velocity),
the corners of the paths (magenta polylines from `NavCrowd.GetCorners`) and the obstacles (orange). Polygons and edges are lifted by `Lift` (0.05 m) so the floor does not hide them. `NavigationSystem.DebugDraw` is the switch: `WorldView` draws when it is on, and `RuntimeLoop` has the **Navigation** overlay toggle beside *Physics shapes*. `NavDebugOptions.Volumes` (a set of volume entity ids) limits the drawing to those volumes and their agents; the editor uses it for its *Selected* mode.

## In the editor

The editor's pieces are in `Weft.Editor/Editing` (`NavigationBaker`, `NavigationFit`, `NavigationGizmos`) and `Weft.Editor/Inspector/NavigationRows.cs` (the forms, registered in `DrawerTable.CreateDefault`, built like `PhysicsRows`).

**The scratch world.** An editing session runs no physics and no navigation, and adding bodies to the edit world would add `Body` components that are saved and undone. So a bake in the editor gets its collision from `ScriptSession.CopyCollision()` (`Weft.Host/SceneCollision.cs`):
it makes an editing world, loads `World.SaveScene()` into it (the scene as it is now, unsaved changes included), builds a `PhysicsWorld` with the session's physics assets and steps it by 0, and returns a `SceneCollision` that owns them. The bake reads that world with `NavigationSystem.Gather(volume, physics)` on the editor's thread
(the old `Gather(volume)` uses the session's own world) and runs `NavMeshBaker.Bake` on a worker. The copy costs a scene load for each bake, which is small next to the bake; the scratch world has one physics thread and room for the colliders it holds, and is disposed when the bake is gathered.

**`NavigationBaker`** (one for each `EditorProject`, made on first use) keeps a queue of volumes: one bakes at a time, each with its own `CancellationTokenSource`, and `Progress` is read by the form every frame. A bake that is cancelled, or whose session was replaced (`SessionReplacing`, a stage change), is discarded: no file, no change.
When a bake finishes, `Update` (called by `EditorProject.Update`) writes `<scene>.<volume name>.wnav` through `Browser.ResolveWritable`, writes the `.wimp` with a new UID (a `.wnav` has no importer), tells the asset browser with `NoteWritten`, loads the file in the session's `NavigationSystem` (`Load`, or `Reload` when the volume already has it) and sets the `NavMesh` field as one history step,
"Bake navigation mesh". A value that does not change adds no step. `StaleWarning` compares the volume's `NavBakeSettings` with the file's (`NavBakeSettings.Matches`).

**Display.** `EditorApp.Record` calls `NavigationSystem.Refresh()` in edit mode (it syncs the volumes and takes their loaded meshes, without agents or obstacles) and then `NavigationGizmos.DrawMeshes` (which calls `DrawDebug` with the filter of the *Selected* mode) and `DrawAllShapes`. `GizmoSettings.Navigation` (`NavigationGizmoMode`: Off, Selected, All) is bound to
the toolbar's Show list and the Navigation menu, and `EditorPreferences` keeps it under `editor.navigation`. The boxes of a selected entity are drawn by `EditorHelpers` through `NavigationGizmos.DrawShapes`; an area's box is `NavAreaBox.Of` (the same function the baker uses), an obstacle's shape uses `NavObstacle.ResolvedRadius`, `ResolvedHeight` and `ResolvedSize`.

## The `.wnav` file

A `.wnav` is a little-endian binary file: a header, then the navmesh as Recast's serializer writes it (`NVMS`, listed in [Native libraries](native/native-libraries.md#recast-navigation-weftnativerecast)).

| Offset | Content |
|---|---|
| 0 | magic `WNAV` (the bytes `57 4E 41 56`), `u32` version (1 or 2) |
| 8 | `f32` agent radius, agent height, max climb, max slope (degrees), cell size, cell height |
| 32 | `i32` tile size in cells |
| 36 | `f32` x, y, z size of the box |
| 48 | `f64` x, y, z of the centre of the box when it was baked (informational: a mesh is placed on its volume's entity) |
| 72 | `u32` size of the mesh in bytes, then the mesh (`NVMS`); in version 2 the size may be 0 (a dynamic volume's tiles are built from its layers) |
| after the mesh | version 2 only: `u32` number of layers, then for each layer `u32` size and the layer's bytes (what `nv_tilecache_add_layer` takes) |

The header is 76 bytes. `NavMeshData.Parse` throws a `ContentException` that names the file for a wrong magic, a newer version (the engine reads 1 to 2), a short file, a size that does not add up and settings that are not valid numbers;
the mesh itself is checked by Recast's own reader (`nv_navmesh_deserialize`, which verifies everything), so a damaged file fails to load and is logged, and the volume has no mesh.

A static volume still writes version 1 (so older engines read it); a dynamic one writes version 2, which holds the layers only. `NavMeshData.IsDynamic` says which a file is, and a damaged layer list (missing, too short, bytes after the last layer) is a `ContentException` too. `AssetFormats.NavMesh` has version 2.

The format is **`AssetFormKind.Plain`** in `AssetFormats`: a file a person commits, read as it is. It is packed as it is (a cooked export leaves it alone), is found by the UID in its `.wimp` sidecar like a sound's,
and is not a cache under `imported/` (an *imported* kind is made from a source file by an importer, and a `.wnav` has none: a bake makes it). The asset type is `navmesh`; a volume's `NavMesh` field is a number
the system hands out for a path (`Load`), and a scene saves the path (the session registers the asset type).

When a volume is set up with other settings than a file's, the file is still used (a game that has changed a field by accident should not lose its mesh) and a warning, once for each change, says to bake again.

## Queries

`NavMeshInstance` owns one Detour navmesh and one query object (2048 nodes, 256 polygons for a path). A query object is used by one thread at a time, so the system answers on the game's thread. Positions go from the world
to the volume's own space (relative to its centre, in `float`) and the answers come back as double precision positions: a mesh far from the origin keeps its precision. `NearestPoint` filters what Detour returns to the extents box (Detour
returns points beyond the box on a large polygon). Random points draw from a `System.Random` that the system owns (`Seed` replaces it): the session has no shared random generator, so scripts seed the navigation's
own.

## Tests

`Tests/Weft.Navigation.Tests` bakes real physics worlds: a floor with a pillar, dynamic and kinematic bodies, areas that cut and cost, several tiles, serial against parallel bytes, body order, a volume a million metres away, the
`.wnav` round trip and every way it can be wrong, a cooked pack, a session's `BakeOnStart` and `Baked`, agents (a wall to walk round, `arrived` once, stop, destinations off the mesh, head on, 100 agents that grow the crowd past 64, `FaceMovement`, a parented agent, a teleport, removal, a kinematic body), obstacles (a path that goes round and opens again, more than 64 changes, the tile budget, a static volume that ignores them with one log line, `.wnav` v2 and v1), the repeatability of a whole scenario and the counts of what `DrawDebug` draws. `Tests/Weft.Host.Tests/NavigationScriptTests` and `Tests/Luau/navigation.test.luau` run the queries and agents from scripts.
`Tests/Weft.Native.Tests` checks Jolt's triangle export (`aj_body_get_triangles`). `Tests/Weft.Editor.Tests/NavigationEditorTests` covers the editor: a bake writes the file and sets the field as one step (undo and redo), a bake of unsaved edits, cancel, bake all, the stale warning, the refusals, the file names, Fit, the gizmo shapes, the mesh display modes and the forms' rows.
