# Vehicles and hitches

Vehicles tuned for heavy trucks, trailers and attachments: Jolt's wheeled and tracked `VehicleConstraint`, with the game owning the gearbox, plus the two ways
to hitch things together. They are part of [Physics](physics.md) (`PhysicsWorld.CreateVehicle`, `CreateHitch`); in a game, scripts reach them through the global `physics`.

```lua
local desc = VehicleDesc.new()
desc.engine_max_torque = 2500
local wheels = {}                                        -- build the list, then assign it: reading desc.wheels gives a copy
for _, axle in { { z = 2.2, r = 0.55, steer = 35, share = 0.513 }, { z = -0.2, r = 0.8, steer = 0, share = 1.579 } } do
    for _, x in { 0.95, -0.95 } do
        local wheel = WheelDesc.new()
        wheel.position = Vector3(x, axle.r, axle.z)      -- the wheel's center with its suspension fully extended
        wheel.radius, wheel.powered, wheel.max_steer_angle, wheel.torque_share = axle.r, true, axle.steer, axle.share
        wheel.entity = wheelEntity[x][axle.z]            -- optional: follows the wheel each frame
        table.insert(wheels, wheel)
    end
end
desc.wheels = wheels
local truck = physics:create_vehicle(truckEntity, desc)   -- the entity has a dynamic body

truck.stepping:connect(function(dt)                  -- before every fixed step: the game drives
    truck.forward, truck.steering = throttle, steer
    truck.drive_ratio, truck.clutch = gearbox:ratio(), gearbox:clutch()
end)
```

## A worked example: a car that drives itself

A box car on a flat ground, four powered wheels (the front pair steers), and a `stepping` handler that holds the throttle. The models are the example shapes from
[`Docs/assets/examples/models`](https://github.com/weftengine/weft/tree/main/Docs/assets/examples/models) (`cube.glb`, `plane.glb`, `wheel.glb`), and the three materials are small `.wmat` files in `materials/`:

```xml
<Material version="1">
  <Color name="baseColor" value="0.8 0.15 0.1 1"/>   <!-- paint.wmat; tire.wmat is 0.05 0.05 0.05 with roughness 0.8, floor.wmat 0.5 0.5 0.5 -->
  <Float name="roughness" value="0.3"/>
</Material>
```

```lua
local Transform = world:component("Transform")
local ModelRenderer = world:component("ModelRenderer")
local Light = world:component("Light")
local SkyEnvironment = world:component("SkyEnvironment")
local CameraComponent = world:component("CameraComponent")
local MainCamera = world:component("MainCamera")

local function place(name, position, scale, rotation, parent, model, material)
	local e = if parent then world:create_entity(name, parent) else world:create_entity(name)
	world:set(e, Transform, { Position = position, Rotation = rotation or Quat.identity, Scale = scale or Vector3(1, 1, 1) })
	if model then
		world:set(e, ModelRenderer, { Model = models:load("res://models/" .. model .. ".glb"), Material = materials:load("res://materials/" .. material .. ".wmat") })
	end
	return e
end

-- The ground: a model, and a static box to drive on.
place("ground", Vector3(0, 0, 0), Vector3(1000, 1, 1000), nil, nil, "plane", "floor")
local ground_desc = BodyDesc.new()
ground_desc.shape = PhysicsShape.box(Vector3(12, 0.5, 12))
ground_desc.motion = "static"
physics:add_body(place("ground body", Vector3(0, -0.5, 0)), ground_desc)

-- The car: one entity with the body, and models as its children. The vehicle's +Z is forward, so a yaw of 90 degrees drives toward +X.
local car = place("car", Vector3(-6, 0.9, 0), nil, Quat.euler(Vector3(0, math.rad(90), 0)))
place("hull", Vector3(0, 0, 0), Vector3(1.9, 0.7, 4), nil, car, "cube", "paint")
place("cab", Vector3(0, 0.6, -0.3), Vector3(1.4, 0.5, 1.8), nil, car, "cube", "paint")
local body = BodyDesc.new()
body.shape = PhysicsShape.box(Vector3(0.95, 0.35, 2))
body.mass = 1200
body.center_of_mass = Vector3(0, -0.3, 0)                     -- low: it does not roll over
physics:add_body(car, body)

-- Four wheels, all powered; the front two steer. Wheel models have their axle along X.
local desc = VehicleDesc.new()
desc.engine_max_torque = 600
local wheels = {}                                             -- desc.wheels gives a copy: build the list, then assign it
for _, axle in { { z = 1.3, steer = 30 }, { z = -1.3, steer = 0 } } do
	for _, x in { 0.95, -0.95 } do
		local w = WheelDesc.new()
		w.position = Vector3(x, -0.1, axle.z)
		w.radius = 0.4
		w.powered = true
		w.max_steer_angle = axle.steer
		w.entity = place("wheel " .. #wheels, Vector3(0, 0, 0), Vector3(0.8, 0.8, 0.8), nil, car, "wheel", "tire")
		table.insert(wheels, w)
	end
end
desc.wheels = wheels
local vehicle = physics:create_vehicle(car, desc)

-- The game drives: before every fixed step it sets the controls.
vehicle.stepping:connect(function(dt)
	vehicle.forward = 1
	vehicle.steering = 0
	vehicle.drive_ratio = 6                                    -- the gearbox is ours: one gear, 6:1
	vehicle.clutch = 1
end)

world:set(place("sun", Vector3(0, 10, 0), nil, Quat.euler(Vector3(math.rad(-40), math.rad(20), 0))), Light, { Color = Vector3(1, 0.97, 0.9), Intensity = 100000, Kind = 0, CastsShadows = true })
world:set(place("sky", Vector3(0, 0, 0)), SkyEnvironment, { Source = 0, GroundAlbedo = Vector3(0.3, 0.3, 0.3) })
local eye = place("eye", Vector3(2, 2.6, 8), nil, Quat.lookAt((Vector3(1.5, 0.5, 0) - Vector3(2, 2.6, 8)):normalized(), Vector3(0, 1, 0)))
world:set(eye, CameraComponent, { FovDegrees = 55, Near = 0.1, ClusterFar = 100 })
world:add(eye, MainCamera)
```

![A red box car with a smaller cab and four black wheels, driving toward the right over a gray plane](../../assets/screenshots/physics/vehicle-driving.jpg){ width="720" }

*The car about two seconds in (130 frames at 60 Hz), driving along +X: the throttle is 1, the gearbox is one 6:1 gear and the clutch is engaged.*

A few things the script shows. The body is one entity and the models are its **children**, made with `world:create_entity(name, parent)`; the car entity keeps scale 1, because a scaled parent would squash the
wheels (give the visible hull a scaled child instead, as here). The body is `1200` kg with a low `center_of_mass`, so the car does not roll over in a turn. The engine's torque is the only number that makes it fast;
`drive_ratio` is the whole gearbox (see [the game owns the gearbox](#the-vehicle)).

Add `physics.debug_draw = true` to see what the simulation has: the body's box, and for each wheel its circle, its suspension and the contact frame.

![The same car drawn as wireframes: the body's box in orange, four green wheel circles with colored axes at their centers, the ground's box in white](../../assets/screenshots/physics/vehicle-debug-draw.jpg){ width="720" }

*The same run with `physics.debug_draw = true`. The orange box is the body (not the models), the green circles are the wheels' radius and the colored lines are the wheel frames.*

## Try it

- Set `vehicle.steering = 0.5` in the handler: the car now curves away from its straight line (in a test, two seconds in, it had drifted 2.7 m to the side). The front wheels turn by `max_steer_angle` times the input.
- Change `desc.engine_max_torque` to 150: the same car reaches 14 km/h in two seconds where the 600 one is at 18 km/h after one. A top speed is the gear ratio and the torque together.
- Brake after a second: set `vehicle.forward = 0` and `vehicle.brake = 1` in the handler once a flag your `task.delay(1, ...)` raises is set, and the speed falls from 18 km/h to about 5 km/h in the next second.
- Print `vehicle.speed_kmh` from a `task.every(0.5, ...)` to see the readings.

## The vehicle

The vehicle's space is the body's: **+Z forward, +Y up, +X to its left** (glTF's). A wheel's `position` is where its center sits with the suspension extended; the suspension reaches `suspension_length`
above that. `WheelDesc`: `radius`, `width`, `suspension_length`, `suspension_frequency` (Hz) and `suspension_damping`, `max_steer_angle` (degrees), `steer_ratio`, `powered`, `max_brake_torque`,
`max_handbrake_torque`, `friction` (scales the tire's grip), `torque_share` and `brake_factor`. `VehicleDesc`: `drive` (`wheels` or `tracks`), `wheels`, the engine (`engine_max_torque`, `engine_min_rpm`,
`engine_max_rpm`, `engine_torque_curve`, `engine_inertia`), `differential_ratio`, `clutch_slip_rpm`, `track_brake_torque` and `max_pitch_roll_angle`. A heavier body with a **low center of mass**
(`BodyDesc.center_of_mass`) drives better.

**The game owns the gearbox.** Jolt's transmission stays in manual mode with one forward and one reverse gear, whose ratio is rewritten every step from `drive_ratio` (signed: negative reverses; 0 is neutral) and
`clutch` (0 drives nothing, 1 is engaged; the clutch's strength comes from `clutch_slip_rpm`). The inputs are `forward` (throttle), `steering` (-1 to 1, positive toward +X), `brake` and `handbrake`.
Set all of them in the `stepping` signal of the vehicle (or of the physics world): it runs before each step, then the vehicle gives the values to Jolt. A dynamic gearbox, an automatic with a torque converter,
a CVT sweeping its ratio, ABS and engine braking are all game code on top of this (a game's own Luau scripts).

### What the port does for the powertrain

- **Differentials:** powered wheels at about the same Z (within 0.25 m) form an axle with one differential, the wheel with the larger X as its left one. Its ratio is `differential_ratio` scaled by the axle's
  wheel radius over the largest powered radius, so axles of smaller wheels turn them faster and every wheel covers the same ground.
- **Torque shares:** the engine's torque goes to the axles by the `torque_share` of their wheels (an even split by default). By their load, the lightly loaded front axle of a truck would spin.
- **A vehicle with no powered wheel** (a trailer) gets a dummy differential and stays in neutral whatever it is told.
- **Wheel inertia** is that of a wheel of about 250 kg per meter of radius (`0.5 · 250 · r · r²`): Jolt's car default is knocked to a stop by the brakes in a single step on a truck.
- **The engine's torque curve** is sampled at 17 points of rpm / max rpm; `engine_peak_power_rpm` is where torque times rpm peaks, found over 65 points.

### Steering

Each wheel steers by `max_steer_angle` times the steering input times its `steer_ratio` (1 for front steering, -1 for rear steering, 1 on every axle for crab steering). A wheel with no steer angle is the
fixed axle. With wheels of different ratios, **Ackermann geometry** applies: from two such wheels the vehicle finds the wheelbase and the pivot (the axle where the ratio is 0), and every steered wheel turns about
the one turning center: the inner wheel of an axle more than the outer, at most 80°. (Jolt sets all wheels from one input before its casts; the port puts each wheel's angle in the wheel's settings and gives Jolt an
input of 1, which comes to the same.)

### Tracks

`drive = "tracks"`: a track per side (+X is left) made of the wheels on that side, driven by its powered wheel (the sprocket), or the rearmost one. Steering slows one side (and reverses it at full lock); steering
with no throttle turns on the spot, the two sides running opposite ways. `track_brake_torque` is a sprocket's brake.

### Readings

`speed_kmh`, `engine_rpm`, `engine_torque`, `engine_load`, `engine_peak_power_rpm`, `gear_ratio`, `brake_capacity` (what all the brakes give together), `wheel_count`; per wheel `get_wheel_contact`,
`get_wheel_compression` (0 extended to 1), `get_wheel_rpm`, `get_wheel_steer_degrees`, `get_wheel_contact_point`, `get_wheel_contact_normal`, `get_wheel_contact_entity`; and
`get_wheel_readings()`, four numbers per wheel for the assists: contact (1 or 0), angular velocity in rad/s, the load in newtons (the suspension's force; a vehicle's wheels together carry its weight) and the tire's grip.
`set_brake_factor(wheel, factor)` scales one wheel's brake torque from the next step on (an ABS releases a locking wheel with it); `physics:get_mass(entity)` is the body's mass.

Wheel entities (`WheelDesc.entity`, usually children of the vehicle's entity) get their local `Transform` written after each update: their place on the suspension, steered and spinning, in the vehicle's space
(wheel models have their axle along X). A vehicle ends when it is destroyed, its body goes or its entity does.

## Hitches

A hitch is an entity under the vehicle's entity (any depth), whose transform is the hitch's frame in the vehicle's space. `physics:create_hitch(hitchEntity, "mount" | "trailer")` makes the `Hitch`;
`hitch:attach(entity, point, rotation)` takes the **attachment's entity** and the attach point in the **attachment's** space, which meets the hitch's frame; it returns false if the hitch holds something. A hitch
holds one body. The two never collide while hitched.

### Mount hitch: loader, crane, blade

The attachment becomes part of the truck. Its collision shape is added to the truck's body, which becomes a mutable compound of its own shape and one child per attachment (so the truck feels what the
attachment hits, and several attachments can be mounted), its mass is added to the truck's (the inertia of the whole shape, scaled to the total mass), and the attachment's **body is removed**: its entity stays,
as a child of the hitch entity at the inverse of the attach point, and the transform cascade carries it with the truck's interpolated pose. **Lifting is moving the hitch entity:** each step the compound child is
moved to match (and the truck's center of mass moves with it). The attachment must be a dynamic or kinematic body without a vehicle.

`hitch:detach()` gives the attachment a body again where it is (the same shape and settings as before), moving as the point of the truck it was at (`v + ω × r`), takes its mass back, makes it a root entity in the
world and restores the truck's own shape when nothing else is mounted. The same happens, as far as it can, when the truck's body is removed. Destroying the attachment's entity while it is mounted lets go of
it. Destroying the truck's entity destroys the mounted attachment's entity too: it is a child of the hitch entity.

### Trailer hitch: drawbar, fifth wheel

The trailer keeps its body (it may be a vehicle with wheels of its own, which stays in neutral) and a six-degrees-of-freedom joint holds the attach point to the hitch: the three linear axes are locked and the rotation is
limited about the hitch's X, Y and Z by `angular_limits` (degrees; default 25, 75, 15: pitch, yaw, roll). The joint's frames are taken from the exact poses of the bodies when you attach, so attach after
placing the trailer behind the truck; the joint pulls the two points together if they are apart. The pair do not collide (the native layer rejects every contact of the pair: `aj_ignore_pair`).

## Not done

No hydraulics or linkage geometry (lift is the hitch entity's height, set by the game; what an attachment does is game code), no motorcycles (Jolt has the controller, the engine
does not use it), no per-wheel slip reading and no hitch for more than one body.

## Tests

`Tests/Weft.Physics.Tests/VehicleTests.cs` is the old `vehicle.test.luau` (the ratio drives it, neutral and an open clutch drive nothing, the step runs every step before the inputs, brake factors, the readings
with the load equal to the weight, torque shares, a trailer in neutral) with Ackermann angles checked against `cot(outer) − cot(inner) = track / wheelbase`, rear and crab steering, wheel entities, a tracked
vehicle turning on the spot. `HitchTests.cs` covers a scenario (a mounted attachment lifted 0.35 m, riding within 1 cm of the hitch, lowered and detached to rest on the ground; a trailer holding its
drawbar within 5 cm through a turn and staying upright), plus the cleanup paths. `Tests/Luau/physics.test.luau` drives a vehicle and a mount hitch from a script, in the NativeAOT binary too.
