# Navigation

Navigation builds walkable meshes (**navmeshes**) from static physics collision using Recast and Detour for pathfinding, crowd avoidance, and runtime obstacle carving. Scripts access it through the global `navigation`.

## NavMeshVolume

Add **`NavMeshVolume`** to an entity to define an axis-aligned box (rotation and scale ignored). Zero fields use defaults:

| Property | Default | Description |
|---|---|---|
| `Size` | `20 10 20` | Box dimensions in metres (max `4000` m/side). |
| `AgentRadius`, `AgentHeight` | `0.4`, `1.8` | Wall clearance radius (max `50`) and overhead clearance (m). |
| `MaxClimb`, `MaxSlope` | `0.4`, `45` | Max step height (m) and walkable slope (deg, max `89`). |
| `CellSize`, `CellHeight` | `r/2`, `cell/2` | Horizontal (`0.05`–`1` m, at least `r/120`) and vertical voxel size. |
| `TileSize` | `64` | Tile side in cells (`8`–`255`) for multithreaded baking. |
| `NavMesh` | none | Pre-baked [`.wnav` file](#the-mesh-file). |
| `BakeOnStart`, `Dynamic`, `Disabled` | `false` | Runtime bake if no file / enable `NavObstacle` carving / disable volume. |

```xml
<Entity id="3" name="nav">
  <Transform Position="0 3 0" Rotation="0 0 0 1" Scale="1 1 1"/>
  <NavMeshVolume Size="24 8 24" AgentRadius="0.5" BakeOnStart="true"/>
</Entity>
```

Overlap multiple volumes for different agent sizes (e.g. `0.4` vs `1.5`) and pass `volume` to queries (omitting it picks the first ready volume containing the start point). Moving a volume shifts its mesh without rebaking—avoid moving it while agents are walking.

## Baked sources and NavArea

Baking reads **static physics bodies** (and terrain) inside the box; sensors and dynamic bodies are ignored, as are kinematic bodies unless `navigation.include_kinematic = true`. Surfaces within `MaxSlope` of up are walkable. Bakes are deterministic across threads, and spanning triangles may extend slightly past the volume box.

Add **`NavArea`** to mark regions during baking (yaw + entity scale applied):

| Property | Default | Description |
|---|---|---|
| `Size` | `4 4 4` | Box dimensions in metres. |
| `Area` | `0` | `0` cuts a hole; `1`–`63` assigns an area ID (`1` = plain ground). |
| `Cost` | `1` | Distance cost multiplier (`2` = twice as costly). |

Overlap priority: hole (`0`), then higher area ID. Shape changes require rebaking; `Cost` updates live at query time.

## Runtime baking

With `BakeOnStart="true"` and no `NavMesh`, volumes bake asynchronously on worker threads at Play/game start (never while editing). Call `navigation:bake(volume)` anytime to rebuild while keeping the old mesh active until swap:

```lua
local nav = world:lookup("nav")
navigation.baked:connect(function(volume) print("ready", volume) end)
navigation:bake(nav)
while not navigation:is_ready(nav) do
	print(navigation:bake_progress(nav), navigation:is_baking(nav))
	task.wait(0.1)
end
```

## The mesh file

Baked meshes save as binary **`.wnav`** files ([File formats](../assets/formats.md)): version 2 (`Dynamic`) also stores tile layers for obstacle carving; version 1 loads and auto-rebakes if switched to `Dynamic`.

```xml
<NavMeshVolume Size="24 8 24" NavMesh="mod://core/nav/level.wnav"/>
```

Pre-baked files load on frame 1 without baking (`navigation:load(path)` loads a handle in Luau). Settings mismatches still load with a warning.

## Queries

World coordinates; pass `volume` or `nil` to auto-select:

| Query | Returns | Notes |
|---|---|---|
| `find_path(from, to, vol?, opts?)` | `path, partial` | Waypoints; `partial = true` if unreachable (empty if no path). |
| `nearest_point(pos, extents?, vol?)` | `Vector3` or `nil` | Closest point within `extents` (default `navigation.query_extents` = `2, 4, 2`). |
| `raycast(from, to, vol?)` | `hit, pos, normal` | Mesh line trace; `hit = true` on edge/wall or off-mesh start. |
| `random_point(center?, r?, vol?)` | `Vector3` or `nil` | Random walkable point (reachable within `r` if given). |
| `is_reachable(from, to, vol?, opts?)` | `boolean` | `true` if a complete path exists. |
| `seed(n)` | — | Deterministic RNG seed for `random_point`. |
| `is_ready`, `is_baking`, `bake_progress` | state | Bake status and `0..1` progress for `volume`. |

**Options** (`find_path`, `is_reachable`): `{ costs = { 1, 3 }, exclude = { 3 } }` — `costs[n]` overrides area `n` (`<= 0` keeps `NavArea` cost); `exclude` forbids areas `1`–`15`.

```lua
local path, partial = navigation:find_path(from, to, nil, { costs = { 1, 3 }, exclude = { 3 } })
local ground = navigation:nearest_point(Vector3(3, 1.2, 3))
local hit, where, normal = navigation:raycast(from, to)
```

## Agents and crowds

Add **`NavAgent`** (entity position = feet) to steer automatically in the volume's crowd. Moving the entity > 1 m manually teleports the agent.

| Property | Default | Description |
|---|---|---|
| `Radius`, `Height` | volume | Agent size in metres (keep `<=` volume `AgentRadius`). |
| `MaxSpeed`, `MaxAcceleration` | `3.5`, `8` | Top speed (m/s) and acceleration (m/s²). |
| `Avoidance` | `0` (`Medium`) | `0` Medium, `1` Low, `2` High, `3` Highest, `4` None. |
| `SteerOnly` | `false` | The agent finds the way and does not move the entity: its [root motion](../graphics/root-motion.md), a character controller or a script does. |
| `SeparationWeight`, `FaceMovement`, `Disabled` | `2`, `false`, `false` | Neighbor push / turn `+Z` toward velocity (up to `720°/s`) / pause agent. |

| API | Description |
|---|---|
| `set_destination(e, pos)` / `stop(e)` | Navigate to `pos` (returns `false` if off-mesh) / decelerate to stop. |
| `move_agent(e, offset)` | Moves it along the mesh at once, on top of its walk (a push, a dodge): it stops at the edges and keeps its destination. |
| `get_velocity(e)` / `has_arrived(e)` | World `Vector3` velocity / `true` within radius (≥ 10 cm) and nearly stopped. |
| `navigation.arrived` / `agent_count` | Signal `arrived(entity)` (not fired on unreachable targets) / active count. |

```lua
navigation:set_destination(walker, Vector3(8, 0, 0))
navigation.arrived:connect(function(entity) print("arrived", entity) end)
```

Agent calls error without an enabled `NavAgent`. Agents step deterministically after physics and before transforms (max 1/20 s substeps; kinematic bodies work, dynamic `Rigidbody` is unsupported). Crowds grow from 64 up to **1024 agents/volume** (profiled as **Navigation update**: ~0.02 ms for 20 agents, ~0.5–0.85 ms for 200).

## Moving obstacles

Add **`NavObstacle`** inside a `Dynamic` volume to carve holes at runtime (ignored on non-dynamic volumes with warning):

| Property | Default | Description |
|---|---|---|
| `Shape` | `0` | `0` Cylinder, `1` Box. |
| `Radius`, `Height` | `0.5`, `2` | Cylinder dimensions (m). |
| `Size` | `1 2 1` | Box dimensions (m; ignores scale, rotates by yaw). |

Centered on the entity; updates when moved > 10 cm or turned > 3°, rebuilding up to **`navigation.tiles_per_update`** tiles/frame (default `4`; read `navigation.tiles_rebuilt`) while walking agents re-plan.

## Links: jumps, ladders, drops

Add **`NavLink`** where agents can cross what is not walkable ground: a gap to jump, a ladder, a ledge to drop from, a teleporter. It starts at its entity and leads to `Target` (another entity) or `End`. Paths use it at once, **without baking**, in every volume its start is in; it can be added, moved and switched off while the game runs.

| Property | Default | Description |
|---|---|---|
| `Target` | none | The entity the link leads to. |
| `End` | `0 0 3` | The other end in the entity's own space, when there is no `Target`. |
| `OneWay` | `false` | Can only be crossed from the entity to the other end. |
| `Motion` | `0` | `0` Walk (a straight line), `1` Jump (an arc), `2` Manual (a script moves the agent). |
| `Speed` | `0` | Metres per second along the link; `0` is the agent's `MaxSpeed`. |
| `JumpHeight` | `0.5` | How far a jump rises above the higher end (m). |
| `Area`, `Cost` | `1`, `1` | Area ID for `exclude` and `costs`; `Cost` makes agents prefer to walk round, and needs an area of its own (`2`–`63`: it is the cost of that area everywhere in the volume). |
| `Disabled` | `false` | No path goes through it; an agent that is on it crosses to the end. |

| API | Description |
|---|---|
| `navigation.link_started` / `link_ended` | Signals `(agent, link)`: play the jump or the climb here. |
| `is_link_connected(link)` | `true` while paths can go through it: it is on, with ground near both ends. |
| `get_link(agent)` | The link the agent is crossing, or `0`. |
| `finish_link(agent)` | Ends a crossing: the agent walks on from the link's end. |

With `Manual`, the agent waits where the link starts. Move its entity yourself; the crossing ends when it is at the other end, or when you call `finish_link`:

```lua
navigation.link_started:connect(function(agent, link)
	if world:get_name(link) == "lift" then
		task.delay(2, function() -- the doors close, the lift goes up
			if world:is_alive(agent) then
				navigation:finish_link(agent)
			end
		end)
	end
end)
```

Each end is moved to walkable ground near it (about two agent radii away at most), so an end can be put right at a ledge.

## Debug drawing

Enable `navigation.debug_draw = true` (or **Navigation** in the dev overlay) to draw area-colored polygons, yellow tile borders, agent cylinders/velocities (green walking, cyan arrived, grey off/disabled), magenta path corners, orange obstacles, and links (green connected, red not).

![Five walkers on a blue navigation mesh with walls and blocks, each with a cylinder, a yellow arrow for its velocity and a magenta line for its path](../../assets/screenshots/navigation/agents-walking.gif){ width="560" }

*Five agents navigating around obstacles (`navigation.debug_draw = true`).*

## In the editor

- **Creating**: **+ > Navigation** (Hierarchy) or **Add > Navigation** (Inspector) for volumes, areas, obstacles, links, and agents.
- **Links**: **+ > Navigation > Navigation link** makes the link and a child *Link end* that it leads to: move either in the Viewport. The Inspector says whether paths go through the link, and if not, why.
- **Fit to model bounds**: Wraps all scene static colliders plus `AgentHeight` (undoable).
- **Baking**: **Bake** (or **Bake N volumes** / **Navigation > Bake all volumes** / **Cancel baking**) bakes unsaved scene edits on worker threads, saves `<scene>.<volume>.wnav` + `.wimp` beside the saved scene, and sets `NavMesh` (undoable). Requires a saved scene outside prefabs and Play mode; red warning flags stale settings.
- **Viewport display**: **Show > Navigation meshes** in the bar of the Viewport, or the **Navigation** menu, chooses *None*, *Of what is selected* or *All* for meshes and volume/area/obstacle wireframes.

![The Inspector of a navigation volume that has been baked: its size, Fit to model bounds, the agent and bake settings, the Nav mesh field, the Bake button and the line that says which file was saved](../../assets/screenshots/navigation/navmesh-volume-inspector.png){ width="345" }

*Baked `NavMeshVolume` in the Inspector.*

![The viewport from above, with the mesh of the selected volume: the floor of the atrium in blue, with holes round the pillars, the outlines of its polygons, and walkers on it](../../assets/screenshots/navigation/navmesh-viewport.jpg){ width="640" }

*Baked atrium floor cut around pillars by `AgentRadius` (Sponza by Frank Meinl, Katica Putica and others at Intel, CC BY 4.0).*

## Limits

- Exclusions support areas `1`–`15`; custom costs support `1`–`63`.
- Runtime carving requires `Dynamic` volumes + `NavObstacle`; static edits require rebaking.
- Per-volume caps: `1024` agents, `1024` obstacles (max `8` tiles each; > 64 changes/frame queue across frames), `4 km` side, `16384` tiles, max `255` cells/dynamic tile.
- A link reaches no further than the next tile of the mesh (`TileSize` × `CellSize`: 12.8 m with the defaults). For a longer one, bake with a bigger `TileSize`.
- Main-thread queries cap at `2048` nodes / `256` polygons (returning `partial`); points beyond `extents` return empty/`nil`/`false`.
