# Binary formats

Byte-level layouts for Weft's binary asset and pack formats. All integers are little-endian, and all formats start with a 4-byte ASCII magic.

## Common binary container

`WMDL`, `WTEX`, and `WSND` share a chunked container (`BinaryAsset` / `BinaryAssetWriter` in `Weft.Content`):

The header is 64 bytes:

| Offset | Type | Field |
| --- | --- | --- |
| `0x00` | `char[4]` | Magic of the format (`WMDL`, `WTEX`, `WSND`) |
| `0x04` | `u16` | Version of the container: 1 |
| `0x06` | `u16` | Version of the format |
| `0x08` | `u32` | Flags of the format |
| `0x0C` | `u32` | Size of the header: 64 |
| `0x10` | `u32` | Number of blocks |
| `0x14` | `u32` | Size of a row of the block table: 40 |
| `0x18` | `u64` | Where the block table starts: 64 |
| `0x20` | `u64` | UID of the asset, 0 for none |
| `0x28` | `u8[16]` | The first 16 bytes of the SHA-256 of what the file was imported from, or zeros |
| `0x38` | `u32` | CRC-32C of the 56 bytes before it and the block table |
| `0x3C` | `u32` | 0 |

A row of the block table, 40 bytes for each block:

| Offset | Type | Field |
| --- | --- | --- |
| `0x00` | `char[4]` | Kind of the block, each once in a file |
| `0x04` | `u8` | Codec: 0 as it is, 1 zstd, 2 meshoptimizer vertices, 3 meshoptimizer indices |
| `0x05` | `u8` | Flags |
| `0x06` | `u8` | Alignment: the block starts at a multiple of two to this power |
| `0x07` | `u8` | 0 |
| `0x08` | `u64` | Where the block starts in the file |
| `0x10` | `u64` | Its size in the file |
| `0x18` | `u64` | Its size once decoded |
| `0x20` | `u32` | CRC-32C of the decoded bytes |
| `0x24` | `u32` | Size of an element, for the mesh codecs; 0 for the others |

The blocks follow in the order of the table, with zeros between them. The first is always `META`, a structure of the format.

## `WMDL` (Model, v9)

`WmdlFile` in `Weft.Content`. The blocks, in this order and no others:

- **`META`**: the name and bounds; the textures (name and sub-asset UID); the materials (UID, `.wmat` remap, parameters); the meshes (name, material, bounds, vertex count, index count); the nodes; the lights; the sockets; the kind of the collision shape and its numbers; then, for each mesh, two `u32`: the indices of its levels of detail and its clusters (both 0 for a mesh without a [cluster hierarchy](../graphics/cluster-lod.md)); then three `u32`: the byte size of the `SKIN` block, the number of ragdoll parts and the byte size of the `RAGD` block (all 0 for a model without a skin or a ragdoll); then the reference to the [skeleton](../../manual/graphics/animation.md) the model names (`path|uid://…`, empty for none).
- **`V000`, `I000`, `V001`, …**: for each mesh, its vertices (56 bytes each, meshoptimizer's vertex codec) and its indices (`u32`, meshoptimizer's index codec): its own, then those of its levels of detail. The index codec keeps the triangles and their order and may start a triangle at another corner.
- **`CLUS`** (zstd), when a mesh has a hierarchy: the clusters of every such mesh, mesh after mesh, 52 bytes each: first index and index count (`u32`, counted in the mesh's indices followed by its levels'), level (`i32`), sphere (4 `f32`), error (`f32`), the parent's sphere (4 `f32`) and the parent's error (`f32`, infinite where nothing replaces the cluster).
- **`COLL`** (zstd), when the collision shape is hulls or a triangle mesh: their points (and indices).
- **`SKIN`** (zstd), when the model has a skin: the skins (name, the matrix from the mesh's space to the model's, then each joint's name, parent, inverse bind matrix, bind-pose translation, rotation and scale, and the matrix of the nodes between it and its parent that are not joints), the skin index of each mesh instance (`i32`, -1 for none), then for each mesh a flag and, when set, its skin vertices (four joint indices as `u16` and four weights as `f32` for each vertex), and the animation clips (name, duration, what they move of a character with root motion as a `u8`: 1 travel, 2 height, 4 turn; and for each channel its target joint index and name, path, interpolation, components per value, times and values). Morph targets are not stored.
- **`RAGD`** (zstd), when the model was imported with a `<Ragdoll/>` ([the ragdoll's parts](../../manual/physics/ragdolls.md)): for each part its joint's name, the index of its joint in the skin and of its parent part (-1 for the root), its shape (`u8`: capsule, box or sphere), radius, length and mass, the middle of the part, its rotation (a quaternion), the anchor of the joint to the parent, the twist and plane axes of that joint and its twist range and the two swing half angles (radians). The parts are in order: a part comes after its parent, and part 0 is the root. At most 64 parts.

The reader checks every count against the limits and the bytes left before it allocates, the blocks against the sizes the counts imply, and, when the geometry is decoded, every index and the clusters (the levels go up from 0, level 0 tiles the mesh's indices, the others lie after them, no cluster has more than 128 triangles, every number is finite but a parent's error, and no error is larger than its parent's). A file of another version is not read: the model is imported again.

The reader checks a `SKIN` and a `RAGD` block as it checks the rest: the sizes against the counts, every joint index against the skin's joints, every parent (the joints are in any order, not in a loop, and at most 1,024 deep; a part of a ragdoll comes after its parent), and every number for finiteness; the writer reads the block back before it writes the file. The textures are not in the file: each is a sibling sub-asset at `imported/<model>/<n>.wtex`.

## `WSAV` (Save game, v1)

`SaveFile` uses the common 64-byte binary container with `WSAV` magic and format version 1. Its blocks are `META` followed by `DATA` (Zstd). The `META` bytes, in order, are the schema version (`i32`), saved UTC time in Unix seconds (`i64`), play time in seconds (`f64`), title (UTF-8 byte length as `i32`, then bytes), mod count (`i32`, at most 512), and that many mod IDs in the same string form. The decoded metadata block must end there.

The decompressed `DATA` bytes are the scene XML (string in the same form), value count (`i32`, at most 16,384), then that many key and value string pairs. Strings have a signed 32-bit byte length followed by UTF-8 bytes. The payload must end after the last value. The container checks block CRC-32C after decoding; unsupported format versions and invalid lengths or counts are rejected.

## `WTEX` (Texture, v1)

- **`META`** (48 bytes): width, height, depth, layers, faces and number of mip levels (`u32` each), the flags (`u32`: portable 1, sRGB 2, two-channel normal map 4, alpha coverage 8, premultiplied 16, HDR 32, cube 64, array 128), then a byte each for the payload (0 UASTC, 1 RGBA8, 2 BC7, 3 BC5, 4 BC4, 5 BC6H, 6 half-float RGBA), the group, the LOD bias (signed) and the first level of the tail, the alpha cutoff (`f32`), then a byte each for the filter, whether mips are used, the wrap across and down, and the channels; zeros to the end.
- **`TAIL`**: the small levels together, the smallest first.
- **`MIP<n>`**: each larger level (`n` in hexadecimal), the smallest of them first in the file, compressed with zstd or as it is.
- **Forms**: portable (UASTC or RGBA8) after `Weft.Runtime --import`, or blocks the GPU samples after `--pack --cooked`.

## `WSND` (Sound, v1)

- **`META`** (40 bytes): sample rate, frames, loop start and loop end (`u32` each), loudness in LUFS and peak (`f32` each), the flags (`u32`: decode as it plays 1, has a loop 2), then a byte each for the channels and the payload (0 the sound file as it was, 1 16-bit PCM); zeros to the end.
- **`DATA`**: the payload, as it is.

## `WNAV` (Navigation mesh, v2)

Not a chunked container: a 76-byte header (the agent and cell settings, the box, the size of the mesh) followed by Recast's serialized navmesh (version 2, for a dynamic volume, has the tile cache's layers after it, and its mesh may be empty). Version 1 files still load. The layout is in [Navigation](../navigation.md#the-wnav-file); the engine writes it from a bake and reads it as it is.

## `WSHD` (Shader, v1)

Not a chunked container. The magic, the version and the version of the shader interface (`ShaderAbi.Version`, `i32` each), the name of the module, and the number of variants (`i32`). Each variant: its key (the defines, `A=1;B=2`), the reflection (JSON), the compiler's warnings, and the number of blobs (`i32`), each with the backend (`u8`), the entry point, a length (`i32`) and the code (SPIR-V, or Metal source). A string is its length in UTF-8 bytes (7 bits a byte, the lowest first) and the bytes.

## `WPAK` (Pack, v1)

Archive created by `--pack`. The header is 80 bytes: the magic (`WPAK`, or four bytes of a hash of the key when it is encrypted), the version, the flags (index encrypted 1, another part follows 2) and 0 (`u32` each), then where the index starts, its size in the file and its size decompressed (`u64` each), the number of files and 0 (`u32` each), then 32 random bytes the key of the part is made with. The data of the files follows, each at a multiple of 16 bytes, then the index: the number of entries (`u32`) and, for each, its path (a string as in `WSHD`), its flags (`u8`: compressed 1, encrypted 2, removed 4), where it starts, its size in the file and decompressed (`i64` each) and the first 16 bytes of the SHA-256 of its content. See [Packs](../../manual/packages/packs.md).

## `WXMB` (Cooked XML)

Binary tree representation of any XML document (`.wscn`, `.wprf`, `.wmat`, `.wdat`, etc.) stored in `--cooked` packs for fast, zero-allocation parsing at runtime.

## `WSHC2` (Shader cache)

Private runtime cache of compiled GPU shader pipelines stored under `user://`.
