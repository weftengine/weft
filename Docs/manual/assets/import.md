# Asset import

Weft imports source assets (`.glb`, `.gltf`, `.fbx`, `.obj`, `.dae`, `.png`, `.jpg`, `.ktx2`, `.hdr`, `.exr`, `.wav`, `.ogg`, `.flac`, `.mp3`, `.slang`, `.vshd`) into `imported/` as fast-loading binary artifacts (`.wmdl`, `.wtex`, `.wsnd`, `.wshd`).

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

## FBX, OBJ and COLLADA

FBX (text and binary, versions 3.0 to 7.7), OBJ and COLLADA (`.dae`, 1.4 and 1.5) files are used like glTF ones: drop them on the Assets panel, and write `res://models/chair.fbx` where a model is asked for, or `res://anims/people.fbx#Walk` for a clip. All the model settings above work for them. When the tool can write glTF, that stays the better choice: its materials are the ones the engine has, and nothing has to be guessed.

| | FBX | OBJ | COLLADA |
| --- | --- | --- | --- |
| Size and direction | Converted to metres with Y up from what the file says it was made in | Taken as metres with Y up (the file does not say) | Converted to metres with Y up from the file's `unit` and `up_axis` |
| Meshes | Faces of any number of corners, normals (made when missing), two sets of texture coordinates, one mesh for each material | The same, with one set | As FBX |
| Skins and clips | The skin of each mesh, the four strongest joints of a vertex; each animation of the file is a clip of its name, with 30 keys a second | None | The skin of each mesh, the four strongest joints of a vertex; a clip for each `animation_clip`, and without those one clip of all the file animates |
| Materials | Base colour, normal map, emission, opacity, double-sided; roughness from the shininess, or roughness and metalness when the material has them | The same, from the `.mtl` file | Base colour, normal map (`bump`), emission, opacity, double-sided, unlit (`constant`); roughness from the shininess, never metal |

**Textures** are taken from inside an FBX, or from the file that an FBX, `.mtl` or `.dae` names. That path is often one of the computer the model was made on, so a file is looked for where the path says when that is in the model's folder or below it, then by its name alone beside the model, in `textures/`, in `<model>.fbm/`, and in a `textures` folder beside the model's own. Only `.png`, `.jpg` and `.ktx2` are read: convert others (`.tga`, `.psd`, `.tif`, `.dds`) first. A texture or `.mtl` file that is missing is a warning in the console, and the model is imported without it. Dropping a model on the Assets panel brings the textures and `.mtl` files it names along.

**What is left out:** lights and cameras, vertex colours, and all but the first skin of a mesh. Blend shapes are read and, as with glTF, [not drawn](../graphics/animation.md#what-is-imported). Of a `.dae`, the animation of morph targets is not read either, nor a zipped file (`.zae`), and Bézier and Hermite keys are joined by straight lines. Pictures of their own for roughness, metalness and opacity are not used (the console names them): put roughness in the green channel and metalness in the blue one of one picture, opacity in the alpha of the base colour's, and set them in the [material](../graphics/materials.md).

!!! tip "Characters and clips from a library"
    Download the character once with its skin, and each animation *without skin*. The clips then come in small files with only a skeleton, and the character [plays them](../graphics/animation.md#clips-of-other-files).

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
