# Animation

Weft imports skeletal skins, morph targets (blend shapes), and keyframed animation clips from glTF (`.gltf` / `.glb`) and stores standalone animation clips in `.wanim` binary assets.

## glTF Import (`GltfLoader`)

- **Skins (`SkinData`):** Joint hierarchies (`ParentIndex`), `InverseBindMatrices`, and rest-pose TRS (`RestTranslation`, `RestRotation`, `RestScale`) are imported into `ModelData.Skins`, with `MeshInstance.SkinIndex` linking each skinned mesh instance to its skin.
- **Skinning vertex attributes:** `JOINTS_0` and `WEIGHTS_0` are read into `MeshData.SkinVertices` (`SkinVertex`, 4 influences per vertex with normalized weights).
- **Morph targets:** Per-primitive `POSITION` and `NORMAL` target deltas are imported into `MeshData.MorphTargets`, with default weights in `MeshData.DefaultMorphWeights`.
- **Animation clips (`AnimationClipData`):** Translation, rotation, scale, and morph-weight channels (`Linear`, `Step`, and `CubicSpline` interpolation) are imported into `ModelData.Animations`.

## `.wanim` Binary Format

`WanimFile` (`AssetFormats.Animation`, extension `.wanim`, magic `WANM`, version 1) stores an `AnimationClipData` on Weft's shared `BinaryAsset` container with Zstd-compressed `META` and `DATA` blocks, validating channel counts, monotonic finite timestamps, and exact value-buffer bounds on read.

## Runtime Playback & Compute Skinning

Attach an `Animator` component alongside `ModelRenderer` to play clips on an entity:

- `AnimationSystem` (exposed to Luau scripts as the `animation` global) advances `Animator.Time`, samples `AnimationClipData` via `AnimationSampler`, cross-fades clips with `PoseBlender`, and computes per-joint skinning matrices (`AnimationPose.ComputeSkinningMatrices`).
- `animation:play(entity, clipName, loop, speed)` and `animation:cross_fade(entity, clipName, duration, loop, speed)` control playback from Luau.
- `SceneRenderer` dispatches a GPU compute skinning pass (`skinning.slang`) into a per-frame vertex buffer before shadow, depth, and forward passes. Static meshes incur zero skinning overhead.

A model that has a skin and a clip is all it takes. This script plays the clip `wave` of a skinned beam (three joints, `wave.glb` of the manual's [example models](https://github.com/weftengine/weft/tree/main/Docs/assets/examples/models)) on five copies of it, each at its own speed, in the scene of [A first scene](index.md#a-first-scene):

```lua
local Transform = world:component("Transform")
local ModelRenderer = world:component("ModelRenderer")
local Light = world:component("Light")
local SkyEnvironment = world:component("SkyEnvironment")
local CameraComponent = world:component("CameraComponent")
local MainCamera = world:component("MainCamera")

local function place(name, position, scale, rotation)
	local e = world:create_entity(name)
	world:set(e, Transform, { Position = position, Rotation = rotation or Quat.identity, Scale = scale or Vector3(1, 1, 1) })
	return e
end

world:set(place("ground", Vector3(0, 0, 0), Vector3(1000, 1, 1000)), ModelRenderer, { Model = models:load("res://models/plane.glb") })
world:set(place("sun", Vector3(0, 10, 0), nil, Quat.euler(Vector3(math.rad(-40), math.rad(25), 0))), Light, { Color = Vector3(1, 0.97, 0.9), Intensity = 100000, Kind = 0, CastsShadows = true })
world:set(place("sky", Vector3(0, 0, 0)), SkyEnvironment, { Source = 0, GroundAlbedo = Vector3(0.3, 0.3, 0.3) })
local eye = place("eye", Vector3(0, 3, 12.5), nil, Quat.euler(Vector3(math.rad(-6), 0, 0)))
world:set(eye, CameraComponent, { FovDegrees = 44, Near = 0.1, ClusterFar = 100 })
world:add(eye, MainCamera)

-- A model with a skin and a clip named "wave" (any glTF with an animation is the same). Each copy plays it at its own speed.
local wave = models:load("res://models/wave.glb")
for i = -2, 2 do
	local e = place("wave" .. i, Vector3(i * 3, 0, 0))
	world:set(e, ModelRenderer, { Model = wave })
	animation:play(e, "wave", true, 1.5 + 0.5 * i)           -- entity, clip name, loop, speed
end
```

![Five skinned beams bending and straightening, each at its own pace](../../assets/screenshots/graphics/animation-skinned-clip.gif){ width="600" }

*The script, with a material on each copy: the beams play the same 2-second clip at 0.5, 1, 1.5, 2 and 2.5 times its speed, so all of them are back where they started after 4 seconds. The skinning is computed on the GPU, and the shadows follow the animated shape.*

`animation:cross_fade(entity, "other_clip", 0.3, true, 1)` blends to another clip over 0.3 seconds. For blends and state machines driven by a parameter, use an animation graph, below.

## Animation Graphs (`.wagh`)

For blend trees and state machines, author a `.wagh` animation graph (root element `<AnimationGraph>`; made with **New > Animation graph** in the Asset Browser and edited in the editor's **Animation graph** window, which a double click on the file opens). It shares its layout with [visual shaders](../assets/formats.md#implemented-formats), but is its own format: a field that wants an animation graph offers only `.wagh` files.

- **Nodes:** `clip.sample`, `blend.lerp`, `blend.1d`, `blend.additive` (with optional `maskJoint` subtree masking), `state.machine` (states, parameter-driven transitions, and `clip@time:eventName` events), and `output.pose`.
- **Luau API:** `animation:set_graph(entity, "res://...")`, `animation:set_param(entity, name, value)`, `animation:get_param(entity, name)`, `animation:set_root_motion(entity, enabled)`, `animation:root_motion_delta(entity)`, and the `event_fired(entity, eventName)` signal.

### In the editor

**+ > Animation graph** in the Assets panel makes a `.wagh`; select it and press *Open in Animation Graph Editor* (or double click it). It opens as a tab next to the Viewport, and works like the [visual shader editor](custom-material-shaders.md#in-the-editor-the-visual-shader-editor): the same canvas, toolbar, node search and undo, with a side panel for the selected node's properties instead of a material preview. A new graph is a **Sample Clip** linked to the **Pose Output**.

A **right click** on the empty canvas (or Space or Tab) opens the node search, grouped by *Clips* (Sample Clip), *Blending* (Blend, Blend 1D, Layer Blend) and *Flow* (State Machine), with *Comment frame here* at the bottom:

![The node search of the animation graph editor: Clips, Blending and Flow, and a Comment frame here button](../../assets/screenshots/graphics/anim-add-node.png){ width="300" }

Pins carry poses (cyan). Select a node to edit its properties on the right: a *Sample Clip* has a **Clip** name, **Loop** and **Speed**, and a *Blend* a **Weight** (or the name of a parameter that drives it).

![The animation graph editor: two Sample Clip nodes feed the a and b inputs of a Blend node, whose out goes to Pose Output; the status says Valid, 4 nodes, 3 links](../../assets/screenshots/graphics/anim-graph-editor.png){ width="900" }

**Try it: blend two clips.**

1. Make an animation graph and open it.
2. Right click the empty canvas and add a **Blend**; add a second **Sample Clip** the same way.
3. Select each *Sample Clip* and type the name of a clip of your model in *Clip*.
4. Link the clips to the Blend's `a` and `b`, and its `out` to the *Pose Output*, replacing the old link. The status line says *Valid* when the graph can run.
5. Set the Blend's *Weight* (or a *Param* that a script sets with `animation:set_param`). Save with Ctrl+S, then give the graph to an entity with `animation:set_graph`.

The saved file is plain XML. This graph (the second clip is not named yet) is:

```xml
<AnimationGraph version="1" uid="uid://9pk3ftqtpx5b7">
  <Node id="n1" type="clip.sample" x="100" y="100">
    <Pin name="out" direction="out" type="pose"/>
    <Property name="clip" value="Idle"/>
    <Property name="loop" value="true"/>
    <Property name="speed" value="1"/>
  </Node>
  <!-- n2 is output.pose, n4 a second clip.sample, n3 the blend: -->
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

## Inverse Kinematics (IK)

`IkSolver` provides analytical two-bone IK (`IkSolver.SolveTwoBone`) and constrained look-at IK (`IkSolver.SolveLookAt`) on `AnimationPose`:

- **Luau API:** `animation:set_two_bone_ik(entity, rootJoint, midJoint, tipJoint, target, pole, weight)`, `animation:set_look_at_ik(entity, jointName, target, localForward, maxAngleRadians, weight)`, and `animation:clear_ik(entity)`.

## Ragdolls

A skinned character can be turned into physics bodies that fall, collide and blend back to the animation: the `Ragdoll` component, see [Ragdolls](../physics/ragdolls.md). It changes the pose of the skin after the animation is done, so it works with clips, graphs and IK as they are.

## Try it

1. Run the script (it needs `plane.glb` and `wave.glb` in `res://models/`).
2. Change the speed of one copy from the keyboard: `task.delay(2, function() animation:play(world:lookup("wave0"), "wave", true, 3) end)`.
3. Put a character with several clips in `res://models/` and use `animation:cross_fade(entity, "run", 0.25, true, 1)` when the player moves: the walk and the run blend instead of jumping.
