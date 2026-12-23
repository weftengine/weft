# Navigation

A **navigation mesh** (navmesh) is the map an agent walks on: the places a character of a size can stand, joined into polygons that a path search runs over. `Weft.Navigation` builds one from the **static collision of
the physics world**, so the ground, walls and props that things collide with are also what a character walks on and round. Scripts see the system as the global `navigation`.

The mesh is made by Recast and searched by Detour (see [Native libraries](../../engine/native/native-libraries.md#recast-navigation-weftnativerecast)); how a bake runs is in
[Navigation (engine)](../../engine/navigation.md).

## A navigation volume

A **`NavMeshVolume`** is a box of the world that has a navmesh. Put the component on an entity (the box is centred on it) and the volume covers what is inside. Every field has a usual value, which is what 0 stands for, so a
volume you only give a `Size` is a valid one.

| Field | Meaning |
|---|---|
| `Size` | The box in metres along the world's axes (the entity's rotation and scale are ignored). A side of 0 is the usual 20 by 10 by 20. At most 4 km a side. |
| `AgentRadius` | The radius of the agents, in metres: the mesh keeps this far from walls and ledges. 0 is 0.4. |
| `AgentHeight` | The height of the agents: ground with less room above it is not walkable. 0 is 1.8. |
| `MaxClimb` | The highest step an agent climbs (stairs, kerbs). 0 is 0.4. |
| `MaxSlope` | The steepest slope an agent walks, in degrees (up to 89). 0 is 45. |
| `CellSize` | The size of a voxel on the ground: smaller is more exact, slower to bake and bigger. 0 is half the radius; kept between 0.05 and 1. |
| `CellHeight` | The height of a voxel. 0 is half the cell size. |
| `TileSize` | The size of a tile in cells (8 to 255). The mesh is baked in tiles, on several threads at once. 0 is 64. |
| `NavMesh` | The baked mesh, a [`.wnav` file](#the-mesh-file). 0 is none. |
| `BakeOnStart` | Bake the mesh when the game starts (or the volume appears) if the volume has no `NavMesh`. |
| `Disabled` | The volume has no mesh and no query uses it. |

**One volume is one mesh with one agent size.** A game with people and trucks puts two volumes over the same place, one with a radius of 0.4 and one with a radius of 1.5, and asks the one that fits
(`volume` in the queries below). Volumes may overlap; a query without a volume uses the first volume (the one whose entity was made first) that has a mesh and holds the start point.

The mesh is placed relative to the volume's entity: if the entity moves, the mesh moves with it, queries answer in world coordinates, and nothing is baked again.

A scene file that has a volume:

```xml
<Entity id="3" name="nav">
  <Transform Position="0 3 0" Rotation="0 0 0 1" Scale="1 1 1"/>
  <NavMeshVolume Size="24 8 24" AgentRadius="0.5" BakeOnStart="true"/>
</Entity>
```

## What is baked

A bake reads the physics world inside the box:

- **Static bodies** are ground and walls: a `Collider` with no `Rigidbody`, or a body a script made with `motion = "static"`. Boxes, spheres, capsules, convex hulls, meshes, height fields and compounds all count.
- **Dynamic bodies** (crates, ragdolls) are not: they move, so a mesh made round them would be wrong in a moment. **Kinematic bodies** (doors, lifts) are left out too, unless `navigation.include_kinematic` is true; then they count where they
  are when the bake reads them.
- **Sensors** (triggers) are ignored.
- Ground has to face up: a triangle whose normal is within `MaxSlope` of straight up is walkable, the rest is wall.

The same world and settings always give the same mesh, whatever order the bodies were made in and however many threads the bake used.

The mesh may reach past the box (by less than a tile) where a big triangle, such as a floor, crosses its edge: the box says what is read, it does not trim the ground to its edge.

### Areas

A **`NavArea`** is a box that changes the ground inside it when a volume is baked (the box is centred on its entity and turned by its yaw; its scale multiplies `Size`; it counts for the volumes that contain its centre).

| Field | Meaning |
|---|---|
| `Size` | The box in metres. A side of 0 is 4. |
| `Area` | 0 **cuts a hole**: nothing there is walkable and the agent keeps its radius from it, like a wall (a pool, a closed-off yard). 1 to 63 mark ground as that area; plain ground is area 1. |
| `Cost` | What walking through this area costs, as a multiple of the distance (2 is as bad as twice the way). 0 is 1. |

Where boxes overlap, a cut wins, then the higher area. A change to an area shows after the volume is baked again. Costs are read when a query runs, so they are the current ones; the *area numbers* are what the bake kept.

A path search prefers cheap ground (`Cost` below the others) and goes round dear ground when the way round is not longer than the cost. A game that wants a different cost for one search passes `costs` in the options (below).

## Baking while the game runs

A volume with **`BakeOnStart`** and no `NavMesh` bakes when the session starts. The bake runs on worker threads, the game goes on, and a volume has no mesh until it is done:

```lua
local nav = world:lookup("nav")                       -- the entity with the NavMeshVolume
navigation.baked:connect(function(volume)
	print("mesh of", volume, "is ready")              -- emitted on the frame the bake is swapped in
end)
```

A script can bake any volume whenever the world has changed, with **`navigation:bake(volume)`**: the old mesh (if there is one) stays in use until the new one replaces it, and a bake that is running is cancelled and started again.

```lua
task.spawn(function()
	navigation:bake(nav)                              -- after the first frame that saw the volume
	while not navigation:is_ready(nav) do
		print(navigation:bake_progress(nav), navigation:is_baking(nav))
		task.wait(0.1)
	end
end)
```

A bake of a big volume at a small cell size takes seconds on several cores and a lot of memory: a volume that would need more than 16384 tiles is refused with a message that says how to make it smaller. Bake at a coarser
`CellSize` for a level that is made as the game runs, and use a baked file (below) for one that does not change.

Scenes opened for editing bake nothing by themselves: `BakeOnStart` works in Play and in the game.

## The mesh file

A baked mesh is a **`.wnav`** file (a binary format, see [File formats](../assets/formats.md)): it holds the settings it was baked with and the mesh. A volume's `NavMesh` field names it, as a path in the scene file:

```xml
<NavMeshVolume Size="24 8 24" NavMesh="mod://core/nav/level.wnav"/>
```

A game that has a file loads it with no bake: the volume has its mesh in the first frame, and the physics world is not read. Scripts can load one with `navigation:load("mod://core/nav/level.wnav")`, which returns the number a
volume's `NavMesh` holds. If the volume's settings no longer say what the file was baked with (the agent's radius was changed, say), the file is still used and the log tells you to bake it again.

## The queries

Every query takes positions in the world and answers in the world. `volume` is the entity of a `NavMeshVolume`; leave it out (or pass `nil`) to let the system pick the first volume with a mesh that holds the start point.

| Call | Does |
|---|---|
| `navigation:find_path(from, to, volume, options)` | Returns `path, partial`. `path` is the shortest walk as a list of the points where it turns, the first being the start moved onto the mesh; `partial` is true when `to` cannot be reached and the path leads to the nearest point that can. The list is empty when there is no path. |
| `navigation:nearest_point(position, extents, volume)` | The point of the mesh nearest to a position, or `nil` when there is none within `extents` (half sizes; the default is `Vector3(2, 4, 2)`, and `navigation.query_extents` changes it). |
| `navigation:raycast(from, to, volume)` | Walks the straight line along the mesh. Returns `hit, position, normal`: `hit` is true when the line leaves the mesh (a wall, an edge) before `to`, with the point and the horizontal normal there. A start that is not on the mesh is a hit at the start. |
| `navigation:random_point(center, radius, volume)` | A random point of the mesh; with a `center` and a `radius` above 0, one within that radius that can be walked to from the centre. `nil` when there is none. |
| `navigation:is_reachable(from, to, volume, options)` | Whether a walkable path leads from one point to the other. |
| `navigation:seed(n)` | Makes the random points repeat: the same seed and the same queries in the same order give the same points. Without it each run draws from a seed of its own. |
| `navigation:is_ready(volume)`, `is_baking(volume)`, `bake_progress(volume)` | The state of a volume's mesh and bake. |
| `navigation:bake(volume)`, `navigation:load(path)` | Described above. |

```lua
local from, to = Vector3(-8, 0, 0), Vector3(8, 0, 0)

local path, partial = navigation:find_path(from, to)
if #path > 0 then
	for i = 2, #path do
		debug_draw.line(path[i - 1], path[i], Vector3(0, 1, 0))
	end
	if partial then print("as near as it gets") end
end

local ground = navigation:nearest_point(Vector3(3, 1.2, 3))          -- onto the mesh, or nil
local hit, where, normal = navigation:raycast(from, to)              -- is there a wall in the way?
local spot = navigation:random_point(Vector3(0, 0, 0), 10)            -- somewhere to wander to
if navigation:is_reachable(from, to) then print("can walk there") end

navigation:seed(42)                                                   -- the same wander points every run
```

### Options

`find_path` and `is_reachable` take a table of options (the third argument, `volume`, is `nil` to use any):

```lua
-- Area 2 (water) costs three times the distance of the ground, and area 3 (a fence) is not walked at all.
local path = navigation:find_path(from, to, nil, { costs = { 1, 3 }, exclude = { 3 } })
```

- `costs` is a list: its n-th number is what area n costs in this search (a multiple of the distance). A number that is 0 (or not above 0) keeps the cost that the volume's `NavArea` components gave that area.
- `exclude` is a list of areas (1 to 15) that the path must not enter. Another number is an error.

## Limits

- Areas **1 to 15** can be excluded from a search; the areas up to 63 can be given a different cost.
- The mesh is made from static collision: nothing that moves carves it while the game runs. To change it, bake the volume again.
- A volume is at most 4 km on a side, and needs at most 16384 tiles.
- Queries are answered on the thread that runs the game. A search looks through at most 2048 nodes and a path crosses at most 256 polygons: a path that would need more is cut short and reported as `partial`.
- A query that is not near a mesh (further than `extents` from it) answers with nothing: an empty path, `nil`, false.
- A point is put on the mesh only if the mesh is within `extents` of it, so a point high in the air, or far beside the walkable ground, is "not on the mesh".
