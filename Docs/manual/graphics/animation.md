# Animation

Weft imports skeletal skins and keyframed animation clips from glTF (`.gltf` / `.glb`) and [FBX and COLLADA](../assets/import.md#fbx-obj-and-collada), stores them in the imported model, and evaluates GPU compute skinning before shadow, depth, and forward passes (static meshes incur zero skinning cost).

## What is imported

- **Skins:** Joint hierarchies, inverse bind matrices, rest poses, and 4-influence vertex weights (`JOINTS_0`, `WEIGHTS_0`). Nodes above or between the joints that are not joints themselves (a scaled and turned `Armature`) are kept as fixed transforms; a clip that moves such a node logs a warning and that movement is left out.
- **Several skins:** A file with a skin for each mesh of a character (the body, the clothes, the hair) gets one skeleton with the joints of all of them, so one clip moves every mesh.
- **Morph targets (blend shapes, as for a face) are not drawn.** The mesh keeps its base shape, a clip moves its joints only, and the import logs a warning.
- **Clips:** Translation, rotation, and scale channels with `Linear`, `Step`, and `CubicSpline` interpolation. A file can have a skeleton and clips and no mesh at all: it draws nothing, and other models [play its clips](#clips-of-other-files).

## Playing clips from Luau

Attach `ModelRenderer` (and optionally `Animator`, added automatically by `animation:play`) and control playback via the global `animation` service:

```lua
local wave = models:load("res://models/wave.glb")
for i = -2, 2 do
	local e = world:create_entity("wave" .. i)
	world:set(e, world:component("Transform"), { Position = Vector3(i * 3, 0, 0), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
	world:set(e, world:component("ModelRenderer"), { Model = wave })
	animation:play(e, "wave", true, 1.5 + 0.5 * i) -- entity, clip, loop, speed
end

-- Smoothly blend to another clip over 0.3 seconds:
-- animation:cross_fade(entity, "run", 0.3, true, 1)
```

![Five skinned beams bending and straightening, each at its own pace](../../assets/screenshots/graphics/animation-skinned-clip.gif){ width="600" }
*Five copies playing the same 2-second skinned clip at 0.5× to 2.5× speed; shadows follow the GPU-skinned pose.*

## Clips of other files

Characters with the same skeleton share their clips: export the walk once, in a file of its own (with or without a mesh), and every character plays it. A clip is named by its file, `#` and its name:

```lua
animation:play(hero, "res://anims/walk.glb#Walk")
animation:cross_fade(hero, "res://anims/people.glb#Wave", 0.3)
animation:play(hero, "res://anims/walk.glb")           -- the file alone: its first clip
animation:play(hero, "uid://7c8k4x27vxwd5#Walk")       -- by UID: still right after the file has moved

local jump = animation:load("res://anims/people.glb#Jump") -- have it ready before it is needed
```

- **Same skeleton** means the same joint names. The clip is matched to the character joint by joint, once; a joint of the character that the clip does not move keeps its rest pose, and a joint of the clip that the character does not have is named in the log.
- **Proportions are not converted.** Joints turn as the clip says, so a tall and a short character both walk. A clip that also *moves* its joints (most often the hips) moves them by the distances of the character it was made for.
- **Loading:** the file is read once, in the background, for all the characters that use it, and the clip starts (or the fade into it begins) when it has been read. `play` returns `false` when there is no such file; a name that the file turns out not to have is in the log.
- **Hot reload:** export the file again and every character plays the new clip.

### In a scene

The `Animator` component plays a clip without a script. Its **Animation** field takes a clip of any model file: click it for the list, drop a clip on it, or drop a model file for its first clip. Leave it empty and **Clip** is the number of a clip of the character's own model.

![The list Pick an animation clip: a search box, then the clips Idle, Walk, Run, Jump and Wave of res://models/hero.glb](../../assets/screenshots/graphics/animation-clip-picker.png){ width="434" }

```xml
<Entity id="1" name="knight">
  <Transform Position="0 0 0" Rotation="0 0 0 1" Scale="1 1 1"/>
  <ModelRenderer Model="res://models/knight.glb"/>
  <Animator Animation="res://anims/walk.glb#Walk" Speed="1" Loop="true" Playing="true"/>
</Entity>
```

Its **Graph** field takes an [animation graph](animation-graphs.md), which then plays the clips instead.

### Looking at clips in the editor

Select a model file that has clips in the [Assets panel](../editor/assets-panel.md) and the Inspector plays them. Click a clip to see it, drag the time bar to hold a moment, and drag in the picture to turn around the character. A file without a mesh is shown on the model of the project that has the most of its joints; **Seen on** chooses another.

![The Inspector for hero.glb: a character in the middle of a step, a pause button and a time bar at 1.07 of 1.10 s, Loop, Speed, how far the clip moves, Seen on, and the clips Idle, Walk, Run, Jump and Wave with their lengths](../../assets/screenshots/graphics/animation-clip-preview.png){ width="340" }

Drag a clip from the list onto a character, in the viewport or the Hierarchy, and it plays it (an `Animator` is added when it has none). Right-click a clip and choose **Copy reference** to paste its name in a script.

## Things in hands: joints and sockets

An entity with an `Attachment` hangs from a **joint** of its parent's model: a sword from a hand, a hat from a head, a rider from a saddle. It follows the animation in the same frame, with everything below it, and its `Transform` is its place from that joint.

A **socket** is a named place on a joint, for a thing to sit right: in the palm and not in the wrist. Everything that takes the name of a joint takes that of a socket, and a socket goes before a joint of the same name.

### In the editor

Drag an entity from the Hierarchy onto a character in the viewport. Its skeleton shows, with the joint or socket nearest to the pointer; let go, and the entity hangs from it.

![The viewport while the entity Sword is dragged from the Hierarchy onto the hand of a character: the lines of its skeleton, a mark on the hand, and the hint Sword > grip of Knight](../../assets/screenshots/graphics/animation-attach-drop.png){ width="760" }

The **Joint** field of the `Attachment` component changes it: click it for the list of the sockets and joints. In a scene file it is the name after a `#`:

```xml
<Entity id="1" name="knight">
  <Transform Position="0 0 0" Rotation="0 0 0 1" Scale="1 1 1"/>
  <ModelRenderer Model="res://models/knight.glb"/>
  <Entity id="2" name="sword">
    <Transform Position="0 0 0" Rotation="0 0 0 1" Scale="1 1 1"/>
    <ModelRenderer Model="res://models/sword.glb"/>
    <Attachment Joint="#grip"/>
  </Entity>
</Entity>
```

### From a script

```lua
local Transform, Attachment = world:component("Transform"), world:component("Attachment")

local function hold(sword, hero)
	world:set_parent(sword, hero)
	world:set(sword, Transform, { Position = Vector3(0, 0, 0), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
	world:set(sword, Attachment, { Joint = animation:joint("grip") })
end

local function drop(sword)
	world:set_parent(sword, nil, true) -- stays where it is in the world
	world:remove(sword, Attachment)
end

-- Where a joint or a socket is now, to start an effect or a ray from it:
if animation:has_joint(hero, "muzzle") then
	local position, rotation = animation:joint_pose(hero, "muzzle")
end
```

- **A name the model does not have** is in the log, and the entity hangs from the character itself. `joint_pose` raises an error for one, so ask `has_joint` first when you are not sure.
- **Physics and `on_late_update`** see an attached entity where it was in the last frame. A collider on it, below a character with a body, is a part of that body and stays where it was when the body was made: give a sword that has to hit things a kinematic `Rigidbody` of its own.

## Skeletons that models share (`.wskl`)

A `.wskl` file is a skeleton of its own: the joints with the pose they rest in, the sockets, masks (parts of the body with a name), [constraints](ik.md#joints-that-go-by-other-joints) (joints that move with others), [springs](ik.md#hair-tails-and-antennas-that-swing) (hair and tails that swing), and what each joint is in a person. The models that name it all get its sockets, so a `grip` is placed once for every character.

1. Right-click a model in the [Assets panel](../editor/assets-panel.md) and choose **New skeleton from this model**. The model uses it from then on, and its own sockets move to it.
2. Give it to the other models: the **Skeleton** field of their [import settings](../assets/import.md#model-settings).

- **Same joint names:** a socket on a joint that a model does not have is left out for that model, and the log says so.
- **A socket of the model itself** (in its `.wimp`) goes before the skeleton's of the same name, for the one character that needs another place.
- **Hot reload:** move a socket while the game runs, and what hangs from it moves.
- A model has its import settings once it is imported, which the editor does by itself; `--import` does it for a game that runs from its folder.

### The Skeleton Editor

Double-click a `.wskl` (or click **Open in Skeleton Editor** in the Inspector). Each change is written to the file at once, and Undo takes it back.

![The Skeleton Editor: the joints as a tree with a box for each, a walking character with the upper body in orange and the socket grip on its hand, and the fields of the socket, the mask UpperBody and the clip hero.glb#Walk](../../assets/screenshots/graphics/animation-skeleton-editor.png){ width="900" }

- **The picture:** click a joint or a socket to select it. Drag to turn around the character, drag with the right or middle button to move, use the wheel to come nearer. `F` looks at what is selected; click on nothing and press `F` to see everything again.
- **Sockets:** select a joint and click **Add a socket**, then name and place it. Renaming a socket does not change what hangs from its old name. To see a thing in place, attach it in the scene: it follows while you edit.
- **Constraints**: have the selected joint [go by another one](ik.md#joints-that-go-by-other-joints), such as a twist joint by the hand. A line in the picture leads to the joint it goes by, and the tree says which it is.
- **Swing** and **Colliders**: have [hair, a tail or an antenna swing](ik.md#hair-tails-and-antennas-that-swing), and keep it out of the body. **Shake** moves the model to and fro to see it.
- **Masks**, for the [layers of a graph](animation-graphs.md#blending): choose one under **Shown** to colour its joints, and tick joints in the tree. **Weight** puts a part of a joint in it, and **With children** says whether a change is for the joints below too.
- **Person:** what each joint is in a person (*Left hand*, *Head*). **Find by name** knows the names of the usual tools; correct a joint with **In a person**.
- **Seen on:** the model in the picture, and a **Clip** to see sockets and masks in motion.
- **Take its joints** is for a model you have exported again with other joints or another rest pose: the skeleton gets them, and keeps all the rest.

## Luau `animation` API

| Function / Signal | Description |
| --- | --- |
| `animation:play(entity, clip, loop, speed)` | Starts playing a clip on `entity`: one of its model, by name, or one of [another file](#clips-of-other-files). Returns `false` when there is no such clip or file, or while the entity has a graph. |
| `animation:load(clip)` | Starts to read the file of a clip (`res://anims/walk.glb#Walk`) and returns the number that `Animator.Animation` takes. |
| `animation:cross_fade(entity, clip, duration, loop, speed)` | Blends smoothly into `clip` over `duration` seconds. The fade goes on when the clip ends inside it. |
| `animation:joint_pose(entity, name)` | The place and the turn, in the world, of a [joint or socket](#things-in-hands-joints-and-sockets) in the pose the character has now. An error when the model has neither. |
| `animation:has_joint(entity, name)` | Whether the entity's model has that joint or socket. |
| `animation:joint(name)` | The number that `Attachment.Joint` takes for a name. |
| `animation:set_graph(entity, path)` / `clear_graph(entity)` | Assigns an [animation graph](animation-graphs.md), which plays the clips from then on, or takes it off. `set_graph` returns `false` when the graph does not load; the log says why. |
| `animation:load_graph(path)` | The number that `Animator.Graph` takes for a graph. |
| `animation:set_param(entity, name, value)` / `get_param(entity, name)` | Sets or reads a [parameter](animation-graphs.md#parameters) that is a number. Like the two below, setting returns `false` when the graph has no such parameter. |
| `animation:set_flag(entity, name, value)` / `get_flag(entity, name)` | Sets or reads one that is yes or no. |
| `animation:set_trigger(entity, name)` / `reset_trigger(entity, name)` | Sets a trigger, or takes back one that no transition has used. |
| `animation:state(entity, machine)` | The name of the state that plays, or the one it goes to during a transition. `machine` names a state machine when the graph has several. |
| `animation:set_root_motion(entity, enabled, joint, turn)` / `root_motion_delta(entity)` / `root_motion_turn(entity)` | For a script that moves the entity itself, instead of the [RootMotion](root-motion.md) component: takes the movement out of the poses, and reads what the last frame moved, and with `turn` how it turned. `joint` is the root (the first joint of the skin without it). |
| `animation.event_fired` | Signal `(entity, eventName)` raised by the [events](animation-graphs.md#events) of a graph. |
| `animation:set_two_bone_ik(entity, root, mid, tip, target, pole, weight)` | For a script that places the goal itself, instead of an [IkGoal](ik.md) component: bends a limb so that `tip` is at `target`. `mid` is below `root` and `tip` below `mid`; twist bones between them are fine. Returns `false` for joints that are not such a chain. |
| `animation:set_look_at_ik(entity, joint, target, localForward, maxAngleRad, weight)` | For a script that turns one joint itself, instead of a [LookAt](ik.md#look-at-something) component. |
| `animation:clear_ik(entity)` | Removes active IK constraints from `entity`. |
| `animation:reset_springs(entity)` | Has the hair and all else that [swings](ik.md#hair-tails-and-antennas-that-swing) hang still at once, for a cut to a place near by. |

## Animation graphs (`.wagh`)

For a character that walks, runs and jumps, let a graph play the clips: states with transitions between them, blends that follow a parameter, layers for a part of the body, and events. A script then only says how fast the character goes and that it jumps. See [Animation graphs](animation-graphs.md).

## Reaching and looking

A hand holds the grip of a rifle, a foot is on a pedal, the head turns to whoever comes in, the feet stand on the steps of a staircase: the components `IkGoal`, `LookAt` and `FootIk` do it on top of the clips, without a script. Hair and tails swing by themselves. See [Reaching and looking](ik.md).

## Actions

An attack, a wave or a reload plays once over the walk or the graph, for the whole body or a part: `animation:play_action(hero, "Wave")`. See [Actions](animation-actions.md).

## Ragdolls

To transition a skinned character into physics bodies and blend back to animation, add a `Ragdoll` component ([Ragdolls](../physics/ragdolls.md)). Ragdoll poses apply after clips, graphs, actions, and IK.
