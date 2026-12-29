# Force zones

A `ForceZone` component pushes dynamic bodies and characters inside its entity's trigger: wind, a lift shaft, a room without gravity, mud or water drag, a magnet, or a gravity well.

## Shape and filtering

A `ForceZone` uses the trigger body on its entity, built from its `Collider` with `IsTrigger = true` (and any non-rigidbody child colliders, as described in [Rigidbodies and colliders](rigidbody-and-colliders.md)). Its `Layer` and `Mask` control which bodies are affected.

An entity with a `ForceZone` and no trigger body does nothing and logs a warning once.

## Fields

Every field defaults to `0` (`false` for booleans), so anything left out of a scene file or script does nothing. When you create a force zone in the editor (**Hierarchy > Create > Physics > Force zone**), it starts with `Acceleration` set to `(0, 15, 0)` so it lifts right away, and the viewport draws an arrow showing its acceleration or wind direction when selected.

| Field | Type | Default | What it does |
| --- | --- | --- | --- |
| `Acceleration` | `Vector3` | `(0, 0, 0)` | Constant acceleration in m/s^2 in the zone entity's own axes. Turning the entity turns the force. Affects light and heavy bodies equally. |
| `Wind` | `Vector3` | `(0, 0, 0)` | Target wind velocity in m/s in the zone entity's own axes. |
| `WindStrength` | `number` | `0` | How fast velocities are drawn toward `Wind`, in 1/s (`a = (wind - v) * WindStrength`). `0` means no wind. |
| `Pull` | `number` | `0` | Acceleration in m/s^2 toward the zone entity's origin; negative values push away. |
| `PullRange` | `number` | `0` | Distance in meters over which `Pull` drops linearly to zero; `0` applies the full pull everywhere inside the zone. |
| `GravityOff` | `boolean` | `false` | Cancels world gravity inside the zone regardless of each body's own gravity scale. |
| `LinearDrag` | `number` | `0` | Linear drag in 1/s that slows down movement inside the zone. |
| `AngularDrag` | `number` | `0` | Angular drag in 1/s that slows down turning inside the zone. |
| `Disabled` | `boolean` | `false` | Turns the zone off without removing the component or its trigger. |

## Examples

### Lift shaft

```lua
local Transform = world:component("Transform")
local Collider = world:component("Collider")
local ForceZone = world:component("ForceZone")

local lift = world:create_entity("lift")
world:set(lift, Transform, { Position = Vector3(0, 4, 0), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
world:set(lift, Collider, { Size = Vector3(4, 8, 4), IsTrigger = true })
world:set(lift, ForceZone, { Acceleration = Vector3(0, 18, 0) })
```

### Wind tunnel

```lua
local Transform = world:component("Transform")
local Collider = world:component("Collider")
local ForceZone = world:component("ForceZone")

local tunnel = world:create_entity("wind")
world:set(tunnel, Transform, { Position = Vector3(0, 2, 0), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
world:set(tunnel, Collider, { Size = Vector3(12, 4, 4), IsTrigger = true })
world:set(tunnel, ForceZone, { Wind = Vector3(14, 0, 0), WindStrength = 3 })
```

### Gravity well

```lua
local Transform = world:component("Transform")
local Collider = world:component("Collider")
local ForceZone = world:component("ForceZone")

local well = world:create_entity("well")
world:set(well, Transform, { Position = Vector3(0, 5, 0), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
world:set(well, Collider, { Shape = 1, Radius = 8, IsTrigger = true })
world:set(well, ForceZone, { Pull = 20, PullRange = 8, GravityOff = true, LinearDrag = 0.5 })
```

## Characters, vehicles, and ragdolls

- **Characters:** A character controller inside a zone is tested against active zones by its capsule. Vertical acceleration, `GravityOff`, pull, and wind go directly into its vertical speed, so an upward zone lifts a standing character off the ground. Horizontal acceleration, pull, and wind add to a push velocity damped by the zone's drag (`LinearDrag + WindStrength`) and an extra ground drag of `6` per second while the character stands on the ground. Characters with `UseGravity = false` are moved only by the game and are ignored by force zones.
- **Vehicles and ragdolls:** Vehicles and simulated ragdolls are made of ordinary dynamic bodies and react to force zones automatically with no extra setup.

## Overlapping, sleeping, and limits

- Overlapping zones add their accelerations, wind targets, pulls, and drags together. World gravity is turned off if any overlapping enabled zone sets `GravityOff`. A body with multiple colliders inside one zone is counted once.
- Changing fields on a zone or switching `Disabled` off wakes sleeping bodies inside it; bodies resting in a drag-only zone can fall asleep normally.
- Within `1` cm of a zone's origin, `Pull` applies `0` acceleration to avoid singularities.
- Zones act on every physics step, whatever the frame rate. Strong wind and drag never overshoot: a body ends at the wind's speed, or at rest.
- Static and kinematic bodies are not affected.
