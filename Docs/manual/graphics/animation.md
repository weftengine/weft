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

## Animation Graphs (`.wagh`)

For blend trees and state machines, author a `.wagh` animation graph (root element `<AnimationGraph>`; made with **New > Animation graph** in the Asset Browser and edited in the editor's **Animation graph** window, which a double click on the file opens). It shares its layout with [visual shaders](../content/formats.md#vshd-and-wagh-node-graphs), but is its own format: a field that wants an animation graph offers only `.wagh` files.

- **Nodes:** `clip.sample`, `blend.lerp`, `blend.1d`, `blend.additive` (with optional `maskJoint` subtree masking), `state.machine` (states, parameter-driven transitions, and `clip@time:eventName` events), and `output.pose`.
- **Luau API:** `animation:set_graph(entity, "res://...")`, `animation:set_param(entity, name, value)`, `animation:get_param(entity, name)`, `animation:set_root_motion(entity, enabled)`, `animation:root_motion_delta(entity)`, and the `event_fired(entity, eventName)` signal.

## Inverse Kinematics (IK)

`IkSolver` provides analytical two-bone IK (`IkSolver.SolveTwoBone`) and constrained look-at IK (`IkSolver.SolveLookAt`) on `AnimationPose`:

- **Luau API:** `animation:set_two_bone_ik(entity, rootJoint, midJoint, tipJoint, target, pole, weight)`, `animation:set_look_at_ik(entity, jointName, target, localForward, maxAngleRadians, weight)`, and `animation:clear_ik(entity)`.
