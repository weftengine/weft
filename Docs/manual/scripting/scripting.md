# Scripting

`Weft.Scripting` runs Luau, the only scripting language: the engine is C#, and games and mods are written in Luau and data. It sits on the
Luau library and the layer over its C API described in [Native libraries](../../engine/native/native-libraries.md#luau-weftnativeluau).

## The VM and its owners

```csharp
using var vm = new LuauVm(new LuauVmOptions { MemoryLimit = 256 << 20, TimeBudgetMilliseconds = 100 });
ScriptOwner mod = vm.CreateOwner("coolmod", isMod: true, memoryLimit: 32 << 20, timeBudgetMilliseconds: 20);

IReadOnlyList<Value> results = vm.Execute(mod, "@/mods/coolmod/main.luau", source);   // what the chunk returns
```

There is **one VM for the game and all its mods**. What separates them is the `ScriptOwner`: the base game's (`vm.BaseOwner`) or one mod's.

- **Memory:** everything an owner's scripts allocate is counted in the owner's memory category (up to 255 owners in a VM). Going over the owner's
  `MemoryLimit` is a memory error in that owner's code at its next call or loop iteration; the other owners are not affected. `MemoryLimit` of the VM
  is the hard limit for everyone. An owner that is over its limit has its garbage collected before its next call, so one failure does not
  make the next call fail too.
- **Time:** each call gets the owner's `TimeBudgetMilliseconds` (the VM's default when it has none). Once a call's time is up, every function
  call and loop iteration raises, so a script's own `pcall` cannot swallow it. A long native function (`string.rep` of a gigabyte) is not interrupted.
- **Coroutines** belong to the owner of the script that made them, and so do the objects they allocate.
- A module that a script requires runs as that script's owner, unless `LuauVmOptions.OwnerOfModule` (the packages) says whose file it is.

A failure is a `ScriptException` with a `Kind` (`Compile`, `Runtime`, `Timeout`, `Memory`) and the script's message; a runtime error has a traceback.
An error that crosses `coroutine.wrap` arrives as a plain runtime error whose message is "not enough memory".

## The sandbox

Every script runs in a thread of its own with its own globals over the VM's read-only ones (`luaL_sandbox`, `luaL_sandboxthread`): a script
cannot change `string` or `math`, and what it assigns to a global is not seen by the next script. The base library is Luau's, without
`getfenv`, `setfenv` and `loadstring`: code comes from `require`, never from a string. `print` and `warn` go to `LuauVmOptions.Output` (the log by default,
with the owner's id), and `Vector3(x, y, z)` makes a `vector` (`Quat` makes rotations: see [Math](../../engine/core/math.md)); the compiler turns calls with constant arguments into constants.

Scripts with `--!native` on their first line are compiled to machine code where the machine supports it (`NativeCodeEnabled`).

## require

Require-by-string, as Luau's RFC describes it:

| Request | Means |
| --- | --- |
| `./x`, `../x` | relative to the folder of the requiring file |
| `@alias/x` | the alias from the nearest `.luaurc` (`{ "aliases": { "lib": "./libs" } }`, comments allowed) in that folder or above it |
| `@self/x` | relative to the folder of an `init.luau` (an error from any other file) |
| `@engine/name` | a module of the engine, added with `AddEmbeddedModule` |

A module is `x.luau` or `x/init.luau`; having both is an error. Paths cannot leave the roots given to `AddRoot`. A module runs once in a thread of its
own and its single result is cached, so a module cannot yield into its requirer, one that returns zero or two values is an error, and a cycle is
reported (`cyclic require`). The requiring file is the nearest *Luau* function on the stack, so `pcall(require, "./x")` works from where it was written.
A chunk is a file when its name is `@path`; a `=name` chunk is not, so it can only require `@engine` modules.

Scripts are read through `IScriptFileSystem`: the real file system by default, or `VfsScriptFiles` for the content [file system](../../engine/content/loading.md#file-system) (`res://`, `mod://<id>/`, zips, packs).
Add what scripts may load from with `AddRoot` (a folder, or a prefix such as `res://`); `./` and `../` never climb out of a scheme, and `@alias` comes from the nearest `.luaurc` as usual.

## Engine objects in scripts

The classes of the [registry](../../engine/core/reflection.md) are what scripts see. A class marked `Scriptable = false` is not there at all (an object of it is `nil`).

```lua
local actor = Actor.new()                       -- only for Creatable classes
actor.name = "rex"                              -- properties: strings, numbers, vectors, objects, lists, enums
actor.mood = "very_happy"                       -- an enum is the snake_case name of its member
actor.traits = { "fast", "tough_skin" }         -- a [Flags] enum is a list of names
local moved, speed = actor:try_move(Vector3(1, 0, 0), 2)   -- methods take ':'; a tuple gives several results
actor.hurt:connect(function(amount, who) print(amount) end)   -- signals
```

- **Objects are handles.** A script holds an object by its slot and generation (`SlotHandle`), never by a pointer. `==` and table keys work, because
  there is one userdata per live object. A destroyed object, or one whose slot was reused, raises `attempt to use a destroyed object`.
- **Types are checked.** Arguments and values are converted by the declared type, strictly (a number is not a string, a float is not an integer),
  and a mistake names the member: `bad argument #1 (word) to 'speak': expected string, got number`.
- **An object a script creates with `Class.new()` belongs to the script**: it is destroyed when the script no longer holds it, unless the engine called
  `Adopt()` on it. (The collector only notes it; `LuauVm.ProcessPending()` destroys, after every `Execute` and whenever a game loop calls it.) Every other
  object lives until the engine calls `Destroy()`.
- **Signals:** `obj.signal:connect(fn)` returns a connection with `:disconnect()` and `.connected`. A handler that fails is logged with its traceback
  and the emitter never sees it. A connection stays until it is disconnected or its object is destroyed (`ProcessPending` lets go of those).
- **Mods:** an object of a class with `ModsBlocked` raises `mod "x" can't use Steam: it is the base game's` when a mod's script uses it.
- **Static methods** are on the class (`Actor.make("rex")`); a `[ScriptLibrary("imgui")]` class is a read-only global table.
- **Functions** a script passes to the engine come back as `ScriptFunction`s. Calling one runs it as its owner, on a thread of the owner's, with the
  owner's time budget.
- **Entities** are numbers. A pair (a relationship) does not fit in the 53 bits of a number, so it is a table of two ids: `world:add(e, { likes, apple })`.
- `vector`s have `v:length()`, `v:normalized()`, `v:dot(w)`, `v:cross(w)` and the rest of Luau's `vector` library as methods.

A host gives scripts its objects with `vm.SetGlobal("world", world)`. The scripts compiled after that read `world.x` every time (Luau would otherwise
resolve `global.field` once, when a function loads, which is wrong for an object whose members change).
Types are registered when their assembly's module initializer runs; make sure the assemblies with described classes are loaded before the VM is made.

## ECS from scripts

`World` is a class like the others (`world:create_entity("hero")`, `world:lookup`, `world:progress(dt)`, `world.frame`, `world.delta_time`) and has the calls that take tables and
functions, written by hand and listed in the definitions:

```lua
local Position = world:component("Position", { value = "vec3", on = "bool" })    -- or world:component("Health") for one the engine registered
local e = world:create_entity()
world:set(e, Position, { value = Vector3(1, 2, 3) })
local p = world:get(e, Position)                    -- a copy: { value = ..., on = false }

world:each({ Position, { Frozen, "not" } }, function(entity, position)    -- views that write in place
    position.value += Vector3(0, 1, 0)
end)
world:system("Move", { Position, Velocity }, function(entity, pos, vel)
    pos.value += vel.value * world.delta_time
end, "on_update")                                   -- a real Flecs system, in a phase
```

Field types are `bool`, `i8` … `u64`, `f32`, `f64`, `vec3`, `dvec3` (a world position, narrowed to a `vector` in scripts), `quat` and `entity`. The view a callback gets is the component's memory, not a copy; it is only valid during the call
(`a component view is only valid during the call it was given to`). Writing through a view does not notify observers; `world:set` does. Structural changes inside
`each` are applied when it ends. An error in `each` reaches its caller. A system that fails is logged with its traceback and skipped for the rest of that frame, and
the other systems still run.

### Building a hierarchy

Entities are numbers, and a hierarchy is made with the calls of `world`:

| Call | What it does |
|---|---|
| `world:create_entity(name?, parent?)` | The entity of that name under that parent, **made when there is none**; a nil or missing parent makes a top-level one. |
| `world:create_unique_entity(name?, parent?)` | **Always a new entity.** When a sibling has the name, it takes a free one: `lamp`, `lamp 2`, `lamp 3`… (`world:get_name` tells which). |
| `world:find_child(parent, name)` | The child of `parent` (nil: a top-level entity) with that name, or nil. It makes nothing and does not read a path (`world:lookup("a.b")` does). |
| `world:get_parent(entity)` | The parent, or **nil** for a root. |
| `world:set_parent(entity, parent?, keep_world_transform?)` | Moves the entity under `parent`, or makes it a root when `parent` is nil. |
| `world:children(entity)`, `world:roots()` | The children, and the top-level entities, in [their order](../scenes/scenes.md#the-order-of-entities). |

`create_entity` with a name is **get-or-create**: a name is unique among the children of one parent, so asking twice for `"lamp"` under the same parent gives the same entity back and makes nothing new. It is what you want
for "the entity called `ear`, whether or not it is there yet". When every call has to make an entity (a bullet, a particle, a row of a list), use `create_unique_entity`, or leave the name out.

```lua
local squad = world:create_entity("squad")
for i = 1, 3 do
	local soldier = world:create_unique_entity("soldier", squad)     -- soldier, soldier 2, soldier 3
	world:set(soldier, Transform, { Position = Vector3(i * 2, 0, 0), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
end

local reserve = world:create_entity("reserve")
for _, soldier in world:children(squad) do
	world:set_parent(soldier, reserve, true)          -- stays where it is in the world
end
assert(world:get_parent(squad) == nil)                -- a root
```

`set_parent` makes the entity the **last** of its new siblings, and gives it a free name (`lamp 2`) when a child of the new parent already has its name. By default the entity's `Transform` (which is relative to its
parent) is left as it is, so the entity moves in the world with its new parent; with `keep_world_transform` set to `true` the `Transform` is recomputed so that it stays where it is (the editor's drag does this).
An entity that has no `Transform` is not given one. Asking for a parent that would make a cycle (the entity itself, or one of its own descendants), or an entity or a parent that is not alive, is an error:
`pcall(world.set_parent, world, a, a)` returns `false` and the message. Moving a member of a [prefab](../scenes/prefabs.md) instance is allowed from a script (the editor does not allow it).

### A stage for the examples

The worked examples of this section and of [Tasks](tasks.md), [Tweens](tweens.md) and [Math](math.md) share one small module that puts a floor, a sun, a sky and a camera in the world, so there is something to look at. They
assume a package like the one in [Packages](../packages/packages.md): a `main.luau`, this module as `stage.luau` next to it, the example shapes from
[`Docs/assets/examples/models`](https://github.com/weftengine/weft/tree/main/Docs/assets/examples/models) in `models/`, and one material in `materials/orange.wmat`:

```xml
<Material version="1">
  <Color name="baseColor" value="0.9 0.5 0.15 1"/>
</Material>
```

```lua
-- stage.luau: a floor, a sun, a sky and a camera, so that an example has something to show.
local Transform = world:component("Transform")
local ModelRenderer = world:component("ModelRenderer")
local Light = world:component("Light")
local SkyEnvironment = world:component("SkyEnvironment")
local CameraComponent = world:component("CameraComponent")
local MainCamera = world:component("MainCamera")

local stage = {}

-- An entity with a transform, and a model when it is given one (a name from models/, a name from materials/).
function stage.place(name, position, scale, rotation, model, material)
	local entity = world:create_entity(name)
	world:set(entity, Transform, { Position = position, Rotation = rotation or Quat.identity, Scale = scale or Vector3(1, 1, 1) })
	if model then
		local renderer = { Model = models:load("res://models/" .. model .. ".glb") }
		if material then renderer.Material = materials:load("res://materials/" .. material .. ".wmat") end
		world:set(entity, ModelRenderer, renderer)
	end
	return entity
end

-- The floor, a sun (lux) with shadows and a sky, and a camera at `eye` looking at `target`.
function stage.set(eye, target, fov, lux)
	stage.place("floor", Vector3(0, 0, 0), Vector3(600, 1, 600), nil, "plane")
	local sun = stage.place("sun", Vector3(0, 10, 0), nil, Quat.euler(Vector3(math.rad(-45), math.rad(30), 0)))
	world:set(sun, Light, { Color = Vector3(1, 0.98, 0.94), Intensity = lux or 100000, Kind = 0, CastsShadows = true })
	world:set(stage.place("sky", Vector3(0, 0, 0)), SkyEnvironment, { Source = 0, GroundAlbedo = Vector3(0.3, 0.3, 0.3) })
	local camera = stage.place("camera", eye, nil, Quat.lookAt((target - eye):normalized(), Vector3(0, 1, 0)))
	world:set(camera, CameraComponent, { FovDegrees = fov or 55, Near = 0.1, ClusterFar = 300 })
	world:add(camera, MainCamera)
	return sun, camera
end

return stage
```

Run the folder with `Weft.Runtime --game <folder>`; add `--headless --screenshot out.png --frames 120 --size 960x540` to get the picture of frame 120 without a window.

### A worked example: twelve cubes on a ring

A component of the script's own (`Orbit`, with three fields), twelve entities that have it, and one system that moves every entity that has an `Orbit` and a `Transform`.

```lua
local stage = require("./stage")
local Transform = world:component("Transform")
local ModelRenderer = world:component("ModelRenderer")
local Orbit = world:component("Orbit", { radius = "f32", angle = "f32", speed = "f32" })   -- a component of our own

stage.set(Vector3(0, 7, 7), Vector3(0, 0, 0))

for i = 0, 11 do
	local e = stage.place("orbiter " .. i, Vector3(0, 0.5, 0), Vector3(0.5, 0.5, 0.5), nil, "cube", "orange")
	world:set(e, Orbit, { radius = 3, angle = i * math.pi / 6, speed = 0.5 + 0.1 * i })
end

-- A system runs for every entity that has all the components of its query, once a frame, with the entity and its components.
world:system("Orbit", { Orbit, Transform }, function(entity, orbit, transform)
	orbit.angle += orbit.speed * world.delta_time
	transform.Position = Vector3(math.cos(orbit.angle) * orbit.radius, 0.5, math.sin(orbit.angle) * orbit.radius)
end, "on_update")
```

![Twelve orange cubes in a ring on a gray floor at frame 3, and the same ring at frame 120 with the cubes spread out unevenly along it](../../assets/screenshots/scripting/system-orbit.jpg){ width="720" }

*The script at frame 3 and at frame 120 (two seconds of game time). Every cube has its own `speed`, so the ring unravels: the system changes the data, never a particular cube.*

A system gets the entity and the views of its components, in the order of its query; `orbit.angle += …` writes the component's memory in place, and `world.delta_time` is the frame's game time. The system runs once a frame in the
phase `on_update`, which is after physics and before animation (the order is in [One frame](#one-frame)).

## One frame

![The steps of one frame in order: Steam and network, input, physics, world systems and behaviours, animation, tasks and tweens, audio, user interface, render, end of frame](../../assets/diagrams/frame-order.svg){ width="760" }

*What `ScriptSession.Progress(dt)` does each frame, and then the render. Transforms written by physics are visible to the systems, and what a task or a tween writes is what audio, the UI and the render see.*

## Behaviours

For the logic of one entity, write a [behaviour](behaviours.md): a module with `on_awake`, `on_start`, `on_update`, `on_fixed_update`, `on_late_update`, contact callbacks and properties the Inspector edits, which the engine calls for each entity
that has it (`world:add_behaviour`). A system is still the tool for the same work on thousands of entities.

## Tasks and time

The `task` global library (`task.spawn`, `task.wait`, `task.delay`, `task.every`, `task.defer`, `task.cancel`) runs functions over several frames on one scheduler per VM, stepped by
`LuauVm.AdvanceTime` with the game's time; each resume has its owner's budget and memory category. See [Tasks and game time](tasks.md). The `tween` library animates numbers, vectors, colours, rotations, engine-object properties and component fields over time, on the same clocks: see [Tweens](tweens.md).

## Definitions for the editor

`DefinitionWriter.Write()` writes the API as Luau type definitions (`weft.d.luau`) from the registry: classes as `declare extern type`, enums as unions of strings, signals as
`Signal<…>`, libraries and statics as `declare` tables, and the hand-written methods with the declarations they were registered with. A host adds the globals it sets
(`DefinitionOptions.Globals`: the runtime declares `world`) and can leave classes out (`HiddenClasses`: its smoke-test class). The runtime's `--luau-defs <folder>` writes the file
and the engine's Luau modules (`engine/test.luau`) to a folder (see [Runtime](../running/runtime.md)).

To use it in VS Code with the luau-lsp extension: run `Weft.Runtime --luau-defs Bin/defs`, add the file to `"luau-lsp.types.definitionFiles"`
(`{ "@weft": "Bin/defs/weft.d.luau" }`), and give each script folder a `.luaurc` whose `engine` alias points at `Bin/defs/engine`, so that `require("@engine/test")` resolves (at
run time the alias is built in; the `.luaurc` is only for tools). See `Samples/Scripting/.luaurc`. From a terminal:

```sh
luau-lsp analyze --platform=standard --definitions=@weft=Bin/defs/weft.d.luau Samples/Scripting Samples/Mods Bin/defs/engine
```

CI runs exactly that, on Linux, with a pinned luau-lsp (1.70.1), and fails on any error: the engine's own modules type-check against the generated file (the samples are run by hand, not in CI; they are written to type-check too).

Things the definitions cannot say, found by running luau-lsp:

- **Flag lists and field tables that may be omitted** are declared `({ Flags } | {})?` (and `({ [string]: FieldType } | {})?` for `world:component`). luau-lsp's default solver infers a
  literal such as `{ "no_move" }` as `{ string }` and refuses it against `{ Flags }?`; the union with an empty table takes the literal, nothing and nil in both solvers, and
  hover still lists the names. The cost is that a misspelled flag in an optional list is not reported. A required list (`{ Flags }`) is checked.
- **Vector methods** (`v:length()`, `v:dot(w)`, `v:cross(w)`) are not in the file: `vector` is a primitive of Luau, which a definitions file cannot extend, so luau-lsp reports them as
  missing keys. Use them from nonstrict scripts, or `--!nolint`; the arithmetic operators are fine.
- **`type` aliases** in the file (`Entity`, the enums) are not visible to scripts, only to the declarations. Scripts name the class types (`World`, `Animal`).
- **`world:lookup`** returns `0` for a missing entity, not nil, and `0` is truthy in Luau: compare with `== 0`.

## Try it

- In the ring example, use `radius = 3 + i * 0.2`: the ring becomes a spiral. Nothing else changes, because the system reads each entity's own `radius`.
- Add one more entity after the loop with `stage.place("extra", Vector3(0, 0.5, 0), Vector3(0.5, 0.5, 0.5), nil, "cube", "orange")` and `world:set(extra, Orbit, { radius = 1.5, angle = 0, speed = 3 })`: it orbits at once, because it matches the query.
- Take `Transform` out of the system's query (`{ Orbit }`) without touching the function: `transform` is nil, and the log says `The system Orbit failed and is skipped for the rest of this frame: …attempt to index nil with 'Position'`
  every frame, while the cubes stand still and the rest of the game runs.

## Tests

`Tests/Weft.Scripting.Tests` (needs the `luau` native library): values, the sandbox, errors with tracebacks, time and memory limits per owner including
coroutines, native code, `require` with real files, the bridge (properties, methods, enums, lists, identity, lifetimes, signals, libraries, mods), the ECS from scripts, and the
definitions (an exact expected block). The runtime's smoke test runs the bridge and the ECS from a script under NativeAOT, which CI runs.
