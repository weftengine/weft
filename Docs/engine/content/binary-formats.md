# Binary formats

Byte-level layouts for Weft's binary asset and pack formats. All integers are little-endian, and all formats start with a 4-byte ASCII magic.

## Common binary container

`WMDL`, `WTEX`, and `WSND` share a chunked container (`BinaryAsset` / `BinaryAssetWriter` in `Weft.Content`):

| Offset | Field | Type | Notes |
| --- | --- | --- | --- |
| `0x00` | `magic` | `char[4]` | Format magic (`WMDL`, `WTEX`, `WSND`) |
| `0x04` | `version` | `u32` | Format version |
| `0x08` | `uid` | `u64` | 64-bit asset UID |
| `0x10` | `chunkCount` | `u32` | Number of chunks |
| `0x14` | `toc` | `ChunkEntry[]` | `tag[4]` (`u32`), `offset` (`u64`), `size` (`u64`) |

Every container includes a `META` chunk for key-value metadata (`u32` string length + UTF-8 bytes).

## `WMDL` (Model, v7)

`WmdlFile` in `Weft.Content`. The blocks, in this order and no others:

- **`META`**: the name and bounds; the textures (name and sub-asset UID); the materials (UID, `.wmat` remap, parameters); the meshes (name, material, bounds, vertex count, index count); the nodes; the lights; the sockets; the kind of the collision shape and its numbers; then, for each mesh, two `u32`: the indices of its levels of detail and its clusters (both 0 for a mesh without a [cluster hierarchy](../graphics/cluster-lod.md)); then three `u32`: the byte size of the `SKIN` block, the number of ragdoll parts and the byte size of the `RAGD` block (all 0 for a model without a skin or a ragdoll).
- **`V000`, `I000`, `V001`, …**: for each mesh, its vertices (56 bytes each, meshoptimizer's vertex codec) and its indices (`u32`, meshoptimizer's index codec): its own, then those of its levels of detail. The index codec keeps the triangles and their order and may start a triangle at another corner.
- **`CLUS`** (zstd), when a mesh has a hierarchy: the clusters of every such mesh, mesh after mesh, 52 bytes each: first index and index count (`u32`, counted in the mesh's indices followed by its levels'), level (`i32`), sphere (4 `f32`), error (`f32`), the parent's sphere (4 `f32`) and the parent's error (`f32`, infinite where nothing replaces the cluster).
- **`COLL`** (zstd), when the collision shape is hulls or a triangle mesh: their points (and indices).
- **`SKIN`** (zstd), when the model has a skin: the skins (name, the matrix from the mesh's space to the model's, then each joint's name, parent, inverse bind matrix, bind-pose translation, rotation and scale, and the matrix of the nodes between it and its parent that are not joints), the skin index of each mesh instance (`i32`, -1 for none), then for each mesh a flag and, when set, its skin vertices (four joint indices as `u16` and four weights as `f32` for each vertex), and the animation clips (name, duration, and for each channel its target joint index and name, path, interpolation, components per value, times and values). Morph targets are not stored.
- **`RAGD`** (zstd), when the model was imported with a `<Ragdoll/>` ([the ragdoll's parts](../../manual/physics/ragdolls.md)): for each part its joint's name, the index of its joint in the skin and of its parent part (-1 for the root), its shape (`u8`: capsule, box or sphere), radius, length and mass, the middle of the part, its rotation (a quaternion), the anchor of the joint to the parent, the twist and plane axes of that joint and its twist range and the two swing half angles (radians). The parts are in order: a part comes after its parent, and part 0 is the root. At most 64 parts.

The reader checks every count against the limits and the bytes left before it allocates, the blocks against the sizes the counts imply, and, when the geometry is decoded, every index and the clusters (the levels go up from 0, level 0 tiles the mesh's indices, the others lie after them, no cluster has more than 128 triangles, every number is finite but a parent's error, and no error is larger than its parent's). Version 6 files (none of those two matrices) are read with the identity for both. Version 5 files (no `SKIN` or `RAGD` and none of their three counts) are read as models without a skin or a ragdoll (the importer of version 5 did not keep a model's skin, weights or clips: a model has to be imported again to be animated or to have a ragdoll). Version 4 files (no cluster counts in `META`, no `CLUS`) are read as meshes without hierarchies, version 3 also without a collision shape.

The reader checks a `SKIN` and a `RAGD` block as it checks the rest: the sizes against the counts, every joint index against the skin's joints, every parent (the joints are in any order, not in a loop, and at most 1,024 deep; a part of a ragdoll comes after its parent), and every number for finiteness; the writer reads the block back before it writes the file. The textures are not in the file: each is a sibling sub-asset at `imported/<model>/<n>.wtex`.

## `WTEX` (Texture, v1)

- **Chunks**: `META` (width, height, format, mip count, sRGB/linear, normal flag), `MIPS` (smallest mip levels packed together), and `MIP<n>` for larger mip levels.
- **Forms**: portable (Basis/KTX2-transcodable) after `Weft.Runtime --import`, or GPU-ready BC/ASTC blocks after `--pack --cooked`.

## `WSND` (Sound, v1)

- **Chunks**: `META` (sample rate, channels, frame count, loop points, loudness), `DATA` (decoded PCM or compressed audio stream).

## `WNAV` (Navigation mesh, v2)

Not a chunked container: a 76-byte header (the agent and cell settings, the box, the size of the mesh) followed by Recast's serialized navmesh (version 2, for a dynamic volume, has the tile cache's layers after it, and its mesh may be empty). Version 1 files still load. The layout is in [Navigation](../navigation.md#the-wnav-file); the engine writes it from a bake and reads it as it is.

## `WSHD` (Shader, v1)

Compiled Slang shader module (`WSHD` magic, version, target stage/profile, SPIR-V / MetalIR bytecode).

## `WPAK` (Pack)

Archive created by `--pack` (`WPAK` magic, or a key hash when encrypted with `WEFT_PACK_KEY`). Contains a zstd-compressed file table (virtual paths, offsets, sizes, flags) and payload blocks.

## `WXMB` (Cooked XML)

Binary tree representation of any XML document (`.wscn`, `.wprf`, `.wmat`, `.wdat`, etc.) stored in `--cooked` packs for fast, zero-allocation parsing at runtime.

## `WSHC2` (Shader cache)

Private runtime cache of compiled GPU shader pipelines stored under `user://`.
