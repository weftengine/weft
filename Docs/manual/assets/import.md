# Asset import

Weft imports source assets (`.glb`, `.gltf`, `.png`, `.jpg`, `.ktx2`, `.wav`, `.ogg`, `.flac`, `.mp3`, `.slang`, `.vshd`) into `imported/` as fast-loading binary artifacts (`.wmdl`, `.wtex`, `.wsnd`, `.wshd`).

## Importing

- **In the editor**: drag files onto the [Assets panel](../editor/assets-panel.md) to copy and import them automatically. Select an asset to edit its `.wimp` import settings in the Inspector and click **Apply and re-import**.
- **From the CLI**:

```sh
Bin/publish/runtime/Weft.Runtime --import <game folder>
```

Only assets whose source hash, `.wimp` settings, or importer version changed are re-imported.

## Sidecars (`.wimp`)

Each imported source gets a `<source>.wimp` XML sidecar storing its `uid`, content hash, sub-asset UIDs, and import settings. Commit `.wimp` files to version control so asset UIDs stay stable across machines.

## Model settings

| Setting | Default | Description |
| --- | --- | --- |
| `maxSize` | `none` | Maximum texture dimension (`32`–`2048`) for embedded model textures |
| `optimizeMeshes` | `true` | Run vertex cache, overdraw, and fetch optimization, and build the levels of detail of every static mesh of more than 4096 triangles ([cluster levels of detail](../../engine/graphics/cluster-lod.md)) |
| `collisionShape` | `none` | Collision shape generation (`none`, `box`, `sphere`, `capsule`, `convex`, `mesh`) |

A skinned model can also be imported with a **ragdoll**: a `<Ragdoll mass="70" radiusScale="1" bones="Hips Spine"><Bone name="Head" radius="0.12"/></Ragdoll>` element in its `.wimp` (the editor's import settings have a *Ragdoll* section for the mass, the scale of the radii and the joints), which makes a physics body for each joint and a limited joint between them and stores them in the model file. What it chooses and how to override it is on the [Ragdolls](../physics/ragdolls.md) page. Importing a skinned model also keeps its skeleton, the weights of its vertices and its animation clips in the model file.

## Texture settings

| Setting | Default | Description |
| --- | --- | --- |
| `srgb` | `true` | Treat colour data as sRGB (disable for normal/roughness/data maps) |
| `normalMap` | `false` | Encode as a normal map |
| `compression` | `uastc` | GPU compression (`none`, `etc1s`, `uastc`) |
| `maxSize` | `none` | Maximum dimension (`32`–`2048`) |
| `mipChain` | `true` | Generate mipmaps |
| `mipBias` | `0` | Mipmap level bias |
| `keepAlphaCoverage` | `false` | Preserve alpha-test coverage across mips |
| `alphaCutoff` | `0.5` | Alpha threshold when preserving coverage |

Standalone `.ktx2` files can also be used as sources and are transcoded to `.wtex`.

## Cooking

`--pack --cooked` (or **Cooked** in the Export dialog) transcodes `.wtex` files into GPU-ready block formats and converts XML assets into `WXMB` binary trees.
