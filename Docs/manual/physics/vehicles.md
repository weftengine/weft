# Vehicles and hitches

Wheeled and tracked vehicles built on Jolt's vehicle constraint—tuned for heavy trucks, trailers, and attachments—with a game-owned gearbox plus mount and trailer hitches. Scripts create and control them through the global `physics` ([Physics](physics.md)).

```lua
-- Chassis entity (keep scale 1 on the root; put scaled visuals on children)
local body = BodyDesc.new()
body.shape = PhysicsShape.box(Vector3(0.95, 0.35, 2))
body.mass = 1200
body.center_of_mass = Vector3(0, -0.3, 0) -- low center prevents rollover
physics:add_body(car, body)

-- Configure wheels (desc.wheels returns a copy: build a table, then assign it)
local desc = VehicleDesc.new()
desc.engine_max_torque = 600
local wheels = {}
for _, axle in { { z = 1.3, steer = 30 }, { z = -1.3, steer = 0 } } do
	for _, x in { 0.95, -0.95 } do
		local w = WheelDesc.new()
		w.position = Vector3(x, -0.1, axle.z) -- wheel center at full suspension droop
		w.radius, w.powered, w.max_steer_angle = 0.4, true, axle.steer
		w.entity = wheel_entities[x][axle.z]  -- optional child entity synced each frame
		table.insert(wheels, w)
	end
end
desc.wheels = wheels

local vehicle = physics:create_vehicle(car, desc)
vehicle.stepping:connect(function(dt)
	vehicle.forward, vehicle.steering = throttle, steer
	vehicle.drive_ratio, vehicle.clutch = 6, 1 -- game owns the gearbox
end)
```

![A red box car with a smaller cab and four black wheels, driving toward the right over a gray plane](../../assets/screenshots/physics/vehicle-driving.jpg){ width="720" }

*A four-wheel vehicle driving along +X under a fixed 6:1 ratio.*

![The same car drawn as wireframes: the body's box in orange, four green wheel circles with colored axes at their centers, the ground's box in white](../../assets/screenshots/physics/vehicle-debug-draw.jpg){ width="720" }

*The same vehicle with `physics.debug_draw = true` showing chassis box, wheel circles, and suspension frames.*

![An orange box car weaving between white and blue cones, its front wheels turning from side to side, with the camera turning to follow it](../../assets/screenshots/physics/vehicle-steering.gif){ width="560" }

*Sinusoidal steering input weaving through cones.*

## Vehicle and wheel setup

Vehicle local space follows glTF conventions: **`+Z` forward, `+Y` up, `+X` left** (wheel models should have their axle along `X`). Keep the chassis entity at uniform scale `1` so child wheel transforms are not distorted.

| `VehicleDesc` field | Description |
|---|---|
| `drive` | `"wheels"` (default) or `"tracks"`. |
| `wheels` | Array of `WheelDesc` (assign the whole table). |
| `engine_max_torque`, `engine_min_rpm`, `engine_max_rpm` | Engine torque (N·m) and RPM operating range. |
| `engine_torque_curve`, `engine_inertia` | Custom torque curve (sampled at 17 points) and flywheel inertia. |
| `differential_ratio`, `clutch_slip_rpm` | Final drive ratio and clutch coupling strength. |
| `track_brake_torque` | Sprocket braking torque for tracked vehicles. |
| `max_pitch_roll_angle` | Maximum tilt angle before stability limit engages. |

| `WheelDesc` field | Description |
|---|---|
| `position` | Wheel center in chassis space with suspension fully extended. |
| `radius`, `width` | Tire dimensions in metres. |
| `suspension_length`, `suspension_frequency`, `suspension_damping` | Travel (reaches upward from `position`), spring Hz, and damping ratio. |
| `max_steer_angle`, `steer_ratio` | Max steer degrees; ratio (`1` front, `-1` rear, `1` all for crab steering). |
| `powered`, `torque_share` | Drive toggle and relative torque share per axle. |
| `max_brake_torque`, `max_handbrake_torque`, `brake_factor` | Service brake, handbrake, and per-wheel brake scale. |
| `friction` | Scales tire grip. |
| `entity` | Optional visual entity whose local `Transform` follows suspension, steer, and spin. |

## Gearbox, powertrain, and steering

**Game-owned gearbox**: Connect to `vehicle.stepping` (or `physics.stepping`) to set `forward` (throttle), `steering` (`-1..1`, positive toward `+X`), `brake`, `handbrake`, `drive_ratio` (negative reverses, `0` is neutral), and `clutch` (`0..1`). Automatic transmissions, CVTs, ABS, and engine braking are written in your Luau scripts on top of these controls.

- **Differentials & axles**: Powered wheels within `0.25 m` along Z automatically pair into one axle differential (larger X = left). Each axle's differential ratio scales by `wheel_radius / max_powered_radius` so mixed wheel sizes match ground speed.
- **Torque split & trailers**: Torque distributes across axles by `torque_share` (even split by default). A vehicle with no powered wheels (a trailer) stays in neutral.
- **Wheel inertia & peak power**: Wheel inertia is tuned for heavy trucks (`0.5 * 250 * r³`), and `engine_peak_power_rpm` is computed over 65 curve samples.
- **Ackermann steering**: When wheels use differing `steer_ratio` values (including unsteered fixed axles), the vehicle automatically applies Ackermann geometry around a shared turning center (capped at 80°).
- **Tracks (`drive = "tracks"`)**: Wheels on each side (`+X` left) form a track driven by its powered (or rearmost) sprocket. Steering slows or reverses the inside track; steering with zero throttle pivots in place.

## Telemetry and wheel API

| Member | Description |
|---|---|
| `speed_kmh`, `engine_rpm`, `engine_torque`, `engine_load` | Live vehicle speed and engine telemetry. |
| `engine_peak_power_rpm`, `gear_ratio`, `brake_capacity`, `wheel_count` | Static/combined drivetrain metrics (`physics:get_mass(entity)` gives chassis mass). |
| `get_wheel_contact(i)`, `get_wheel_compression(i)` | Contact boolean and suspension compression (`0` extended to `1`). |
| `get_wheel_rpm(i)`, `get_wheel_steer_degrees(i)` | Wheel spin speed and current steering angle. |
| `get_wheel_contact_point(i)`, `get_wheel_contact_normal(i)`, `get_wheel_contact_entity(i)` | World contact point, normal, and hit entity. |
| `get_wheel_readings()` | Flat per-wheel values for assists: contact (`1`/`0`), angular velocity (rad/s), load (N), tire grip. |
| `set_brake_factor(wheel, factor)` | Scales a single wheel's brake torque from the next step (useful for ABS). |

A vehicle ends automatically when destroyed or when its body or entity is removed.

## Hitches

Place a hitch entity anywhere under the vehicle hierarchy; its transform defines the hitch frame. Create it with `physics:create_hitch(hitchEntity, "mount" | "trailer")`, attach with `hitch:attach(entity, point, rotation)` (`point` in the attachment's local space; returns `false` if occupied), and release with `hitch:detach()`. A hitch holds one body, and the hitched pair never collides.

| Mode | Behavior |
|---|---|
| `"mount"` (loader, crane, blade) | Merges a dynamic/kinematic non-vehicle attachment's shape and mass into the truck's compound body, removes the attachment's body, and reparents its entity under the hitch entity. **Move the hitch entity to lift/tilt** (updates shape and center of mass each step). `detach()` restores the body with point velocity `v + ω × r` and reparents to root. The attachment's `Rigidbody` and `Collider` are not used while it is mounted (its triggers are); changes to them take effect when it is released. Destroying the truck destroys mounted children; destroying the attachment detaches it. |
| `"trailer"` (drawbar, fifth wheel) | Keeps the trailer's own body (including wheeled trailers) and joins it via a 6-DOF constraint with locked translation and `angular_limits` (default `25, 75, 15` deg for pitch, yaw, roll). Place the trailer behind the truck before attaching. |

## Limitations

No built-in hydraulic linkage geometry (lift by moving the hitch entity), no motorcycle controller, no per-wheel slip reading, and one attached body per hitch.
