# Behaviours

A **behaviour** is a Luau module attached to an entity to give it per-entity logic (`on_start`, `on_update`, collision callbacks) and Inspector-editable properties. Use behaviours for individual objects (doors, turrets, pickups, cameras) and [systems](scripting.md#ecs-from-scripts) for bulk work across thousands of entities.

```lua
-- mod://mygame/spin.luau
local Spin = {}

Spin.properties = {
	speed = { type = "number", default = 90, min = 0, max = 720 },
}

function Spin.on_update(self, dt)
	local Transform = world:component("Transform")
	local rot = world:get(self.entity, Transform).Rotation
	local turn = Quat.axisAngle(Vector3(0, 1, 0), math.rad(self.speed) * dt)
	world:set(self.entity, Transform, { Rotation = turn * rot })
end

return Spin
```

Attach via **Add component > Behaviour**, drag the `.luau` file onto an entity in the editor, or attach from Luau:

```lua
local spin = world:add_behaviour(entity, require("./spin"), { speed = 45 }) -- or "mod://mygame/spin.luau"
```

## `self` and lifecycle callbacks

Every callback receives `self`—a per-entity table holding `self.entity`, `self.world`, every declared property, and any runtime state you assign to it. All callbacks are optional; omitted callbacks have zero per-frame cost.

| Callback | When it runs | Arguments |
| --- | --- | --- |
| `on_awake(self)` | Once on creation (scene load, spawn, `add_behaviour`), before anything else. | |
| `on_enable(self)` | After `on_awake` and whenever re-enabled. | |
| `on_start(self)` | Once, just before the first `on_fixed_update` or `on_update`. | |
| `on_fixed_update(self, dt)` | Before each physics step (0..n times per frame). | Fixed step `dt` (s) |
| `on_update(self, dt)` | Once per frame (game time). | Frame `dt` (s) |
| `on_late_update(self, dt)` | Once per frame after all `on_update` calls and transform composition (ideal for follow cameras). | Frame `dt` (s) |
| `on_net_tick(self, input, dt)` | Once per [replication](../network/replication.md#prediction) tick on server and owning client. | `input` table, `dt` |
| `on_disable(self)` | When disabled and before `on_destroy`. | |
| `on_destroy(self)` | On behaviour removal, entity destruction, or session end. | |
| `on_collision_enter(self, other, contact)` | Solid body contact started (`contact`: `{ point, normal, speed, surface }`). | `other` entity, `contact` |
| `on_collision_exit(self, other)` | Solid body contact ended. | `other` entity |
| `on_trigger_enter(self, other)` | Entered a trigger (`IsTrigger` / `is_sensor = true`). | `other` entity |
| `on_trigger_exit(self, other)` | Left a trigger. | `other` entity |

> **Legacy physics names:** `on_contact_began(self, other, point, normal)`, `on_contact_ended`, `on_sensor_entered`, and `on_sensor_exited` are still supported alongside the newer names.

### Frame order

![The steps of one frame in order: Steam and network, input, physics, world systems and behaviours, animation, tasks and tweens, audio, user interface, render, end of frame](../../assets/diagrams/frame-order.svg){ width="760" }

*`on_fixed_update` and physics events run in **Physics**; `on_awake`, `on_start`, `on_update`, transforms, and `on_late_update` run in **World systems** (before tasks and tweens).*

Execution order within each phase is deterministic: entity creation order, then the order behaviours were added to each entity. If any `on_late_update` runs, transforms are recomputed the same frame.

### Physics events

- Both entities receive callbacks (`other` swapped, `contact.normal` pointing from `self` to `other`) deterministically after the physics step.
- Solid collisions report only when a behaviour on either body implements a collision callback (script bodies also need `events = true`); triggers always report. No `on_collision_stay`.
- Attach the behaviour to the entity owning the `Rigidbody` or `Collider` ([Rigidbodies and colliders](../physics/rigidbody-and-colliders.md#collision-and-trigger-events)).

## Properties

Declare Inspector-editable, scene-saved fields in `M.properties`. Plain values (`speed = 90`, `loop = true`, `offset = Vector3(0, 2, 0)`) are shorthand for `number`, `bool`, and `vector`.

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

| `type` | Storage | Inspector control |
| --- | --- | --- |
| `"number"` | 32-bit float | Drag field, or slider when `min` and `max` are set |
| `"int"` | 32-bit integer | Drag field / slider |
| `"bool"` | Boolean | Checkbox |
| `"vector"` | `Vector3` | X / Y / Z fields |
| `"color"` | Linear RGB `Vector3` | Colour picker |
| `"entity"` | Entity ID (`0` = none) | Drag-and-drop entity slot |
| `"asset"` | Asset handle (`asset = "model" \| "texture" \| ...`) | Asset picker |

**Optional descriptors:** `default`, `min`, `max`, `step`, `category` (Inspector group heading), `hidden`, `read_only`, and `replicated` ([Replication](../network/replication.md#behaviour-properties)).

- **Strings:** A plain string default (`label = "door"`) is copied onto `self` as a script constant—it is not saved to scenes or shown in the Inspector.
- **Reserved names:** `enabled` (auto-added boolean checkbox on every behaviour), `entity`, and `world`.
- **Component backing:** Properties are stored in an ECS component named `<PackageId><FileName>` in PascalCase (e.g., `mod://garden/door.luau` -> `GardenDoor`), supporting scenes, prefab overrides, and `world:get` / `world:set` / `world:each`. Assigning `self.speed = 5` updates only the runtime instance; call `world:set` to update the backing component.

## In the editor

- **Packages required:** Behaviours must live in a package (`packages/<id>/` with `mod.wmod`), not the game root. **+ > Script** outside a package prompts **Which package?** (or create one via **File > New package...**). Entry scripts in `mod.wmod` cannot be attached as behaviours.
- **No world at top level:** The editor inspects `properties` in an isolated VM **without `world` or engine globals**. Keep top-level code to table declarations and `require`s; put `world:component(...)` and setup in `on_awake` or `on_start`.
- **Execution:** Callbacks run only in Play mode or `Weft.Runtime`, never while editing.

![The question Which package?: a script is made in the Assets panel's root folder, and the list shows the package mygame with the buttons New package and Cancel](../../assets/screenshots/editor/script-which-package.png){ width="466" }

![The Add component menu of the Inspector with Behaviour at its end; its submenu lists mod://mygame/Spin.luau and mod://mygame/Turret.luau](../../assets/screenshots/scripting/add-behaviour-menu.png){ width="460" }

![The Inspector of the Turret behaviour: Enabled, then Combat (Damage, Mesh, Target, Tint) and Aim (Loop, Offset, Speed); the hidden debug property is not shown](../../assets/screenshots/scripting/behaviour-properties.png){ width="345" }

*`Turret.properties` grouped by `category`; `hidden` fields are omitted.*

![The Inspector of the ToyCar with its Transform, Model renderer and the Mygame spin component: Enabled and Speed 90](../../assets/screenshots/getting-started/first-game-behaviour.png){ width="345" }

## Managing behaviours from Luau

| Method | Description |
| --- | --- |
| `world:add_behaviour(entity, module, props?)` | Attaches a module (path or `require`d table), runs `on_awake` and `on_enable`, and returns `self`. Errors if already attached or in edit mode. In a `world:each` or `world:system` callback, and in `on_disable` and `on_destroy`, changes wait until the callback ends: there it returns `nil`, and the behaviour starts afterwards. |
| `world:get_behaviour(entity, module)` | Returns the behaviour's `self` table, or `nil`. |
| `world:remove_behaviour(entity, module)` | Runs `on_disable` and `on_destroy`, then detaches. Safe inside callbacks. |
| `world:set_behaviour_enabled(entity, module, enabled)` | Toggles enabled state (`on_enable` / `on_disable`), equivalent to setting the component's `enabled` field. |

### Minimal trigger example

```lua
local Door = {}
Door.properties = { panel = { type = "entity" }, height = 3, speed = 4 }

function Door.on_start(self)
	self.inside = 0
	self.closed_y = world:get(self.panel, world:component("Transform")).Position.y
end

function Door.on_trigger_enter(self) self.inside += 1 end
function Door.on_trigger_exit(self) self.inside -= 1 end

function Door.on_update(self, dt)
	local T = world:component("Transform")
	local p = world:get(self.panel, T).Position
	local goal = self.closed_y + (if self.inside > 0 then self.height else 0)
	local y = p.y + math.clamp(goal - p.y, -self.speed * dt, self.speed * dt)
	world:set(self.panel, T, { Position = Vector3(p.x, y, p.z) })
end

return Door
```

## Errors and hot reload

### Errors

A callback error (or mod time-budget overrun) is logged once with entity, file, and callback name, and **disables only that behaviour instance** until the module reloads. Other entities and behaviours continue running. Behaviours of a mod that used up its time for the frame are skipped in that frame, not disabled.

### Hot reload

When a behaviour file is saved during Play or `--watch`, live instances keep their `self` state and swap in the new functions (without re-running `on_awake` or `on_start`). New properties receive defaults, removed/retyped properties are dropped on reload, and error-disabled instances re-enable automatically. A module that could not be loaded at all (a syntax error, a property that is not valid) is tried again whenever a script file is saved, and its behaviours start then.

## Behaviour, system, or task

| | Behaviour | System | Task |
| --- | --- | --- | --- |
| **Scope** | Logic for one entity | Bulk query over all matching entities | Coroutine that waits (`task.wait`) |
| **State** | On `self` + backing component | ECS components | Function locals |
| **Inspector** | Yes (`properties`) | No | No |
| **Best for** | Tens/hundreds of distinct objects (doors, cameras, pickups) | Thousands of uniform entities (bullets, particles) | Timers, waves, sequences ([Tasks](tasks.md)) |

## Limits

- **One instance per module per entity:** Use separate modules or a child entity for duplicates.
- **Path-bound identity:** Scenes reference behaviour modules by path, so moving or renaming a `.luau` file breaks the reference.
- **No per-entity enabled flag:** `enabled` toggles an individual behaviour, not an entity subtree.
- **No string scene properties:** String defaults are script constants only.

## Coming from other engines

| Concept | Weft |
| --- | --- |
| `Awake` / `OnEnable` / `Start` | `on_awake` / `on_enable` / `on_start` |
| `FixedUpdate` / `Update` / `LateUpdate` | `on_fixed_update` / `on_update` / `on_late_update` |
| `OnDisable` / `OnDestroy` | `on_disable` / `on_destroy` |
| `OnCollisionEnter` / `OnTriggerEnter` | `on_collision_enter` / `on_trigger_enter` |
| `GetComponent` / `AddComponent` | `world:get_behaviour` (or `world:get`) / `world:add_behaviour` |
| `Time.deltaTime` / Coroutines | `dt` (or `world.delta_time`) / `task.spawn` + `task.wait` ([Tasks](tasks.md)) |
