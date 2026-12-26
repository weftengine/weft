# Rigidbodies and colliders

Add physics directly in scenes and [prefabs](../scenes/prefabs.md) without scripts: a **`Collider`** creates a static shape, and adding a **`Rigidbody`** makes it move. Authored bodies work alongside scripted bodies ([Physics](physics.md)) and accept all `physics` forces, velocities, queries, and [joints](joints.md).

![A pyramid of six crates and a hollow cup with a ball in it, drawn with the collision shapes as colored wireframes over the models](../../assets/screenshots/physics/authored-colliders.jpg){ width="720" }

*Authored `Collider` and `Rigidbody` components at runtime (`physics.debug_draw = true`).*

## How authored bodies work

- **Static**: `Collider` with no `Rigidbody` on itself or any ancestor.
- **Dynamic / kinematic**: `Rigidbody` merges colliders on itself and descendants into one compound body. A child with its own `Rigidbody` is a separate body (cannot nest dynamic under dynamic). A `Rigidbody` with no colliders creates no body and logs a warning.
- **Lifecycle**: Bodies spawn on play/start and rebuild next frame on component changes (or immediately via `physics:sync_components()`). Scripted bodies (`physics:add_body`) take precedence until removed.

## Collider component

Every field defaults to `0`, so `<Collider/>` on a `ModelRenderer` entity auto-fits a box to the model. Enums are integers in XML and Luau.

| Property | Default | Description |
|---|---|---|
| `Shape` | `0` | `0` Box, `1` Sphere, `2` Capsule, `3` Cylinder, `4` Model. |
| `Size` | `0 0 0` | Full box size in local space (`0` per axis fits model, or `1` if none). |
| `Radius`, `Height` | `0`, `0` | Sphere/capsule/cylinder radius (`0` fits model / `0.5`) and Y height (`0` fits model / `2` capsule / `1` cylinder). |
| `Center`, `Rotation` | `0 0 0` | Local offset (added to auto-fit center) and Euler degrees (X, Y, Z). |
| `Model` | none | Model for `Shape="4"` or auto-fitting (`0` uses entity's `ModelRenderer`). |
| `IsTrigger` | `false` | Non-blocking sensor volume. |
| `Layer`, `Mask` | `0`, `0` | Collision layer (`0`–`13`) and mask bitmask (`0` = all; use `8192` for empty layer 13 to collide with nothing). |
| `Material` | none | `.wphy` [physics material](../assets/formats.md#implemented-formats) (defaults: friction `0.5`, restitution `0`, density `1000` kg/m³). |

- **Scale & compounds**: Entity hierarchy scale stretches shapes at creation (non-uniform on spheres/capsules stretches evenly with warning; later edits need component reset). Compound bodies union all child layers/masks and take the first named `.wphy` material.
- **Model shapes (`Shape="4"`)**: Uses imported `<Collision>` ([Shapes from models](physics.md#shapes-from-models)). `mesh` shapes are **static/kinematic only** (skipped with error on dynamic bodies; use `decomposed` or `convex_hull`).

## Rigidbody component

| Property | Default | Description |
|---|---|---|
| `Motion` | `0` | `0` Dynamic, `1` Kinematic (follows `Transform`), `2` Static. |
| `Mass` | `0` | Dynamic kg (`0` computes from collider volume × material density). |
| `LinearDamping`, `AngularDamping` | `0` | Fraction of velocity lost/s (`0.05` when added via Editor). |
| `GravityScale`, `NoGravity` | `0`, `false` | Gravity multiplier (**`0` means `1.0`**; negative lifts) / disable gravity. |
| `LockPosition`, `LockRotation` | `0` | World-axis lock bitmask: `1` X, `2` Y, `4` Z (`5` = X + Z). |
| `NeverSleep`, `StartAsleep`, `Bullet` | `false` | Keep active / spawn asleep / continuous collision detection. |
| `CenterOfMassOffset` | `0 0 0` | Local offset from geometric center (scaled by entity scale). |
| `InitialLinearVelocity`, `InitialAngularVelocity` | `0 0 0` | Velocities when body is created. |

## Compound bodies and triggers

Place colliders on child entities under a `Rigidbody` for multi-part shapes (child transforms bake at creation):

```xml
<Entity id="1" name="dumbbell">
  <Transform Position="0 3 0" Rotation="0 0 0 1" Scale="1 1 1"/><Rigidbody/>
  <Entity id="2" name="bar"><Transform Position="0 0 0"/><Collider Shape="3" Radius="0.05" Height="1.2" Rotation="0 0 90"/></Entity>
  <Entity id="3" name="weight"><Transform Position="-0.6 0 0"/><Collider Shape="1" Radius="0.2"/></Entity>
</Entity>
```

**Triggers (`IsTrigger="true"`)**: A trigger with no `Rigidbody` is a static zone; a `Rigidbody` with only triggers is a moving zone; a trigger on a **child** of a solid body becomes a separate attached sensor. A trigger on the **same entity** as a `Rigidbody` with solid children blocks like a solid collider (with a warning).

## Collision and trigger events

[Behaviours](../scripting/behaviours.md#physics-events) on a body's root entity (`Rigidbody`, static `Collider`, or trigger) receive callbacks:

| Callback | Fired when | Arguments |
|---|---|---|
| `on_collision_enter(self, other, contact)` | Solid contact starts | `other`; `contact = { point, normal, speed, surface }` (`normal`: `self`→`other`, `surface`: `other`'s material). |
| `on_collision_exit(self, other)` | Solid contact ends | `other`. |
| `on_trigger_enter(self, other)` / `exit` | Body enters / exits trigger | `other` (both entities notified). |

- **Opt-in & semantics**: Solid collisions report only when a behaviour defines a collision callback (or scripted `events = true`); triggers always report (also emitting `physics.sensor_entered` / `sensor_exited`). One enter/exit per body pair (no `stay`); a body that falls asleep is still in the trigger, or on what it lies on.
- **Determinism & cleanup**: Callbacks run deterministically after each step. Removing/destroying a body sends exit to surviving partners (check `world:is_alive(other)`). No contact is ever lost; past 4096 events in a step, bodies that wake or fall asleep are not reported, and `physics.dropped_events` counts them.

```lua
-- pickup.luau on a trigger entity
local Pickup = { properties = { value = { type = "int", default = 1 } } }
function Pickup.on_trigger_enter(self, other)
	if world:has(other, world:component("Player")) then
		print(`picked up {self.value}`)
		world:destroy(self.entity)
	end
end
return Pickup
```

```lua
-- thud.luau on a dynamic crate
local Thud = {}
function Thud.on_collision_enter(self, other, contact)
	if contact.speed > 2 then print(`thud on {contact.surface} at {string.format("%.1f", contact.speed)} m/s`) end
end
return Thud
```

## In the editor

- **Adding**: **Add component > Physics** (*Rigidbody*, *Collider*, *Rigidbody and box collider*, *Joint*) or **Create > Physics** in Hierarchy.
- **Collider Inspector**: Shows active shape fields, **Fit to model bounds** (undoable across selection), layer list, mask checkboxes (all checked = `0`; last box stays checked), `.wphy` picker, and red warnings for missing/invalid model shapes.
- **Rigidbody Inspector**: Hides dynamic fields for Kinematic/Static, shows `GravityScale = 0` as `1`, lock checkboxes, and missing-collider errors.
- **Viewport gizmos**: Toolbar **Colliders** menu (*Off*, *Selected* default, *All*) draws green colliders (yellow triggers) including compound children; saved in [editor preferences](../editor/index.md#preferences). **Play** simulates (Inspector read-only); **Stop** restores transforms.

![The Inspector of a crate with a box Collider and a dynamic Rigidbody](../../assets/screenshots/physics/inspector-collider-rigidbody.png){ width="345" }

*Box `Collider` and dynamic `Rigidbody` in the Inspector.*

![The Inspector of a cup with a model Collider that has 12 hulls](../../assets/screenshots/physics/inspector-model-collider.png){ width="345" }

*Model `Collider` showing imported hull count.*

![The constraints, sleeping and starting velocity of a Rigidbody in the Inspector](../../assets/screenshots/physics/inspector-rigidbody-settings.png){ width="345" }

*Axis locks, sleep flags, and initial velocities.*

![The viewport with the colliders of a crate, a ball, a cup and the ground drawn as green outlines](../../assets/screenshots/physics/collider-gizmos.jpg){ width="720" }

*Viewport gizmos (*Colliders: All*), including the cup's 12 decomposed hulls.*

## Scripting and live changes

```lua
local Transform, Collider, Rigidbody = world:component("Transform"), world:component("Collider"), world:component("Rigidbody")
local barrel = world:create_entity("barrel")
world:set(barrel, Transform, { Position = Vector3(0, 4, 0), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
world:set(barrel, Collider, { Shape = 3, Radius = 0.3, Height = 0.9 })
world:set(barrel, Rigidbody, { Mass = 40, LockRotation = 5 })
physics:sync_components() -- create immediately instead of next frame
physics:add_impulse(barrel, Vector3(120, 0, 0))
print(physics:get_mass(barrel), physics.authored_body_count)
```

| Runtime change | Result |
|---|---|
| Add, set, or remove `Collider` / `Rigidbody` | Rebuilds body group next frame, keeping velocity. |
| Destroy entity | Removes body immediately. |
| Set `Transform` (dynamic / static) | Ignored; use `physics:teleport(entity, pos, rot)`. |
| Set `Transform` (kinematic) | Body follows `Transform`. |
| Change scale | Applies only when a physics component is set again. |
| Reparent (`set_parent`) | Rebuilds old and new body groups next frame. |
| Edit `.wphy` or reimport model | Applies on next body creation/rebuild. |
