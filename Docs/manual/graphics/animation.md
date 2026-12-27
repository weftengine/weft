# Animation

Weft imports skeletal skins and keyframed animation clips from glTF (`.gltf` / `.glb`), stores standalone clips in `.wanim` assets, and evaluates GPU compute skinning before shadow, depth, and forward passes (static meshes incur zero skinning cost).

## Importing from glTF

- **Skins:** Joint hierarchies, inverse bind matrices, rest poses, and 4-influence vertex weights (`JOINTS_0`, `WEIGHTS_0`). Nodes above or between the joints that are not joints themselves (a scaled and turned `Armature`) are kept as fixed transforms; a clip that moves such a node logs a warning and that movement is left out.
- **Several skins:** A file with a skin for each mesh of a character (the body, the clothes, the hair) gets one skeleton with the joints of all of them, so one clip moves every mesh.
- **Morph targets (blend shapes, as for a face) are not drawn.** The mesh keeps its base shape, a clip moves its joints only, and the import logs a warning.
- **Clips:** Translation, rotation, and scale channels with `Linear`, `Step`, and `CubicSpline` interpolation. Standalone clips use the compressed `.wanim` binary format.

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

### Luau `animation` API

| Function / Signal | Description |
| --- | --- |
| `animation:play(entity, clip, loop, speed)` | Starts playing a named clip on `entity`. Returns `false` when the model has no such clip, or while the entity has a graph. |
| `animation:cross_fade(entity, clip, duration, loop, speed)` | Blends smoothly into `clip` over `duration` seconds. The fade goes on when the clip ends inside it. |
| `animation:set_graph(entity, path)` / `clear_graph(entity)` | Assigns a `.wagh` animation graph, which plays the clips from then on, or takes it off. `set_graph` returns `false` when the graph does not load; the log says why. |
| `animation:set_param(entity, name, value)` / `get_param(entity, name)` | Sets or reads a float graph parameter. |
| `animation:set_root_motion(entity, enabled, joint)` / `root_motion_delta(entity)` | Enables [root motion](#root-motion) and reads what the last frame moved. `joint` is the root (the first joint of the skin without it). |
| `animation.event_fired` | Signal `(entity, eventName)` raised by state-machine clip events. |
| `animation:set_two_bone_ik(entity, root, mid, tip, target, pole, weight)` | Analytical two-bone IK solver. `mid` is below `root` and `tip` below `mid`; twist bones between them are fine. Returns `false` for joints that are not such a chain. |
| `animation:set_look_at_ik(entity, joint, target, localForward, maxAngleRad, weight)` | Constrained look-at IK solver. |
| `animation:clear_ik(entity)` | Removes active IK constraints from `entity`. |

## Animation graphs (`.wagh`)

Use `.wagh` graphs for blend trees, layered masks, and parameter-driven state machines. Create one via **+ > Animation graph** in the Assets panel and double-click it (or click **Open in Animation Graph Editor**).

- **Available nodes:**
  - *Clips:* `clip.sample` (`clip`, `loop`, `speed`)
  - *Blending:* `blend.lerp` (`weight` or `param`), `blend.1d`, `blend.additive` (with optional `maskJoint` subtree mask)
  - *Flow:* `state.machine` (states, parameter transitions, and `clip@time:eventName` events)
  - *Output:* `output.pose`

Right-click the canvas (or press `Space`/`Tab`) to add nodes or comment frames; cyan pins carry poses, and the right panel edits the selected node's properties:

![The node search of the animation graph editor: Clips, Blending and Flow, and a Comment frame here button](../../assets/screenshots/graphics/anim-add-node.png){ width="300" }

![The animation graph editor: two Sample Clip nodes feed the a and b inputs of a Blend node, whose out goes to Pose Output; the status says Valid, 4 nodes, 3 links](../../assets/screenshots/graphics/anim-graph-editor.png){ width="900" }

Graphs save as readable XML (`.wagh`):

```xml
<AnimationGraph version="1" uid="uid://9pk3ftqtpx5b7">
  <Node id="n1" type="clip.sample" x="100" y="100">
    <Pin name="out" direction="out" type="pose"/>
    <Property name="clip" value="Idle"/>
    <Property name="loop" value="true"/>
    <Property name="speed" value="1"/>
  </Node>
  <Node id="n3" type="blend.lerp" x="291" y="312">
    <Pin name="a" direction="in" type="pose"/>
    <Pin name="b" direction="in" type="pose"/>
    <Pin name="out" direction="out" type="pose"/>
    <Property name="param" value=""/>
    <Property name="weight" value="0.5"/>
  </Node>
  <Link from="n3" fromPin="out" to="n2" toPin="in"/>
  <Link from="n1" fromPin="out" to="n3" toPin="a"/>
  <Link from="n4" fromPin="out" to="n3" toPin="b"/>
</AnimationGraph>
```

A graph is read again when its file changes ([Hot reload](../running/hot-reload.md)): the entities that have it play the new one, with their parameters. A graph with an error is logged, and the old one keeps playing.

### Events

An event of a state machine (`Walk@0.3:Step`) fires each time the clip of the active state plays past its time, in either direction. An event at `0` fires when the state is entered and at the start of every loop; one at the clip's duration when it ends.

### Root motion

With root motion on, a graph does not move the root joint: it stays where each clip starts, and `root_motion_delta` is what the clips moved it by in the last frame, for the script to move the entity with. The movement goes on across the end of a loop, and is blended as the poses are between two clips or states. It is a translation in the model's space; a turn of the root stays in the pose. Clips played without a graph have none.

```lua
local Animator, Transform = world:component("Animator"), world:component("Transform")
animation:set_graph(hero, "res://hero.wagh")
animation:set_root_motion(hero, true, "Hips")

world:system("Walk", { Animator, Transform }, function(entity, _, transform)
	transform.Position += transform.Rotation * animation:root_motion_delta(entity)
end, "on_update")
```

## Ragdolls

To transition a skinned character into physics bodies and blend back to animation, add a `Ragdoll` component ([Ragdolls](../physics/ragdolls.md)). Ragdoll poses apply after clips, graphs, and IK.
