# Physics

`Weft.Physics` is Jolt Physics for the ECS: entities get **bodies**, the simulation steps at a fixed rate, and the entities' transforms follow. The raw library is in
[Native libraries](../../engine/native/native-libraries.md#jolt-physics-weftnativejolt); this is what the engine makes of it. In a game, scripts see the world as the global `physics`.

There are two ways to give an entity a body, and they work side by side:

- **Authored**: put a `Collider` (and a `Rigidbody`, to make it move) on the entity in the scene, with no script. This is how most games build levels and props, and it is what the Inspector edits:
  see [Rigidbodies and colliders](rigidbody-and-colliders.md).
- **Scripted**: describe a body with a `BodyDesc` and call `physics:add_body(entity, desc)`, as on this page. This is for bodies a script decides on at run time, and for everything the components cannot say.

The queries, events, forces and vehicles below work on both. Bodies are held to each other, or to the world, by [joints](joints.md): hinges, sliders, ropes and more, also data alone. A skinned character can fall apart into a [ragdoll](ragdolls.md) made from its skeleton when it is imported.

```lua
local Transform = world:component("Transform")
local ground = world:create_entity("ground")
world:set(ground, Transform, { Position = Vector3(0, -1, 0), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
local floor = BodyDesc.new()
floor.shape = PhysicsShape.box(Vector3(100, 1, 100))        -- half extents
floor.motion = "static"
physics:add_body(ground, floor)

local crate = world:create_entity("crate")
world:set(crate, Transform, { Position = Vector3(0, 5, 0), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
local body = BodyDesc.new()
body.shape = PhysicsShape.box(Vector3(0.5, 0.5, 0.5))
body.mass = 20
body.events = true                                           -- report its contacts
physics:add_body(crate, body)

physics.contact_began:connect(function(a, b, point, normal) print("hit", a, b, point) end)
local hit, entity, point, normal, distance = physics:raycast(Vector3(0, 10, 0), Vector3(0, -1, 0), 50)
```

## A worked example: a pyramid of crates

A ground, fifteen crates and a heavy ball, in one script (`main.luau` of a [game](../packages/packages.md); the models are the example shapes from
[`Docs/assets/examples/models`](https://github.com/weftengine/weft/tree/main/Docs/assets/examples/models), copied to the package's `models` folder). The ground and the crates are bodies; the models are only what you
see, so a body and its picture are two components of the same entity.

```lua
local Transform = world:component("Transform")
local ModelRenderer = world:component("ModelRenderer")
local Light = world:component("Light")
local SkyEnvironment = world:component("SkyEnvironment")
local CameraComponent = world:component("CameraComponent")
local MainCamera = world:component("MainCamera")

local function place(name, position, scale, rotation)
	local e = world:create_entity(name)
	world:set(e, Transform, { Position = position, Rotation = rotation or Quat.identity, Scale = scale or Vector3(1, 1, 1) })
	return e
end
local function body(entity, shape, motion, mass)
	local desc = BodyDesc.new()
	desc.shape = shape
	desc.motion = motion
	if mass then desc.mass = mass end
	desc.restitution = 0.2
	desc.friction = 0.6
	physics:add_body(entity, desc)
end

-- The ground: a model to see and a static box to stand on (half extents: a box 18 m wide and 1 m thick).
world:set(place("ground", Vector3(0, 0, 0), Vector3(1000, 1, 1000)), ModelRenderer, { Model = models:load("res://models/plane.glb") })
body(place("ground body", Vector3(0, -0.5, 0)), PhysicsShape.box(Vector3(9, 0.5, 9)), "static")

-- Fifteen crates in a pyramid. The entity's position is where the body starts; afterwards the body moves the entity.
local cube, crate_shape = models:load("res://models/cube.glb"), PhysicsShape.box(Vector3(0.5, 0.5, 0.5))
for row = 0, 4 do
	for i = 0, 4 - row do
		local crate = place("crate " .. row .. "," .. i, Vector3((i - (4 - row) / 2) * 1.05, 0.5 + row, 0))
		world:set(crate, ModelRenderer, { Model = cube })
		body(crate, crate_shape, "dynamic", 20)
	end
end

-- A heavy ball, thrown at it.
local ball = place("ball", Vector3(-9, 1.6, 0.1), Vector3(1.2, 1.2, 1.2))
world:set(ball, ModelRenderer, { Model = models:load("res://models/sphere.glb") })
body(ball, PhysicsShape.sphere(0.6), "dynamic", 800)
physics:set_linear_velocity(ball, Vector3(24, 0, 0))

world:set(place("sun", Vector3(0, 10, 0), nil, Quat.euler(Vector3(math.rad(-45), math.rad(25), 0))), Light, { Color = Vector3(1, 0.97, 0.9), Intensity = 100000, Kind = 0, CastsShadows = true })
world:set(place("sky", Vector3(0, 0, 0)), SkyEnvironment, { Source = 0, GroundAlbedo = Vector3(0.3, 0.3, 0.3) })
local eye = place("eye", Vector3(1, 3.5, 11), nil, Quat.lookAt((Vector3(-1, 2, 0) - Vector3(1, 3.5, 11)):normalized(), Vector3(0, 1, 0)))
world:set(eye, CameraComponent, { FovDegrees = 55, Near = 0.1, ClusterFar = 100 })
world:add(eye, MainCamera)
```

![Fifteen crates in a pyramid, a heavy ball hitting it from the left and the crates scattering until they come to rest](../../assets/screenshots/physics/pyramid.gif){ width="600" }

*The same pyramid and ball (the crates coloured by row, made with `Collider` and `Rigidbody` components instead of `BodyDesc`), the first 3.4 seconds at 60 Hz: the ball arrives 0.8 s in and the crates are at rest by about 3 s.*

Turn on `physics.debug_draw = true` (add it to the end of the script) and the same scene shows what the simulation sees: each body's shape as a wireframe, a color of its own, the static ground in white.

![The pyramid collapsing, each crate and the ball drawn as colored wireframes over the models](../../assets/screenshots/physics/debug-draw-shapes.jpg){ width="720" }

*The pyramid with `physics.debug_draw = true`: the wireframes are the bodies, the shaded boxes are the models. A box is its twelve triangles, so each face has a diagonal.*

## A worked example: a ray and a zone

The first half of the script above (the `place` and `body` helpers, the ground, the sun, the sky and the camera) is the setup; this one replaces the crates with a target, a sensor zone with a ball in it, and a ray that is
cast every frame and drawn with [`debug_draw`](../graphics/debug-drawing.md#from-a-script).

```lua
local Transform = world:component("Transform")
local ModelRenderer = world:component("ModelRenderer")
local Light = world:component("Light")
local SkyEnvironment = world:component("SkyEnvironment")
local CameraComponent = world:component("CameraComponent")
local MainCamera = world:component("MainCamera")

local function place(name, position, scale, rotation)
	local e = world:create_entity(name)
	world:set(e, Transform, { Position = position, Rotation = rotation or Quat.identity, Scale = scale or Vector3(1, 1, 1) })
	return e
end
local function body(entity, shape, motion, mass)
	local desc = BodyDesc.new()
	desc.shape = shape
	desc.motion = motion
	if mass then desc.mass = mass end
	desc.restitution = 0.2
	desc.friction = 0.6
	physics:add_body(entity, desc)
end

-- The ground: a model to see and a static box to stand on (half extents: a box 18 m wide and 1 m thick).
world:set(place("ground", Vector3(0, 0, 0), Vector3(1000, 1, 1000)), ModelRenderer, { Model = models:load("res://models/plane.glb") })
body(place("ground body", Vector3(0, -0.5, 0)), PhysicsShape.box(Vector3(9, 0.5, 9)), "static")


-- A target to shoot at, and a zone (a sensor) with a ball in it.
local cube = models:load("res://models/cube.glb")
local target = place("target", Vector3(-3, 0.75, 0), Vector3(1.5, 1.5, 1.5), Quat.euler(Vector3(0, math.rad(20), 0)))
world:set(target, ModelRenderer, { Model = cube })
body(target, PhysicsShape.box(Vector3(0.75, 0.75, 0.75)), "static")

local zone = place("zone", Vector3(3, 1, 0))
local zone_desc = BodyDesc.new()
zone_desc.shape = PhysicsShape.box(Vector3(1.5, 1, 1.5))
zone_desc.motion = "static"
zone_desc.is_sensor = true                                   -- it reports, it does not collide
physics:add_body(zone, zone_desc)
physics.sensor_entered:connect(function(sensor, other) print("entered", world:get_name(sensor), world:get_name(other)) end)

local ball = place("ball", Vector3(3.2, 0.5, 0.3))
world:set(ball, ModelRenderer, { Model = models:load("res://models/sphere.glb") })
body(ball, PhysicsShape.sphere(0.5), "dynamic", 5)

-- Every frame: shoot a ray at the target and draw what it found.
task.spawn(function()
	while true do
		local origin = Vector3(-8, 1.2, 4)
		local direction = (Vector3(-3, 0.9, 0) - origin):normalized()
		local hit, entity, point, normal, distance = physics:raycast(origin, direction, 30)
		if hit then
			debug_draw.line(origin, point, Vector3(1, 0.9, 0.2))
			debug_draw.sphere(point, 0.12, Vector3(1, 0.2, 0.2))
			debug_draw.arrow(point, point + normal * 1.2, Vector3(0.2, 1, 0.3))
		end
		debug_draw.box(Vector3(3, 1, 0), Vector3(1.5, 1, 1.5), Vector3(0.3, 0.8, 1))
		task.wait()
	end
end)

world:set(place("sun", Vector3(0, 10, 0), nil, Quat.euler(Vector3(math.rad(-45), math.rad(25), 0))), Light, { Color = Vector3(1, 0.97, 0.9), Intensity = 100000, Kind = 0, CastsShadows = true })
world:set(place("sky", Vector3(0, 0, 0)), SkyEnvironment, { Source = 0, GroundAlbedo = Vector3(0.3, 0.3, 0.3) })
local eye = place("eye", Vector3(-1, 4.2, 10), nil, Quat.lookAt((Vector3(-1.5, 0.8, 1) - Vector3(-1, 4.2, 10)):normalized(), Vector3(0, 1, 0)))
world:set(eye, CameraComponent, { FovDegrees = 60, Near = 0.1, ClusterFar = 100 })
world:add(eye, MainCamera)
```

![A yellow line from the left ends at a red marker on a cube with a green arrow along the surface normal; on the right a blue box outlines the zone with a ball in it](../../assets/screenshots/physics/raycast-sensor.jpg){ width="720" }

*The ray ends where `physics:raycast` says it hit (red), and the green arrow is the surface normal there. The blue box is the zone: the ball starts inside it, so the log line `entered zone ball` appears on the first frame.*

The ray ignores the zone (a sensor is never hit); the ball is inside it only because it was made there, and `sensor_entered` fires for it all the same.

## Try it

- Change the ball's `mass` from 800 to 20 and run again: the pyramid stays up and the ball bounces off. Then give the ball `restitution = 1` for a ball that comes back faster.
- In the ray example, move the target with `physics:teleport(target, Vector3(-3, 0.75, 2), Quat.identity)` from a task and watch the red marker follow it.
- Change `physics:raycast` to `physics:cast_sphere(origin, direction, 0.3, 30)`: the sweep reports a shorter `distance`, because the sphere touches the cube before its center would.

## The world and its frame

`PhysicsWorld(ecsWorld, options)` makes one simulation for an ECS world; a game session makes it for you. **Call `Update(deltaSeconds)` once a frame, before `World.Progress`**
(`ScriptSession.Progress` does): the physics then writes the transforms of its bodies, the frame's systems and scripts see them, and the world's transform system composes the `WorldTransform`s as usual.

- **A fixed step**, `StepRate` times a second (64 in the tests, 60 by default). `Update` adds the frame's time to an accumulator and runs as many steps as fit, at most `MaxSubsteps` (4): a slow frame loses
  time instead of spiralling. The results depend on the step rate, not on the frame rate or the number of threads.
- **`stepping`** (`Stepping` in C#) is raised before each fixed step. Anything that must act once per step, vehicle controls above all, connects there, not to a per-frame callback.
- **Interpolation** (`Interpolate`, on by default): the entity of a moving dynamic body shows the pose between its last two steps by how far the accumulator is into the next one, so motion is smooth at any frame
  rate, at the price of showing the past by up to one step. `physics:pose(entity)` is the exact pose of the last step. A body that comes to rest shows exactly where it is, not a blend.
- **Determinism:** the library is built so that the same inputs give the same bits on every OS (see [Native libraries](../../engine/native/native-libraries.md#jolt-physics-weftnativejolt)), whatever `ThreadCount` is.
- Options: `MaxBodies` (10 240), `MaxBodyPairs`, `MaxContactConstraints`, `TempBufferBytes` (32 MiB), `Gravity`, `VelocitySteps` 10, `PositionSteps` 2, `EventCapacity` (4096). These are the old project's settings.

## Bodies

A `BodyDesc` says what a body is: its `shape`, `motion`, `mass` (or a `density`, with the shape's volume), `friction`, `restitution`, damping, `gravity_factor`, `layers` and `mask`, whether it is a sensor (`is_sensor`),
whether it reports `events`, `allow_sleeping`, `bullet` (sweep the whole path, so a fast body cannot tunnel through a thin wall), `lock_position` and `lock_rotation` (the axes it cannot move along or turn around: a list such as
`{ "x", "z" }`), `start_asleep` and its starting velocities. One description can make any number of bodies.
`physics:add_body(entity, desc)` puts the body where the entity's transform is now; the entity gets a `Transform` if it has none, and a `Body` component (`Id`, `Slot`, `Motion`). Removing the component
(`physics:remove_body`) or destroying the entity removes the body.

| `motion` | Meaning |
| --- | --- |
| `static` | Never moves (ground, walls). `physics:teleport` moves it, slowly. |
| `kinematic` | The game moves it: it goes to where its entity is by the end of each frame's steps, and pushes dynamic bodies (doors, lifts, platforms). |
| `dynamic` | The simulation moves it, and its entity follows. |

### Physics materials

A **physics material** is a [`.wphy` document](../assets/formats.md#implemented-formats): friction, restitution, density and a `surface` name, with an optional `parent` it overrides. In a script:

```lua
local ice = assets:load_physics_material("res://packages/core/physics/ice.wphy")
local desc = BodyDesc.new()
desc.shape = PhysicsShape.box(Vector3(0.5, 0.5, 0.5))
desc.material = ice                                -- friction, restitution and density come from it
physics:add_body(crate, desc)
print(physics:get_surface(crate))                  -- "ice": what a footstep or an impact looks up
```

`desc.material` is read when the body is made. A value the description sets itself (`desc.friction`, `desc.restitution`, `desc.density`) wins over the material's, a `mass` wins over any density, and a description with
neither has the defaults (friction 0.5, restitution 0, density 1000). `desc.friction` and the others read back the value that will be used. A `PhysicsMaterial` (`friction`, `restitution`, `density`, `surface`) is immutable and
can be shared by any number of descriptions; in C# make one with `new PhysicsMaterial(friction, restitution, density, surface)`, which refuses a number that is not finite or is out of range (friction 0 to 10, restitution 0
to 1, density above 0 and at most 100000). `physics:get_surface(entity)` gives the surface name of a body's material, or an empty string. Jolt combines the surfaces of a contact (the geometric mean of the frictions, the
larger restitution); there are no combine modes.

### Shapes

A `PhysicsShape` is made with a static function and shared by any number of bodies: `box(halfExtents)`, `sphere(radius)`, `capsule(halfHeight, radius)` and `cylinder(halfHeight, radius)` (along Y), `convex_hull(points)`,
`mesh(vertices, indices)` and `height_field(heights, size, offset, scale)` (static and kinematic bodies only), `compound(children, positions, rotations)`, `offset(shape, position, rotation)` (moves the shape inside its own space,
so a box can stand on the entity's origin) and `scaled(shape, scale)`. Jolt counts references, so a shape that is dropped lives on in the bodies that use it. `volume`, `center_of_mass` and `is_valid_scale(scale)` say what
it is. Dimensions are checked: a zero radius or a mesh index past the vertices is an error with the reason.

**Scale.** The entity's world scale is applied to the shape when the body is made (a scale a shape cannot take, such as a stretched sphere, is an error). Changing the scale later does not change the body: make it again.

### Shapes from models

A model carries the collision shape it was [imported with](../assets/import.md#model-settings) (a `<Collision kind="…"/>` in its `.wimp` sidecar), and `assets:load_physics_shape` gives it as a `PhysicsShape` in the model's own
space, so the body lines up with the model drawn at the same transform:

```lua
local shape = assets:load_physics_shape("res://packages/core/models/chair.glb")   -- a path, a uid:// or a reference
local desc = BodyDesc.new()
desc.shape = shape
physics:add_body(chair, desc)       -- a dynamic body: the chair's hulls, the same shape for every chair
```

The same model gives the same shape object every time (a hundred crates share one), and a model imported again shows after the game reloads. A model with no collision setting is an error that says how to give it one
(`has no collision shape: add <Collision kind="box"/> … to chair.glb.wimp and import it again`); so is a model that was never imported. Which `kind` to choose:

| `kind` | Shape | Cost | Dynamic body | Use it for |
|---|---|---|---|---|
| `box` | a box (`box`, offset to the model's bounds) | the lowest | yes | crates, pickups, triggers, anything near a box |
| `convex_hull` | one convex hull (`convex_hull`) | low | yes | rocks, barrels, props with no hollows |
| `decomposed` | several convex hulls in one shape (`compound`) | medium: each hull is a part to test (16 by default) | yes | concave things that move: a chair, a cup, a car body |
| `mesh` | the triangles (`mesh`) | the highest to build, and exact | **no**: static and kinematic only | buildings, terrain, level geometry |

A worked example: a cup that moves, and a ball that stays in it. `cup.glb` ([example models](https://github.com/weftengine/weft/tree/main/Docs/assets/examples/models)) is a hollow cup; its sidecar asks for a decomposition:

```xml
<!-- models/cup.glb.wimp -->
<Import>
  <Collision kind="decomposed" maxHulls="12" resolution="200000"/>
</Import>
```

```lua
local Transform, ModelRenderer = world:component("Transform"), world:component("ModelRenderer")
local cup = world:create_entity("cup")
world:set(cup, Transform, { Position = Vector3(0, 0.6, 0), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
world:set(cup, ModelRenderer, { Model = models:load("mod://core/models/cup.glb") })
local desc = BodyDesc.new()
desc.shape = assets:load_physics_shape("mod://core/models/cup.glb")   -- twelve convex hulls in one shape
physics:add_body(cup, desc)                                            -- a dynamic body: it falls and lands on its base

local ball = world:create_entity("ball")
world:set(ball, Transform, { Position = Vector3(0.05, 1.8, 0.05), Rotation = Quat.identity, Scale = Vector3(0.4, 0.4, 0.4) })
world:set(ball, ModelRenderer, { Model = models:load("mod://core/models/sphere.glb") })
local ball_desc = BodyDesc.new()
ball_desc.shape = PhysicsShape.sphere(0.2)
physics:add_body(ball, ball_desc)                                      -- dropped from above, it ends up in the cup
physics.debug_draw = true
```

![A hollow cup drawn with its twelve collision hulls as orange wireframes, and a ball lying inside it](../../assets/screenshots/physics/decomposed-cup.jpg){ width="720" }

*The cup after it has landed, with `physics.debug_draw = true`: the wireframes are the hulls the import made, and the ball is in the hollow (a headless run on a software Vulkan driver). As one `convex_hull` the cup would be a solid block and the ball would rest on top.*

A concave shape cannot be one convex hull: a dynamic cup made as `convex_hull` is a solid lump, and a ball dropped on it rests on top. `decomposed` splits it into convex parts, which keeps its hollow. `mesh` is exact but a dynamic body
cannot have one (`add_body` says so), so a thing that moves and is concave is `decomposed`. The shape is made when the model is imported, not when the game runs. In C#, `ContentLoader.LoadModelCollision(path)` gives the
`ModelCollision`, `ModelPhysics.CreateShape(collision)` makes the shape, and `PhysicsShape.FromHulls(hulls)` makes one from convex hulls you have.

### How a body fits the entity tree

`Transform` is local to the parent and `WorldTransform` is computed top-down (see [Math](../../engine/core/math.md)). A body takes its **world** pose from `World.ComputeWorldTransform(entity)` when it is made, and a dynamic body
**writes back a local `Transform`**: its world pose from Jolt, taken into the space of its parent (`parentWorld⁻¹ × pose`, with the position subtraction done in double). The scale is left alone. So a crate under a moving
platform entity falls in the world's space, and its local transform changes to match. A kinematic body reads its entity's world transform. The rule that keeps this simple: **a body's ancestors must not be dynamic bodies**
(`add_body` refuses); a parent that is not a body, or is static or kinematic, is fine.

## Layers

A body is in some of 14 collision layers (`layers`, a bit each: `1` is the default layer) and collides with the layers in its `mask` (all by default). Two bodies collide when each is in a layer the other's mask holds.
Two more bits are the world's own and sort bodies into three broad-phase trees (static, sensor, moving); Jolt never collides two bodies that are both static or kinematic. The native layer builds the object layer from them, and the query filters (`mask`, `ignore`) run natively too: see `Native/jolt/weft_jolt.cpp`.

## Events

Bodies that have `events` (and every sensor) report to the world's event queue (`weft_jolt`), which is drained after each step and delivered on the main thread once the frame's steps are done:

| Signal | Arguments |
| --- | --- |
| `contact_began` | the two entities, the contact point (a position) and the normal |
| `contact_ended` | the two entities (a body that falls asleep does not end its contacts) |
| `sensor_entered`, `sensor_exited` | the sensor's entity, then the other |
| `body_woke`, `body_slept` | the entity |

The signals are for scripts that make bodies themselves. For bodies made from `Rigidbody` and `Collider` components, and for any entity, the usual way to hear these events is a behaviour:
`on_collision_enter(self, other, contact)` (with how hard and what surface), `on_collision_exit`, `on_trigger_enter` and `on_trigger_exit`; see [Rigidbodies and colliders](rigidbody-and-colliders.md#collision-and-trigger-events)
and [Behaviours](../scripting/behaviours.md#physics-events). The signals come after the step too, in the same order, and a body that goes ends its pairs (the signals are told with the entity that is gone).

A **sensor** (`is_sensor = true`) does not collide and is not pushed; it reports the bodies inside it. Events a step produced beyond `EventCapacity` are dropped and counted (`dropped_events`).
A signal handler runs while the world is not inside Jolt, so it may add or remove bodies.

## Queries

A query asks the world a question without changing it: what is in front of me, can I stand here, what is in this box. Positions are in the world (double precision inside, `vector`s in a script), directions need not be unit
vectors, and distances are in metres. Every query looks only at the layers you give it (a `mask`, a bit for each of the 14 [layers](#layers); all of them when you leave it out) and passes through the bodies you tell it to
(`ignore`); a [sensor](#events) is not hit unless you ask for it.

| Query | Asks | Gives |
|---|---|---|
| `raycast(origin, direction, maxDistance, mask?, ignore?)` | the nearest body along a ray | `hit, entity, point, normal, distance` |
| `raycast_all(origin, direction, distance, options?)` | every surface along a ray | a list of [hits](#what-a-hit-has), nearest first |
| `cast_sphere(origin, direction, radius, maxDistance, mask?, ignore?)` | the first body a swept sphere touches | `hit, entity, point, normal, distance` |
| `cast(shape, origin, direction, distance, options?)` | the first body a swept [shape](#shapes-in-queries) touches | a hit, or `nil` |
| `cast_all(shape, origin, direction, distance, options?)` | every body a swept shape touches | a list of hits, nearest first |
| `overlap_sphere(center, radius, mask?, ignore?)`, `overlap_box(center, rotation, halfExtents, mask?, ignore?)` | the bodies that touch a sphere or a box | a list of entities |
| `overlap(shape, position, rotation?, options?)` | the bodies that a shape overlaps, with how deep | a list of hits, deepest first |
| `closest_point(entity, point, maxDistance?)` | the nearest point of a body to a point | `{ point, normal, distance, inside }` or `nil` |
| `entities_at(point, options?)` | the bodies that contain a point | a list of entities |

The first, third and sixth rows are the older, shorter forms (`mask` and `ignore` are plain arguments, `ignore` is one entity); they keep working. The others take a table of `options`.

### Options

`options` is a table whose fields are all optional:

| Field | Meaning |
|---|---|
| `mask` | The layers that count, a bit for each (`1` is the default layer, `6` is layers 1 and 2). Without it, every layer. |
| `ignore` | A list of entities whose bodies the query passes through: the shooter's own body, what it carries. |
| `triggers` | `true` to hit [sensors](#events) too, which a query never does by default. This is how a script asks which zone a point is in. |
| `back_faces` | `true` to hit the back of the triangles of a mesh or a height field. By default only their front counts, so a ray from inside a closed building passes through its walls' backs. |
| `limit` | The most hits a list has: the nearest (or, for `overlap`, the deepest) are kept. |

### Shapes in queries

A swept or overlapping shape is a table that describes it, so no shape has to be made first. Sizes are those of a [collider](rigidbody-and-colliders.md): a box's `size` is the whole size along each axis, and a capsule or
cylinder stands along Y with `height` from end to end (a capsule's includes its two caps).

| Shape | Table |
|---|---|
| Box | `{ kind = "box", size = Vector3(1, 2, 1) }` |
| Sphere | `{ kind = "sphere", radius = 0.5 }` |
| Capsule | `{ kind = "capsule", radius = 0.3, height = 1.8 }` |
| Cylinder | `{ kind = "cylinder", radius = 0.3, height = 1 }` |
| An entity's own body | `{ entity = e }`: all its colliders, as the world has them. The query passes through that body. |

Any of them may have `rotation = Quat` to turn the shape. For `{ entity = e }` the shape is placed at the `origin` or `position` you give, turned as the entity is now, so `cast({ entity = player }, where_it_would_stand, direction, distance)`
asks "can I move there". `overlap` also takes the rotation as its third argument (`nil` for none).

### What a hit has

A hit is a table: `entity` (the body that was hit), `point` (where, on its surface), `normal` (the surface's, pointing out of the hit body towards you), `distance` (how far along the ray or the sweep, in metres: how far the shape's
origin got), `fraction` (that as a part of the distance you asked for, 0 to 1) and `penetration` (how deep two shapes sink into each other: for an overlap, and for a sweep that starts inside something, which is hit
at `distance` 0). A graze has a `penetration` of 0. For an overlap the `point` is the deepest contact and the `normal` is the way to push your shape out.

`closest_point` finds the nearest point of one body's surface within `maxDistance` (100 by default) and says how far it is; for a point inside a solid body, `inside` is `true`, the distance is 0 and the point is on the nearest face.
A triangle mesh has no inside: `entities_at` does not find a point in one, and `closest_point` of one gives the nearest point of its surface.

### Recipes

A **ground check**: a capsule the size of the player, cast a little way down from where it stands. It finds slopes and ledges that a single ray down the middle misses, and `ignore` keeps it from hitting the player's own body.

```lua
local function ground_below(player: number, position: vector): any
	return physics:cast({ kind = "capsule", radius = 0.3, height = 1.8 }, position, Vector3(0, -1, 0), 0.2, { ignore = { player } })
end

local ground = ground_below(player, (physics:pose(player)))
if ground then
	print("on", world:get_name(ground.entity), "the capsule can fall", ground.distance, "m")
end
```

**What is in this box**: every body a box overlaps, deepest first, with how deep (a blast, a trigger by hand, a spot to place something):

```lua
local hits = physics:overlap({ kind = "box", size = Vector3(4, 2, 4) }, Vector3(10, 1, 0), nil, { ignore = { player } })
for _, hit in hits do
	print(world:get_name(hit.entity), "overlaps by", hit.penetration, "m")
end
```

A **laser that passes through glass**: `raycast_all` gives every surface along the beam, so the beam can go on after each pane and stop at the first thing that is not glass. `panes` is a set the script keeps of its glass entities:

```lua
local function laser_end(origin: vector, direction: vector, panes: { [number]: boolean }, shooter: number): vector
	for _, hit in physics:raycast_all(origin, direction, 30, { ignore = { shooter } }) do
		if not panes[hit.entity] then
			return hit.point          -- the first thing that is not glass
		end
	end
	return origin + direction * 30    -- nothing: the beam goes the whole way
end

debug_draw.line(muzzle, laser_end(muzzle, aim, panes, player), Vector3(1, 0.2, 0.2))
```

**Can I move there**: the player's own shape (its colliders, as they are) swept along the step it wants to take. The player's body does not block itself:

```lua
local step = Vector3(0.5, 0, 0)
local blocked = physics:cast({ entity = player }, physics:pose(player), step:normalized(), step:length())
if blocked == nil then
	physics:teleport(player, physics:pose(player) + step, Quat.identity)
end
```

**Which zone am I in**: sensors are only found when you ask, with `triggers`:

```lua
for _, entity in physics:entities_at(player_position, { triggers = true }) do
	print("inside", world:get_name(entity))
end
```

### Seeing what the queries ask

`physics.debug_queries = true` draws the last 64 queries of the frame over the picture, so you can see what a script is really asking for: a ray as a line (gray when it hit nothing, yellow when it did), a swept shape as its
outline where it started and where it stopped (orange when it hit something), an overlap as the shape's outline, the closest point as a line, a point as a small cross, and every hit as a red mark with a green arrow along its
normal. It works with or without `debug_draw`, costs a little for each query, and is for developing. See [Debug drawing](#debug-drawing).

## Bodies from code

`get_linear_velocity`, `set_linear_velocity`, `get_angular_velocity`, `set_angular_velocity`, `add_force` (newtons, for the next step only: call it every step), `add_torque`, `add_impulse` (newton seconds), `wake`, `is_awake`, `pose`
(the exact pose), `teleport(entity, position, rotation)` (body and entity at once, no blend).

## Vehicles

`physics:create_vehicle` and `physics:create_hitch`: see [Vehicles and hitches](vehicles.md). `BodyDesc.center_of_mass` and `physics:get_mass(entity)` are for them.

## Characters

`physics:create_character(entity, height, radius, layers?, mask?)` makes a **character controller** (Jolt's `CharacterVirtual`): a capsule whose feet are at the entity's position that slides along walls, walks up
stairs (steps up to 0.4 m) and slopes (up to `max_slope_degrees`, read-only, 50), sticks to the ground going down and stands on moving platforms. It is not a rigid body: dynamic bodies are pushed by it and do not push it.
Set `desired_velocity` (the horizontal part counts; gravity and jumps decide the vertical one), call `jump(speed)` (from the ground only), read `is_on_ground`, `ground_velocity`, `velocity` and `position`. It
steps with the world, and its entity follows, blended like a dynamic body. `teleport(position)` and `set_rotation(rotation)` move it; destroying it stops the following.

## Far from the origin

Jolt is built with double positions, so a body, a ray or a character is as exact 10 000 km out as at the origin; the tests run the same scenes at `x = 1e7`. Rotations, scales, velocities and forces are floats. Scripts
see positions as `vector`s, narrowed to float (see [Math](../../engine/core/math.md)): a script that works that far out keeps its coordinates relative to something near.

## Pausing

`physics.paused = true` stops the world: `Update` adds no time and runs no step, so bodies stay where they are, keep their velocities, and resume from there when it is false again. A pause menu sets it.

## Debug drawing

`physics.debug_draw = true` (or the *Physics shapes* checkbox in the dev overlay's Debug section) draws the world over the picture: every body's shape as wireframe, colored by what it is, the [joints](joints.md) and drawbars, a vehicle's wheels
and suspension, and the capsules of characters. In C#, `PhysicsWorld.DrawDebug(DebugDraw draw, PhysicsDebugOptions? options, Double3 camera)` adds the same to any [`DebugDraw`](../graphics/debug-drawing.md#debug-drawing);
`PhysicsDebugOptions` chooses what: shapes (solid or wireframe), bounding boxes, centers of mass, velocities, constraints and their limits, characters. `camera` picks the level of detail of round shapes.

`physics.debug_queries = true` draws what the [queries](#seeing-what-the-queries-ask) ask and find instead of the bodies; in C#, `PhysicsWorld.DrawQueryDebug(draw)` adds the last 64 of them to a `DebugDraw` and forgets them.

Jolt draws, and our C API only collects: `aj_world_draw_debug` runs Jolt's `DebugRendererSimple` into one process-wide collector (Jolt allows one debug renderer at a time; it is made on first use and freed by `aj_shutdown`),
and `aj_debug_lines` / `aj_debug_triangles` hand its arrays over, so no managed code runs inside Jolt's drawing. `DebugLine` and `DebugTriangle` have the layout of the C structs (a test pins it), so the arrays are copied as they are.
A character is not a body, so `aj_character_draw_debug` draws its capsule separately. Jolt's wireframe is the edges of the shape's triangle mesh (a box is its twelve triangles, so 36 lines), not just its outline.

## Not done

Ragdolls from a skeleton, soft bodies, and changing a body's shape or scale after it
is made. The Jolt library has all of them in its C API (`Weft.Native.Jolt`).
