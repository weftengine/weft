# Physics

Weft uses Jolt Physics for rigidbody simulation, queries, character controllers, vehicles, joints, and ragdolls. Scripts access the simulation through the global `physics`.

Create bodies either declaratively with `Collider` and `Rigidbody` components ([Rigidbodies and colliders](rigidbody-and-colliders.md)) or dynamically from scripts with `BodyDesc` and `physics:add_body`. All queries, forces, events, [force zones](force-zones.md), [joints](joints.md), [vehicles](vehicles.md), and [ragdolls](ragdolls.md) work on both.

```lua
local Transform = world:component("Transform")

local ground = world:create_entity("ground")
world:set(ground, Transform, { Position = Vector3(0, -1, 0), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
local floor = BodyDesc.new()
floor.shape, floor.motion = PhysicsShape.box(Vector3(100, 1, 100)), "static"
physics:add_body(ground, floor)

local crate = world:create_entity("crate")
world:set(crate, Transform, { Position = Vector3(0, 5, 0), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
local body = BodyDesc.new()
body.shape, body.mass, body.events = PhysicsShape.box(Vector3(0.5, 0.5, 0.5)), 20, true
physics:add_body(crate, body)

physics.contact_began:connect(function(a, b, point, normal) print("hit", a, b, point) end)
local hit, entity, point, normal, distance = physics:raycast(Vector3(0, 10, 0), Vector3(0, -1, 0), 50)
```

![Fifteen crates in a pyramid, a heavy ball hitting it from the left and the crates scattering until they come to rest](../../assets/screenshots/physics/pyramid.gif){ width="600" }

*Dynamic pyramid struck by an 800 kg ball at 60 Hz.*

![The pyramid collapsing, each crate and the ball drawn as colored wireframes over the models](../../assets/screenshots/physics/debug-draw-shapes.jpg){ width="720" }

*Same scene with `physics.debug_draw = true`.*

## Simulation step and pausing

- **Fixed timestep**: 60 Hz default (max 4 substeps/frame so slow frames drop time rather than spiral). Deterministic across OSes and thread counts.
- **Per-step signal**: Connect to `physics.stepping` for fixed-step logic (continuous forces, vehicle inputs).
- **Interpolation**: Moving dynamic transforms blend between the last two steps; resting bodies snap to their exact pose. Call `physics:pose(entity)` for the uninterpolated pose.
- **Large worlds**: Simulation positions use double precision (accurate past 10,000 km). Since Luau `vector` is float, keep script math relative to a nearby reference point far from the origin.
- **Pausing**: `physics.paused = true` freezes stepping while preserving poses and velocities.

## Scripted bodies

Configure a reusable `BodyDesc` and call `physics:add_body(entity, desc)`. The entity gets a `Transform` if absent and spawns at its current world pose. Call `physics:remove_body(entity)` or destroy the entity to remove the body.

| `motion` | Behavior |
|---|---|
| `static` | Immovable (ground, walls); `physics:teleport` moves slowly. |
| `kinematic` | Follows entity `Transform` each step; pushes dynamic bodies. |
| `dynamic` | Simulated; writes world pose back to local `Transform` (scale untouched). |

| `BodyDesc` field | Description |
|---|---|
| `shape`, `motion` | `PhysicsShape` (required) and `"dynamic"` (default), `"kinematic"`, or `"static"`. |
| `mass`, `density` | Mass in kg (overrides `density`), or density in kg/m³ (default `1000`). |
| `material` | Shared `.wphy` material (friction, restitution, density, surface). |
| `friction`, `restitution` | Friction (`0.5`), bounce (`0`); override `material`. |
| `gravity_factor` | Gravity multiplier (also supports damping and starting velocities). |
| `layers`, `mask` | 14-bit collision membership (`1`) and mask (all). |
| `is_sensor`, `events` | Trigger volume (non-blocking) / emit contact signals. |
| `allow_sleeping`, `start_asleep`, `bullet` | Sleep control and continuous collision detection (CCD). |
| `lock_position`, `lock_rotation` | Locked world axes, e.g. `{ "x", "z" }`. |
| `center_of_mass` | Local center-of-mass offset. |

**Hierarchy rule**: Ancestors of a body cannot be dynamic bodies (`add_body` refuses); static, kinematic, or non-physics parents are fine.

### Physics materials

Load a `.wphy` [physics material](../assets/formats.md#implemented-formats) (optional `parent` inheritance) and assign `desc.material`:

```lua
local desc = BodyDesc.new()
desc.shape = PhysicsShape.box(Vector3(0.5, 0.5, 0.5))
desc.material = assets:load_physics_material("res://packages/core/physics/ice.wphy")
physics:add_body(crate, desc)
print(physics:get_surface(crate)) -- "ice"
```

Explicit `desc` fields override the material; `mass` overrides `density`. Contacts combine using geometric mean friction and maximum restitution.

### Shapes

`PhysicsShape` instances are reference-counted and shareable (`volume`, `center_of_mass`, `is_valid_scale(scale)`). Entity world scale is baked at creation; invalid non-uniform scales error, and later scale edits require recreating the body.

| Constructor | Notes |
|---|---|
| `box(halfExtents)`, `sphere(radius)` | Box from half-extents; sphere requires uniform scale. |
| `capsule(halfHeight, radius)`, `cylinder(halfHeight, radius)` | Aligned along Y. |
| `convex_hull(points)` | Single convex hull. |
| `mesh(vertices, indices)`, `height_field(heights, size, offset, scale)` | **Static and kinematic only**. |
| `compound(children, positions, rotations)` | Multi-part shape. |
| `offset(shape, pos, rot)`, `scaled(shape, scale)` | Local transform wrappers. |

### Shapes from models

Add `<Collision kind="..."/>` in a model's `.wimp` [import sidecar](../assets/import.md#model-settings) and load via `assets:load_physics_shape(path)` (cached per model):

| `kind` | Shape | Dynamic | Best for |
|---|---|---|---|
| `box` | Offset bounding box | Yes | Crates, pickups, triggers |
| `convex_hull` | Single convex hull | Yes | Rocks, barrels, convex props |
| `decomposed` | Compound of convex hulls (16 default) | Yes | Concave movers (cups, chairs, cars) |
| `mesh` | Exact triangle mesh | **No** | Static buildings, level geometry |

```xml
<!-- models/cup.glb.wimp -->
<Import><Collision kind="decomposed" maxHulls="12" resolution="200000"/></Import>
```

```lua
local desc = BodyDesc.new()
desc.shape = assets:load_physics_shape("mod://core/models/cup.glb")
physics:add_body(cup, desc)
```

![A hollow cup drawn with its twelve collision hulls as orange wireframes, and a ball lying inside it](../../assets/screenshots/physics/decomposed-cup.jpg){ width="720" }

*`decomposed` cup with 12 convex hulls (`physics.debug_draw = true`).*

## Layers

Bodies use 14 collision layers (`layers` bitmask, default `1`; `mask` default all). Two bodies collide only if each is in the other's mask; static and kinematic pairs never collide.

## Events

Bodies with `events = true` and all sensors fire main-thread signals after each frame's steps (safe to add/remove bodies inside handlers):

| Signal | Arguments |
|---|---|
| `physics.contact_began` / `contact_ended` | `a, b, point, normal` / `a, b` (sleeping keeps contacts) |
| `physics.sensor_entered` / `sensor_exited` | `sensor, other` |
| `physics.body_woke` / `body_slept` | `entity` |

For authored bodies, prefer behaviour callbacks ([Collision and trigger events](rigidbody-and-colliders.md#collision-and-trigger-events)). Removing a body ends its active pairs; no contact is ever lost, however many there are in a step (`physics.dropped_events` counts bodies that woke or fell asleep and were not reported, past 4096 events in a step).

## Queries

Queries inspect the world in metres (directions need not be normalized; sensors ignored unless requested).

| Query | Returns | Notes |
|---|---|---|
| `raycast(origin, dir, maxDist, mask?, ignore?)` | `hit, entity, point, normal, dist` | Nearest ray hit (single `ignore` entity). |
| `raycast_all(origin, dir, dist, options?)` | `{ hit, ... }` | All ray hits, nearest first. |
| `cast_sphere(origin, dir, r, maxDist, mask?, ignore?)` | `hit, entity, point, normal, dist` | Nearest swept sphere hit. |
| `cast(shape, origin, dir, dist, options?)` | `hit` or `nil` | Nearest swept shape hit. |
| `cast_all(shape, origin, dir, dist, options?)` | `{ hit, ... }` | All swept shape hits, nearest first. |
| `overlap_sphere(center, r, mask?, ignore?)` | `{ entity, ... }` | Entities overlapping sphere. |
| `overlap_box(center, rot, halfExtents, mask?, ignore?)` | `{ entity, ... }` | Entities overlapping oriented box. |
| `overlap(shape, pos, rot?, options?)` | `{ hit, ... }` | Overlaps, deepest first. |
| `closest_point(entity, point, maxDist?)` | `{ point, normal, distance, inside }` or `nil` | Nearest surface point (`maxDist` default `100`). |
| `entities_at(point, options?)` | `{ entity, ... }` | Solid bodies containing `point` (skips meshes). |

- **Options**: `mask` (14-bit), `ignore` (entity list), `triggers = true` (include sensors), `back_faces = true` (hit mesh/heightfield backs), `limit` (max hits).
- **Shape tables** (full `Collider` dimensions; optional `rotation = Quat`): `{ kind = "box", size = Vector3(...) }`, `{ kind = "sphere", radius = r }`, `{ kind = "capsule" | "cylinder", radius = r, height = h }`, or `{ entity = e }` (uses `e`'s colliders and rotation, ignoring `e`).
- **Hit fields**: `entity`, `point`, `normal` (outward), `distance`, `fraction` (`0..1`), `penetration`.

```lua
local ground = physics:cast({ kind = "capsule", radius = 0.3, height = 1.8 }, (physics:pose(player)), Vector3(0, -1, 0), 0.2, { ignore = { player } })
local zones = physics:entities_at(player_pos, { triggers = true })
```

![A yellow line from the left ends at a red marker on a cube with a green arrow along the surface normal; on the right a blue box outlines the zone with a ball in it](../../assets/screenshots/physics/raycast-sensor.jpg){ width="720" }

*Raycast hitting a static cube while passing through the blue sensor zone.*

## Controlling bodies

`get_linear_velocity`, `set_linear_velocity`, `get_angular_velocity`, `set_angular_velocity`, `add_force` (N, next step only), `add_torque`, `add_impulse` (N·s), `wake`, `is_awake`, `get_mass`, `pose`, and `teleport(entity, pos, rot)` (no interpolation).

Numbers have to be finite: a NaN or infinite velocity, force, position or shape size (the result of `0/0`, say) is a script error and leaves the body as it was.

## Character controller

`physics:create_character(entity, height, radius, layers?, mask?)` creates a capsule controller (feet at entity origin) that slides along walls, climbs steps up to `0.4 m` and slopes up to `max_slope_degrees` (`50°`, read-only), sticks to downhill slopes, rides moving platforms, and pushes dynamic bodies without being pushed.

- **Control**: `desired_velocity` (horizontal), `jump(speed)` (ground only), `teleport(pos)`, `set_rotation(rot)`.
- **Climb, swim, fly**: with `use_gravity = false` the character does not fall, and goes up and down as `desired_velocity` says.
- **Move by a distance**: `move_by(offset, seconds)` moves it by what a frame moved, such as an animation: call it every frame. [Root motion](../graphics/root-motion.md) does it by itself.
- **Read**: `is_on_ground`, `ground_velocity`, `velocity`, `position`, `rotation`.
- **End**: Destroying the entity (`world:destroy(entity)`) ends its character.

## Debug drawing

- `physics.debug_draw = true` (or **Physics shapes** in the dev overlay) draws wireframes for bodies, joints, vehicles, and character capsules.
- `physics.debug_queries = true` draws the last 64 queries of the frame (rays, sweeps, overlaps, hit markers, and normals).

## Limitations

Soft bodies and runtime shape/scale changes are not supported yet (recreate the body to change shape or scale).
