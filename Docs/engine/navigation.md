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
| `NavMeshData` | A baked mesh as a `.wnav` file holds it (`Parse`, `ToBytes`). Immutable, no native memory. |
| `NavMeshInstance` | The native navmesh and its query object, made from a `NavMeshData`; one for each volume with a mesh. |
| `NavigationSystem` | The `[WeftClass]` that scripts see as `navigation`: volumes, bakes in the background, mesh files, queries, the `Baked` signal. |

`ScriptSession` makes one `NavigationSystem` (with the game's files and content loader) and calls `Update` after the physics world and the ECS world have progressed in `Progress`; it is disposed before the physics world.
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

## The `.wnav` file

A `.wnav` is a little-endian binary file: a header, then the navmesh as Recast's serializer writes it (`NVMS`, listed in [Native libraries](native/native-libraries.md#recast-navigation-weftnativerecast)).

| Offset | Content |
|---|---|
| 0 | magic `WNAV` (the bytes `57 4E 41 56`), `u32` version (1) |
| 8 | `f32` agent radius, agent height, max climb, max slope (degrees), cell size, cell height |
| 32 | `i32` tile size in cells |
| 36 | `f32` x, y, z size of the box |
| 48 | `f64` x, y, z of the centre of the box when it was baked (informational: a mesh is placed on its volume's entity) |
| 72 | `u32` size of the mesh in bytes, then the mesh (`NVMS`) |

The header is 76 bytes. `NavMeshData.Parse` throws a `ContentException` that names the file for a wrong magic, a newer version, a short file, a size that does not add up and settings that are not valid numbers;
the mesh itself is checked by Recast's own reader (`nv_navmesh_deserialize`, which verifies everything), so a damaged file fails to load and is logged, and the volume has no mesh.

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
`.wnav` round trip and every way it can be wrong, a cooked pack, a session's `BakeOnStart` and `Baked`. `Tests/Weft.Host.Tests/NavigationScriptTests` and `Tests/Luau/navigation.test.luau` run the queries from scripts.
`Tests/Weft.Native.Tests` checks Jolt's triangle export (`aj_body_get_triangles`).
