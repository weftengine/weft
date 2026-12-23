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
| `Dynamic` | The mesh can be carved by [`NavObstacle`](#moving-obstacles) components while the game runs. The baked file is a bigger one (version 2, see [The mesh file](#the-mesh-file)). |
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

A baked mesh is a **`.wnav`** file (a binary format, see [File formats](../assets/formats.md)): it holds the settings it was baked with and the mesh; a dynamic volume's file (version 2) also holds the tile layers that obstacles are carved from. A version 1 file, from a static volume, loads as before; a game that has one for a volume that is now `Dynamic` bakes it again. A volume's `NavMesh` field names it, as a path in the scene file:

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

## Agents

A **`NavAgent`** is an entity that walks by itself. Put it on an entity that stands on the mesh of a volume (its position is its **feet**), and tell it where to go from a script: the navigation system moves the entity and writes its `Transform` every frame
(in the entity's parent space, so an agent under a moving parent still ends up where the mesh says; a script that moves the entity by more than a metre puts the agent there instead: it is placed again, it does not walk). An agent joins the crowd of the first volume that has a mesh and holds it; one
that is not on a mesh stands still until it is.

| Field | Meaning |
|---|---|
| `Radius`, `Height` | The size of the agent, in metres. 0 is the volume's `AgentRadius` and `AgentHeight`. |
| `MaxSpeed` | The top speed in metres per second. 0 is 3.5. |
| `MaxAcceleration` | The most the speed changes by each second. 0 is 8. |
| `Avoidance` | How hard the agent works at steering round others: `Medium` (0, the usual), `Low` (1, cheap), `High` (2), `Highest` (3), `None` (4, it only keeps clear of agents it touches). A scene file saves the number. |
| `SeparationWeight` | How hard neighbours push the agent away. 0 is 2; 0.001 leaves them nearly alone. |
| `FaceMovement` | The system turns the entity about the up axis to face the way it walks (+Z is forward), at up to 720 degrees a second. |
| `Disabled` | The agent stands where it is and the system does not touch its entity. |

```lua
local walker = world:lookup("walker")                 -- an entity with a NavAgent
navigation:set_destination(walker, Vector3(8, 0, 0))   -- true when the point is on the mesh and can be walked towards
navigation.arrived:connect(function(entity)
	print(entity, "is there")                         -- once for each destination, after all agents have moved that frame
end)
```

| Call | Does |
|---|---|
| `navigation:set_destination(entity, position)` | Sends the agent to a point (put on the mesh within `navigation.query_extents`). Returns false when there is no mesh at the agent or the point is not near one. A new destination replaces the old. |
| `navigation:stop(entity)` | Forgets the destination: the agent slows to a stop. |
| `navigation:get_velocity(entity)` | The agent's velocity in the world, as a `Vector3`. |
| `navigation:has_arrived(entity)` | True from the frame it reached its last destination until it is given another. |
| `navigation.arrived` | The signal, `arrived(entity)`. |
| `navigation.agent_count` | How many agents are in crowds now. |

These raise an error for an entity that has no `NavAgent`, or has one that is `Disabled`.

An agent **has arrived** when it is within its radius (at least 10 cm) of the destination and nearly at rest. A destination that cannot be reached (it is behind a wall that has no way round) leads the agent to the nearest point that can be, and it does not arrive: it stops there and
`has_arrived` stays false.

The agents run **after the physics step and before the transform system** each frame, with the frame's delta scaled by the game's time scale (in steps of at most 1/20 s, so that a long frame does not make them skip). An agent whose entity has a **kinematic** body keeps working (the body follows
the `Transform`); one with a **dynamic** body is not supported (the physics world would fight the crowd over where it is) and the log says so, once, and leaves it out.

### Crowds

All the agents of one volume form its crowd, and they steer round each other: two head on pass without touching, a group squeezes through a gap one after the other. A crowd starts with room for 64 agents and doubles when it is full, up to 1024 agents for each volume (more stand still, and the log says so once); growing re-adds
every agent where it stands. Each agent costs time every frame, more with a better `Avoidance` (see [Cost](#cost)). A crowd's movement is deterministic: the same world, the same destinations and the same frame deltas give the same positions, bit for bit, on one machine.

Things to know: an agent wider than its volume's `AgentRadius` can touch walls (the mesh keeps only that distance from them), so give wide agents a volume of their own with their radius; and the crowd lives on the volume's mesh, so move a volume only when no agent is walking in it.

## Moving obstacles

A volume with **`Dynamic`** keeps what a bake needs to rebuild a piece of itself, so that something can **stand in the way** while the game runs. Put a **`NavObstacle`** on an entity inside it:

| Field | Meaning |
|---|---|
| `Shape` | 0 a cylinder, 1 a box. |
| `Radius`, `Height` | A cylinder. 0 is 0.5 and 2 metres. |
| `Size` | A box, in metres (the entity's scale does not change it). A side of 0 is 1, 1 and 1 (the height 2). The box turns about the up axis with the entity's yaw. |

The entity's position is the **centre** of the shape. The obstacle cuts a hole in the ground it stands in and the agent keeps its radius from the hole, like a wall; paths round it are found by the next query and the agents that are walking re-plan. The system tracks every obstacle: one that appears is added,
one that moves by more than 10 cm or turns by more than 3 degrees is moved (taken out and put back), and one whose entity or component goes is removed. The tiles it touches are rebuilt on the game's thread, at most **`navigation.tiles_per_update`** of them each frame (4 is the usual; `navigation.tiles_rebuilt` says how many the last frame did), so a
crate pushed through a level costs a little each frame rather than a pause. The change shows once the rebuild is done, which may be a frame or several after the move.

```lua
local crate = world:lookup("crate")                   -- NavObstacle on a Rigidbody that something pushes
-- nothing more to do: the agents' paths go round it while it stands there
```

**A volume that is not `Dynamic` ignores obstacles**; the log says so once for each obstacle. A baked file of a dynamic volume is a **version 2 `.wnav`** (see [The mesh file](#the-mesh-file)); bake it again to turn a volume dynamic.

An obstacle that touches more than 8 tiles carves only the first 8 (use several smaller ones); a volume takes at most 1024 obstacles; more than 64 changes in one frame are spread over the next frames (nothing is lost, they wait). A dynamic volume bakes slower and its file is bigger than a static one's (it has the ground's layers as well as the mesh), so make a volume `Dynamic`
only where something moves.

## Seeing it

`navigation.debug_draw = true` draws the navigation over the picture: the mesh as translucent polygons coloured by area (plain ground blue), its border edges bright and the edges between polygons dim, the borders between tiles in yellow, every agent as a cylinder of its size with an arrow for its velocity (green when it walks, cyan when it has arrived, grey when it
is disabled or off the mesh), the corners of its path as magenta lines and the obstacles in orange. In the dev overlay (see [Dev tools](../running/devtools.md)) the Debug section has a **Navigation** checkbox beside *Physics shapes*. The editor draws the mesh in its viewport without a game running: see [In the editor](#in-the-editor).

![Five walkers on a blue navigation mesh with walls and blocks, each with a cylinder, a yellow arrow for its velocity and a magenta line for its path](../../assets/screenshots/navigation/agents-walking.gif){ width="560" }

*Five agents sent to random points of a small yard with `navigation.debug_draw = true`: they go round the walls and the blocks by the paths drawn in magenta and steer round each other.*

### Cost

The time of a frame's agent update is shown in the profiler as **Navigation update**. Measured in a Release build on one core of a desktop processor, with every agent walking to a random point of a 40 by 40 metre floor with a wall and sent on to another when it got there: 20 agents cost about 0.02 ms a frame, and 200 agents about
0.5 ms with `Low` avoidance, 0.6 ms with `Medium` and 0.85 ms with `Highest` (the slowest frame of 600 was under 3 ms). A crowd's work grows with the agents that are near each other, not only with their number. Obstacles cost when they change, not while they stand: each rebuilt tile is a fraction of a millisecond at the usual cell size.

## In the editor

The editor bakes, shows and edits navigation without writing the XML above. The mesh of a volume is baked from the **static colliders of the scene as you see it**, unsaved changes included.

![The Inspector of a navigation volume that has been baked: its size, Fit to model bounds, the agent and bake settings, the Nav mesh field, the Bake button and the line that says which file was saved](../../assets/screenshots/navigation/navmesh-volume-inspector.png){ width="262" }

*A navigation volume after a bake: the mesh is the `.wnav` file named in the Nav mesh field, and the line under Bake says where it was saved.*

**Making a volume.** *Create > Navigation* in the Hierarchy makes a whole entity: a **Navigation volume**, a **Navigation area** or a **Navigation obstacle**. On an entity that exists, *Add component > Navigation* lists the volume, the area, the obstacle and the agent
(they are left out of the flat list of components until you type in its filter). Click **Fit to model bounds** next to a volume's *Size*: the box becomes the box of every static collider of the scene (a collider that is on no rigidbody, or on a static one; triggers do not count) with the agent's height added above, and the entity moves to its centre. It is one step to undo, and it is greyed out when the scene has no static collider.

**Baking.** **Bake** (under *Nav mesh*) reads the static colliders in the volume's box and bakes on worker threads, so the editor goes on: a progress bar replaces the button, with **Cancel** beside it, which leaves no file and the volume as it was. When it is done the mesh is saved next to the scene as `<scene name>.<volume name>.wnav` (a volume named *Navigation volume* in `level.wscn` makes `level.Navigation-volume.wnav`; a space becomes `-` and characters that a file name cannot hold become `_`, and two volumes whose names come out the same get `-1`, `-2` after the name) with its `.wimp` file, and the volume's *Nav mesh* field is set to it. **Setting the field is one step to undo**; undoing it empties the field and leaves the file, so *Bake* again writes the same file over it. Baking over a mesh that the field already names changes only the file, so there is nothing to undo.
The scene has to be saved once (the mesh goes next to it), it cannot be baked while the game plays or in a prefab, and a volume with no static collider in its box says so instead of writing an empty file.

The Hierarchy's selection decides what the button does: with several volumes selected it reads **Bake N volumes** and they bake one after another. The **Navigation** menu has **Bake all volumes** (every volume of the scene) and **Cancel baking**.

When the volume's settings (the radius, the height, the cell size and so on) are not the ones the mesh was baked with, the form says *Baked with other settings: bake again.* in red, and it goes away when you bake again. A change to an area or an obstacle is not a setting of the volume: bake again after moving them.

![The Navigation menu: Bake all volumes, Cancel baking, and the three ways to show the meshes](../../assets/screenshots/editor/navigation-menu.png){ width="372" }

**Seeing the mesh.** The viewport draws the mesh of a volume as it does in a running game (above). The **Navigation** part of the **Show** list in the viewport's toolbar, and the same three choices in the *Navigation* menu, say which meshes: **Off**, **Selected** (the meshes of the selected volumes) or **All**. The choice is saved with the editor's other preferences.
The mesh is the file that the volume's field names, so it shows again after a bake, an undo or a reload of the scene. Beside the mesh, the boxes of what you are editing are outlined in the colour of a selection, like the box of a [GI volume](../graphics/global-illumination.md): a volume's box (always along the world's axes), an area's box (turned by its yaw) and an obstacle's cylinder or box; with *All* every one of the scene's is drawn, dimmer.

![The viewport from above, with the mesh of the selected volume: the floor of the atrium in blue, with holes round the pillars, the outlines of its polygons, and walkers on it](../../assets/screenshots/navigation/navmesh-viewport.jpg){ width="640" }

*The ground floor of the demo's atrium, seen from above with its volume selected: the walkable floor, cut round the pillars by the agent's radius. Sponza by Frank Meinl, Katica Putica and others at Intel, CC BY 4.0.*

**The forms.** A volume's form says what a `0` means in *Size*. An area's form says that area 0 cuts a hole, and hides *Cost* while it does. An obstacle's form shows *Radius* and *Height* for a cylinder and *Size* for a box, and says that it cuts a mesh only when the volume is *Dynamic*. An agent's *Avoidance* is a list of names (Medium, Low, High, Highest, None).

## Limits

- Areas **1 to 15** can be excluded from a search; the areas up to 63 can be given a different cost.
- The mesh is made from static collision: only `NavObstacle` components in a `Dynamic` volume carve it while the game runs. To change it otherwise, bake the volume again.
- A crowd has at most 1024 agents for each volume; a volume at most 1024 obstacles, each touching at most 8 tiles. A tile of a `Dynamic` volume is at most 255 cells a side.
- A volume is at most 4 km on a side, and needs at most 16384 tiles.
- Queries are answered on the thread that runs the game. A search looks through at most 2048 nodes and a path crosses at most 256 polygons: a path that would need more is cut short and reported as `partial`.
- A query that is not near a mesh (further than `extents` from it) answers with nothing: an empty path, `nil`, false.
- A point is put on the mesh only if the mesh is within `extents` of it, so a point high in the air, or far beside the walkable ground, is "not on the mesh".
