# Behaviours

A **behaviour** is a script that gives one entity its own logic. You write a Luau module that returns a table of callbacks (`on_start`, `on_update`, ...) and some properties, attach it to an entity, and the engine calls it
while the game runs: once when it starts, every frame, when the entity touches something, when it goes away. Each entity that has the behaviour gets its own copy of the properties and of anything the script keeps on `self`.

Behaviours are a thin layer over the ECS, not a replacement for it. Use them for **the logic of one thing**: a door, a pickup, a camera rig, a turret. For the same operation on thousands of entities, write a
[system](scripting.md#ecs-from-scripts) (see [Behaviour, system or task](#behaviour-system-or-task)).

## A first behaviour

Make a script in the Assets panel (*New > Script*; the template is a working behaviour), or write `spin.luau` in a package:

```lua
local Spin = {}

-- What the Inspector shows and the scene saves.
Spin.properties = {
	speed = { type = "number", default = 90, min = 0, max = 720 }, -- degrees per second
}

function Spin.on_update(self, dt)
	local Transform = world:component("Transform")
	local rotation = world:get(self.entity, Transform).Rotation
	local turn = Quat.axisAngle(Vector3(0, 1, 0), math.rad(self.speed) * dt)
	world:set(self.entity, Transform, { Rotation = turn * rotation })
end

return Spin
```

Select an entity in the editor and either drag `spin.luau` from the Assets panel onto the entity (in the Hierarchy, or anywhere in the Inspector), or choose *Add component > Behaviour* and pick the file. Press Play: the entity turns. Change
`speed` in the Inspector and each entity that has the behaviour turns at its own speed.

From a script, the same thing is:

```lua
local spin = world:add_behaviour(entity, require("./spin"), { speed = 45 })   -- or the path: "mod://my_game/spin.luau"
```

## What `self` is

Every callback gets `self` first. It is a table that belongs to one behaviour on one entity:

- `self.entity` is the entity, and `self.world` the world.
- Each property is a field: `self.speed`.
- Anything else you put on `self` stays between calls, for as long as the behaviour lives (`self.timer = 0` in `on_start`, `self.timer += dt` in `on_update`).

`self` is what `world:add_behaviour` returns and `world:get_behaviour(entity, module)` finds, so other scripts can read and call into a behaviour.

## The callbacks

All of them are optional. A module that has no `on_update` is never called every frame: a callback you do not write costs nothing.

| Callback | Called | Arguments |
| --- | --- | --- |
| `on_awake(self)` | Once, when the behaviour is made (its entity was loaded, spawned, or `add_behaviour` ran), before anything else. | |
| `on_enable(self)` | Right after `on_awake`, and every time the behaviour is switched on again. | |
| `on_start(self)` | Once, just before the first `on_fixed_update` or `on_update` the behaviour gets. | |
| `on_fixed_update(self, dt)` | Before each physics step, at the physics rate (`dt` is the step's length). Zero or several times in a frame. | `dt` seconds |
| `on_update(self, dt)` | Once per frame. | `dt` seconds of game time |
| `on_late_update(self, dt)` | Once per frame, after every `on_update` and after the transforms have been computed. | `dt` seconds |
| `on_disable(self)` | When the behaviour is switched off, and before `on_destroy`. | |
| `on_destroy(self)` | When the behaviour is removed, its entity is destroyed, or the game ends. | |
| `on_collision_enter(self, other, contact)` | The entity's body started touching another solid body. `contact` is a table with `point`, `normal` (from `self` toward `other`), `speed` (how fast they came together, m/s) and `surface` (the other's surface name). | `other` entity, `contact` table |
| `on_collision_exit(self, other)` | They stopped touching. | `other` entity |
| `on_trigger_enter(self, other)` | A body came into this entity's **trigger** (a `Collider` with `IsTrigger`, or a body with `is_sensor = true`), or this entity's body came into a trigger. | `other` entity |
| `on_trigger_exit(self, other)` | It left. | `other` entity |
| `on_contact_began(self, other, point, normal)` | The older form of `on_collision_enter`: `point` and `normal` as arguments, no `speed` or `surface`. Both are called when a module has both. | `other` entity, `point` and `normal` vectors |
| `on_contact_ended(self, other)` | The older form of `on_collision_exit`. | `other` entity |
| `on_sensor_entered(self, other)`, `on_sensor_exited(self, other)` | The older forms of `on_trigger_enter` and `on_trigger_exit`. | `other` entity |

### Physics events

The collision and trigger callbacks go to both entities: when `a` hits `b`, `a`'s behaviours are called with `other = b` and `b`'s with `other = a` (and the normal turned around). They are called after the physics step, in an order that is the same on
every run (by the entities' ids), and an entity that was destroyed is not called. Which bodies report, what happens when a body goes, and the worked example (a pickup zone and a crate that thuds) are in
[Rigidbodies and colliders](../physics/rigidbody-and-colliders.md#collision-and-trigger-events).

The rule that matters: **a collision is reported only when a behaviour listens to it** on one of the two entities (a body of a `Rigidbody` or `Collider` component; a body that a script made reports when it has `events = true`), and a trigger always reports. Put the behaviour on the entity that has the body.
There is no `on_collision_stay`.

### One frame

```
frame start      behaviours made since the last frame:   on_awake, on_enable
physics          for each physics step (0..n):            on_fixed_update
                 after the last step, the bodies are written back, then the collisions and triggers of the steps:  on_collision_*, on_trigger_*
Phase OnUpdate   first update of new behaviours:          on_start
                 every enabled behaviour:                 on_update
Phase PostUpdate transforms are computed, then:           on_late_update
                 transforms are computed again if any on_late_update ran
```

Where this sits among the other work of a frame:

![The steps of one frame in order: Steam and network, input, physics, world systems and behaviours, animation, tasks and tweens, audio, user interface, render, end of frame](../../assets/diagrams/frame-order.svg){ width="760" }

*A behaviour's callbacks are the "Physics" step (`on_fixed_update` before each step, then the collisions and triggers of the frame) and the "World systems" step (`on_awake`, `on_start`, `on_update`, transforms, `on_late_update`). Tasks and tweens run after them, so a tween sees what a behaviour wrote in the same frame.*

Within each step the order is deterministic: by entity (the order they were created in), and for one entity by the order its behaviours were added. A behaviour made inside a callback (`add_behaviour` in an `on_update`)
gets `on_awake` and `on_enable` at once and its `on_start` before its first update.

`on_late_update` is where a camera that follows something belongs: every `on_update` has moved its target by then, `WorldTransform` is up to date, and what the camera writes to `Transform` is composed the same frame.

## Properties

`properties` is a table of names and defaults. They are the behaviour's fields in the scene file, and what the Inspector shows.

```lua
M.properties = {
	speed = 90,                                              -- a number
	loop = true,                                             -- a boolean
	offset = Vector3(0, 2, 0),                               -- a vector
	label = "door",                                          -- a string: a constant of the script (see below)
	damage = { type = "int", default = 10, min = 0, max = 100, step = 5, category = "Combat" },
	tint = { type = "color", default = Vector3(1, 0.8, 0.2) },
	target = { type = "entity" },                            -- another entity
	mesh = { type = "asset", asset = "model" },              -- a file (here a model)
	debug = { type = "bool", default = false, hidden = true },
}
```

| `type` | What it is | In the Inspector |
| --- | --- | --- |
| `"number"` (or a plain number) | A 32-bit float | A drag field, a slider with `min` and `max` |
| `"int"` | A 32-bit integer | A drag field |
| `"bool"` (or a plain boolean) | `true` or `false` | A checkbox |
| `"vector"` (or a plain vector) | A `Vector3` | Three fields |
| `"color"` | A `Vector3` of linear red, green, blue | A colour picker |
| `"entity"` | An entity (0 for none) | A button that takes a dropped entity |
| `"asset"` | A file, of the `asset` kind (`"model"`, `"texture"`, ...) | The asset picker |

Other entries: `min`, `max`, `step`, `category` (a heading to group under), `hidden` and `read_only`. A plain value (`speed = 90`) is the short form of a `number`, `bool` or `vector` with that default.

A string is allowed as a plain default and is a **constant of the script**: it is copied onto `self`, but it is not saved with the scene and the Inspector does not show it. A property of another kind is an error that says so, and the behaviour is not made.

`enabled` is a property of every behaviour (a checkbox at the top): a behaviour that is not enabled is not called. The names `enabled`, `entity` and `world` are reserved.

### Where the values live

The values are stored in the entity, like any component's: a scene or prefab file saves them, a prefab instance overrides them field by field (and *Revert* and *Apply* work on them), copy and paste and undo carry them. The script's defaults fill in a
property that a scene file does not have, so adding a property to a module is safe: old scenes get the default. Removing or retyping one drops the old value from the entities the next time the module is read (when the project opens, and when its file changes).

`self.speed = 5` in a callback changes the script's copy of the value only; to change the saved value that the Inspector shows, write the component (`world:set`). The component is what a scene saves.

A behaviour is a component named after the file in capitals (`door_opener.luau` is `DoorOpener`; a file of a package gets the package's id in front: `mod://garden/door.luau` is `GardenDoor`), so scripts can also use it with `world:get`, `world:set` and `world:each` like a component.

## In the editor

- **Add:** *Add component > Behaviour* lists the scripts of the game's packages. Or drag a `.luau` from the Assets panel onto an entity in the Hierarchy, or onto the Inspector. With several entities selected, all get it.
  A package's entry scripts (the ones its `mod.wmod` runs once when the game starts) are not listed and are refused: they are not modules.
- **Inspector:** a behaviour is a component with the script's name as its heading (hover it for the file). The Inspector shows names as words (`max_speed` shows as *Max speed*) with the real name in the tooltip: scenes and scripts keep using `max_speed`. It folds like any component. Each property has the control for its type. *Reset to default*, *Remove component* and prefab overrides work as for any component.
- **Editing never runs a behaviour.** The callbacks run when the game runs: in a built game, in `--game`, and in the editor while you press Play. The Inspector reads the module's properties by loading the file, which runs its top level (the code outside the callbacks) once, in a separate script VM that has **no world** (and no physics, audio, UI, saves, Steam or network): the edited scene and the game's files cannot be touched by a module being inspected.
  So the rule is: **the top level of a behaviour module only defines the table** (and `require`s other modules, which follow the same rule). Anything that uses `world` or another engine object, such as `world:component("Transform")` or `saves:save(...)`, belongs in a callback (`on_awake` for what must be done once). A module that does otherwise fails to read, with this message in the editor: *the top-level code of a behaviour module runs in the editor without a world: move it into on_awake*.
- **Edits to the script** reload while the editor is open: properties added or removed show in the Inspector, and in Play the new functions are used at once (see [Hot reload](#hot-reload)).

**A script has to be in a package.** Scripts load from the folders of the game's packages (a folder under `packages/` with a `mod.wmod`, or a mod): a `.luau` in the game's root folder, or in a folder that is not a package, is refused as a behaviour with a message that says it is outside the folders scripts may load from. So **+ > Script** in a folder that is not in a package does not make the file yet: it asks *Which package?*, lists the game's packages and has a *New package...* button. Pick one and the script is made in it; or make a package first with **File > New package...** (or **+ > Package...**), which needs no restart: see [Packages in the editor](../editor/editor.md#packages).

![The question Which package?: a script is made in the Assets panel's root folder, and the list shows the package mygame with the buttons New package and Cancel](../../assets/screenshots/editor/script-which-package.png){ width="466" }

By hand it is a folder with a `mod.wmod` under `packages/`. The editor reads the packages when a session starts, so a package made outside the editor while it is open shows after the next Play and Stop, or when the project is opened again:

```sh
mkdir -p mygame/packages/mygame
echo '<Mod id="mygame" name="My Game" version="0.1.0" author="You"/>' > mygame/packages/mygame/mod.wmod
```

The package then shows in the Assets panel's tree as `mygame (package)`, its files are `mod://mygame/...`, and **+ > Script** inside it makes a behaviour.

**Add component > Behaviour** lists the scripts of the packages by their path:

![The Add component menu of the Inspector with Behaviour at its end; its submenu lists mod://mygame/Spin.luau and mod://mygame/Turret.luau](../../assets/screenshots/scripting/add-behaviour-menu.png){ width="460" }

A behaviour that has been added is a component in the Inspector, with *Enabled* and one control for each property, under the headings of their `category`. This script has a property of each kind (the `Turret` of the examples below, its numbers are the defaults of the module):

```lua
Turret.properties = {
	speed = { type = "number", default = 45, min = 0, max = 360, category = "Aim" },
	loop = { type = "bool", default = true, category = "Aim" },
	offset = { type = "vector", default = Vector3(0, 1.5, 0), category = "Aim" },
	damage = { type = "int", default = 10, min = 0, max = 100, step = 5, category = "Combat" },
	tint = { type = "color", default = Vector3(1, 0.8, 0.2), category = "Combat" },
	target = { type = "entity", category = "Combat" },
	mesh = { type = "asset", asset = "model", category = "Combat" },
	debug = { type = "bool", default = false, hidden = true },
}
```

![The Inspector of the Turret behaviour: Enabled, then Combat (Damage, Mesh, Target, Tint) and Aim (Loop, Offset, Speed); the hidden debug property is not shown](../../assets/screenshots/scripting/behaviour-properties.png){ width="345" }
*Damage is a slider with a step of 5, Mesh and Target take a dragged file and a dragged entity, Tint is a colour with a swatch, and `debug`, which is `hidden`, is not shown. The headings are the `category` values.*

The first behaviour, from the template, as it shows once it is on an entity:

![The Inspector of the ToyCar with its Transform, Model renderer and the Mygame spin component: Enabled and Speed 90](../../assets/screenshots/getting-started/first-game-behaviour.png){ width="345" }

**Try it: a spinning car.**

1. In a package folder, **+ > Script**, name it `Spin`.
2. Drag it onto an entity of the Hierarchy: a *... spin* component appears with *Speed* 90.
3. Press Play (F5). The entity turns about the vertical axis; select it while playing and watch its *Rotation* change (the Inspector is read-only while a game plays).
4. Press Stop: the entity is back as it was. Set *Speed* to 360 and play again: it turns four times as fast. Another entity that has the behaviour keeps its own *Speed*.

## Errors

A callback that raises an error is logged **once**, with the entity, the file and the callback, and **that behaviour on that entity** is switched off until its module is reloaded. Other behaviours, and the same module on other entities, go on.

```
[Script:garden] mod://garden/door.luau on entity 'Front door' (#412) failed in on_update and is disabled until its module is reloaded: door.luau:9: attempt to index nil with 'open'
```

Fix the file and save it: the hot reloader runs the new module and every behaviour that was switched off by an error is on again.

Callbacks run under the module's **owner**, like every script: a mod's behaviours get the mod's time budget and memory limit, not the base game's. A callback that runs over the budget is stopped with an error, which switches off that behaviour as above.

## Hot reload

When a module's file changes while the game runs, the behaviours that are alive keep their `self` (the fields set in `on_start` and the like) and get the **new functions**. A property that the new version adds takes its default on entities
that have no saved value for it. `on_awake` and `on_start` are not called again.

## Behaviour, system or task

| | Behaviour | System | Task |
| --- | --- | --- | --- |
| Is | The logic of one entity, in a file you attach | One function over every entity that has some components | A function that waits (`task.wait`) |
| Called | By the engine, per entity and per frame | By the engine, once per frame with every match | Once, and again when its wait is over |
| State | On `self`, per entity | In the components | In the function's locals |
| Best for | A door, a turret, a pickup, a camera rig; things you place and tune in the editor | Moving ten thousand bullets; anything bulk | Timers, cutscenes, spawn waves, "do this, wait, do that" |
| Edited in the Inspector | Yes (properties) | No | No |

They mix well: a behaviour's `on_start` can `task.spawn` a sequence, and a system can write what a behaviour reads.

### Performance

A callback is a Luau call with a pointer to `self` and `dt`; the engine builds the list of what to call when behaviours are made, removed or reloaded, and walks it each frame, so a frame with nothing to call does nothing and a module without
`on_update` is not in the list. A call costs more than one iteration of a system, because the system hands the function the component memory and a behaviour reads and writes through the world.

`Samples/Benchmarks/behaviours.luau` measures it: ten thousand entities moved along x, by an `on_update` per entity and by one system. In a debug build of the runtime the behaviours took about twice as long as the system. Measure your
case in a release build before choosing; the rule of thumb is a behaviour for tens or hundreds of things with logic of their own, a system for thousands of the same.

## Examples

### A door that opens when something enters its sensor

The entity has a trigger (a `Collider` with `IsTrigger`, or a body with `is_sensor = true`) around the doorway, and the door panel is a child. `open` is a property so each door can be set in the Inspector.

```lua
local Door = {}

Door.properties = {
	panel = { type = "entity" },                 -- the child that slides
	height = { type = "number", default = 3 },
	speed = { type = "number", default = 4 },
}

function Door.on_start(self)
	self.inside = 0
	self.closed_y = world:get(self.panel, world:component("Transform")).Position.y
end

function Door.on_trigger_enter(self, other)
	self.inside += 1
end

function Door.on_trigger_exit(self, other)
	self.inside -= 1
end

function Door.on_update(self, dt)
	local Transform = world:component("Transform")
	local position = world:get(self.panel, Transform).Position
	local target = self.closed_y + (if self.inside > 0 then self.height else 0)
	local y = position.y + math.clamp(target - position.y, -self.speed * dt, self.speed * dt)
	world:set(self.panel, Transform, { Position = Vector3(position.x, y, position.z) })
end

return Door
```

### A camera that follows a target

The camera runs in `on_late_update`: the target moved in `on_update`, so the camera never lags a frame behind.

```lua
local Follow = {}

Follow.properties = {
	target = { type = "entity" },
	offset = Vector3(0, 4, -8),
	stiffness = { type = "number", default = 8, min = 0 },
}

function Follow.on_late_update(self, dt)
	if self.target == 0 then
		return
	end
	local Transform = world:component("Transform")
	local goal = world:get(self.target, world:component("WorldTransform")).Position + self.offset
	local here = world:get(self.entity, Transform).Position
	local blend = 1 - math.exp(-self.stiffness * dt)
	world:set(self.entity, Transform, { Position = here + (goal - here) * blend })
end

return Follow
```

### A day and night cycle

On the entity that has the sun's `Light`: the sun turns about the x axis once per `day_length` seconds, and its brightness follows its height.

```lua
local Sun = {}

Sun.properties = {
	day_length = { type = "number", default = 120, min = 1 }, -- seconds for a whole day
	noon_intensity = { type = "number", default = 3 },
}

function Sun.on_start(self)
	self.time = 0.25 * self.day_length -- start in the morning
end

function Sun.on_update(self, dt)
	self.time = (self.time + dt) % self.day_length
	local angle = self.time / self.day_length * 2 * math.pi            -- 0 is sunrise
	local height = math.sin(angle)                                      -- 1 at noon, below 0 at night
	world:set(self.entity, world:component("Transform"), { Rotation = Quat.axisAngle(Vector3(1, 0, 0), -angle) })
	world:set(self.entity, world:component("Light"), { Intensity = self.noon_intensity * math.max(height, 0) })
end

return Sun
```

### A pickup that removes itself

```lua
local Pickup = {}

Pickup.properties = { value = { type = "int", default = 1 } }

function Pickup.on_collision_enter(self, other, contact)
	if world:has(other, world:component("Player")) then
		print(`picked up {self.value}`)
		world:destroy(self.entity)   -- on_disable and on_destroy run as it goes
	end
end

return Pickup
```

## Managing behaviours from scripts

| Call | What it does |
| --- | --- |
| `world:add_behaviour(entity, module, properties?)` | Attaches the module (its path, or the table `require` returned) and returns `self`. `properties` overrides defaults. It is an error to add the same module twice to one entity. `on_awake` and `on_enable` have run when it returns. |
| `world:get_behaviour(entity, module)` | `self` of the entity's behaviour of that module, or `nil`. |
| `world:remove_behaviour(entity, module)` | `on_disable` and `on_destroy`, then the behaviour is gone. Safe inside a callback, including the behaviour's own. |
| `world:set_behaviour_enabled(entity, module, enabled)` | Switches it off (`on_disable`) or on (`on_enable`). Setting its `enabled` field with `world:set`, or the Inspector's checkbox, does the same. |

Adding, removing, enabling and destroying are all allowed from inside callbacks. What is removed during a frame is not called again in it, and entities destroyed in an `on_update` do not get their later callbacks.

`world:add_behaviour` raises an error in a world where no game runs (the editor's editing view): there, a behaviour is only data.

## Limits

- A behaviour **runs only while a game runs.** In the editor, editing a scene calls nothing.
- A **string** property is a constant of the script, not data of the scene.
- **One behaviour per module per entity.** To have two of the same logic, make two modules, or put the second on a child entity.
- There is no per-entity *enabled* flag in the engine yet: the *enabled* property switches one behaviour, not an entity and its children.
- A script has no identity apart from its path: a scene names a behaviour's module by path, so renaming or moving the file breaks the reference (the console says which module cannot be read).

## Coming from other engines

If you know a game engine with per-object scripts, this table maps what you used to Weft. The names are the common ones; the details (the order inside a frame, what counts as a contact) are in the sections above.

| You may be looking for | In Weft |
| --- | --- |
| `Awake` | `on_awake(self)` |
| `OnEnable` | `on_enable(self)` |
| `Start` | `on_start(self)`: once, before the first update; the entity and the others made in the same frame already exist |
| `FixedUpdate` | `on_fixed_update(self, dt)`: before each physics step |
| `Update` | `on_update(self, dt)` |
| `LateUpdate` | `on_late_update(self, dt)` |
| `OnDisable` | `on_disable(self)` |
| `OnDestroy` | `on_destroy(self)` |
| `OnCollisionEnter`, `OnCollisionExit` | `on_collision_enter(self, other, contact)`, `on_collision_exit(self, other)` |
| `OnTriggerEnter`, `OnTriggerExit` | `on_trigger_enter(self, other)`, `on_trigger_exit(self, other)` |
| A public field on the script, shown in the editor | An entry of `properties` |
| `GetComponent` | `world:get_behaviour(entity, module)` for a script; `world:get(entity, Component)` for data |
| `AddComponent` of a script | `world:add_behaviour(entity, module, properties?)` |
| Destroying a script alone | `world:remove_behaviour(entity, module)` |
| Enabling a script | `world:set_behaviour_enabled(entity, module, true)` or its `enabled` property |
| A coroutine that waits | `task.spawn` with `task.wait`; see [Tasks](tasks.md) |
| A callback per frame for thousands of objects | A [system](scripting.md#ecs-from-scripts) |
| `Time.deltaTime` | The `dt` argument |

What is different: `self` is a table, not an object of a class; properties are declared in a table, not as fields of a class; an entity is a number and a behaviour is data on it, so a prefab can override a behaviour's property like any other field; and the same
entity can have several behaviours, called in the order they were added.

## Tests

`Tests/Weft.Scripting.Tests/BehaviourTests.cs` (the callbacks and their order, properties, add, remove and enable inside callbacks, errors, hot reload, owners' budgets, late update, scene round trip), `Tests/Weft.Host.Tests/BehaviourSessionTests.cs`
(fixed updates, contacts and sensors from a real physics world, editing against running), `Tests/Weft.Ecs.Tests/BehaviourComponentTests.cs` (prefab overrides, layout changes) and `Tests/Weft.Editor.Tests/BehaviourEditorTests.cs` (adding from the editor).
The C# side is in [Behaviours from C#](../../engine/hosting/behaviours.md).
