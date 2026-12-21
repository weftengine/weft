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

## `WMDL` (Model, v4)

- **Chunks**: `META`, `MESH` (vertex/index buffers optimized via `meshoptimizer`), `MATS` (material bindings), `SKEL` (optional skeleton/joints), `ANIM` (optional embedded clips).
- **Textures**: extracted as sibling sub-assets at `imported/<model>/<n>.wtex`.

## `WTEX` (Texture, v1)

- **Chunks**: `META` (width, height, format, mip count, sRGB/linear, normal flag), `MIPS` (smallest mip levels packed together), and `MIP<n>` for larger mip levels.
- **Forms**: portable (Basis/KTX2-transcodable) after `Weft.Runtime --import`, or GPU-ready BC/ASTC blocks after `--pack --cooked`.

## `WSND` (Sound, v1)

- **Chunks**: `META` (sample rate, channels, frame count, loop points, loudness), `DATA` (decoded PCM or compressed audio stream).

## `WSHD` (Shader, v1)

Compiled Slang shader module (`WSHD` magic, version, target stage/profile, SPIR-V / MetalIR bytecode).

## `WPAK` (Pack)

Archive created by `--pack` (`WPAK` magic, or a key hash when encrypted with `WEFT_PACK_KEY`). Contains a zstd-compressed file table (virtual paths, offsets, sizes, flags) and payload blocks.

## `WXMB` (Cooked XML)

Binary tree representation of any XML document (`.wscn`, `.wprf`, `.wmat`, `.wdat`, etc.) stored in `--cooked` packs for fast, zero-allocation parsing at runtime.

## `WSHC2` (Shader cache)

Private runtime cache of compiled GPU shader pipelines stored under `user://`.
