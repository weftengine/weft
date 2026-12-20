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
local eye = place("eye", Vector3(0, 2.2, 8.5), nil, Quat.euler(Vector3(math.rad(-6), 0, 0)))
world:set(eye, CameraComponent, { FovDegrees = 50, Near = 0.1, ClusterFar = 100 })
world:add(eye, MainCamera)

-- A model with a skin and a clip named "wave" (any glTF with an animation is the same). Each copy plays it at its own speed.
local wave = models:load("res://models/wave.glb")
for i = -2, 2 do
	local e = place("wave" .. i, Vector3(i * 1.7, 0, 0))
	world:set(e, ModelRenderer, { Model = wave })
	animation:play(e, "wave", true, 1 + 0.25 * i)          -- entity, clip name, loop, speed
end
```

![Five copies of a skinned beam bending in different phases, at 0.5 and at 1.25 seconds](../../assets/screenshots/graphics/animation-skinned-clip.jpg){ width="720" }

*The script after 0.5 and 1.25 seconds: the copies play the same clip at speeds from 0.5 to 1.5. The skinning is computed on the GPU, and the shadows follow the animated shape.*

`animation:cross_fade(entity, "other_clip", 0.3, true, 1)` blends to another clip over 0.3 seconds. For blends and state machines driven by a parameter, use an animation graph, below.

## Animation Graphs (`.wagh`)

For blend trees and state machines, author a `.wagh` animation graph (root element `<AnimationGraph>`; made with **New > Animation graph** in the Asset Browser and edited in the editor's **Animation graph** window, which a double click on the file opens). It shares its layout with [visual shaders](../assets/formats.md#vshd-and-wagh-node-graphs), but is its own format: a field that wants an animation graph offers only `.wagh` files.

- **Nodes:** `clip.sample`, `blend.lerp`, `blend.1d`, `blend.additive` (with optional `maskJoint` subtree masking), `state.machine` (states, parameter-driven transitions, and `clip@time:eventName` events), and `output.pose`.
- **Luau API:** `animation:set_graph(entity, "res://...")`, `animation:set_param(entity, name, value)`, `animation:get_param(entity, name)`, `animation:set_root_motion(entity, enabled)`, `animation:root_motion_delta(entity)`, and the `event_fired(entity, eventName)` signal.

## Inverse Kinematics (IK)

`IkSolver` provides analytical two-bone IK (`IkSolver.SolveTwoBone`) and constrained look-at IK (`IkSolver.SolveLookAt`) on `AnimationPose`:

- **Luau API:** `animation:set_two_bone_ik(entity, rootJoint, midJoint, tipJoint, target, pole, weight)`, `animation:set_look_at_ik(entity, jointName, target, localForward, maxAngleRadians, weight)`, and `animation:clear_ik(entity)`.

## Try it

1. Run the script (it needs `plane.glb` and `wave.glb` in `res://models/`).
2. Change the speed of one copy from the keyboard: `task.delay(2, function() animation:play(world:lookup("wave0"), "wave", true, 3) end)`.
3. Put a character with several clips in `res://models/` and use `animation:cross_fade(entity, "run", 0.25, true, 1)` when the player moves: the walk and the run blend instead of jumping.
