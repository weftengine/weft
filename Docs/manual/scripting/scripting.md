# Scripting

Luau is the language of games and mods (JavaScript runs only inside [UI pages](../ui/javascript.md)). Scripts run in a single sandboxed VM with per-owner memory/time budgets, `require`-by-string, ECS queries/systems, [behaviours](behaviours.md), [tasks](tasks.md), and [tweens](tweens.md).

## Sandbox and budgets

- **Isolation:** Every script runs in its own sandboxed thread with read-only built-in libraries (`string`, `math`, etc.). `getfenv`, `setfenv`, and `loadstring` are disabled; code loads only through `require`.
- **Owners:** The base game and each mod have separate memory categories and per-call time budgets. Exceeding either raises a script error in that owner without affecting other owners, and `pcall` does not get past it: the error comes back until the call ends.
- **Frame time of a mod:** The rows of a system share one time budget. Once a mod's systems and behaviours together (or its tasks together) took as long as its time budget in one frame, the rest of them is skipped for that frame (tasks go on in the next one) and a warning is logged.
- **Memory:** All scripts together can take 4 GiB at most.
- **Native codegen:** Place `--!native` on line 1 to compile hot scripts to native code on supported CPUs.
- **Built-ins:** `print` and `warn` log under the script's owner; `Vector3(x, y, z)` and `Quat` are built in ([Math](math.md)).

## `require`

Weft implements Luau's require-by-string over the virtual file system (`res://`, `mod://<id>/`, zips, and packs):

| Syntax | Resolves to |
| --- | --- |
| `./x`, `../x` | Relative to the requiring file (cannot escape its root scheme) |
| `@alias/x` | Alias from the nearest `.luaurc` (`{ "aliases": { "lib": "./libs" } }`) |
| `@self/x` | Relative to an `init.luau` directory (valid only inside `init.luau`) |
| `@engine/name` | Built-in engine module (e.g., `@engine/test`) |

A module may be `x.luau` or `x/init.luau` (not both). Each module runs once, caches its single return value, cannot yield while loading, and errors on cyclic requires.

## Engine objects

Engine classes are exposed as typed handle userdata (`world`, `input`, `physics`, `audio`, `ui`, `steam`, `net`, etc.):

```lua
local actor = Actor.new()                                -- creatable classes only (GC-owned by script)
actor.name = "rex"                                       -- strict type checking
actor.mood = "very_happy"                                -- enums use snake_case strings
actor.traits = { "fast", "tough_skin" }                  -- flag enums use string lists
local moved, speed = actor:try_move(Vector3(1, 0, 0), 2) -- methods use ':'; tuples return multiple values
local conn = actor.hurt:connect(function(dmg) print(dmg) end)
conn:disconnect()
```

- **Safe handles:** Accessing a destroyed engine object raises `attempt to use a destroyed object`. `==` and table keys compare object identity.
- **Signals:** `obj.signal:connect(fn)` returns a connection (`:disconnect()`, `.connected`). Errors in signal handlers are logged without breaking the emitter.
- **Mod restrictions:** Base-game-only APIs (such as Steamworks) raise an error when called by a mod.
- **Entities and pairs:** Entities are numbers (`0` means no entity—compare with `== 0`, since `0` is truthy in Luau). Relationship pairs are two-element tables: `world:add(e, { likes, apple })`.
- **Optional arguments:** `nil` for an optional argument gives its default, so a later one can be set alone: `physics:raycast(from, dir, 100, nil, car)`.
- **Text is UTF-8:** A string given to the engine must be text. Bytes that are not (`string.pack`, `buffer.tostring`) raise an error; keep them with `fs.write_bytes` / `fs.read_bytes`.
- **Big tables:** A table given to the engine is copied, at most 8 million values with everything in it (a table that appears twice counts twice).
- **Vector methods:** `v:length()`, `v:normalized()`, `v:dot(w)`, `v:cross(w)` are available alongside Luau's `vector` operators.

## ECS from scripts

Use `world` to define components, query entities, and register ECS systems:

```lua
local Position = world:component("Position", { value = "vec3", on = "bool" }) -- define custom component
local Health = world:component("Health")                                      -- look up existing component

local e = world:create_entity()
world:set(e, Position, { value = Vector3(1, 2, 3) })
local copy = world:get(e, Position)

world:each({ Position, { Frozen, "not" } }, function(entity, pos)
	pos.value += Vector3(0, 1, 0)   -- in-place view
end)

world:system("Move", { Position, Velocity }, function(entity, pos, vel)
	pos.value += vel.value * world.delta_time
end, "on_update")
```

- **Field types:** `bool`, `i8`..`u64`, `f32`, `f64`, `vec3`, `dvec3`, `quat`, `entity`.
- **Views vs. copies:** `world:get` returns a copy. Callbacks in `world:each` and `world:system` receive live memory views valid only during the call; writing a view does not trigger observers (`world:set` does).
- **Dead entities:** `world:has` answers `false` and `world:get` `nil` for an entity that is not alive; `add`, `remove` and `set` raise an error, and `destroy` does nothing. `world:is_alive(entity)` tells.
- **Engine entities:** Components, the engine's systems and the built-in ids cannot be changed or destroyed by a script. A system your script made can: `world:destroy(system)` ends it.
- **Errors:** Structural changes inside `each` and `world:system` callbacks are done when it finishes: `world:get`, `get_name` and `get_parent` show the state before them, while names stay unique and `create_entity` finds what the same callback made. A failing system logs its traceback and is skipped for the rest of that frame while other systems continue.

### Building a hierarchy

| Method | Description |
| --- | --- |
| `world:create_entity(name?, parent?)` | Get-or-create by name under `parent` (`nil` = root). Reuses an existing sibling with the same name. |
| `world:create_unique_entity(name?, parent?)` | Always creates a new entity, appending ` 2`, ` 3`... if the name is taken. |
| `world:find_child(parent, name)` | Direct child of `parent` (`nil` for roots) with `name`, or `nil`. Use `world:lookup("a.b")` for paths (returns `0` if missing). |
| `world:get_parent(entity)` | Parent entity, or `nil` for a root. |
| `world:set_parent(entity, parent?, keep_world_transform?)` | Reparents as the last child (auto-renaming on collision). Set `keep_world_transform = true` to preserve world pose. Errors on cycles, dead entities, or more than 1024 entities inside each other. |
| `world:children(entity)`, `world:roots()` | Lists children or top-level entities in [sibling order](../scenes/scenes.md#the-order-of-entities). |

```lua
local squad = world:create_entity("squad")
for i = 1, 3 do
	local unit = world:create_unique_entity("soldier", squad)
	world:set(unit, Transform, { Position = Vector3(i * 2, 0, 0), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
end
```

### A stage for the examples

Examples across Scripting, [Tasks](tasks.md), [Tweens](tweens.md), and [Math](math.md) share this minimal `stage.luau` helper (with models from `Docs/assets/examples/models` in `models/` and an `orange.wmat` material in `materials/`):

```lua
local Transform = world:component("Transform")
local ModelRenderer = world:component("ModelRenderer")
local Light = world:component("Light")
local SkyEnvironment = world:component("SkyEnvironment")
local CameraComponent = world:component("CameraComponent")
local MainCamera = world:component("MainCamera")

local stage = {}

function stage.place(name, position, scale, rotation, model, material)
	local e = world:create_entity(name)
	world:set(e, Transform, { Position = position, Rotation = rotation or Quat.identity, Scale = scale or Vector3(1, 1, 1) })
	if model then
		local r = { Model = models:load("res://models/" .. model .. ".glb") }
		if material then r.Material = materials:load("res://materials/" .. material .. ".wmat") end
		world:set(e, ModelRenderer, r)
	end
	return e
end

function stage.set(eye, target, fov, lux)
	stage.place("floor", Vector3(0, 0, 0), Vector3(600, 1, 600), nil, "plane")
	local sun = stage.place("sun", Vector3(0, 10, 0), nil, Quat.euler(Vector3(math.rad(-45), math.rad(30), 0)))
	world:set(sun, Light, { Color = Vector3(1, 0.98, 0.94), Intensity = lux or 100000, Kind = 0, CastsShadows = true })
	world:set(stage.place("sky", Vector3(0, 0, 0)), SkyEnvironment, { Source = 0, GroundAlbedo = Vector3(0.3, 0.3, 0.3) })
	local cam = stage.place("camera", eye, nil, Quat.lookAt((target - eye):normalized(), Vector3(0, 1, 0)))
	world:set(cam, CameraComponent, { FovDegrees = fov or 55, Near = 0.1, ClusterFar = 300 })
	world:add(cam, MainCamera)
	return sun, cam
end

return stage
```

### Example: orbiting cubes

```lua
local stage = require("./stage")
local Transform = world:component("Transform")
local Orbit = world:component("Orbit", { radius = "f32", angle = "f32", speed = "f32" })

stage.set(Vector3(0, 7, 7), Vector3(0, 0, 0))
for i = 0, 11 do
	local e = stage.place("orbiter " .. i, Vector3(0, 0.5, 0), Vector3(0.5, 0.5, 0.5), nil, "cube", "orange")
	world:set(e, Orbit, { radius = 3, angle = i * math.pi / 6, speed = 0.5 + 0.1 * i })
end

world:system("Orbit", { Orbit, Transform }, function(_, orbit, transform)
	orbit.angle += orbit.speed * world.delta_time
	transform.Position = Vector3(math.cos(orbit.angle) * orbit.radius, 0.5, math.sin(orbit.angle) * orbit.radius)
end, "on_update")
```

![Twelve orange cubes in a ring on a gray floor at frame 3, and the same ring at frame 120 with the cubes spread out unevenly along it](../../assets/screenshots/scripting/system-orbit.jpg){ width="720" }

*Frame 3 vs. frame 120 (2 s): the `Orbit` system updates every matching entity in place.*

## One frame

![The steps of one frame in order: Steam and network, input, physics, world systems and behaviours, animation, tasks and tweens, audio, user interface, render, end of frame](../../assets/diagrams/frame-order.svg){ width="760" }

*Order of work per frame: systems see physics results, and audio, UI, and rendering see changes from tasks and tweens.*

- Per-entity logic: [Behaviours](behaviours.md)
- Coroutines and timers: [Tasks and game time](tasks.md)
- Eased animations: [Tweens](tweens.md)

## Definitions for the editor

Generate type definitions (`weft.d.luau`, plus `weft-ui.d.ts` for `game` in JavaScript UI pages) and `@engine` module stubs for `luau-lsp`:

```sh
Weft.Runtime --luau-defs Bin/defs
luau-lsp analyze --platform=standard --definitions=@weft=Bin/defs/weft.d.luau path/to/scripts Bin/defs/engine
```

In VS Code (`luau-lsp`), set `"luau-lsp.types.definitionFiles": { "@weft": "Bin/defs/weft.d.luau" }` and add `"aliases": { "engine": "<path>/Bin/defs/engine" }` to your `.luaurc`.

**Known `luau-lsp` quirks:**
- Optional flag lists and field tables allow `{}` unions, so misspelled flags in optional lists are not caught (required lists are checked).
- Primitive `vector` methods (`v:length()`, `v:dot(w)`) cannot be declared in `.d.luau`; use `--!nonstrict`, `--!nolint`, or `vector.*` functions.
- Type aliases inside `weft.d.luau` are not exported to scripts—use class names (`World`, etc.) directly.
