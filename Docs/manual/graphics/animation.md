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
- `animation.play(entity, clipName, loop, speed)` and `animation.cross_fade(entity, clipName, duration, loop, speed)` control playback from Luau.
- `SceneRenderer` dispatches a GPU compute skinning pass (`skinning.slang`) into a per-frame vertex buffer before shadow, depth, and forward passes. Static meshes incur zero skinning overhead.
