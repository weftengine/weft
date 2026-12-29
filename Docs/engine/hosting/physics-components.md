# Physics components from C\#

`Weft.Physics` defines authored ECS components (`Rigidbody`, `Collider`, `Joint`, `Ragdoll`, `ForceZone`) that `PhysicsWorld` synchronizes into Jolt bodies, constraints, and ragdolls. For the game-maker reference and field tables, see [Rigidbodies and colliders](../../manual/physics/rigidbody-and-colliders.md), [Joints](../../manual/physics/joints.md), and [Ragdolls](../../manual/physics/ragdolls.md).

## Architecture

| Type / Asset | Assembly | Responsibility |
|---|---|---|
| `Rigidbody`, `Collider`, `Joint`, `Ragdoll`, `ForceZone` | `Weft.Physics` | Pure ECS data components; no dependency on `Weft.Content`. |
| `ColliderGeometry`, `JointFrame` | `Weft.Physics` | Single source of truth converting components to shape/constraint geometry (shared by simulation and editor gizmos). |
| `PhysicsSync`, `JointSync`, `RagdollSync`, `ForceZones` | `Weft.Physics` (internal) | Owned by `PhysicsWorld`; observe ECS changes and synchronize Jolt state. |
| `IPhysicsAssets` / `SessionPhysicsAssets` | `Weft.Physics` / `Weft.Host` | Host bridge supplying model `COLL` shapes (`AssetLibrary.LoadPhysicsShape`), model bounds, `RagdollTemplate`, and `physicsmaterial` handles. |
| `PhysicsRows`, `ColliderGizmos`, `ConvexHullEdges`, `ColliderFit`, `ModelCollisionCache`, `ImportCollisionField`, `Ragdoll*`, `JointGizmos` | `Weft.Editor` | Inspector forms, outlines (rebuilding hull edges from baked points since Jolt does not expose hull faces), and `<Collision/>`/`<Ragdoll/>` sidecar editing. |

Without `PhysicsWorld.Assets`, primitive colliders with explicit sizes still work; fitted bounds, model shapes, materials, and ragdolls require the host bridge.

## Zero-default conventions

Omitted scene fields deserialize to `0`, so every field's zero value is its normal default (enums serialize as integers in files/scripts and names in the Inspector):

| Component | Field | Meaning of `0` |
|---|---|---|
| `Rigidbody` | `Motion` | Dynamic (`RigidbodyMotion` differs from `MotionKind`, where `0` is static). |
| `Rigidbody` | `GravityScale` / `Mass` | `1.0` gravity (`NoGravity` disables) / derive mass from density. |
| `Rigidbody` | Damping, locks, `NeverSleep` | Literal `0` / unlocked / off (`Rigidbody.Default` and `ComponentDefaults` set damping to `0.05`). |
| `Collider` | Size / radius / height | Fit to model bounds (fallback default if no model). |
| `Collider` | `Layer` / `Mask` / `Model` / `Material` | Default layer (bit 0) / all layers / entity's own model / none. |

## `PhysicsSync` lifecycle

Observers on `Rigidbody` and `Collider` (added, set, removed) and `World.ParentChanged` only enqueue dirty entity IDs—never building bodies inline while a scene loads. Late `PhysicsWorld` creation scans existing entities. `PhysicsWorld.Update` calls `PhysicsSync.Apply` before stepping (`SyncComponents` triggers it on demand).

For each dirty entity, `Apply` gathers affected **groups** (previous group via `_groupOf`, current nearest ancestor-or-self with `Rigidbody` or lone `Collider`, plus descendant collider groups when a `Rigidbody` appears/disappears), tears each group down (preserving main-body velocity), and rebuilds it:

1. **Collect colliders:** Entity and descendants, stopping at any child with its own `Rigidbody`. A lone collider builds a static body.
2. **Split triggers:** All-trigger groups build one sensor body. Mixed groups build one solid body plus separate **kinematic sensor bodies** for child triggers (tracked by `FollowKinematics`); a trigger on the `Rigidbody` entity itself degrades to solid with a warning.
3. **Build shapes:** Construct primitive or shared `IPhysicsAssets` model shape, fit zero dimensions via `TryGetBounds`, apply `PhysicsShape.Offset` (`Center`, Euler `Rotation`), then `PhysicsShape.Scaled` by **world** scale (unsupported non-uniform scales average axes with a warning; meshes on dynamic bodies are skipped).
4. **Compose body frame:** Express each collider pose in meters relative to the body entity (one centered shape directly, one offset via `Offset`, multiple via `Compound`), then release temporary managed wrappers (Jolt ref-counts shapes).
5. **Create body:** Merge layers/masks by OR, take the first named material, scale `CenterOfMassOffset` per axis by world scale, and call `AddBodyCore(entity, desc, authored: true)` (skips redundant entity scaling and allows kinematic child triggers under dynamic parents).
6. **Conflict & error policy:** Existing script-owned `Body` components take precedence with a warning (removing a script body dirties the entity to reclaim it; `_owned` tracks sync-created bodies). Invalid shapes log warnings without throwing.

**Untracked state:** Post-creation transform scale edits and live `.wphy`/model re-imports do not auto-rebuild (re-setting the component does). `StartAsleep` applies only on first build (`_started`). The editor never calls `PhysicsWorld.Update` in edit mode.

## Events: from Jolt to behaviours

Jolt invokes contact and activation listeners on worker threads inside `aj_world_update`; managed code never runs there.

| Stage | Where | Mechanism |
|---|---|---|
| 1. Native filter | Jolt workers (`AjWorld::events`) | A static sensor is an active kinematic body to Jolt, so that it also sees bodies that sleep in it. Queues contacts when either body is a sensor or has `AjBodyDesc.events` (`aj_body_set_events`), carrying point, normal, depth, and closing `speed`. Deduplicated per body pair (`AjWorld::touching`) across compound sub-shapes. Past `PhysicsOptions.EventCapacity` events in a step, activations are dropped (`aj_events_dropped`); contacts never are. |
| 2. Drain | `PhysicsWorld.DrainEvents` (post-step) | Resolves body IDs to entities (dropping unknown), sorts deterministically by `(minEntityId, maxEntityId, joltOrder)`, holds back the ends of solid contacts that only mean a body fell asleep (`_dormant`: reported when a body is awake again and the contact is not), logs first overflow (`DroppedEvents`), and appends to `_queue`. |
| 3. Dispatch | `PhysicsWorld.DispatchEvents` (post-`WriteBack`) | Walks `_queue` (safe if callbacks remove bodies), validates `_touching`/liveness, and emits `Collided` (`ContactInfo`), `ContactBegan`, `ContactEnded`, `SensorEntered`, `SensorExited`, `BodyWoke`, `BodySlept`. |
| 4. Body removal | `OnBodyRemoved` -> `EndContactsOf` | Removes active `_touching` pairs for the entity and queues forced ends (`ContactEnded`/`SensorExited` may receive a dead entity). |
| 5. Behaviours | `BehaviourHost` (wired by `ScriptSession`) | Invokes legacy (`on_contact_began`, etc.) and current (`on_collision_enter`, etc.) callbacks; allocates the contact table only when a behaviour defines the callback. |
| 6. Interest tracking | `PhysicsWorld.EventInterest` / `RefreshEvents` | `PhysicsSync` queries `BehaviourHost.WantsContactEvents` for authored bodies (triggers always report); `ContactInterestChanged` updates live bodies via `RefreshEvents` (script `AddBody` bodies untouched). |

## Queries

Implemented on `PhysicsWorld` (`PhysicsWorld.Casts.cs`, `ScriptQueries.cs`, `DebugQueries.cs`) over [Jolt queries](../native/native-libraries.md#jolt-queries):

- **Typed C\# API:** `RaycastAll`, `CastShape`/`CastBox`/`CastCapsule`/`CastCylinder`/`CastCollider` (+ `*All`), `OverlapShape`/`OverlapCapsule`/`OverlapCylinder`/`OverlapCollider`, `ClosestPoint`, `EntitiesAt` accept `Double3` positions and `QueryOptions` (`Mask`, `Ignore`, `Triggers`, `BackFaces`, `Limit`) and return `PhysicsHit` results. List overloads reuse caller `List<PhysicsHit>` and return total hit count; array overloads allocate for convenience.
- **Zero allocation (when warm):** Reuses one growing pinned native hit buffer, stack-allocates up to 32 ignored body IDs (pinned fallback above), and caches up to 64 primitive shapes by size. `CastCollider`/`OverlapCollider` borrow the entity's existing Jolt shape (`aj_body_get_shape`) and auto-ignore its body.
- **Luau & debug:** Separate `[Method(Name = ...)]` wrappers (`ScriptRaycastAll`, etc.) unpack `ScriptTable` (`GetValueAt` for vectors/quats) and return `ScriptRecord`s. With `DebugQueries` enabled, the last 64 queries render via `aj_shape_draw_debug` and flush in `DrawQueryDebug` once per frame.

## Joints

`JointSync` observes `Joint` and `World.ParentChanged` and runs in `PhysicsWorld.Update` after `PhysicsSync.Apply`. `JointFrame` computes the shared world anchor/axes for both Jolt and editor gizmos.

- **Bodies & rest pose:** Body A is `Connected` (or world `AJ_INVALID_BODY`); body B is the joint entity's nearest ancestor-or-self authored body. Constraints build from current world poses so the initial pose is rest (angle/position 0) unless `ManualConnectedAnchor` overrides it; `ConnectedAnchor` is read-only. Multiple joints on one body live on child entities.
- **Updates & waiting:** `Joint.SameStructure` distinguishes full rebuilds (kind, connected entity, anchors, axis) from live updates (`aj_constraint_set_limits`, `set_motor`, `set_enabled`). Joints targeting entities without a body yet sit in a waiting set (one warning) and retry when bodies appear; `BodyGone` drops constraints when either body is removed.
- **Breaking & pairs:** `AfterStep(dt)` checks `aj_constraint_get_state` impulses (`|impulse| / dt` vs `BreakForce`/`BreakTorque`), disables the constraint, sets `Joint.Broken = true`, and queues `JointBroken` (emitted after `DispatchEvents`). `CollideConnected = false` uses ref-counted `aj_ignore_pair`/`aj_allow_pair`.

## Force zones

`ForceZones` keeps, for each `ForceZone` on a trigger body, the dynamic bodies inside it: from the step's enter and exit events, and from one overlap query when the zone or a body is made, rebuilt or teleported. Before each world step it adds up the zones of every awake body.

- **Velocity, not force:** `ApplyForces` changes the velocity. A force restarts Jolt's sleep timer on every step, so nothing inside a zone would fall asleep.
- **Large steps:** Wind and drag use `DragFactor`, `(1 - exp(-k dt)) / (k dt)`, so a strong zone ends at the wind's speed and never past it.
- **Characters:** Sensors do not see a `CharacterController`, so `Step` asks with the character's capsule (`ComputeCharacterEffect`), only while an enabled zone exists. What a wall stops is not kept as speed.

## Ragdolls

`ModelRagdoll.Generate` (`Weft.Content`) bakes skeletal parts into `WmdlFile`'s `RAGD` block ([binary formats](../content/binary-formats.md)); `ModelPhysics.CreateRagdoll` (`Weft.Host`) resolves bind poses into a `RagdollTemplate` via `IPhysicsAssets.RagdollOf`.

- **`RagdollSync`:** Creates Jolt bodies at bind pose under the entity's world transform (`aj_ragdoll_create`) so limits reference bind space, then snaps to the animation pose (`aj_ragdoll_set_pose`). Runs `Update` pre-step and `AfterStep` pre-`WriteBack`:
  - **Blending:** Moves weight by `dt / BlendTime` toward 1 (active) or 0 (off); dynamic bodies exist while active or `weight > 0`.
  - **Modes:** `Hitboxes` while off runs kinematic `aj_ragdoll_follow` for raycasts; `Powered` drives `StiffnessAndDamping` joint motors via `aj_ragdoll_drive` scaled by `Strength` (0 -> 0.5) and subtree load; switching to simulated transfers velocities from the last two animation poses (clamped to 25 m/s, 40 rad/s).
  - **Entity tracking & hits:** The entity follows part 0 (pelvis) while dynamic. Parts register `BodyRecord`s (entity, part index, name) in the body-ID map only, so queries/events report `PhysicsHit.Part` without triggering `WriteBack`.
- **Animation hook:** `RagdollAnimation` implements `AnimationSystem`'s `IPoseModifier` (`AnimationPose.ApplyWorldOverrides`), feeding previous-frame animation poses to physics and writing resulting body poses back to animation each frame (adding an idle `Animator` if missing).

## Native C API additions

All additions live in `Native/jolt/weft_jolt.h` (rebuild via `./build.sh native` and `./build.sh bindings jolt`):

| Area | Key functions & behavior |
|---|---|
| **Bodies & events** | `AjBodyDesc.lockedAxes` (bits `1,2,4` XYZ translation, `8,16,32` rotation -> `mAllowedDOFs`; all 6 locked becomes kinematic in managed code), `startAsleep`, `aj_body_set_mass` (preserves DOFs), `AjEvent.speed`, `aj_body_set_events`. |
| **Constraints** | `aj_constraint_create` (`FIXED`, `POINT`, `HINGE`, `SLIDER`, `DISTANCE`, `CONE`, `SWING_TWIST`, `SIX_DOF`; radians), `set_limits`, `set_motor`, `set_enabled`/`get_enabled`, `get_state`, `is_alive`, `destroy`, `aj_world_get_constraint_count`. Removing a body marks its constraints not alive until destroyed. |
| **Ragdolls** | `aj_ragdoll_create`/`destroy`/`part_count`/`get_body`, `add`/`remove`/`is_in_world`, `set_pose`/`get_pose`, `set_velocities`, `set_kinematic` (zeroes velocities), `follow`, `drive`, `release`, `set_layers`, `activate`/`is_active`, `get_joint_state`. Internal collision group prevents self-collision. |

## Tests

`Tests/Weft.Physics.Tests` (`AuthoredBodyTests`, `CollisionEventTests`, `ColliderGeometryTests`, `JointTests`, `RagdollTests`), `Tests/Weft.Native.Tests` (`JoltConstraintTests`, `JoltRagdollTests`), `Tests/Weft.Content.Tests/ModelRagdollTests`, `Tests/Weft.Rendering.Tests/RagdollPoseTests`, `Tests/Weft.Host.Tests` (`AuthoredPhysicsSessionTests`, `BehaviourSessionTests`, `JointSessionTests`, `RagdollSessionTests`), `Tests/Weft.Scripting.Tests/BehaviourTests`, `Tests/Weft.Editor.Tests` (`PhysicsInspectorTests`, `ColliderGizmoTests`, `ImportCollisionFormTests`, `JointEditorTests`, `ImportRagdollFormTests`, `RagdollGizmoTests`), and `Tests/Luau/` (`physicscomponents.test.luau`, `physicsjoints.test.luau`).
