# Ragdolls

A **ragdoll** turns a skinned character into physics bodies and swing-twist joints generated automatically when the model is imported. At runtime, the **`Ragdoll`** component switches between animation, limp simulation, and motor-powered poses with smooth blending.

![A character in a T pose, hit by a ball and falling, then lying on the floor](../../assets/screenshots/physics/ragdoll-fall.jpg){ width="720" }

*A character switching to a simulated ragdoll on impact and coming to rest.*

## Import setup

Add `<Ragdoll/>` to a skinned `.glb` or `.gltf` model's `.wimp` sidecar and reimport, or enable **Make a ragdoll** in the model's import settings via the [Assets panel](../editor/assets-panel.md):

```xml
<Import>
  <Ragdoll mass="70" radiusScale="1" bones="Hips Spine Chest Head"/>
</Import>
```

| Attribute | Default | Description |
|---|---|---|
| `mass` | `70` | Total ragdoll mass in kg, distributed across parts by volume. |
| `radiusScale` | `1` | Multiplier (`0.01`–`10`) on auto-fitted capsule radii; lower values prevent adjacent limbs from snagging. |
| `bones` | empty | Space-separated joint names to include (up to 64). Empty enables automatic selection (up to 32). |

![The Ragdoll part of the import settings: Make a ragdoll with the arrow that puts it back, the mass, the radius scale and the bones, and the line that says the model file has a ragdoll of 24 parts](../../assets/screenshots/physics/ragdoll-import-settings.png){ width="345" }

*Ragdoll import settings in the editor.*

![A character with an orange capsule for each part and a yellow cone at each joint](../../assets/screenshots/physics/ragdoll-gizmo.jpg){ width="720" }

*Selected `Ragdoll` entity in the editor showing part capsules and joint swing cones.*

### Automatic bone selection and joint limits

- **Selection**: When `bones` is empty, the importer picks up to 32 joints that own at least 3 vertices (≥ 0.3% of the skin, heaviest weight ≥ 0.5) and span at least 4% of character height. Fingers, face bones, and helpers follow their nearest included ancestor.
- **Shapes**: Each part defaults to a capsule along the bone, sized to the 80th-percentile vertex radius × `radiusScale` (at least 1% of character height); leaf joints extend to 95% of their vertices.
- **Limits**: Recognized by case-insensitive common joint names (`UpperArm`, `mixamorig:LeftArm`, `Thigh.R`, `calf`, etc.) relative to bind pose (`+Z` forward, `+Y` up). `Leg` under `UpLeg` resolves as shin; `Arm` under `UpperArm` resolves as forearm.

| Joint (matched names) | Twist (°) | Swing ref (°) | Swing other (°) |
|---|---|---|---|
| Pelvis (`pelvis`, `hips`, `root`) | ±20 | 25 | 20 |
| Spine (`spine`, `chest`, `abdomen`, `torso`, `waist`) | ±20 | 25 | 20 |
| Neck (`neck`) | ±35 | 30 | 25 |
| Head (`head`) | ±40 | 35 | 30 |
| Clavicle (`clavicle`, `collar`, `shoulder`) | ±10 | 15 | 15 |
| Upper arm (`upperarm`, `uparm`) | ±50 | 85 | 80 |
| Forearm (`forearm`, `lowerarm`, `elbow`) — hinge | 0 to 145 | 5 | 5 |
| Hand (`hand`, `wrist`) | ±20 | 40 | 30 |
| Thigh (`thigh`, `upleg`, `upperleg`) | ±35 | 80 | 45 |
| Shin (`shin`, `calf`, `lowerleg`, `knee`) — hinge | 0 to 140 (back) | 5 | 5 |
| Foot (`foot`, `ankle`) | ±15 | 35 | 20 |
| Toe (`toe`, `ball`) | ±5 | 30 | 10 |
| Any other | ±30 | 45 | 45 |

The reference swing axis is character up for arms and side-to-side for all other joints.

### Per-bone overrides

Add `<Bone>` elements inside `<Ragdoll>` in the `.wimp` file to override individual joints (preserved when editing the top-level settings in the editor):

```xml
<Ragdoll mass="80">
  <Bone name="Forearm.L" radius="0.05" length="0.3"/>
  <Bone name="Head" shape="sphere" radius="0.12" mass="5" swing1="20" swing2="20"/>
</Ragdoll>
```

| Attribute | Description |
|---|---|
| `name` | Required joint name (forces inclusion even if auto-selection would skip it). |
| `shape` | `capsule` (default), `box`, or `sphere`. |
| `radius`, `length` | Part radius (or half-width for boxes) and bone length in metres. |
| `mass` | Explicit mass in kg (remaining ragdoll `mass` splits by volume across unnamed parts). |
| `twistMin`, `twistMax` | Twist range in degrees (`-180` to `180`). |
| `swing1`, `swing2` | Swing cone half-angles in degrees (`0` to `180`) about the reference and secondary axes. |

## Ragdoll component

Attach `Ragdoll` to the entity that holds the skinned `ModelRenderer` (an idle `Animator` is added automatically if absent).

| Property | Default | Description |
|---|---|---|
| `Mode` | `0` | `0` Off, `1` Simulated, `2` Powered. |
| `Hitboxes` | `false` | When `Mode` is `0`, spawns kinematic limb bodies following the animation for hit detection. |
| `Strength` | `0` (`0.5`) | Motor stiffness for `Powered` mode (`0` = `0.5`; low sags/staggers, `1+` holds rigidly). |
| `BlendTime` | `0` (`0.2`) | Seconds to blend skinning between animation and physics on mode changes (`0` = `0.2` s). |
| `Layer` | `0` | Collision [layer](rigidbody-and-colliders.md) (`0`–`13`); parts collide with all layers. |

- **Off (`0`)**: Animation drives the skeleton; zero physics cost unless `Hitboxes` is enabled.
- **Simulated (`1`)**: Dynamic bodies spawn from the current animation pose and velocity; the entity's position follows the pelvis.
- **Powered (`2`)**: Dynamic bodies with joint motors tracking the animation pose, allowing physical hit reactions.

Mode transitions blend smoothly over `BlendTime`, keeping bodies active and collidable until blend weight reaches `0`.

## From a script

```lua
local person = world:lookup("person")

physics:ragdoll(person, "simulated") -- "off", "simulated", or "powered"
physics:apply_ragdoll_impulse(person, "Head", Vector3(0, 0, 40))
physics:apply_ragdoll_impulse(person, "Chest", Vector3(20, 0, 0), hit_point) -- adds torque

local head = physics:get_ragdoll_part(person, "Head")
-- head = { joint, position, rotation, linear_velocity, angular_velocity, simulated }
```

- `physics:ragdoll(entity, mode)` sets `Mode` (adding `Ragdoll` if missing).
- `physics:apply_ragdoll_impulse(entity, joint, impulse, point?)` applies an impulse (N·s) to a dynamic part; returns `false` if missing or kinematic.
- `physics:get_ragdoll_part(entity, joint)` returns world pose and velocities, or `nil`.
- **Queries & events**: Raycasts, sweeps, and overlaps report `hit.entity` as the character and `hit.part` as the hit joint name (`nil` for non-ragdoll bodies). Collision events (`on_collision_enter`) fire on the character entity as a whole, ending when the first part separates.

## Limits

- Requires a skinned model ; models imported before ragdolls existed must be reimported.
- Do not place a dynamic `Rigidbody` on the same entity as a `Ragdoll` (both write `Transform`).
- The entity tracks the pelvis position only—not its rotation.
- Query `ignore` excludes an entity's own body, not its ragdoll parts.
- Non-uniform entity scales are averaged; joint limits always measure from bind pose.
- Collision events report the character entity rather than which limb hit—use queries (`hit.part`) or `get_ragdoll_part` for per-limb detail.
