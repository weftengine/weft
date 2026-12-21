# Asset import

Source assets (glTF models, PNG and JPEG images, Radiance HDR environment maps, WAV, FLAC, MP3 and Ogg Vorbis sounds, Slang shaders) are made for artists; a game wants its own formats, ready to load. *Importing* turns one into the other and keeps the result, so that it
is done once, not at every start.

```sh
Weft.Runtime --import Samples/Mods/res              # import what changed (in the folder's imported/)
Weft.Runtime --import Samples/Mods/res --force      # import everything again
./build.sh pack Samples/Mods/res Bin/data/game.wpak --cooked   # pack the artifacts instead of the sources they replace
```

## What it makes

The layout of each artifact, its magic and its version are in [File formats](formats.md); [Sidecars and artifacts](formats.md#sidecars-and-artifacts) says where the source, the `.wimp` and the artifact live.

| Source | Artifact | |
| --- | --- | --- |
| `.glb`, `.gltf` | `imported/<path>.wmdl`, `imported/<path>/<n>.wtex`, and `imported/<path>/m<n>.wmat` | the model as the engine uses it ([`WmdlFile`](formats.md#wmdl-model), on the common container): its parts, materials, nodes, lights and sockets in one small block, the vertices and indices of each mesh in blocks of their own compressed with meshoptimizer's lossless codecs (the geometry comes back bit for bit); a material carries the glTF's clearcoat, sheen, specular, index of refraction and anisotropy as well as its metallic-roughness parameters ([Materials](../graphics/materials.md#the-gltf-layers)). **Each texture is a [`.wtex`](formats.md#wtex-texture) of its own** and **each material is a [`.wmat`](../graphics/materials.md#runtime-wmat-materials) of its own**, sub-assets in the folder that has the name of the source (below). Loads without a glTF parser or any image decoding |
| `.slang` | `imported/<path>.wshd` | a shader module compiled ahead of time (`ShaderBundle`, [Graphics](../../engine/graphics/graphics.md#compiled-ahead-of-time-shaderbundle)): SPIR-V (Vulkan) and Metal shading language for each entry point, and the reflection, for the module without defines and for each `<Variant>` of its settings. A module with no `[shader(…)]` entry point (a library such as `common.slang`) is not an asset; it is a **dependency** of every shader that imports it, so editing it imports those shaders again |
| `.vshd` (visual shader), and a `.slang` that defines `evaluateMaterialGraph` and has no entry point | `imported/<path>.wshd` | a [custom material shader](../graphics/custom-material-shaders.md#in-a-shipped-game) compiled ahead of time: one variant for each of the engine's passes (`forward`, `depth`, `shadow`), each with SPIR-V and Metal shading language, so that a game without the compiler draws a material that has one. It is imported again when the source, the graph or an engine shader it includes changes (not when the UID the import writes into a `.vshd` does, and a `.slang` material shader may include the engine's shaders only). The hot reloader imports a saved visual shader again by itself. A `.vshd` is an authored asset: it has no `.wimp`, keeps its UID in the file, and stays in a cooked pack as a document; an animation graph (`.wagh`) has no importer |
| `.png`, `.jpg`, `.jpeg`, `.ktx2` | `imported/<path>.wtex` | a [texture](formats.md#wtex-texture) with its whole mip chain, in its **portable** form: **Basis Universal UASTC** blocks (below), or with `compression="none"` 8-bit RGBA. The levels are compressed with zstd, one block each. A `.ktx2` is a source here, not an artifact ([below](#ktx-2-files-as-sources)) |
| `.hdr` | `imported/<path>.wtex` | an [environment map](../graphics/sky-and-ibl.md#environment-maps): the equirectangular picture as a **cube map** of half floats with its mips (`Cube` and `Hdr`, `Rgba16f`), faces about a quarter of the picture's width. It has no settings, and a cooked pack holds it as it is |
| `.ogg`, `.wav`, `.flac`, `.mp3` | `imported/<path>.wsnd` | a [sound](formats.md#wsnd-sound): its length, its loop points, its integrated loudness and its peak, measured with the decoders the audio system plays with, and the sound file as it is (or, with `preload="pcm"`, 16-bit samples) ([below](#sounds)) |

`imported/index.xml` says which source each artifact came from and which other files it was made from (a glTF's `.bin` and its textures):

```xml
<Imports version="6">
  <Import source="models/car.gltf" artifact="imported/models/car.gltf.wmdl" key="9c1e…">
    <Dependency path="models/car.bin"/>
    <Dependency path="models/wood.png"/>
    <SubAsset name="texture/wood.png" path="imported/models/car.gltf/0.wtex"/>
  </Import>
</Imports>
```

An image that a model reads is part of that model and is not imported on its own. Files and folders whose name starts with a dot, and the `imported` folder itself, are never imported.

### A model's textures

A model's textures and materials are emitted as sub-assets in the folder `imported/<source path>/`: each texture is a `.wtex` (`0.wtex`, `1.wtex`…, numbered as the model numbers its textures, in the portable form below, with the sampler of the glTF and the colour space in its own `META` and flags), and each glTF material is a `.wmat` (`m0.wmat`, `m1.wmat`…, referencing the imported `.wtex` textures and carrying the sidecar's `material/<name>` UID). What one texture is, is what the model's materials share: the same image with the same sampler and colour space used by two materials is **one file**. A model with no textures or materials has no folder.

- **They belong to the model.** The index lists them with the artifact (`<SubAsset name path/>`), and the artifact is up to date only while all of them are there (a missing file makes `StatusOf` say *not imported* and
  the next import make them again); an import writes the sidecar, then them, then the model, and all of them or none (if a write fails, the files already written are put back; a process that dies in the middle leaves files of two imports, which the loader finds by their import hashes and refuses: import again);
  a texture the model no longer has is deleted by the import that notices it, and so are the textures and the folder when the source is gone. Renaming or moving the model with
  [`AssetDatabase.Move`](assets.md) moves the folder with it (the model's path is the key of the folder, not stored inside the textures).
- **They have UIDs.** Each is the sub-asset `texture/<name>` of the sidecar, with the UID the first import minted and every later import keeps. The UID is in the header of the `.wtex`, next to the first 16 bytes of the
  import key, and in the model's `META`, which lists each texture by name and UID. `imported/assets.xml` lists the files, so `AssetDatabase.PathOf(uid)` finds a texture, and a scan of the files finds two textures
  that claim the same UID (`AssetDatabase.Duplicates`); a copy of a model and its sidecar gets new UIDs for its textures along with its own before it is imported (so once), and one that was imported already is imported again to write them. A model with no textures has UIDs in its header and its material slots, which are renewed the same way.
- **They load through the loader.** `ContentLoader.LoadModel` reads the `.wmdl`, finds each texture where the model's folder has it (or, if the file has been moved, by the UID the model lists), and loads it with
  `TextureLoader` for the GPU's formats, as an image is. What the renderer receives is what it received when the textures were embedded: the same textures, in the same order, with the same sampler, colour space
  and mips.
- **A cooked pack holds them** with the model (`--pack --cooked` packs everything under `imported/`), and leaves out the glTF, its buffers and the images the import read, as before.

The sidecar's `<MaterialRemap/>` and `<Socket/>` elements are written into the model file (a remap as an asset reference, the path and the file's UID when it exists), where the material and animation work that follows
reads them; `<Lod/>` and `<Clip/>` are kept in the sidecar for later. `<Collision/>` is [made at import](#collision-shapes) and stored in the model file.

### How long a big model takes

The first import of a model with many large textures is the longest wait in a project: the encoder is slow, and it is the textures that take the time, not the geometry. A model of 72 textures of 4096 x 4096 pixels
(Intel's New Sponza, with `maxSize="2048"`) took **about ten minutes and 4.5 GB of memory** when its textures were imported one after the other; now they are imported **a few at a time** and it takes **about four minutes
and 1.6 GB on the same machine** (28 threads, shared with other work), and the same files come out, byte for byte. Where the time goes, in CPU time: about nine tenths is UASTC encoding, 4% is zstd, and decoding the PNG, making it smaller and
building its mips are about 3% together. That was with RDO, which is now off unless you ask for it ([RDO](#rdo)): without it the same import takes **less than half the CPU time** (about 33 minutes of CPU instead of 78), and the textures are 3% bigger.

- **Textures run in parallel**, one thread fewer than there are processors, each one a job that decodes the image, makes it fit `maxSize`, builds the mips and encodes it. The files do not depend on the number of jobs or on which finishes first.
- **Memory is capped**: the jobs in flight hold at most 1 GiB together (the file of an image, the picture the decoder makes of it, its mips and the encoder's working memory are what a job holds, and the picture is freed as soon as it has been made smaller), so a model with
  many 4K images never needs more memory than that, and fewer jobs run at once when the images are big. The cost is time: more memory lets more of them run at once.
- **Two settings of the machine** (environment variables, for the editor, `--import` and export alike; they change nothing in the files): `WEFT_IMPORT_JOBS` is the number of textures encoded at once (1 to 256) and `WEFT_IMPORT_MEMORY` is the memory they may hold, in megabytes (64 and up; the default is 1024). A laptop that
  must stay usable while it imports sets `WEFT_IMPORT_JOBS=2`; a workstation with plenty of memory sets `WEFT_IMPORT_MEMORY=4096`.
- **The editor and `--import` say which texture is done** (`texture 12/72: floor.png`, beside the model's name in the status line of the editor, and on the console for `--import`).
- **Only what changed is imported**, as always: a model whose files are all as they were is checked in a second or two (their hashes) and nothing is encoded. Changing one texture of a model imports the model again, which encodes all its textures again.
- **A smaller `maxSize` is the quickest way to a faster import**: the encoder's time grows with the number of pixels, so a model at `maxSize="1024"` takes roughly a quarter of the time of one at `2048`.

## Collision shapes

A model can be imported with a **collision shape** that physics uses: `<Collision/>` in the model's sidecar asks for one, the importer makes it from the model's triangles and stores it in the imported model, and a script gets
it with `assets:load_physics_shape` ([Physics](../physics/physics.md#shapes-from-models)). Nothing is computed when the game runs. A model has none unless its sidecar says so.

```xml
<!-- models/crate.glb.wimp -->
<Import>
  <Collision kind="decomposed" maxHulls="16" resolution="100000" maxVerticesPerHull="64"/>
</Import>
```

| `kind` | What the importer stores | Use it for |
|---|---|---|
| `none` (the default) | nothing | a model that does not collide |
| `box` | the box around the model | crates, pickups, anything roughly a box; the cheapest |
| `convex_hull` | the smallest convex shape around the model (at most `maxVerticesPerHull` points) | rocks, props with no hollows; moves, and is cheap |
| `decomposed` | several convex hulls that follow a concave model, in one shape | a chair, a cup, a vehicle body: concave things that must move (dynamic bodies) |
| `mesh` | the model's triangles | buildings and terrain: exact, but for static and kinematic bodies only |

The three numbers are for `decomposed` (and `maxVerticesPerHull` for `convex_hull` too); every one is optional:

- `maxHulls` (1 to 1024, default 16): the most hulls to make. More follow the model more closely and cost more in the physics world.
- `resolution` (10000 to 64000000, default 100000): the number of voxels the model is rasterized into before it is split. More follows thin parts and small features and takes longer to import (a few seconds at the default
  for an ordinary model, much longer at several million).
- `maxVerticesPerHull` (4 to 1024, default 64): the most points a hull keeps.

The shape is made from everything the model draws, in the model's own space, with each node's transform applied. It is made by [V-HACD](../../engine/native/native-libraries.md#v-hacd-weftnativevhacd), which is deterministic here
(one thread), so importing the same model with the same settings gives the same hulls. Changing the `<Collision/>` element imports the model again, like any other setting. A model that is not closed (holes, loose faces) can
decompose into hulls that miss its thin parts; a model with no volume (a flat plane) cannot be a convex hull or decomposed: the import fails with the reason, and `box` or `mesh` are the shapes for it. The older spelling of the
attribute, `shape="none|box|convex|mesh"`, is still read (`convex` is `convex_hull`).

### Choosing a shape in the editor

Select a model in the Assets panel: its import settings have a **Collision** section with the kind as a list (*none*, *box*, *convex_hull*, *decomposed*, *mesh*) and, for the kinds that use them, *Max hulls*, *Resolution* and *Max vertices per hull*
as numbers with their limits. A number that is left at its default is not written in the file, and *none* takes the `<Collision/>` element out. Under the section the form says what is stored in the imported model now (*Baked in the model file: 12 hulls, 99 points*, or *no collision shape*), which
is what a [collider](../physics/rigidbody-and-colliders.md#in-the-editor) of shape *Model* will get. *Apply and re-import* writes the element and imports the model again, with the other settings.

![The Collision section of a model's import settings: decomposed, 12 hulls, a resolution of 200000, and what the model file holds](../../assets/screenshots/assets/import-collision.png){ width="345" }

*A cup imported as `decomposed`: the settings are the attributes of `<Collision/>`, and the last line is what the import made.*

## GPU texture compression

An image is imported into a `.wtex` ([wtex](formats.md#wtex-texture)) holding **Basis Universal UASTC**: one file for every platform, which `TextureLoader` transcodes when it loads to what the GPU samples (BC7 on desktop,
ASTC 4x4 on mobile and Apple, RGBA8 where neither exists; `TextureCaps` says which). The loader makes a KTX 2 file of the UASTC levels in memory and gives it to libktx, which transcodes it; a `.wtex` that holds RGBA8 is read as it
is, without libktx. The encoder is the one in libktx (KTX-Software 4.4.2, [Native libraries](../../engine/native/native-libraries.md#libktx-weftnativektx)); `BasisEncoder` drives it, and its KTX 2 output is rewrapped into the `.wtex`
(`WtexFile.FromKtx2`: the same blocks, no second encoding). A model's textures are encoded the same way and are `.wtex` files too ([above](#a-models-textures)). The portable form is what a development run and a mod load; a game that is cooked turns it into the form
the GPU samples directly ([below](#cooked-textures)).

- **Colour and data maps**: UASTC level 2 (the default speed/quality trade-off), then zstd level 18 over the levels. RDO (rate-distortion optimization, at quality 1.0), which shapes the blocks so that zstd squeezes them further, is off unless `rdo="true"` ([below](#rdo)).
- **Normal maps** (a material's base/clearcoat normal texture inside a model unless shared with a multi-channel slot, or an image whose settings say `normalMap="true"`): encoded as UASTC level 3 and never with RDO (and linear whatever `srgb` says) and flagged `NormalMapRG`, so `TextureLoader` and `--pack --cooked` transcode them to two-channel BC5 (`decodeTangentNormal` in `forward.slang` reconstructs the Z component from X and Y). Anisotropy maps use the same accurate UASTC encoding without `NormalMapRG` so they transcode to BC7 and keep their blue strength channel.
- **sRGB or linear** is written in the file (the `Srgb` flag of the `.wtex`); `ContentLoader` reads it from there, so a caller cannot get it wrong. The mip chain is the one the importer built (sRGB averaged in linear light).
- A texture with a side under 4 pixels stays RGBA8 (a block would be bigger than the texture). `compression="none"` in the settings keeps RGBA8 for anything, such as a UI image that must not show block artifacts. Both are flagged `Portable`. (A game that is cooked keeps RGBA8 as it is.)
- The encoder is deterministic (the same bytes on any machine, whatever number of cores it has and however many textures are encoded at once) and **slow**, which is what the import cache is for: nothing is encoded again until the image, its settings or the encoder settings (part of the importer's
  fingerprint) change. Without RDO the bytes are the same on any number of threads; with RDO the encoder is never given fewer than four threads, because the rate-distortion pass splits its work by the number of threads below that.

### Cooked textures

`--pack --cooked` and export rewrite a portable `.wtex` to what the GPUs of the platform sample, at the same path in the pack (`TextureCooker`; [wtex forms](formats.md#wtex-texture) has the rules and the table), but only
when it is **proven to be a world texture**: a model's texture, or a standalone image whose sidecar names a `group` (`<Import group="world"/>`). UASTC becomes **BC7** (colour, data and anisotropy maps), **BC5** for normal maps (`NormalMapRG`), **BC4** for masks (`channels="r"`),
and group `ui` **RGBA8**; RGBA8 stays RGBA8. **A standalone image that does not name a group is not touched**: it stays portable in the pack and loads through libktx, in a shipped game as in development, so an image the
user interface shows needs no setting. The result is transcoded once and kept in `imported/.cooked/` of the game folder (a self-ignoring folder, named after the portable file, the target's texture profile and the
transcoder's version), and the shipped game reads it without libktx and uploads it from the bytes of the file. A development run does not change: it keeps loading the portable form and transcoding it for the GPU it has,
which may be ASTC or RGBA8. Naming a world group for an image that the interface shows is a mistake a cooked game reports: the interface cannot read BC, and the message names the `group` setting. See [Packs](../packages/packs.md#making-one) and [Export](../export/index.md#cooked-textures).

### KTX 2 files as sources

A `.ktx2` in a game is imported like an image, into `imported/<path>.ktx2.wtex`, and loads from there (`LoadTexture("res://art/sky.ktx2")` finds it). Its payload is rewrapped, never encoded again: UASTC (with or
without zstd inside the file), RGBA8, BC7, BC5, BC4, BC6H and half-float RGBA, 2D, 3D, cube map or array, whatever the file holds, are the blocks of the `.wtex`. What a KTX 2 file does not hold, the sidecar says
(`group`, `lodBias`, `alphaCoverage`, `alphaCutoff`, `channels`, [below](#settings)); `srgb`, `normalMap`, `mips` and `compression` do not apply to it (its payload and its levels are the ones it has, its colour space is the
file's). A file that cannot be rewrapped is **refused**: the import of that asset fails with the reason and the other assets are imported. These are ETC1S (BasisLZ) data (convert it to UASTC with `toktx`), zlib
supercompression, a 1D texture, a file that asks for its mip levels to be generated, a format the table in [wtex](formats.md#wtex-texture) does not list, a size over the limits, and a damaged or hostile header or level
index (checked before libktx reads the file). A file that is not a KTX 2 file at all says so.

Measured on the 11 MB `BoomBox.glb` sample (four 2048 x 2048 PNGs; Linux, 28 threads, Release; the model file and its texture files together):

| | RGBA8 + zstd (`compression="none"`) | UASTC (the default) |
| --- | --- | --- |
| `.wmdl` and `.wtex` files | 11.5 MB | **6.1 MB** (5.8 MiB) |
| in a `--cooked` pack | 11.5 MB | **6.1 MB** |
| textures on the GPU (all levels) | 85.3 MiB | **21.3 MiB** (BC7: 4x less) |
| first import | 1.0 s | 18.7 s (139 s of CPU) |
| import with nothing changed | 0.07 s | 0.07 s |

The artifact used to be about the size of its source; now it is about half, and a GPU holds a quarter of the memory.

## When something is imported again

Each artifact has a **key**: the SHA-256 of the importer's version, the asset's `.wimp` settings, the asset itself, and every file the import read for it. `--import` makes an artifact
again only when its key is different, so changing a texture of a model, or a model's buffer, re-imports the model, and touching nothing re-imports nothing. An artifact whose source is
gone is deleted. A failed import (a file that is not a PNG, a settings file that is wrong) is reported with its file, does not stop the others, exits with code 2, and leaves the artifact the
game had (and its index entry) until the source is fixed.

### UIDs and the key

Importing also gives each asset a [UID](assets.md) in its `.wimp` (`<Import uid="uid://…"/>`, made if there is no sidecar) and lists them in `imported/assets.xml`. What the importer writes into the sidecar
(`uid`, `version`, `sourceHash` and the `<SubAsset>` elements, below) is not part of the key (`ImportSettings.KeyText` leaves it out), so a UID that is added, or that changes, imports nothing again. The key is made
from the sidecar as the import left it, so even the change of shape a first `<SubAsset>` makes (an `<Import srgb="false"/>` that gets content) does not import the asset a second time.

### What the importer writes: version 2

The sidecar is version 2 (`version="2"` on the root; a sidecar with no `version` is version 1, and one from a newer engine is refused). Every import, and every `--import` that finds the asset up to date, makes sure the `.wimp`
has these, changing nothing else in the file (comments, layout, quotes, line endings and the elements it does not use are kept character for character, because the edit is made on the text, not by writing the document again).
A version 1 sidecar is therefore **rewritten as version 2 by the next import**, in place, with no command and nothing to migrate; its UID and settings are kept.

```xml
<Import version="2" uid="uid://4k2m9x7q1w3ze" sourceHash="9f86d081…" srgb="false">
  <SubAsset name="material/paint" uid="uid://0123456789abc"/>
  <SubAsset name="texture/albedo" uid="uid://0123456789abd"/>
</Import>
```

- `sourceHash` is the SHA-256 of the source file, in lower-case hexadecimal, as the last import read it. It is written on import and set again whenever the file is found to differ, so it always says which source the
  sidecar (and the artifact) belong to. The key already hashes the source, so the hash is information for tools and for people reading a diff, not a second thing that makes an asset import again.
- `<SubAsset name uid/>` lists the files an import makes from the asset and the UID each was given. The importer asks for a UID by name (`ImportContext.SubAsset`); the first time it mints one and writes it here, and
  every later import finds it by the name, so a reference to a sub-asset survives re-importing the asset. A model's names are `material/<name>` (the glTF material's name, or its index when it has none) and
  `texture/<name>` (the image's name, or its file name or index). Textures with one name (an image used as colour and as data) are told apart by what they are, not by their order in the glTF: the sRGB texture with the
  default sampler keeps `texture/<name>` and the others are `texture/<name>@linear`, `@srgb,nearest-repeat-repeat`…; a name that is still taken gets `#<index>` after it. A name that is no longer asked for (a material that was
  deleted from the model) stays in the file, so its UID is the same if it comes back, until the file has more than 2048 sub-assets: an import then takes out the ones it did not ask for, so that a model that is exported again and
  again with new names cannot fill the sidecar (4096 sub-assets, 1 Mi characters) until it is refused. If the sidecar is deleted, the textures keep the UIDs their files have (the next import writes them again, also when the model is
  up to date); the UIDs of materials are minted again. A copy of an asset and its sidecar gets new sub-asset UIDs along with its new UID. The sub-asset files of a model are its textures, written as `.wtex` files ([above](#a-models-textures)); the
  `material/<name>` UIDs are in the model's material slots and wait for the `.wmat` that will be written for them.

These are written into the model file by the model importer (nothing applies them yet: the material and animation steps that follow do), and the sidecar keeps them as they are:

- `<MaterialRemap slot ref/>` replaces a model's material slot (named like the glTF material, or by its index when it has no name) with the material asset at `ref`, a path relative to `res://` (or a virtual path) or a
  `uid://`. The model file keeps the reference with the path and the UID of the file at that path when the model is imported; the file is not a dependency of the model (it is shipped as it is, not folded into it), so
  import the model again when a `.wmat` that it names is created. A slot the model does not have is a warning in the log, not an error: the material may have been deleted from the model.
- `<Socket name node position rotation/>` is a named attachment point: `node` is the model's node it hangs on (empty for the root), `position` is `x y z`, `rotation` is a quaternion `x y z w`; they default to the origin
  and no rotation. They are kept in the model file by name (the node names are the sidecar's text; the model's own nodes are flattened and have none yet).
- `<Clip name loop start end/>` (a named part of the source's animation, `start` and `end` in seconds) and `<Lod screenSize reduction/>` are kept for animation and levels of
  detail. They are validated by the schema and left untouched.
- `<Collision kind="…"/>` makes a [collision shape](#collision-shapes) from the model when it is imported.

A sidecar is refused, with its file and the line, when it is larger than `ImportSettings.MaxLength` (1 Mi characters), has more than 4096 sub-assets (1024 remaps, sockets or clips, 16 lods), a UID that is not a UID,
the same UID twice (or the asset's own UID in a sub-asset), the same name twice in sub-assets, material slots, sockets or clips, a name with a control character or spaces at its ends, a rotation that is not four numbers
or is all zeros, or an element or attribute the schema does not have. The asset then fails to import (reported like any failed import) and the sidecar is not touched.

### Settings

An `<asset>.wimp` next to an asset (checked against the engine's schema) changes how it is imported; every attribute is optional:

```xml
<Import srgb="false" mips="false" optimize="false"/>
```

`srgb` (default true) is for images: colour maps are sRGB, normal maps, roughness and masks are linear. `maxSize` (default `none`) limits how big a texture is kept ([below](#maximum-texture-size)). `rdo` (default false) trades import time for slightly smaller files ([below](#rdo)). `mips` (default true) builds the mip chain. `compression` is `uastc` (the default) or `none`, for images
and for the textures of a model; `normalMap` (default false) says that an image is a normal map (linear, encoded for accuracy). `optimize` (default true) is for models: merge duplicate vertices and reorder for the GPU's
vertex cache. A model's textures take their sRGB or linear setting, and whether they are normal maps, from how its materials use them (the base colour, emissive, sheen colour and specular colour maps are sRGB; the clearcoat normal map is a normal map like the base layer's; everything else is data).
Tangents (MikkTSpace) and the second set of texture coordinates are in the vertices of the `.wmdl` ([Content](../../engine/content/loading.md#tangents)); a model imported by an earlier version of the engine (its tangents were computed another way) is imported again, as is any `.wmdl` of version 2 (before the materials' layers): the model importer's fingerprint changed.

An image or a `.ktx2` also has the engine's own fields of a texture, which the importer writes into the `.wtex` as they are (they are part of the import key like every setting, so changing one imports the asset again):

| Attribute | Default | Meaning |
| --- | --- | --- |
| `group` | `world` | `world`, `character`, `ui`, `effects` or `lightmap`: the group the texture belongs to; the texture quality setting applies per group. Naming a group at all also tells a cooked game that a standalone image is a world texture ([cooked textures](#cooked-textures)), and `ui` makes it RGBA8 |
| `lodBias` | `0` | -8 to 8: how many mip levels the quality setting drops more (positive) or fewer (negative) for this texture |
| `channels` | `rgba` | `r` says the texture is a mask read from its red channel: a game that is cooked may keep that one channel. A mask is linear whatever `srgb` says, and cannot also be a `normalMap` |
| `alphaCoverage` | `false` | the alpha is a coverage (for alpha-tested materials) that the mip levels should keep, against `alphaCutoff` |
| `alphaCutoff` | `0.5` | 0 to 1: the reference of `alphaCoverage` |

These are stored in the texture and nothing reads them at load yet (the quality setting, the one-channel form and the coverage-preserving mips are later steps; the importer does not change the mip chain for
`alphaCoverage`). The importer edits the sidecar as text, so the attributes you wrote stay as you wrote them.

### Maximum texture size

A scene made for a film or a benchmark ships 4K textures; a game rarely needs them. `maxSize` is the longest side, in pixels, that an imported texture keeps: `none` (the default: every texture keeps the size it has) or a power of two,
32, 64, 128, 256, 512, 1024, 2048, 4096, 8192 or 16384. A bigger image is **made smaller before its mips are built and it is compressed**, so the `.wtex` (and a cooked pack, and the GPU) holds the small one and the big one is
only ever read by the importer. The longest side becomes `maxSize` and the other keeps the aspect ratio (a 512 x 256 image with `maxSize="128"` is 128 x 64; a 300 x 100 one with `maxSize="256"` is 256 x 85; the other side is rounded and
never under 1). An image that is not bigger than `maxSize` is not touched, and neither is a `.ktx2`, which keeps the payload it has.

The filter is an **area (box) filter**: each pixel of the new image is the average of the part of the old one it covers, so the size need not be a power of two or a whole fraction of the old one. Colours of an sRGB texture are
averaged in linear light (the same as the mip chain, and as the sampler does when it filters), alpha and the data of a linear texture (normal, roughness, masks) as they are.

```xml
<!-- textures/ground.png.wimp: this one image, at most 1024 on a side -->
<Import maxSize="1024"/>
```

**Where it is set**, from the most specific: the image's own `.wimp`, then, for the textures of a model, the model's `.wimp` (a model's textures have no sidecar of their own: `maxSize` on `car.glb.wimp` applies to every
texture the model has), then the **game's default**, `<ImportDefaults maxSize="…"/>` in the [`game.wgam`](../packages/game-manifest.md) (**Project > Settings > Import defaults** in the editor), then `none`. A sidecar that writes `maxSize="none"` keeps
the full size against the game's default. The game manifest is the place for a default because it is the one file that already says something about the whole game, and one line there covers every folder, where a default for each
folder would be one more kind of file to find and keep. The editor's import settings panel shows `maxSize` for images and models.

For a big scene, for example a glTF with 135 textures of 4096 x 4096 (2.8 GB of PNG), one line in `game.wgam` is enough:

```xml
<Game name="Showcase" organization="Studio" version="1.0.0">
  <ImportDefaults maxSize="1024"/>
</Game>
```

and `sponza.glb.wimp` can say `<Import maxSize="2048"/>` when the model's textures should be bigger than the rest of the game's. Importing again after the change is automatic: the setting (or, for an asset that does not write
one, the game's default) is part of the asset's import key, so only the textures and models that take it are imported again, and nothing else is (an asset with its own `maxSize`, a sound or a `.ktx2` stays as it is when the
game's default changes). The model's textures are made smaller as they are decoded, so a scene of this size does not need the memory of the big images either.

### RDO

`rdo` (a boolean, default `false`) asks the UASTC encoder to optimize the blocks of an image, and of each texture of a model, for the rate (rate-distortion optimization): the blocks are chosen so that zstd, which compresses the file afterwards, squeezes them a little further. Measured
on colour textures it makes the `.wtex` between 0.6% and 12% smaller (3.2% over the 72 textures of Sponza) and the import of Sponza takes 2.4 times the CPU time, with a slightly lower quality that you cannot see (PSNR 46 to 49 dB against 47 to 58 dB without it). That is not worth the wait for most games, so it is **off**; turn it on when the last bytes of a shipped game matter more than the time of an import.

```xml
<!-- textures/ground.png.wimp, or models/car.glb.wimp for all of the model's textures -->
<Import rdo="true"/>
```

It is set where `maxSize` is: the asset's own `.wimp`, then (for a model's textures) the model's, then the game's default, `<ImportDefaults rdo="true"/>` in the [`game.wgam`](../packages/game-manifest.md) (**Project > Settings > Import defaults**), then `false`; an asset that writes `rdo="false"`
stays off against a game that turns it on. A normal map never uses RDO, whatever the setting says, because errors in a normal show as noise in the lighting. Changing the setting, or the game's default for an asset that does not write its own, imports the textures and models that take it again, and nothing else.

Textures imported before RDO became opt-in were made with it: they are imported again once, without it, the first time the project is opened or imported by this version of the engine (the encoder's settings are part of the importer's fingerprint). Nothing else about them changes.

For a **shader**, `<Variant>` children each list the preprocessor defines of one more version to compile (the version with no defines is always compiled); the shader is loaded in a variant by passing the same defines to `ShaderLibrary.Load`:

```xml
<Import>
  <Variant><Define name="SHADOWS"/><Define name="QUALITY" value="3"/></Variant>
</Import>
```

### Sounds

A sound is decoded once at import, to measure it, and the artifact holds the length, the loop, the loudness and the sound file itself (the bytes of the `.ogg`, `.wav`, `.flac` or `.mp3`, unchanged: it is decoded when it is
loaded, as before). The sidecar's options are optional like all the others:

| Attribute | Default | Meaning |
| --- | --- | --- |
| `preload` | `source` | `source` keeps the sound file; `pcm` decodes it at import and keeps 16-bit samples, so that loading needs no decoder (short effects: the artifact is many times the size of an Ogg) |
| `stream` | `false` | the game decodes the sound as it plays (music, long ambience), unless the script that loads it says otherwise; not together with `preload="pcm"` |
| `loopStart`, `loopEnd` | none | the loop in frames; they replace the loop the sound file declares itself (a WAV's `smpl` chunk, the `LOOPSTART` and `LOOPLENGTH` or `LOOPEND` comments of Ogg Vorbis and FLAC) |

A loop that the sidecar gives and that is not inside the sound refuses the import; one that the file declares and that is not inside it is left out, with a warning. A file that is not a sound the decoders read, one
with fewer than 1000 or more than 384000 Hz, no frames, or more than 2^28 frames, is an import error and keeps the artifact of the last good import. The options are part of the import key. The layout is in
[File formats](formats.md#wsnd-sound); `Weft.Runtime --dump x.ogg.wsnd` writes what was measured.

## Loading

`ContentLoader` is what a game calls: it takes the artifact when there is one and the source otherwise, so the same call works in the editor (sources), in a development run that has imported
(artifacts) and in a shipped game (artifacts in a pack). A mod's files are not imported by the game, but a mod may be imported as a folder of its own and ship its `imported/` (a mod that brings compiled
shaders does); the loader finds it at `mod://id/imported`:

```csharp
var content = new ContentLoader(files);
ModelData car = content.LoadModel("res://models/car.gltf");
WsndFile? door = content.LoadSound("res://sounds/door.ogg");   // null when it was not imported: the audio system then reads the source
TextureData ground = content.LoadTexture("res://textures/ground.png", srgb: true, caps);
```

A sound is loaded by `AudioSystem.LoadSound` (`audio:load_sound` in Luau) through the same loader: from the `.wsnd` when there is one, from the source when not.

It does not check that an artifact is current: importing is the step that does (and, in the editor, a worker thread imports what was made or changed by itself, so a new visual shader needs no *Re-import*: [the Assets panel](../editor/editor.md#the-assets-panel)). The textures of an imported model (its `.wtex` files) or image are transcoded for the GPU in `ContentOptions.TextureCaps` / the `caps` argument, as those of a source model are; those of a cooked pack are in a GPU form already and are read as they are ([cooked textures](#cooked-textures)), so a device without BC cannot load them and says so; a standalone image that was not told it is a world texture is not one of them.

## Packing

`--pack … --cooked` leaves out every source that has an artifact, the files it was made from and its `.wimp`, and packs the rest with the files that `imported/index.xml` names (and the index and the UID list), not the other files of `imported/`
(a texture of a model that has fewer now), and puts each portable texture in its GPU form ([cooked textures](#cooked-textures)). It needs an import first, and is refused, with the files it misses, when an artifact or a texture of one that the index names is not there: a player cannot import it again. A shipped game
therefore holds `models/car.gltf.wmdl`, its textures `models/car.gltf/0.wtex`…, `textures/ground.png.wtex` and `sounds/door.ogg.wsnd`, not the glTF, the `.bin`, the PNGs and the Ogg files, and `ContentLoader.LoadModel("res://models/car.gltf")` finds the artifact by the
path of the source it replaced.

A cooked pack also holds the authored documents (`.wscn`, see `AuthoredAssets.Extensions`) and the UID list `imported/assets.xml` as [cooked XML](#cooked-xml), each at the path of its source, so a
shipped game parses no text for them and a UID still names its asset after the sidecar has been left out. So are the definitions of the base packages: the `.xml` files in the content folders
(`<Content path="data"/>`) of each `packages/<id>/mod.wmod` that reads. Everything else stays as it is: other `.xml` files, the manifests `mod.wmod`, schemas (`.xsd`), RmlUi documents, the scripts, and
everything under `dev_mods/`. The packing is `GamePacker` ([Packs](../../engine/hosting/content.md#packs)); `--pack` is a thin command on top of it. A scene or a definition file that is not well-formed XML
stops the pack, with its path and line.

## Shaders

Shipped games never load the Slang compiler. `./build.sh aot` publishes the runtime and then runs `Weft.Runtime --import` on its `Shaders` folder, which writes `Shaders/imported/*.wshd`; the
renderers load those (`ShaderLibrary`, [Rendering](../../engine/graphics/rendering.md#where-shaders-come-from-shaderlibrary)). In development nothing needs importing: a shader without an artifact is compiled and cached, as before. The bundle records the
engine's shader ABI, so a mod's old compiled shader is refused with "import it again" rather than crashing the driver; to make a mod's shaders, import the mod's folder with the engine's dev runtime. CI runs the published runtime
with the compiler libraries and every `.slang` source deleted, running the fixture game, to prove it.

A material's own shader (a `.slang` file or a visual shader) is imported with the project, not with the engine's shaders: see [Custom material shaders](../graphics/custom-material-shaders.md#in-a-shipped-game). An importer may say no to a particular file of an extension it takes (`IAssetImporter.Takes`): such a file is not importable (no status, no entry).

## Cooked XML

Authored XML (scenes and prefabs, and later materials) and definitions are small, but a shipped game still gains from not parsing text: a cooked file is the same document in a binary encoding, `WXMB`, in
`Weft.Content.Xml.XmlBinary`. It is not typed by the reflection registry: it holds the `XmlNode` tree (names, attributes in their order, text, the line each element started on, children) with every
distinct name and value stored once, so it works for any XML file, does not depend on which components the engine had when the file was cooked, and gives back exactly the tree that was written. A scene with
a thousand entities is less than half the size of its text.

| Part | What it is |
| --- | --- |
| Header, 16 bytes | the magic `WXMB`, a format version (`1`), flags (none are defined), the number of strings and the number of elements; little-endian |
| Strings | each one a length and its UTF-8 bytes, in the order the writer first used them, so the same tree always gives the same file |
| Elements | in document order, root first: name, line, attributes (name and value), text, number of children; every number is a varint (7 bits per byte) |

```csharp
byte[] cooked = XmlBinary.Write(XmlNode.Parse(text));
XmlNode again = XmlBinary.Read(cooked, "res://scenes/start.wscn");   // a ContentException if it is damaged
XmlNode either = XmlFile.Read(files, "res://scenes/start.wscn");     // text or cooked, whichever the file is
```

`XmlFile.Read(files, path)` is the one way to read an authored or definition file: it takes a file that starts with the magic as cooked (no text XML file can: those begin with `<`, a byte order mark or white
space) and anything else as UTF-8 text, so the same code runs on the sources in development and on the cooked files of a shipped pack. A cooked file keeps the path of its source, which is why a script that
reads it as text (`fs.read_text`) gets bytes, and reading it with `XmlFile` is the way that works for both. `--pack --cooked` writes it for authored documents, the definitions of the base packages and the UID list
(see [Packing](#packing)).

Everything in the engine that reads such a file goes through `XmlFile.Read`: `DefDatabase` (the definitions, so `defs` in scripts), `World.LoadSceneFile` (and `world:load_scene_file`), the asset database's UID list, and the Luau
`xml.load(path)`, which gives scripts the table `xml.decode` gives for a text or a cooked file ([Definitions](defs.md#from-luau)). What is not read that way is never cooked: the package manifests `mod.wmod`, schemas
(`.xsd`), `.rml` documents, the import index and the sidecars, `game.wgam`, and the files of mods, which stay text because players and tools open them.

The origin of an element is not stored: the reader gives every element the path it was asked to read, so an error in a cooked file still names the file and the source line. The reader accepts the versions up to the
one it knows; a file from a newer engine, or with a flag it does not know, is refused with "cook again". A file cut short or damaged is a `ContentException`, never anything else, and a count in it (strings,
elements, attributes, children) is checked against the bytes that are left before the reader makes room for it, so a hostile file cannot make it allocate more than a small multiple of its own size. Nesting is
limited as in the text parser (`XmlNode.MaxDepth`).

`AuthoredAssets.ReadUid` also reads the `uid` of a cooked document, from its root only.

## What gets cooked, and what does not (the plan)

**A rule first: source formats always load.** Mods are Luau and data, are never imported, and ship as folders or zips; the editor works on sources. So every loader keeps a source path
(as `ContentLoader` does), and cooking is only an optimization for the base game: a faster, sometimes smaller artifact that is a cache of the source. No format exists *only* cooked.

**One container for the engine's binary artifacts**, the [common container](formats.md#the-common-binary-container): models (`.wmdl`), textures (`.wtex`) and sounds (`.wsnd`) are on it. The level bytes of a texture are those of a KTX 2 file (a `.wtex`
and a `.ktx2` convert to each other by rewrapping), and a `.ktx2` is accepted as a source, so the standard container is still the way to bring in GPU-compressed textures.

| Kind | Authored as | Cooked? | Artifact |
| --- | --- | --- | --- |
| Models | glTF | **yes, done** | `.wmdl` (meshoptimizer) |
| Textures | PNG, JPEG, KTX 2 | **yes, done**: Basis UASTC in a `.wtex`, transcoded to BC7/ASTC/RGBA8 at load | `.wtex` |
| Shaders | Slang | **yes, done**: SPIR-V and Metal shading language and reflection ahead of time, in one bundle (DXIL has a slot), so a shipped game does not carry the compiler | `.wshd` |
| Materials | XML definition (a `Material` type with a schema: textures by path, factors, alpha mode) | **not for now.** They are small data, which mods must be able to author and patch like any definition; a model's built-in materials are already in `.wmdl` | none (an `.amat` only if profiling asks) |
| Scenes, prefabs | XML: entities and their components, written and read through the reflection registry | **yes, done: `WXMB` in place** ([Cooked XML](#cooked-xml)): `--pack --cooked` writes the tree of the document as a binary file in place of the source, under the same path, so that scenes, prefabs and definitions share one format and one reader; the definitions of the base packages are cooked the same way (a mod's are not: mods are never cooked) | binary XML (`WXMB`), same path |
| Audio | WAV, FLAC, MP3 and Ogg Vorbis | **yes, done**: the sound file as it is, or 16-bit samples with `preload="pcm"`, with what was measured (length, loop, loudness, peak); decoded when loaded (streamed if asked), as a source is | `.wsnd` |
| Scripts | Luau | no (a bytecode cache could come later; it is not needed to ship) | none |

**How it grows.** `AssetImporter` is a small registry. An importer (`IAssetImporter`) is a name, the extensions it takes, a **fingerprint** (part of the key: its version, and the versions and options of the tools it calls, such as Slang's, so
changing what it writes imports again), and a function from the source and its settings to an artifact, or to nothing for a file that is not an asset on its own. It reads files through the `ImportContext`, which records them as the
artifact's dependencies. `new AssetImporter(files, importers)` runs them in the order of the list (a file an earlier importer read is not imported by a later one); `AssetImporter.Defaults` is models, images, environment maps and sounds and the runtime adds
`ShaderImporter`, which lives in Weft.Rendering because Content does not reference Graphics. A new kind of asset is a new importer and a `Load…` that takes its artifact; the index, the keys, the sidecar settings, `--import`
and `--pack --cooked` stay as they are.

**What is open for you to decide:** whether a `.amat` is ever worth having. It blocks nothing.

## Tests

`Tests/Weft.Content.Tests`: sounds imported to `.wsnd` (`AudioImportTests`: the measures against the decoders, the payloads and 16-bit samples, the loops from the file and from the sidecar, refusals, the same bytes every time, the stale rules, a cooked pack that holds the sound and not the source; `WsndFileTests`: the layout, every limit, damaged and fuzzed files, the loudness against EBU Tech 3341, the loop tags), images imported to `.wtex` (`ImageImportTests`: the flags and the sizes, the options of the sidecar kept in the file and the sidecar edited as text, the same bytes every time, a KTX 2 source rewrapped and one that cannot be refused, an old `.ktx2` artifact replaced, a cooked pack that holds the texture), what the loader makes of it (`TextureLoaderTests`: BC7, ASTC and RGBA8 by the caps, RGBA8 and BC7 read as they are), GPU compression (transcoding to BC7, ASTC and RGBA8 and how close it stays, the colour space read from the file, normal maps, determinism, the sidecar, the version 2 sidecar (`ImportSidecarTests`: read in full, hash of the source, sub-asset UIDs that survive re-importing and copies, a version 1 sidecar rewritten in place, elements kept byte for byte, hostile files refused), a model's textures and the caps of the loader), the registry (order, an asset that is not one, what an earlier importer read, the fingerprint, a package's own artifacts, shader variants in the settings), the KTX 2 writer read back by libktx's reader (sRGB and linear, odd sizes, one level or a chain, the data format descriptor), the model file (`WmdlFileTests`: every field bit for
bit, deterministic bytes, a mesh that is not a triangle list or has nothing in it, the blocks and their limits, the options (UIDs, remaps, sockets) kept, a META and a block that lie, a fuzz of valid files, the dump) and a model's textures as sub-assets (`ModelSubAssetTests`: one file for each texture and a texture two materials share stored once, the UID and the import hash in each header, the same UIDs and bytes when the model is imported again, a copy getting UIDs of its own, the folder moving with a renamed model and going with a deleted one, an import that fails halfway putting the old files back, the sidecar's remaps and sockets in the model, a cooked pack holding the textures and not the sources), `ParallelImportTests` (the same bytes with one job and with eight, and with a budget that fits one job at a time, and the bytes of the plain decode-and-encode; the encoder's thread count; the limits of the jobs, shrinking, a job that needs more than the whole budget, failures; progress; the key when the jobs hash the files they read) and `ModelImportHardeningTests` (an index that names folders, sources or another asset's files deletes nothing; a model of 2048 primitives fails alone; a file that cannot be deleted does not stop the run; names that differ in case; UIDs that the files and the sidecar disagree about; a copy imported once; a texture of another import refused; names that do not depend on order; geometry that expands too much; a pack that is missing a texture), and the importer (artifacts and the index, nothing imported twice, a change to the source, a dependency or
the settings, deleted sources, failures that keep the old artifact, hidden folders, a damaged index, settings checked against their schema) and `ContentLoader` (the artifact is the one
used, a source otherwise, a mod's files). cooked XML (`XmlBinaryTests`: every field of a tree back, escapes and non-ASCII text, the same bytes every time, size against the text, text and cooked read alike, a newer version or a flag refused, every truncation and a thousand flipped bytes, counts that do not fit the file, nesting). `Tests/Weft.Graphics.Tests`: the shader bundle (variants, damaged files, another ABI, backends that are not written yet). `Tests/Weft.Rendering.Tests`: the shader importer and `ShaderLibrary` (dependencies, variants, the compiler never started when an artifact exists, no compiler no artifact, a mod's artifacts). `Tests/Weft.Runtime.Tests` runs `--import` and `--pack --cooked` end to end, for shaders too.

## Status and re-importing one asset

`AssetImporter.StatusOf("models/car.glb")` says where one asset stands (`AssetStatus`: `NotImportable`, `NotImported`, `UpToDate`, or `Stale` when the file, its `.wimp` or what the import read changed) and `Reimport(source)`
imports just that asset again, leaving the rest of the index as it is. The [editor](../editor/editor.md)'s asset browser uses them, and so does the editor when files are [dropped on it from the system](../editor/editor.md#bringing-files-in): it copies them into the game and calls `Reimport` for each, on a worker thread, with the import gate held so that nothing else imports at the same time.

### Editing from the editor

The [editor](../editor/editor.md#import-settings) edits these settings in a form when a file is selected in its Assets panel, and re-imports just that asset on a worker thread when you apply them. It writes only the attributes you changed, as
text edits (`ImportSidecar.SetAttributes`: replaced in place, added after the last attribute, or taken out when a setting is put back to its default), so the comments, layout, UID, sub-asset list and the elements the form does not edit stay as they were;
the text it would write is read by `ImportSettings.Parse` first, so it never writes a file the importer refuses. The form is drawn from one table of settings that a test holds to `import.xsd`: a new attribute in the schema needs a row in
`Source/Weft.Editor/Assets/ImportSettingTable.cs` or that test fails. The `<Collision/>` element is edited as a [form of its own](#choosing-a-shape-in-the-editor). It does not edit the lists inside a `.wimp` (variants, remaps, sockets, clips and levels of detail), which are changed in the file's text.

![The Inspector for a model: preview, Import settings (Max size, Optimize meshes), Re-import and Revert, and the information about the import](../../assets/screenshots/assets/import-model.png){ width="345" }
*Select a file in the Assets panel: this is Lantern.glb. The settings are the attributes of its `.wimp`.*

A setting you change is not written until you apply it. *Reset* puts one setting back to its default, *Apply and re-import* writes the `.wimp` and imports the asset again, and *Revert* throws the change away:

![Max size set to 256: Reset beside it, Apply and re-import and Revert below](../../assets/screenshots/assets/import-pending.png){ width="345" }

![The Max size list: none, 32, 64, 128, 256, 512, 1024, 2048 and more](../../assets/screenshots/assets/import-maxsize.png){ width="345" }

An image shows its channels and mip levels over the preview, and every setting of the table above. A file that has never been imported has no `.wimp`, says so, and writes one when you apply a change:

![The Inspector for weft-mark.png: "No .wimp file yet: these are the defaults", then sRGB colour, Normal map, Compression, Max size, Mip chain, Group, Mip bias, Channels, Keep alpha coverage and Alpha cutoff](../../assets/screenshots/assets/import-texture.png){ width="345" }

**The dot on a card** says where the file stands, as `AssetImporter.StatusOf` reports it: green is up to date, a different colour means it changed or was never imported, and hovering it says what to do.

![The tooltip of a card: Lantern.glb, its type, size, date and path, and "Imported: the imported copy is up to date."](../../assets/screenshots/assets/status-tooltip.png){ width="760" }

![A texture that was never imported has a grey dot on its card](../../assets/screenshots/assets/status-dot-not-imported.png){ width="330" }

**Try it: cap a model's textures at 256 pixels.**

1. Select `models/Lantern.glb` in the Assets panel.
2. Set *Max size* to `256` and press *Apply and re-import*.
3. Look at `models/Lantern.glb.wimp` (it is next to the model; the Assets panel hides it, and the *.wimp as text* line of the form shows it). The setting is now an attribute of `<Import>`, beside the UID the importer gave the model and the list of its sub-assets, which the editor leaves as they were:

   ```xml
   <Import uid="uid://861je1bq0gemm" version="2" maxSize="256" sourceHash="a79458c4…">
     <SubAsset name="texture/image0" uid="uid://11wp8vtyd4s29"/>
     <!-- … -->
   </Import>
   ```
4. In the *Information* below the form, the textures of the model (`texture/image0`, `texture/image1`) are now at most 256 on a side, and `imported/models/Lantern.glb.wmdl` is smaller.
5. Put the setting back to *none* (or press *Reset*) and apply again to get the full size.

The cooked form of a texture is covered by `TextureCookerTests` (the form of each kind of texture and what stays, determinism, the cache name, the packed levels of every format: offsets, alignment, tail layout, a file with compressed blocks; a GPU form the device cannot sample, a damaged level, a truncated file and a fuzz of a cooked file), `CookedTexturePackTests` (the pack and its cache) and `CookedTexturesAreGpuFormTests` (on a device).
