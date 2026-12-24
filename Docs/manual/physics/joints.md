# Joints

The **`Joint`** component constrains two authored bodies together—or one body to the world—for doors, drawers, ropes, chains, and breakable structures. Joints live in scenes and [prefabs](../scenes/prefabs.md) without scripts, while Luau can read joint state, adjust limits or motors live, and listen for breaks.

![A door on a hinge, a rope of ten links with a weight and a plank on two posts, drawn with their joints and shapes](../../assets/screenshots/physics/joints-recipes.jpg){ width="720" }

*A hinged door, a ten-link point-joint rope, and a breakable fixed-joint plank (`physics.debug_draw = true`).*

## Setup rules

- **Attachment**: Place `Joint` on a body entity or on a child of it (for multiple joints on one body, put each extra joint on its own child entity). Set `Connected` to the other body's entity (or any collider child of it); leave empty to anchor to the world.
- **Rest pose**: The bodies' relative pose when the joint is created defines `0°` and `0 m`. Limits are measured from this pose (`LowerLimit <= 0`, `UpperLimit >= 0`).
- **Anchor and axis**: `Anchor` (metres) and `Axis` (default `+X`) are in the joint entity's local space (scaled by entity scale). The connected body's anchor is inferred from the rest pose unless `ManualConnectedAnchor` is checked.
- **Collisions**: Connected bodies ignore each other unless `CollideConnected` is enabled.
- **Live updates**: Limits, motor settings, break thresholds, `CollideConnected`, `Disabled`, and `Broken` update in place at runtime. Changing `Kind`, `Connected`, anchors, or `Axis` rebuilds the joint (making the current pose the new rest pose).
- **Units & prefabs**: Degrees, metres, Hz, N, and N·m. `Connected` supports prefab-internal references and scene-to-instance-member references (`2/3`).

![The Inspector of a door with a hinge Joint](../../assets/screenshots/physics/inspector-joint-hinge.png){ width="262" }

*Hinge `Joint` in the Inspector (only fields relevant to the chosen kind and motor mode are shown).*

## Joint kinds

Selecting a joint in the editor draws its gizmo: cyan arrow for the axis, yellow for limits, grey for rest pose, and a line to `Connected` (in the animations below, the white line shows the live angle).

| Kind | Motion allowed | Limits / Motors |
|---|---|---|
| `0` Fixed | None (locks bodies together) | — |
| `1` Point | Free rotation about anchor (ball-and-socket) | — |
| `2` Hinge | Rotation about axis | Angle limits, limit spring, velocity/position motor |
| `3` Slider | Translation along axis | Position limits, limit spring, velocity/position motor |
| `4` Distance | Separation within min/max length | Distance limits, limit spring |
| `5` Cone | Axis swings within a circular cone | Half-angle swing limit |
| `6` Swing-twist | Elliptical swing cone + twist about axis | Dual swing limits, twist limits, twist motor |
| `7` Six-DOF | Per-axis fixed / free / limited translation & rotation | 6-axis modes, linear/angular bounds, limit spring |

![A door turning on a hinge about a vertical cyan arrow, between the ends of a yellow arc](../../assets/screenshots/physics/joint-hinge.gif){ width="600" }

*Hinge: motorized door rotating between -45° and 90°.*

![A box sliding along a rail under a yellow line with a tick at each end and a cyan arrow](../../assets/screenshots/physics/joint-slider.gif){ width="600" }

*Slider: translation along the axis limited to -1.2 m .. 1.2 m.*

![A rod hanging from a beam, swinging in a circle about a yellow sphere at its top](../../assets/screenshots/physics/joint-point.gif){ width="600" }

*Point: free rotation about the anchor sphere.*

![A box carried on the end of a swinging, rising and falling arm, with the red, green and blue axes of the joint on it](../../assets/screenshots/physics/joint-fixed.gif){ width="600" }

*Fixed: locks the box rigidly to the moving arm.*

![A weight on a rope under a beam, inside a large yellow sphere and outside a smaller grey one](../../assets/screenshots/physics/joint-distance.gif){ width="600" }

*Distance: keeps the weight between minimum (grey) and maximum (yellow) radius.*

![A rod pivoting on a ball inside a yellow cone, its cyan axis arrow turning with it](../../assets/screenshots/physics/joint-cone.gif){ width="600" }

*Cone: constrains the rod's axis within a cone.*

![A blue limb with an orange flag swinging inside an elliptical yellow cone, with a small yellow arc at its foot for the twist](../../assets/screenshots/physics/joint-swing-twist.gif){ width="600" }

*Swing-twist: elliptical swing cone (50° × 20°) plus motorized twist (-45° .. 45°).*

![An orange disc on a rail that slides along a yellow line and turns about its vertical axis, with red, green and blue axes on it](../../assets/screenshots/physics/joint-six-dof.gif){ width="600" }

*Six-DOF: limited X slide, free Y rotation, other four axes fixed.*

## Properties

| Property | Description |
|---|---|
| `Kind` | `0`–`7` (new editor joints default to Hinge about Y). |
| `Connected` | Target body entity (empty = world). |
| `Anchor`, `Axis` | Local anchor point (m) and primary axis (default `+X`). |
| `ManualConnectedAnchor`, `ConnectedAnchor` | Explicit anchor in connected body's space (or world space). |
| `LowerLimit`, `UpperLimit` | Hinge/twist degrees (`<= 0`, `>= 0`), slider metres, or distance min/max metres. Both `0` = unlimited (for Distance: rope from 0 to initial separation). |
| `SwingLimit`, `SwingLimit2` | Cone half-angle (deg), or Swing-twist Y/Z elliptical half-angles (deg). |
| `LimitSpring`, `LimitDamping` | Soft-limit spring frequency (Hz; `0` = hard limit) and damping ratio. Equal Distance limits with `LimitSpring > 0` act as a coil spring. |
| `MoveX`…`TurnZ`, `LinearLower`, `LinearUpper`, `AngularLower`, `AngularUpper` | Six-DOF axis modes (`0` fixed, `1` free, `2` limited) and bounds (m / deg). Frame X is `Axis`; Y aligns near entity Y (or Z if `Axis` is Y). |
| `MotorMode`, `MotorTarget`, `MotorMaxForce`, `MotorFrequency`, `MotorDamping` | Motor configuration (see below). |
| `BreakForce`, `BreakTorque`, `Broken` | Break thresholds in N / N·m (`0` = unbreakable) and broken state. |
| `CollideConnected`, `Disabled` | Allow collisions between joined bodies; temporarily disable constraint. |

## Motors, springs, and breaking

- **Motors** (Hinge, Slider, Swing-twist twist): `MotorMode` is `0` Off, `1` Velocity (drives toward `MotorTarget` in deg/s or m/s, capped by `MotorMaxForce` in N·m or N; `0` = unlimited), or `2` Position (spring drive to target angle/position with `MotorFrequency` default `4` Hz and `MotorDamping` default `1`). Motors respect joint limits and stop when `Disabled`.
- **Springs**: Setting `LimitSpring > 0` softens hard stops (e.g. cushioned door stops) or turns an equal-limit Distance joint into a spring.
- **Breaking**: Exceeding `BreakForce` or `BreakTorque` in a step disables the joint, sets `Broken = true`, and fires `physics.joint_broken(entity)`. Setting `Broken = false` reconnects the bodies at their current pose.

## From a script

```lua
local Joint = world:component("Joint")
world:set(door, Joint, {
	Kind = 2, Anchor = Vector3(-0.5, 0, 0), Axis = Vector3(0, 1, 0), Connected = frame,
	LowerLimit = 0, UpperLimit = 100, MotorMode = 1, MotorTarget = 30, MotorMaxForce = 400,
})

local state = physics:get_joint_state(door) -- nil if not created
if state then
	print(state.kind, state.angle, state.velocity, state.force, state.torque, state.broken)
end

physics.joint_broken:connect(function(entity) print("snap", world:get_name(entity)) end)
```

`get_joint_state` returns `kind` (`"fixed"`, `"point"`, `"hinge"`, `"slider"`, `"distance"`, `"cone"`, `"swing_twist"`, `"six_dof"`), `angle` (deg; Hinge/Cone/Swing-twist) or `position` (m; Slider/Distance length), `velocity`, last-step `force` (N) and `torque` (N·m), and `broken`.

## XML recipes

```xml
<!-- Motorized hinged door -->
<Entity id="1" name="door post"><Transform Position="-4.5 1.25 0" Scale="0.2 2.5 0.2"/><Collider/></Entity>
<Entity id="2" name="door">
  <Transform Position="-3.95 1.25 0" Scale="1 2.2 0.1"/><Collider/><Rigidbody Mass="20"/>
  <Joint Kind="2" Anchor="-0.5 0 0" Axis="0 1 0" Connected="1" LowerLimit="0" UpperLimit="100"
         MotorMode="1" MotorTarget="30" MotorMaxForce="400"/>
</Entity>

<!-- Breakable plank anchored at both ends (second joint on a child entity) -->
<Entity id="21" name="plank">
  <Transform Position="4.5 1.6 0" Scale="2.6 0.2 0.8"/><Collider/><Rigidbody Mass="10"/>
  <Joint Kind="0" Anchor="-0.5 0 0" Connected="19" BreakForce="600" BreakTorque="600"/>
  <Entity id="23" name="plank joint b">
    <Transform Position="0.5 0 0"/>
    <Joint Kind="0" Connected="20" BreakForce="600" BreakTorque="600"/>
  </Entity>
</Entity>
```

For a **chain rope**, give each link `<Joint Kind="1" Anchor="0 0.5 0" Connected="<previous link>"/>`. For a single-piece rope, use a Distance joint (`Kind="4"`) with both limits `0` and separated anchors.

## Notes and limits

- Skeleton ragdolls use the [Ragdoll](ragdolls.md) component, and vehicle attachments use [hitches](vehicles.md#hitches).
- Fast impacts can momentarily overshoot hard limits; add a `LimitSpring` or lower speed to settle cleanly.
- Enabling `CollideConnected` while two bodies are already overlapping takes effect only after they separate.
