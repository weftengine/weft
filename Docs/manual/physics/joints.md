# Joints

A **joint** holds two bodies to each other, or one body to the world: a door on its hinge, a drawer on its rails, a rope, a hanging lamp, a shoulder. It is the `Joint` component, so it is saved in the scene, can be part of a
[prefab](../scenes/prefabs.md) and shows in the Inspector, with no script. The bodies are the ones that [rigidbodies and colliders](rigidbody-and-colliders.md) make. A script reads a joint's state and hears when it
breaks ([from a script](#from-a-script)).

![A door on a hinge, a rope of ten links with a weight and a plank on two posts, drawn with their joints and shapes](../../assets/screenshots/physics/joints-recipes.jpg){ width="720" }

*The [recipes](#recipes) below at the start and three seconds later: the door has opened to its limit, the rope hangs, and the plank, held by two fixed joints, broke under the box (a run on a real GPU, with
`physics.debug_draw = true`).*

## How it works

- Put a `Joint` on the entity that has the body, or on a child of it, and name the other body in **Connected**: any entity of it (the entity with its `Rigidbody`, or a collider below it). **Connected** empty holds the body to the world, which never moves.
- The joint is made when both bodies exist. It is made again when you change what it joins (the kind, the connected entity, the anchors, the axis) and when either body is made again; it goes with the component or with either body.
  The limits, the motor, the break thresholds, *Collide connected*, *Disabled* and *Broken* change in place while the game runs, so a script can open a door by changing a number.
- **The pose the bodies are in when the joint is made is its rest pose**: a hinge's angle is 0 and a slider's position is 0 there. Place the bodies the way you want them to start. A limit is measured from it, so a hinge's
  *Lowest angle* is 0 or less and its *Highest angle* is 0 or more.
- The connected body can be dynamic, kinematic or static (a door frame is a static collider). If **Connected** names an entity that has no body, the log says so once and the joint is made when the body appears.
- A body can have several joints: a component is one per entity, so put each joint on its own child of the body. A child's **Anchor** and **Axis** are in the child's own space, and the joint moves with the body above it.
- **Anchor** is the joint's point, in the space of the entity with the component (its scale counts, as it does for a collider). **Axis** is the hinge's, the slider's, a cone's or a limb's twist axis in that space; 0 is +X. The other body's point is
  where the anchor is in the pose the bodies are in when the joint is made, unless you tick *Manual connected anchor* and give it in the connected entity's space.
- The two bodies do not collide with each other (a door does not catch on its frame) unless you tick *Collide connected*.
- Units: **degrees** for angles, **metres**, **hertz**, **newtons** and **newton metres**.

![The Inspector of a door with a hinge Joint](../../assets/screenshots/physics/inspector-joint-hinge.png){ width="262" }

*A hinge on the door of the recipe: the form shows only what a hinge has (a distance has lengths, a cone has a half angle), and the motor's fields appear once there is a motor.*

## Kinds

Choose the kind in **Kind**; the Inspector then shows its fields only. Selecting an entity with a joint draws it in the viewport: the anchor, the axis as a cyan arrow, a line to the connected entity and the limits in yellow.

| Kind | What it allows | Fields it uses |
|---|---|---|
| Fixed (0) | Nothing: the two bodies are one. | |
| Point (1) | Turning any way about the anchor (a ball and socket, a rope link, a hanging lamp). | |
| Hinge (2) | Turning about the axis (a door, a wheel). | Axis, limits, limit spring, motor |
| Slider (3) | Moving along the axis (a drawer, a piston). | Axis, limits, limit spring, motor |
| Distance (4) | Staying between a shortest and a longest distance (a rope, a rod, a spring). | Limits, limit spring |
| Cone (5) | The axis staying within a cone of the same axis on the other body (a shoulder without a twist limit). | Axis, swing limit |
| Swing-twist (6) | A limb: the swing limited to an elliptical cone and the twist limited. | Axis, swing limits, twist limits, motor |
| Six-DOF (7) | Each of the three movements and three turnings fixed, free or limited. | Axis, axes, limit spring |

Kinds are numbers in scene files and scripts (`Kind="2"` is a hinge).

Each kind below is a short run of a joint, with its gizmo drawn on the moving bodies as the editor draws it for the selected entity: the cyan arrow is the axis, yellow marks the limits and grey the pose the joint was made in. The limits stay on
the connected body, so the moving body can be seen going to them. A white line, which the editor does not draw, shows where the angle is now.

![A door turning on a hinge about a vertical cyan arrow, between the ends of a yellow arc](../../assets/screenshots/physics/joint-hinge.gif){ width="600" }

*Hinge: the door turns about the axis, and the yellow arc is its range, -45 to 90 degrees from the pose it was made in (the grey line, 0). A motor drives it past both ends and the limits stop it.*

![A box sliding along a rail under a yellow line with a tick at each end and a cyan arrow](../../assets/screenshots/physics/joint-slider.gif){ width="600" }

*Slider: the range along the axis, from -1.2 to 1.2 m, measured from where the joint was made. The white dot is the anchor, which goes to each tick and stops.*

![A rod hanging from a beam, swinging in a circle about a yellow sphere at its top](../../assets/screenshots/physics/joint-point.gif){ width="600" }

*Point: free to turn any way about the anchor (the yellow sphere), here pushed round and round by a force.*

![A box carried on the end of a swinging, rising and falling arm, with the red, green and blue axes of the joint on it](../../assets/screenshots/physics/joint-fixed.gif){ width="600" }

*Fixed: the box is held to the arm in one pose whatever the arm does. The three axes are the frame the two bodies keep.*

![A weight on a rope under a beam, inside a large yellow sphere and outside a smaller grey one](../../assets/screenshots/physics/joint-distance.gif){ width="600" }

*Distance: the weight stays between the shortest (grey) and the longest (yellow) reach of the trolley's anchor, which runs back and forth along the beam.*

![A rod pivoting on a ball inside a yellow cone, its cyan axis arrow turning with it](../../assets/screenshots/physics/joint-cone.gif){ width="600" }

*Cone: how far the axis may swing from the other body's axis. The rod is pushed round the cone and held at its edge.*

![A blue limb with an orange flag swinging inside an elliptical yellow cone, with a small yellow arc at its foot for the twist](../../assets/screenshots/physics/joint-swing-twist.gif){ width="600" }

*Swing-twist: the swing stays in the elliptical cone (50 degrees one way, 20 the other) and the twist in the small arc at the foot (-45 to 45, driven here by a motor). The orange flag turns with the twist.*

![An orange disc on a rail that slides along a yellow line and turns about its vertical axis, with red, green and blue axes on it](../../assets/screenshots/physics/joint-six-dof.gif){ width="600" }

*Six-DOF: sliding along X is limited to the yellow range, turning about Y is free and the other four are fixed.*

The scenes these are recorded from are in `Samples/DocsCaptures` (see the sample's `record.sh`: `Weft.Runtime --headless --record`, then ffmpeg).

## Fields

| Field | Meaning |
|---|---|
| `Kind` | See [Kinds](#kinds). New joints are hinges about the entity's Y axis. |
| `Connected` | The other body, as an entity; empty is the world. In the Inspector it is the same picker as any entity field (drag an entity from the Hierarchy onto it). |
| `Anchor`, `Axis` | The joint's point (metres) and axis, in the entity's space. |
| `ManualConnectedAnchor`, `ConnectedAnchor` | Give the point on the connected body yourself (in its space, or in the world when there is none). |
| `LowerLimit`, `UpperLimit` | Hinge: angles in degrees, `LowerLimit` at most 0 and `UpperLimit` at least 0. Slider: positions in metres, the same. Distance: the shortest and longest distance in metres. Swing-twist: the twist in degrees. For a hinge, slider and swing-twist both 0 is *no limit*. |
| `SwingLimit`, `SwingLimit2` | Cone: the half angle of the cone, in degrees. Swing-twist: the half angles about the frame's Y and Z axes (the cone is elliptical when they differ). |
| `LimitSpring`, `LimitDamping` | Hertz and damping ratio of a spring that makes the limits soft (0 is a hard limit). For a distance whose two limits are equal, it is a spring of that length. |
| `MoveX`…`TurnZ`, `LinearLower`, `LinearUpper`, `AngularLower`, `AngularUpper` | Six-DOF: each movement and turning is fixed (0), free (1) or limited (2) by the lower and upper vectors (metres, degrees). |
| `MotorMode`, `MotorTarget`, `MotorMaxForce`, `MotorFrequency`, `MotorDamping` | See [Motors](#motors). |
| `BreakForce`, `BreakTorque`, `Broken` | See [Breaking](#breaking). |
| `CollideConnected` | The two bodies still collide with each other. |
| `Disabled` | The joint holds nothing while it is set. |

The frame the swing and six-DOF limits are measured in has **Axis** as its X axis and the entity's own Y axis (its Z axis when the axis is along Y) as the nearest to its Y.

A distance with both limits at 0 is a **rope**: no shorter than nothing and no longer than the distance it was made with. Two anchors that are at the same point make a distance of 0, which holds the bodies together: give the
two bodies different anchor points (as a chain of links has) for a rope that lets them swing apart.

## Motors

A hinge, a slider and the twist of a swing-twist can have a motor. **Motor mode** is *Off*, *Velocity* or *Position*:

- **Velocity** drives to a speed, **Motor target** in degrees per second (hinge, twist) or metres per second (slider), with at most **Motor max torque** (N m) or **force** (N); 0 is no limit. A door that is pushed open at 30 degrees a second until its limit stops it.
- **Position** drives to an angle (degrees) or position (metres) with a spring: **Motor spring** is its frequency in hertz (0 is 4 Hz) and **Motor damping** its damping ratio (0 is 1, no overshoot).

The motor works within the limits and the joint's own limits stop it. A joint that is `Disabled` has no motor.

## Springs

Setting **Limit spring** above 0 makes the limits soft: a hinge that is pushed past its highest angle gives a little and pushes back, which is a door with a closer or a bumper. A distance joint with the same lowest and
longest distance and a spring is a spring of that length: the bodies bob about it.

## Breaking

Set **Break force** (newtons) or **Break torque** (newton metres) and the joint breaks when the force or the torque it has to apply in a step goes over it. A broken joint is disabled, its `Broken` field is set (and saved), and
`physics.joint_broken` fires once with the entity. Setting `Broken` to false again joins the bodies again, where they are. 0 never breaks.

The numbers are the joint's own: a 10 kg plank hanging from a fixed joint needs about 100 N, and a heavy box landing on it needs a lot more for a moment.

## From a script

`Joint` is a component like any other (the kinds are numbers), so a script can add one, change a limit while the game runs, or open a door:

```lua
local Joint = world:component("Joint")
world:set(door, Joint, { Kind = 2, Anchor = Vector3(-0.5, 0, 0), Axis = Vector3(0, 1, 0), Connected = frame,
	LowerLimit = 0, UpperLimit = 100, MotorMode = 1, MotorTarget = 30, MotorMaxForce = 400 })

local state = physics:get_joint_state(door)       -- nil until the joint is made, or when the entity has none
if state then print(state.kind, state.angle, state.velocity, state.force, state.torque, state.broken) end

physics.joint_broken:connect(function(entity) print("snap", world:get_name(entity)) end)
```

`physics:get_joint_state(entity)` returns a table with `kind` (`"fixed"`, `"point"`, `"hinge"`, `"slider"`, `"distance"`, `"cone"`, `"swing_twist"` or `"six_dof"`), `angle` in degrees (hinge, cone and swing-twist: for a hinge it is
positive turning the entity's body to the right about the axis, seen from the connected body) or `position` in metres (slider; for a distance, its length), `velocity` (degrees or metres per second), the `force` in
newtons and `torque` in newton metres that held the joint together in the last step, and `broken`. The other kinds have neither `angle` nor `position`. `physics.joint_broken` fires with the entity that has the joint.
Setting a `Joint` again with changed fields updates it: the limits and the motor in place, the rest by making the joint again.

## Recipes

**A door with a hinge, limits and a motor.** The frame is a static collider; the door is a rigidbody beside it with a hinge at its edge. A velocity motor opens it and its limit stops it:

```xml
<Entity id="1" name="door post">
  <Transform Position="-4.5 1.25 0" Rotation="0 0 0 1" Scale="0.2 2.5 0.2"/>
  <Collider/>
</Entity>
<Entity id="2" name="door">
  <Transform Position="-3.95 1.25 0" Rotation="0 0 0 1" Scale="1 2.2 0.1"/>
  <Collider/>
  <Rigidbody Mass="20"/>
  <Joint Kind="2" Anchor="-0.5 0 0" Axis="0 1 0" Connected="1" LowerLimit="0" UpperLimit="100"
         MotorMode="1" MotorTarget="30" MotorMaxForce="400"/>
</Entity>
```

The anchor is in the door's own space, so `-0.5` on a door one metre wide is its left edge. Without the motor the door swings freely between 0 and 100 degrees; with `LimitSpring="4"` it bounces off the stops softly.

**A rope of links.** Each link is a body with a point joint at its top, connected to the link above; the first is connected to the post:

```xml
<Entity id="3" name="rope post"><Transform Position="0 8 0" Scale="0.5 0.3 0.5"/><Collider/></Entity>
<Entity id="4" name="link 0">
  <Transform Position="0 7.5 0" Scale="0.2 0.45 0.2"/>
  <Collider/><Rigidbody Mass="1" LinearDamping="0.05" AngularDamping="0.2"/>
  <Joint Kind="1" Anchor="0 0.5 0" Connected="3"/>
</Entity>
<!-- link 1 is connected to 4 and sits 0.45 m lower, and so on; a weight at the end is one more link with a larger mass. -->
```

Ten links and a weight is the rope in the picture. A single **distance joint** is a rope of one piece (limits 0 and 0, with the anchors apart); links bend and can be cut, a distance joint cannot.

**A breakable plank.** A plank held at both ends by fixed joints that give way when something heavy lands on it:

```xml
<Entity id="21" name="plank">
  <Transform Position="4.5 1.6 0" Scale="2.6 0.2 0.8"/>
  <Collider/><Rigidbody Mass="10"/>
  <Joint Kind="0" Anchor="-0.5 0 0" Connected="19" BreakForce="600" BreakTorque="600"/>
  <Entity id="23" name="plank joint b">
    <Transform Position="0.5 0 0"/>
    <Joint Kind="0" Connected="20" BreakForce="600" BreakTorque="600"/>
  </Entity>
</Entity>
```

The second end's joint is on a child, because an entity has one `Joint`. `physics.joint_broken` tells a script which one went, so it can play a sound or spawn splinters.

## Joints in prefabs

**Connected** is an entity reference, so it works inside a prefab (the door of a prefab connected to its own post) and from a scene entity to a member of an instance, which is written as the instance's entity and the member's
(`2/3`: member 3 of the instance that is entity 2). Every instance makes its own joint.

## What is not here

A ragdoll made from a model's skeleton is not built from these components by hand: the importer generates its bodies and joints, and the `Ragdoll` component runs them (see [Ragdolls](ragdolls.md)). The [hitches](vehicles.md) of a vehicle have their own joint.

A hard limit can be overshot by a few degrees when a body arrives fast; a limit spring or a lower speed makes it settle sooner. When a joint is made again (you changed its anchor, say) the pose the bodies are in then is its new rest, so a
hinge's 0 moves with them. *Collide connected* turned on while the two bodies already touch does not end contacts that already exist until they separate.

The C# side is described in [Physics components from C\#](../../engine/hosting/physics-components.md#joints).
