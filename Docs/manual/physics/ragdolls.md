# Ragdolls

A **ragdoll** turns a skinned character into physics bodies: when it is hit or dies it goes limp and falls, collides with the world and is pushed around, and when a game wants it to it blends back to its animation. The bodies are made when the
model is imported, from its skeleton and the weights of its skin, so a character needs no setup beyond one line in its import settings. At run time it is the `Ragdoll` component, so it is saved in the scene, can be part of a
[prefab](../scenes/prefabs.md) and shows in the Inspector, and a script switches it with `physics:ragdoll`.

![A character in a T pose, hit by a ball and falling, then lying on the floor](../../assets/screenshots/physics/ragdoll-fall.jpg){ width="720" }

*A character with a ragdoll made by the import: standing (animation off), the moment after it was switched to simulated and a ball hit it, and at rest on the floor (a run on a real GPU).*

## Making the ragdoll

Add a `<Ragdoll/>` element to the `.wimp` file of a skinned model (a model with a skin, from `.glb` or `.gltf`) and import it again, or tick **Make a ragdoll** in the model's import settings in the editor
(select the model in the [Assets panel](../editor/assets-panel.md)):

```xml
<Import>
  <Ragdoll mass="70" radiusScale="1" bones="Hips Spine Chest Head"/>
</Import>
```

| Attribute | Default | What it says |
|---|---|---|
| `mass` | `70` | The mass of the whole ragdoll in kilograms, shared out between the parts by their volume. |
| `radiusScale` | `1` | What the radius of every part made from the vertices is multiplied by (0.01 to 10). A smaller one keeps limbs from catching each other. |
| `bones` | empty | The names of the joints that get a part, separated by spaces. Empty lets the import choose (below). |

![The import settings of the model: a Ragdoll section with the mass, the radius scale and the bones](../../assets/screenshots/physics/ragdoll-import-settings.png){ width="262" }

*The Ragdoll section of a model's import settings, and what the last import baked into the model file.*

What is made, and stored in the model file, is a list of **parts**: a body for each chosen joint and a swing-twist joint between a part and the one above it in the skeleton. It is the same everywhere: the numbers come from the model alone, never
from the machine that imported it.

![A character with an orange capsule for each part and a yellow cone at each joint](../../assets/screenshots/physics/ragdoll-gizmo.jpg){ width="720" }

*An entity with a `Ragdoll` selected in the editor: the capsule of each part and the cone each joint swings in.*

### Which joints get a part

With no `bones` the import takes each joint that

- has at least 3 of the skin's vertices, and at least 0.3 % of them, whose heaviest weight is on it (a vertex counts for the joint it is most weighted to, at least half),
- and has a bone that is at least 4 % of the character's height long (the distance to its main child, or the length of its vertices for a joint with no child),

at most 32 of them; the rest of the skeleton (fingers, twist helpers, face bones) moves with the part above it. Joints you name in `bones` are made whatever their size, up to 64.

### The shape of a part

A part is a capsule along its bone (a `<Bone shape="box"/>` or `shape="sphere"` changes that). The **radius** is where 80 % of the joint's vertices are, measured from the bone's line, times `radiusScale` (never under 1 % of the
character's height); a leaf joint (a hand, a head) is as long as 95 % of its vertices reach. The **mass** is `mass` shared out by volume. Every part hangs from the part of its nearest ancestor that has one.

### The limits of a joint

The joints are recognised by the **name** of the joint (upper or lower case, any of the usual spellings: `UpperArm`, `upperarm_l`, `mixamorig:LeftArm`, `Thigh.R`, `calf`). The angles are in degrees, from the pose of the model's bind pose, and are
what a person's body allows. The character is taken to face +Z with +Y up, as glTF has it, so that "forward" and "up" are the model's.

| Joint (names it is found by) | Twist | Swing about the reference axis | Swing about the other |
|---|---|---|---|
| Pelvis (`pelvis`, `hips`, `root`) | 20 | 25 | 20 |
| Spine (`spine`, `chest`, `abdomen`, `torso`, `waist`) | 20 | 25 | 20 |
| Neck (`neck`) | 35 | 30 | 25 |
| Head (`head`) | 40 | 35 | 30 |
| Clavicle (`clavicle`, `collar`, `shoulder`) | 10 | 15 | 15 |
| Upper arm (`upperarm`, `uparm`) | 50 | 85 | 80 |
| Forearm (`forearm`, `lowerarm`, `elbow`): a hinge | bends 0 to 145 | 5 | 5 |
| Hand (`hand`, `wrist`) | 20 | 40 | 30 |
| Thigh (`thigh`, `upleg`, `upperleg`) | 35 | 80 | 45 |
| Shin (`shin`, `calf`, `lowerleg`, `knee`): a hinge | bends 0 to 140, back | 5 | 5 |
| Foot (`foot`, `ankle`) | 15 | 35 | 20 |
| Toe (`toe`, `ball`) | 5 | 30 | 10 |
| Any other | 30 | 45 | 45 |

The twist is the range about the bone either way; the reference axis is the character's up for an arm and its side-to-side axis for the rest. A joint named `Leg` under an `UpLeg` is the shin, a joint named `Arm` under an `UpperArm` is the forearm.

### Overriding a bone

A `<Bone>` inside `<Ragdoll>` replaces what the import chose for one joint; what it leaves out stays as chosen.

```xml
<Ragdoll mass="80">
  <Bone name="Forearm.L" radius="0.05" length="0.3"/>
  <Bone name="Head" shape="sphere" radius="0.12" mass="5" swing1="20" swing2="20"/>
</Ragdoll>
```

| Attribute | What it says |
|---|---|
| `name` | The joint (required). It gets a part even if the rules would have left it out. |
| `shape` | `capsule` (default), `box` or `sphere`. |
| `radius`, `length` | In metres: the radius (half the width of a box) and the length along the bone. |
| `mass` | In kilograms. The ragdoll's `mass` is what is left once the named masses are taken, shared by volume among the others. |
| `twistMin`, `twistMax` | The twist range, degrees (-180 to 180). |
| `swing1`, `swing2` | The half angles of the swing cone, degrees (0 to 180): about the joint's reference axis and about the other. |

The editor's form edits whether there is a ragdoll, its mass, `radiusScale` and `bones`; the `<Bone>` elements stay as they are and are edited in the text of the `.wimp`.

## The component

Put a `Ragdoll` on the entity that has the skinned model's `ModelRenderer`.

| Field | Default | What it says |
|---|---|---|
| `Mode` | `0` | `0` off, `1` simulated, `2` powered. |
| `Hitboxes` | off | With the mode off: the parts are kinematic bodies that follow the animation, so shots and overlaps find the limbs. |
| `Strength` | `0` (is 0.5) | How hard a powered ragdoll holds its pose; 0 to 1 and over. |
| `BlendTime` | `0` (is 0.2) | The seconds the skin takes to go from the animation to the bodies and back when the mode changes. |
| `Layer` | `0` | The [layer](rigidbody-and-colliders.md) of the parts, 0 to 13. They collide with every layer. |

The entity also gets an `Animator` that plays no clip when it has none, so that its skin is made; give it one of your own to play a clip.

- **Off** (`0`): the animation moves the skin. Without `Hitboxes` the character has no bodies at all and costs nothing.
- **Simulated** (`1`): limp. The parts are dynamic bodies that start from the pose of the animation and the speed each part had in it (a character that dies while running keeps running a moment), fall, collide with the world and
  other bodies and are pushed. The entity follows the pelvis, so its position is where the body is.
- **Powered** (`2`): the same bodies, with motors that drive each joint to the pose of the animation. A character that is hit staggers and holds its pose otherwise; `Strength` is how hard it holds (0 is 0.5: a small one sags and staggers, 1 and over hardly moves).

Changing the mode blends the skin: the weight goes towards the bodies (or back to the animation) over `BlendTime`, not in a jump. While the weight is above 0 the bodies exist, so a character blending back to its animation is still collidable.

Selecting an entity with a `Ragdoll` in the editor draws its parts as capsules and the swing cone of each joint over the model (when it is not simulating); the Inspector says how many parts the model's import made, or where to ask for them.

## From a script

```lua
local person = world:lookup("person")

physics:ragdoll(person, "simulated")                       -- "off", "simulated" or "powered"
physics:apply_ragdoll_impulse(person, "Head", Vector3(0, 0, 40))                  -- through the part's centre of mass
physics:apply_ragdoll_impulse(person, "Chest", Vector3(20, 0, 0), hit_point)      -- at a point: it turns the part too

local head = physics:get_ragdoll_part(person, "Head")
-- head.joint, head.position, head.rotation, head.linear_velocity, head.angular_velocity, head.simulated
```

- `physics:ragdoll(entity, mode)` sets `Mode` on the entity's `Ragdoll` (adding the component when it has none) and refuses any other word.
- `physics:apply_ragdoll_impulse(entity, joint, impulse, point?)` pushes the part of that joint (newton seconds); it returns false when the entity has no such part or no bodies (a kinematic part is not pushed).
- `physics:get_ragdoll_part(entity, joint)` is the part's pose and speed in the world, or nil.

The parts report **the ragdoll's entity**: a ray, a cast or an overlap that meets a part has the character in `hit.entity` and the name of the joint in `hit.part` (nil for other bodies), and a collision event of a part is an event of the
character, so a behaviour of the character with `on_collision_enter` hears every part. Events are counted for the whole character against the other entity: the pair ends when the first part moves away.

## Notes and limits

- The model must be skinned (a `<Ragdoll/>` on a model without a skin fails its import with the reason), and its skeleton should be the usual humanoid or a creature with names the table above knows; any other names get the "any other" limits, which are loose.
- Only the first skin of a model is used.
- A ragdoll entity should not also have a dynamic `Rigidbody`: both would write its transform.
- The entity follows the pelvis in position; its rotation stays as it was (the bodies are what turn).
- `QueryOptions.Ignore` leaves out the entity's own body, not the bodies of its ragdoll parts.
- A uniform scale of the entity scales the shapes; a non-uniform scale is averaged.
- The bodies are made from the bind pose of the model and then put into the pose the animation has, so the limits of a joint are always measured from the bind pose.
- A model imported before ragdolls existed has no ragdoll until it is imported again with the element.
- A collision event says which character was hit, not which part: ask a ray or an overlap for the part (`hit.part`), or `get_ragdoll_part` for where each part is.
