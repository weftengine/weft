# Asset import

Weft imports source assets (`.glb`, `.gltf`, `.png`, `.jpg`, `.ktx2`, `.wav`, `.ogg`, `.flac`, `.mp3`, `.slang`, `.vshd`) into `imported/` as fast-loading binary artifacts (`.wmdl`, `.wtex`, `.wsnd`, `.wshd`).

## Importing

- **In the editor**: drag files onto the [Assets panel](../editor/assets-panel.md) to copy and import them automatically. Select an asset to edit its `.wimp` import settings in the Inspector and click **Apply and re-import**.
- **From the CLI**:

```sh
Bin/publish/runtime/Weft.Runtime --import <game folder>
```

Only assets whose source hash, `.wimp` settings, or importer version changed are re-imported. The editor does it by itself for files that change while it runs and, when you open a project, for those that changed since or were imported by another version of the engine.

## Sidecars (`.wimp`)

Each imported source gets a `<source>.wimp` XML sidecar storing its `uid`, content hash, sub-asset UIDs, and import settings. Commit `.wimp` files to version control so asset UIDs stay stable across machines.

## Model settings

| Setting | Default | Description |
| --- | --- | --- |
| `maxSize` | `none` | The longest side, in pixels, that the model's textures keep (a power of two from `32` to `16384`); a bigger one is made smaller |
| `rdo` | `false` | As for a texture (below), for each of the model's textures |
| `optimize` | `true` | Merge duplicate vertices, order them for the GPU's caches, and build the levels of detail of every static mesh of more than 4096 triangles ([cluster levels of detail](../../engine/graphics/cluster-lod.md)) |
| `skeleton` | | The skeleton (`.wskl`) that the model shares with others, as a path or a `uid://`: the model gets the sockets of the skeleton, besides its own. Moving the skeleton in the editor changes it here too |

These are attributes of the `<Import>` element of the model's `.wimp` file. A **collision shape** made from the model is an element in it, `<Collision kind="convex_hull"/>`, with a `kind` of `none`, `box`, `convex_hull`, `decomposed` or `mesh` (see [Physics](../physics/physics.md)).

A skinned model can also be imported with a **ragdoll**: a `<Ragdoll mass="70" radiusScale="1" bones="Hips Spine"><Bone name="Head" radius="0.12"/></Ragdoll>` element in its `.wimp` (the editor's import settings have a *Ragdoll* section for the mass, the scale of the radii and the joints), which makes a physics body for each joint and a limited joint between them and stores them in the model file. What it chooses and how to override it is on the [Ragdolls](../physics/ragdolls.md) page. A `<Clip name="Jump" height="false"/>` says that a clip keeps some of its movement in the pose when the character has [root motion](../graphics/root-motion.md#clips-that-stay-in-place) (the *Clips* section). Importing a skinned model also keeps its skeleton, the weights of its vertices and its animation clips in the model file.

## Texture settings

| Setting | Default | Description |
| --- | --- | --- |
| `srgb` | `true` | Treat colour data as sRGB (disable for normal/roughness/data maps) |
| `normalMap` | `false` | Encode as a normal map (linear, with the more accurate encoder level) |
| `compression` | `uastc` | `uastc` stores blocks that become BC7 or ASTC when the texture is loaded; `none` stores RGBA8 |
| `maxSize` | `none` | The longest side, in pixels (a power of two from `32` to `16384`); a bigger image is made smaller |
| `rdo` | `false` | Optimize the blocks for the size of the file: a few percent smaller, and the import takes more than twice as long |
| `mips` | `true` | Build the mip chain |
| `group` | `world` | The group the quality setting applies to: `world`, `character`, `ui`, `effects`, `lightmap` |
| `lodBias` | `0` | How many mip levels the quality setting drops more or fewer for this texture (`-8` to `8`) |
| `channels` | `rgba` | `r` for a mask that is read from its red channel only |
| `alphaCoverage` | `false` | For leaves, fences and hair with an alpha-tested material: the mips keep the share of the image that is over `alphaCutoff`, so that it does not thin out with the distance |
| `alphaCutoff` | `0.5` | The cutoff `alphaCoverage` works with (0 to 1): give it the `alphaCutoff` of the material |

Standalone `.ktx2` files can also be used as sources and are transcoded to `.wtex`.

## Cooking

`--pack --cooked` (or **Cooked** in the Export dialog) transcodes `.wtex` files into GPU-ready block formats and converts XML assets into `WXMB` binary trees.
