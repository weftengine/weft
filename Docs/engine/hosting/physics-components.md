# Physics components from C\#

`Rigidbody` and `Collider` are components in `Weft.Physics`: data that a scene holds and the Inspector edits, which the physics world turns into bodies. A game maker's view of them, with the field tables, is
[Rigidbodies and colliders](../../manual/physics/rigidbody-and-colliders.md); this page is how the engine does it.

## Where things are

| What | Where | Why there |
|---|---|---|
| `Rigidbody`, `Collider`, `RigidbodyMotion`, `ColliderShape`, `AxisLock` | `Weft.Physics` | components are data; the physics library needs no content to read them |
| `ColliderGeometry` | `Weft.Physics` | the one place that turns a `Collider` and the model's bounds into a shape's kind, size, center and turn (a size of 0 fits the bounds); `PhysicsSync` makes the Jolt shape from it and the editor draws the outline from it, so the two cannot differ |
| `PhysicsSync` (internal) | `Weft.Physics`, owned by `PhysicsWorld` | it makes the bodies; any host that has a `PhysicsWorld` gets authored bodies, including a bare one in a test |
| `IPhysicsAssets`, `PhysicsWorld.Assets` | `Weft.Physics` | what a collider names by handle (a model, a `.wphy`) is answered by the host |
| `SessionPhysicsAssets` (internal) | `Weft.Host` | the implementation over `ModelLibrary` and `AssetLibrary`: a model's collision shape, its bounds, a physics material by handle |
| The `physicsmaterial` asset type | `AssetLibrary.RegisterPhysicsMaterialType` | `Collider.Material` is a number in this run and a path with a UID in a scene, like `ModelRenderer.Model` |

The editor side is in `Weft.Editor`: `PhysicsRows` (the Inspector forms), `ColliderGizmos` and `ConvexHullEdges` (the outlines; Jolt cannot return the faces of a hull, so the edges are found again from the baked hull points: the faces of their convex hull, kept where
neighbouring faces are not coplanar), `ColliderFit` (*Fit to model bounds*, one history step), `ModelCollisionCache` (the summary of a model's baked shape, by `AssetsVersion`) and `ImportCollisionField` (the `<Collision/>` form, written
with `ImportSidecar.SetCollision`, a text edit). See [In the editor](../../manual/physics/rigidbody-and-colliders.md#in-the-editor).

The library keeps `Weft.Content` out: a model's `COLL` shape comes through `AssetLibrary.LoadPhysicsShape`, which the session's `IPhysicsAssets` calls. Without an `Assets` object a collider can still be a box, sphere, capsule
or cylinder with a size of its own; a size fitted to a model, a model shape and a material need the host.

## The zero rule

A scene loader sets any field that a file leaves out to 0, so every field is designed so that 0 is the normal value (the same rule as `PostProcess`): `Rigidbody.Motion` 0 is dynamic (`RigidbodyMotion` is not
`MotionKind`, whose 0 is static), `GravityScale` 0 means 1 (and `NoGravity` turns gravity off), `Mass` 0 takes the density, damping fields are literal (0 is none; `Rigidbody.Default` and the editor's
`ComponentDefaults` use 0.05, the `BodyDesc` default), the locks and `NeverSleep` are "off" at 0, and for `Collider` a size, radius or height of 0 is fitted to the model's bounds (a default without one), `Mask` 0 is every layer, `Layer`
0 is the default layer (bit 0), `Model` and `Material` 0 are none or the entity's own model. Enum fields are numbers in files and scripts (`FieldText` writes the integer), and names in the Inspector.

## How `PhysicsSync` works

The constructor adds observers on both components (added, set, removed) that only record the entity in a dirty set; nothing is built inside an observer, because a scene's entities arrive component by component and
before their parents are in place. It also records what the world already holds when the physics world is made late (a script that makes `PhysicsWorld.create(world)` after loading a scene).

`PhysicsWorld.Update` calls `PhysicsSync.Apply` first (and `SyncComponents` does so on demand). For each changed entity `Apply` finds the **groups** it touches: the group of an entity is its nearest ancestor-or-self with a
`Rigidbody`, else the entity itself when it has a `Collider`. It looks at the group the entity was in (`_groupOf`), the one it is in now, and, when the entity has or had a `Rigidbody`, the groups of the colliders below it, since a
rigidbody that came or went moves them from one body to another. Every group found is torn down (its bodies removed, the velocity of the main body kept) and then built again from the current components, so adding, changing and removing are one path.

Building a group:

1. The colliders are the entity's own and its descendants', not going into a child that has its own `Rigidbody`. A group of a lone collider is a static body.
2. Triggers and solids are split. A group whose colliders are all triggers is one sensor body. Otherwise the solids make the body, and each trigger on another entity becomes a **kinematic sensor of its own** (`FollowKinematics` moves it with its entity,
   which moves with the body); a trigger on the body's own entity is made solid, with a warning.
3. Each collider's shape is made in the space of its entity: the primitive (or the model's shape from `IPhysicsAssets`, shared and not ours to destroy), sized from the component or fitted to `TryGetBounds` (a fitted side is
   centered on the bounds), then `PhysicsShape.Offset` for `Center` and `Rotation` (Euler degrees), then `PhysicsShape.Scaled` by the entity's **world** scale. A scale the shape cannot take is replaced by the mean of its sides, with a warning; a mesh on a dynamic body is skipped.
4. The shapes are put into the body's frame: the pose of each collider relative to the body entity (position in meters from the world positions, so the body's own scale does not multiply it again). One shape at the origin is the shape itself;
   one elsewhere an `Offset`; several a `Compound`. The temporary `PhysicsShape` wrappers are destroyed at the end: Jolt's shapes are reference counted and the body holds its own.
5. `BodyDesc` is filled from the rigidbody and the colliders (the first material named, the layers and masks merged by OR) and `PhysicsWorld.AddBodyCore(entity, desc, authored: true)` makes the body. `authored` skips the entity-scale step (the shape is in
   world scale already) and lets a kinematic body be under a dynamic one (a trigger of a moving body).
6. A body that has a `Body` already (a script made it) is left alone with a warning; a failure to make a shape or body is a warning naming the entity, never an exception: the rest of the scene runs.

After that nothing is special: a dynamic body is written back by `PhysicsWorld.WriteBack` (local to its parent), a kinematic body follows its entity in `FollowKinematics`, and the `Body` observer removes the Jolt body when the component or the entity goes. The editor
does not call `PhysicsWorld.Update` while editing, so no body exists until Play, which makes a new session from the scene's text.

A body that a script removes (its `Body` component goes) marks its entity dirty unless this system made it, so components that were skipped for the script's body are used then; `PhysicsSync` knows its own bodies (`_owned`) and ignores their removal. `World.ParentChanged`
(raised by `SetParent` and `Reparent`) marks the moved entity, and `Apply` regroups the colliders below it, so a reparent rebuilds the old and the new group. `CenterOfMassOffset` is multiplied by the body entity's world scale, per axis.

**What is not tracked:** the scale of an entity after the body was made (a scale change, as opposed to a reparent), and an edit to a `.wphy` or a model's collision setting. Setting a component again rebuilds the group. A body that was made asleep (`StartAsleep`) is
only asleep the first time (`_started`), so a rebuild does not put it back to sleep.

## Events: from Jolt to behaviours

Jolt calls the contact and activation listeners on its worker threads, inside `aj_world_update`, so the native side only appends to a queue (`AjWorld::events`, bounded by `PhysicsOptions.EventCapacity` a step, the rest counted by `aj_events_dropped`).
Managed code never runs there. The path to a callback:

1. **Native filter.** A contact is queued when one of the bodies is a sensor or has the events bit in its user data (`AjBodyDesc.events`, changed later by `aj_body_set_events`). The event carries the point, the normal, the depth and `speed`: the closing speed along the normal at the first contact point,
   from the two bodies' point velocities. Contacts are counted **per pair of bodies** (`AjWorld::touching`): a compound body that lands on several sub-shapes queues one start, and one end when the last sub-shape pair goes.
2. **Drain.** `PhysicsWorld.DrainEvents` (after each step of `Update`) takes the batch, turns body ids into entities (a body that is no longer known is dropped), puts the batch in order by the two entities' ids (smaller first) and then the order Jolt reported them in (so that the order does not
   depend on the worker threads), and appends it to `_queue`. The contact end that Jolt reports when a dynamic body falls asleep is dropped here (`IsAsleep`): the pair is still in `_touching`, and the start that follows the wake-up finds it there and is dropped too. A warning is logged the first time
   events were lost (`DroppedEvents` counts them all).
3. **Dispatch.** `PhysicsWorld.DispatchEvents` runs at the end of `Update`, after `WriteBack`, so callbacks see the written transforms and may remove bodies or destroy entities. It walks the queue in order (a callback that removes a body appends the ends of its pairs, which the walk reaches):
   a start is delivered only when both entities are alive and have bodies and the pair is not in `_touching`; an end only when the pair is in `_touching` (a forced one, from a body that went, always). Delivering emits the signals (`Collided` with `ContactInfo`, then `ContactBegan`; `ContactEnded`; `SensorEntered`; `SensorExited`; `BodyWoke`; `BodySlept`).
4. **A body goes.** `OnBodyRemoved` calls `EndContactsOf`: each pair in `_touching` that involves the entity is removed and queued as a forced end, so what counts the bodies in a zone is right. A queued start whose body is gone fails the check in step 3, and the end Jolt will report for it is dropped in step 2 (its body id is unknown).
5. **Behaviours.** `ScriptSession.StartBehaviours` connects `Collided`, `ContactEnded`, `SensorEntered` and `SensorExited` to `BehaviourHost.ContactBegan`, `ContactEnded`, `SensorEntered` and `SensorExited`, which call both the older callback (`on_contact_began`...) and the new one (`on_collision_enter`...) on the
   behaviours of each entity, `on_collision_enter` with a table (`point`, `normal`, `speed`, `surface`) made only when a behaviour has the callback. Nothing is allocated for an entity that has none.
6. **Who reports.** `PhysicsWorld.EventInterest` (`Func<Entity, bool>`; the session sets `BehaviourHost.WantsContactEvents`) is asked by `PhysicsSync` when it builds the body of a Rigidbody or Collider (`BodyDesc.Events`, never for a trigger, which always reports).
   The host raises `ContactInterestChanged` when a behaviour that has a collision callback is made, removed or reloaded, and the session calls `PhysicsWorld.RefreshEvents`, which sets the flag on the live body. A script's body (`AddBody`) is not touched.

The signals pass the entities as they were reported; after a body went, one of them may be dead (`ContactEnded` and `SensorExited` only). The queue is bounded by the steps of one `Update` (`MaxSubsteps` times the capacity) and is emptied by every `Update`, paused or not.

## Queries

The queries are on `PhysicsWorld` (`PhysicsWorld.Casts.cs`, `PhysicsWorld.ScriptQueries.cs`, `PhysicsWorld.DebugQueries.cs`); the game maker's view, with the Luau forms, is [Queries](../../manual/physics/physics.md#queries), and the C API under them is
[Jolt Physics](../native/native-libraries.md#jolt-queries).

**The typed forms.** `RaycastAll`, `CastShape` (and `CastBox`, `CastCapsule`, `CastCylinder`, `CastCollider`), their `*All` forms, `OverlapShape` (`OverlapCapsule`, `OverlapCylinder`, `OverlapCollider`), `ClosestPoint` and `EntitiesAt` take positions as
`Double3` and a `QueryOptions` (`Mask`, `Ignore`, `Triggers`, `BackFaces`, `Limit`; `default` is everything). A hit is a `PhysicsHit` (entity, point, normal, distance, fraction, penetration, sub shape); the older `Raycast`, `CastSphere`,
`OverlapSphere` and `OverlapBox` stay as they were. The list forms fill a `List<PhysicsHit>` the caller keeps (the contents are replaced) and return how many hits there are in all; with a `Limit` the nearest are kept and the count says the rest
were there. The forms that return an array are for convenience and allocate it.

**Allocation-free.** The list forms, `Cast*` and `ClosestPoint` allocate nothing once warm (a test measures `GC.GetAllocatedBytesForCurrentThread` around them): the native hits are written to one pinned buffer the world keeps and grows, the ignore
list is turned into body ids on the stack (up to 32, then a pinned array), and a box, capsule or cylinder made from a size is cached by that size (at most 64 shapes, then the cache starts again), so asking the same thing every frame makes no
Jolt shape every frame. `CastCollider` and `OverlapCollider` use the shape of the entity's own body as Jolt holds it (all its colliders, scale included, `aj_body_get_shape`) at the pose of the last step, and put the entity's body on the ignore list.

**Luau.** Scripts pass tables, so the Luau forms (`ScriptRaycastAll`, `ScriptCast`, `ScriptCastAll`, `ScriptOverlap`, `ScriptClosestPoint`, `ScriptEntitiesAt`, with `[Method(Name = ...)]` for the script's name) read them through `ScriptTable`, and return `ScriptRecord`s
(a table the engine makes) or lists of them. A shape description with a vector or a `Quat` in it needed `ScriptTable.GetValueAt`, which reads what `GetAt` does and vectors and quaternions too (`GetAt` stays scalar, which the UI data models rely on).
The forms are separate C# methods because a method's script name must be unique and the typed overloads would clash with them.

**Debug.** With `DebugQueries` on, each query makes a small `DebugDraw` of what it asked and found (a shape's outline comes from `aj_shape_draw_debug`), the last 64 are kept, and the host calls `DrawQueryDebug` once a frame (`WorldView`, and the
editor's play view), which adds them to the frame's `DebugDraw` and forgets them.

## Joints

`Joint` (`Weft.Physics`) is a component of data like the other two; its manual page is [Joints](../../manual/physics/joints.md). `JointSync` (internal, owned by `PhysicsWorld` like `PhysicsSync`) makes the Jolt constraints, `JointFrame` (public) is the one
place that turns `Anchor` and `Axis` into a point and two axes (the simulation makes the constraint from it, and the editor draws the gizmo from it, so the two cannot differ), and `JointState` is what `PhysicsWorld.TryGetJointState` and the
Luau `get_joint_state` return.

**Frames and bodies.** A constraint is made from world-space frames taken from the exact poses of the two bodies when it is made, so the pose they are in then is the rest pose (hinge angle 0, slider position 0), and the pair is never pulled together
unless `ManualConnectedAnchor` asks for another point. Body A is the connected one (or the world, `AJ_INVALID_BODY`), body B the joint entity's own body; a state is B relative to A. The joint entity is the entity with the component; its body is the
nearest ancestor-or-self that `PhysicsSync` made a body for. The authored `ConnectedAnchor` is only read, never written back, so a scene is not made dirty by a joint.

**How it is kept up to date.** Like `PhysicsSync`, observers on `Joint` (added, set, removed) and `World.ParentChanged` only record the entity; `PhysicsWorld.Update` (and `SyncComponents`) calls `JointSync.Apply` after the bodies were applied.
For each entity `Apply` compares what the component says with the joint it made (`Joint.SameStructure`): different kind, connected entity, anchors or axis means destroy and make again; limits and motor go through `aj_constraint_set_limits` and
`aj_constraint_set_motor`; `Disabled` and `Broken` through `aj_constraint_set_enabled`. A joint whose connected entity has no body yet is kept in a waiting set, with one warning, and tried again when a body appears (`PhysicsWorld.OnBodyRemoved` calls
`BodyGone` so a joint is dropped when either body goes, and a body made again makes the joint again). Several joints on one body are joints on child entities.

**Breaking.** After every step `AfterStep(dt)` reads `aj_constraint_get_state` of each joint with a break threshold: force is |position impulse| / dt and torque |rotation impulse| / dt (Jolt's accumulated lambdas of the step), over `BreakForce` or
`BreakTorque` the constraint is disabled, `Joint.Broken` is set on the component, and the entity is queued; `PhysicsWorld` emits `JointBroken` after `DispatchEvents`, so a handler runs after the step and may change anything. Setting `Broken` back to false re-enables it.

**Pairs.** `CollideConnected = false` uses `aj_ignore_pair`/`aj_allow_pair`, which count (the map is a count per pair), so a joint and a hitch or two joints on the same pair do not undo each other.

## Ragdolls

`Ragdoll` (`Weft.Physics`) is a component of data; its manual page is [Ragdolls](../../manual/physics/ragdolls.md). The parts come from the model: `ModelRagdoll.Generate` (`Weft.Content`) makes them at import from the skeleton and the skin's weights and
`WmdlFile` keeps them in the `RAGD` block ([binary formats](../content/binary-formats.md)); `ModelPhysics.CreateRagdoll` (`Weft.Host`) turns a `ModelRagdoll` and the model's skin into a `RagdollTemplate` (each part with the bind pose of its joint, from
the inverse of the joint's inverse bind matrix) and `IPhysicsAssets.RagdollOf(model)` gives it to the physics world, so `Weft.Physics` does not know the content library.

**`RagdollSync`** (internal, owned by `PhysicsWorld` like `JointSync`) keeps one instance per entity with a `Ragdoll`. It makes the Jolt bodies with `aj_ragdoll_create` at the bind pose of the model under the entity's world transform (so the
joint limits are measured from the bind pose), then puts them into the animation's pose (`aj_ragdoll_set_pose`). Each frame `Update` runs before the steps and `AfterStep` before the transforms are written back:

- **Weight.** It moves by `frame time / BlendTime` towards 1 while the mode is not off and towards 0 otherwise. The bodies exist (dynamic) while the mode is on or the weight is above 0.
- **Off with `Hitboxes`.** The bodies are kinematic and follow the animation (`aj_ragdoll_follow`, velocities from the two last poses), so a ray finds the limbs.
- **Powered.** `aj_ragdoll_drive` with the animation's world rotations: StiffnessAndDamping motors on every joint, stiffness and torque limit scaled by `Strength` (0 is 0.5) and by the load of the part (its mass and what hangs from it).
- **Switching to simulated** sets the velocities of the parts from the last two animation poses (at most 25 m/s and 40 rad/s), so a character that dies while moving keeps its momentum.
- **The entity** follows the pelvis (the movement of part 0) while the bodies are dynamic.

Each part is a `BodyRecord` with the ragdoll's entity, its part index and its name, registered in the id-to-record map only, so queries and events (which resolve through body ids) report the ragdoll's entity and `PhysicsHit.Part`, while the entity map and
`WriteBack` do not see the parts. A destroyed entity or a removed component destroys the bodies.

**The animation side.** `AnimationSystem` (`Weft.Rendering`) has an `IPoseModifier` hook: after the pose of an animated entity is made, the modifier may change it (`AnimationPose.ApplyWorldOverrides` puts joints at world poses by a weight; a joint
that is not given follows its parent). The host's `RagdollAnimation` is the modifier: it gives the physics world the animation's pose (`SetRagdollAnimationPose`) and takes the bodies' pose (`TryGetRagdollPose`) back. In a frame the physics
world runs first (it uses the previous frame's animation pose), then the animation system (it uses the bodies of this frame). `RagdollAnimation` also gives an entity with a `Ragdoll` and a model an `Animator` that plays no clip.

**C API** (`Native/jolt/weft_jolt.h`): `aj_ragdoll_create(world, &AjRagdollDesc)` (parts with parent, shape, position, rotation, mass, anchor, twist and plane axes, twist range, swing half angles and friction torque, all in world space at the bind pose),
`aj_ragdoll_destroy`, `aj_ragdoll_part_count`, `aj_ragdoll_get_body`, `aj_ragdoll_add/remove/is_in_world`, `aj_ragdoll_set_pose/get_pose` (`AjPartPose`), `aj_ragdoll_set_velocities`, `aj_ragdoll_set_kinematic` (zeroes the velocities when it
makes the bodies kinematic), `aj_ragdoll_follow`, `aj_ragdoll_drive`, `aj_ragdoll_release`, `aj_ragdoll_set_layers`, `aj_ragdoll_activate/is_active` and `aj_ragdoll_get_joint_state`. The parts of one ragdoll do not collide with each other (a collision group), except as
the world's layers say with other bodies. Tests: `Tests/Weft.Native.Tests/JoltRagdollTests.cs` (an 11-part humanoid: falls and rests, limits, no self collision, follow, drive against limp, velocities), `Tests/Weft.Physics.Tests/RagdollTests.cs`,
`Tests/Weft.Content.Tests/ModelRagdollTests.cs`, `Tests/Weft.Rendering.Tests/RagdollPoseTests.cs`, `Tests/Weft.Host.Tests/RagdollSessionTests.cs`, and in the editor `ImportRagdollFormTests` and `RagdollGizmoTests`.

The editor side is `ImportRagdollField` (the `<Ragdoll/>` form: the element is written with only what differs from the defaults and the `<Bone/>` overrides the file had), `ModelRagdollCache` (the parts a model was imported with, by `AssetsVersion`), `RagdollRows`
(the line under the mode in the Inspector) and `RagdollGizmos` (the capsules and swing cones, drawn from the baked parts at the entity's placement; JointGizmos' cone is reused).

## C API additions

**Constraints** (`Native/jolt/weft_jolt.h`): `aj_constraint_create(world, &AjConstraintDesc)` makes one of `AJ_CONSTRAINT_FIXED`, `POINT`, `HINGE`, `SLIDER`, `DISTANCE`, `CONE`, `SWING_TWIST`, `SIX_DOF` between two bodies (or one and the world) from
world-space frames (`positionA/B`, `axisXA/B` and `axisYA/B`), and returns a handle; angles in this API are radians (the component's degrees are converted in `JointSync`); `aj_constraint_set_limits(&AjConstraintLimits)` (`min`/`max`, the swing limits, a spring frequency and damping, and per-axis modes and ranges for six-DOF),
`aj_constraint_set_motor(&AjConstraintMotor)` (off, velocity or position, with a maximum force or torque and a spring), `aj_constraint_set_enabled/get_enabled`, `aj_constraint_get_state(&AjConstraintState)` (the angle or position, its
velocity and the position and rotation impulses of the last step), `aj_constraint_is_alive`, `aj_constraint_destroy` and `aj_world_get_constraint_count`. A create that cannot be made (a body that is gone, a degenerate axis) returns null. Destroying a
body removes the constraints that hold it; their handle stays valid but `aj_constraint_is_alive` is false until `aj_constraint_destroy`, and the world frees what is left. Tests: `Tests/Weft.Native.Tests/JoltConstraintTests.cs`, one or more per kind.

The earlier additions:

`AjBodyDesc` gained `lockedAxes` (bits 1, 2, 4 lock the movement along X, Y, Z of the world and 8, 16, 32 the turning around them; they become Jolt's `mAllowedDOFs`) and `startAsleep` (the body is added without activating it).
`aj_body_set_mass` keeps the allowed degrees of freedom. `AjEvent` gained `speed`, and `aj_body_set_events` turns the reporting of a live body on or off. A dynamic body with all six locked is made kinematic in managed code, since Jolt refuses a body with no freedom. The bindings in `Weft.Native.Jolt/Generated` were regenerated with
`./build.sh bindings jolt`, and the shared library has to be rebuilt (`./build.sh native`) to match.

## Tests

`Tests/Weft.Physics.Tests/AuthoredBodyTests.cs` (bodies appear, fall and rest, compounds, nested rigidbodies, kinematic carrying, locks, gravity, triggers, removal, rebuild keeping velocity, a script's body winning, layers, fitted sizes through a fake
`IPhysicsAssets`, materials, scene round trip and omitted fields), `Tests/Weft.Host.Tests/AuthoredPhysicsSessionTests.cs` (a game with a scene, a prefab instance with an override, a decomposed and a mesh model, a `.wphy`, what the scene saves) and
`Tests/Luau/physicscomponents.test.luau`. The events: `Tests/Weft.Physics.Tests/CollisionEventTests.cs` (who reports, order across threads, compound bodies, triggers, destroyed entities and removed bodies, the overflow counter), `Tests/Weft.Host.Tests/BehaviourSessionTests.cs` and `Tests/Weft.Scripting.Tests/BehaviourTests.cs` (the callbacks and what a behaviour wants). The editor's side: `Tests/Weft.Editor.Tests/PhysicsInspectorTests.cs`, `ColliderGizmoTests.cs` and `ImportCollisionFormTests.cs`, and `Tests/Weft.Physics.Tests/ColliderGeometryTests.cs`.

The joints: `Tests/Weft.Native.Tests/JoltConstraintTests.cs` (each kind), `Tests/Weft.Physics.Tests/JointTests.cs` (limits, motors, a chain, breaking and the signal, waiting for a body, removal and leaks, determinism, saving), `Tests/Weft.Host.Tests/JointSessionTests.cs` (prefabs and addresses), `Tests/Luau/physicsjoints.test.luau` and, in the editor, `Tests/Weft.Editor.Tests/JointEditorTests.cs`.
