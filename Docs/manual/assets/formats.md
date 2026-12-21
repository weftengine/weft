# File formats

Every file the engine makes or reads that is not a format everyone already knows has its own extension, and that extension starts with `w`: `.wscn`, `.wmdl`, `.wpak`… There is one deliberate exception: the visual shader is `.vshd`, the name people who write shaders expect (`FormatNameTests` states the exception, so that no other extension slips past the rule). This page is the reference for all of
them: what each holds, how it is laid out, which version it is and which versions a reader takes, and whether the engine reads it today. The formats everyone knows keep their names: `.luau`, `.slang`, `.rml`,
`.rcss`, `.glb`, `.gltf`, `.png`, `.jpg`, `.ktx2`, `.hdr`, `.ogg`, `.wav`, `.flac`, `.mp3`, `.ttf`, `.otf` and `.xsd`.

Two kinds of format exist, and the engine keeps them apart:

- **XML formats** are what people and tools write and read: scenes, prefabs, manifests, import settings, and the formats planned below. They are UTF-8 text, they have an embedded `.xsd` where the engine reads
  them today, and a version control system shows and merges them as text. XML is the only authored format: there is no other text format in the engine.
- **Binary formats** are what the engine makes for itself: imported models and shaders, packs, and cooked XML. Every one starts with a four-letter magic (the extension in capitals, `WXMB` for cooked XML), is little-endian, and is
  never edited by hand; it is made again from its source.

**Status** says whether the engine reads the format now. *Implemented* means the code reads and writes it as described here (this page was written from the code). *Planned: not read by the engine yet* is a
design: the layout may still change when the format is built, and nothing in the engine opens such a file. A game or a tool must not depend on a planned format.

## The table

| Extension | Holds | Form | Magic | Status |
| --- | --- | --- | --- | --- |
| [`.wscn`](#wscn-scene) | a scene: entities, components, prefab instances | XML; cooked XML in packs | `WXMB` when cooked | implemented |
| [`.wprf`](#wprf-prefab) | a prefab | XML; cooked XML in packs | `WXMB` when cooked | implemented |
| [`.wimp`](#wimp-import-settings) | the import settings, the UID, the hash and the sub-asset UIDs of the source file it sits beside | XML | none | implemented (version 2) |
| [`.wgam`](#wgam-game-manifest) | a game's manifest (`game.wgam`) | XML | none | implemented |
| [`.wmod`](#wmod-package-manifest) | a package's or mod's manifest (`mod.wmod`) | XML | none | implemented |
| [`.wpak`](#wpak-pack) | a pack: a game's files, compressed and optionally encrypted | binary, own layout | `WPAK`, or a hash of the key | implemented |
| [`.wmdl`](#wmdl-model) | an imported model: its parts, materials and geometry; its textures are `.wtex` files beside it | binary, common container | `WMDL` | implemented (version 4) |
| [`.wshd`](#wshd-shader) | a compiled shader module | binary, own layout | `WSHD` | implemented (version 1); on the common container planned |
| [cooked XML](#cooked-xml-wxmb) | any XML document of a cooked pack, as a tree | binary, own layout | `WXMB` | implemented |
| [`.ktx2`](#ktx2-textures) | a texture made by other tools (a standard KTX 2 file): a source that is imported into a `.wtex` | binary, Khronos format | the KTX 2 identifier (`«KTX 20»`) | implemented, as a source |
| [`.wtex`](#wtex-texture) | a texture, in a portable form and in a GPU form | binary, common container | `WTEX` | implemented (version 1); image import writes the portable form, a cooked game holds the GPU form |
| [`.wsnd`](#wsnd-sound) | an imported sound: length, loop points, loudness and the sound itself | binary, common container | `WSND` | implemented (version 1) |
| [`.wmat`](#wmat-material) | a material and its parameters | XML; cooked XML in packs | `WXMB` when cooked | implemented |
| [`.wdat`](#wdat-data-record) | one typed data record, referenced by an asset reference | XML; cooked XML in packs | `WXMB` when cooked | implemented |
| [`.wcur`](#wcur-curve) | a curve of one number over time: keys, tangents, interpolation and wrap modes | XML; cooked XML in packs | `WXMB` when cooked | implemented |
| [`.wloc`](#wloc-string-table) | the strings of one language: ids, texts, plural forms and notes | XML; cooked XML in packs | `WXMB` when cooked | implemented |
| [`.wfnt`](#wfnt-font-family) | a font family: a name, faces by weight and style, and the fallbacks for missing characters | XML; cooked XML in packs | `WXMB` when cooked | implemented |
| [`.wphy`](#wphy-physics-material) | a physics material: friction, restitution, density and a surface name | XML; cooked XML in packs | `WXMB` when cooked | implemented |
| [`.wsfx`](#wsfx-sound-events) | a sound event: weighted clips, volume and pitch ranges, a bus, a 3D range, a cooldown and a voice limit | XML; cooked XML in packs | `WXMB` when cooked | implemented |
| [`.vshd`](#vshd-and-wagh-node-graphs) | a visual shader: a node graph of material nodes that compiles to Slang (the one extension without the `w` prefix) | XML; cooked XML in packs | `WXMB` when cooked | implemented |
| [`.wagh`](#vshd-and-wagh-node-graphs) | an animation graph: a node graph of animation nodes (clips, blends, state machines) that gives a pose | XML; cooked XML in packs | `WXMB` when cooked | implemented |
| [`.wcol`](#wcol-collision-shapes) | cooked collision shapes of a model | binary, common container | `WCOL` | planned |
| [`.wanm`](#wanm-animation-clip) | an animation clip | binary, common container | `WANM` | planned |
| [`.wfx`](#wfx-particle-effect) | a particle effect | XML | none | planned |
| [`.wnav`](#wnav-navigation-mesh) | navigation mesh tiles | binary, common container | `WNAV` | planned |
| [`.wter`](#wter-terrain) | terrain: an XML header and binary tile blocks | mixed | to be decided | planned |
| [`.wsky`](#wsky-sky-and-environment) | a sky and its environment | XML | none | planned |
| [`.wpp`](#wpp-post-process-volume) | a post-process volume | XML | none | planned |
| [`.wsav`](#wsav-save-slot) | a save slot | XML | none | planned |
| [`.wwld`](#wwld-world) | a world made of streamed scene cells | XML | none | planned |
| [`.wbak`](#wbak-baked-lighting) | baked lighting: lightmaps and probe volumes | binary, common container | `WBAK` | planned |

Files that are not assets and are not in this table: `imported/index.xml` and `imported/assets.xml` ([below](#files-that-belong-to-no-asset)), the player's `user://settings.xml`
([Settings](../settings/index.md)), the definitions in a package's `data/*.xml` with their `schemas/*.xsd` ([Definitions and schemas](defs.md)), and the cache of compiled shaders under the user's folder (a
private file, `WSHC2`, which nothing else reads).

**The table is the source of truth.** The extensions, the magics, the root elements and the versions of the formats the engine reads are one table in the code (`AssetFormats` in `Weft.Content`, see [Asset identity](assets.md#kinds-of-files)), and the importers, the hot reload, the editor, the packer and the readers go by it. A format that is *planned* below has no row until the code that reads it lands.

## Conventions

- **Little-endian**, everywhere. A magic is written as the four ASCII letters in this order: `WPAK` is the bytes `57 50 41 4B`. Tables below write offsets from the start of the file.
- **String** (in the formats that are not a container; in the `META` of a container format it is a `u32` length and then the UTF-8 bytes, which must be valid UTF-8): the length in bytes as a 7-bit encoded integer (one byte for under 128, as .NET's `BinaryWriter` writes it), then the UTF-8 bytes. **Vector** is its
  `float32` components in turn (`Vector3` is 12 bytes), a **matrix** is 16 `float32` in row-major order (`M11`, `M12`… `M44`), and a **bool** is one byte.
- **UID**: `uid://` and 13 characters of lower-case Crockford base32, `uid://[0-9a-hjkmnp-tv-z]{13}` ([Asset identity](assets.md)). A UID is 64 random bits and never zero.
- **XML documents** are UTF-8 (a byte order mark is allowed). Where a format has a `version` attribute, a reader refuses a version **newer** than the one it knows, and says so; a binary format says what
  it takes in its own section, because some take only the version they were written with. A file that is wrong is a `ContentException` (or a `FormatException` for a scene or a prefab) that names the file and,
  for XML, the line.
- **Names do not convert.** A file that still has an extension these formats had before this naming is not read as any of them; see [File names](paths-and-files.md#file-names).

## Sidecars and artifacts

One pattern holds for everything that is *imported* from a file made by other tools:

```text
models/car.glb                       the source: kept, edited in the tool that made it
models/car.glb.wimp                  the sidecar: XML, kept in version control, holds the UID and the import settings
imported/models/car.glb.wmdl         the artifact: binary, made by --import, never edited
```

- The **source** stays where it is and is what artists work on. Nothing in a game needs it once it is imported and cooked.
- The **sidecar** is the source's path plus `.wimp`. It is small, it is XML, and it belongs in version control: the identity (UID) and the settings of an asset are decisions, and a diff of them makes sense. It is
  made on the first import ([Asset import](import.md#settings)).
- The **artifact** is in the `imported/` folder at the root of the game or the package, at the path of the source with the extension of the artifact added: `imported/<source path>.<extension>`
  (`imported/textures/ground.png.wtex`, `imported/lit.slang.wshd`). There is **no suffix** to tell it from the source (nothing like a `_c`): the folder and the extension are enough. The artifact is a cache, so
  it is made again from the source and the sidecar whenever its key changes ([Asset import](import.md#when-something-is-imported-again)); a game decides for itself whether it keeps it in version control.
- An import may make **more than one file**. A model's textures are files of their own, *sub-assets* of the model: `imported/<source path>/<n>.wtex` (`imported/models/car.glb/0.wtex`, `1.wtex`…), in a
  folder that has the name of the source, next to the artifact `imported/models/car.glb.wmdl`. Each has a UID of its own in the sidecar (`<SubAsset name="texture/albedo" uid="…"/>`), minted once and kept by name,
  and the same UID in the header of its file; the index lists the files with the artifact, and moving, replacing or deleting the model moves, replaces or deletes them ([Asset import](import.md#what-it-makes)).
- A **pack holds the same bytes** as the folder. `--pack --cooked` puts each artifact at its path in the pack and leaves out the source and the sidecar ([Packs](../packages/packs.md)); the UID list `imported/assets.xml` goes along, so a
  UID still names its asset. The exceptions are documents: a scene, a prefab and the definitions of the base packages are stored as [cooked XML](#cooked-xml-wxmb) at the path of their source.
- **Models** are imported to a binary `.wmdl` and one `.wtex` for each of their textures. There is no authored XML model format: the source of a model is a glTF file, and a model that is described in XML instead is only an idea (see [wmdl](#wmdl-model)).
- Authored documents (a scene, a prefab, the planned XML formats) are their own source: they have no sidecar and no artifact, and their UID is the `uid` attribute of the root element.

## Formats the engine reads today

### wscn: scene

**Purpose.** The entities of a world with their components, as an XML document. The editor saves and opens them, a game's entry scene is one, scripts and tools make and read them. Details and the C# and Luau API:
[Scenes](../scenes/scenes.md).

**Layout.** The root is `<Scene>`; the schema is `scene.xsd` (embedded in `Weft.Ecs`).

| Part | Meaning |
| --- | --- |
| `<Scene version uid>` | `version` is required by the schema: 1, or 2 when the scene holds a prefab instance. `uid` is the file's identity, optional (text made by `SaveScene` has none; a saved file has one). |
| `<Components>` | optional; the components that scripts defined, each `<Component name>` with `<Field name kind [assetType]>` children. Components of the engine and the game are not listed. |
| `<Entity id name [prefab]>` | an entity, any number. `id` is its number in the file (from 1). Its children are its components (an element named after the component, one attribute per field, empty for a tag) and its child entities (more `<Entity>`). |
| `<Entity prefab="path\|uid">` | an instance of a [prefab](#wprf-prefab): it holds only what the instance changes: component elements (changes to the root), `<Entity>` children (added below the root) and `<Override entity name remove>` elements (changes to any other entity of the instance). |

```xml
<?xml version="1.0" encoding="utf-8"?>
<Scene version="1">
  <Components>
    <Component name="Ticker">
      <Field name="count" kind="Int32"/>
      <Field name="look" kind="AssetRef" assetType="model"/>
    </Component>
  </Components>
  <Entity id="1" name="ground">
    <Transform Position="0 -0.5 0" Rotation="0 0 0 1" Scale="1 1 1"/>
    <ModelRenderer Model="res://models/ground.glb|uid://8c1q0w3e5r7ty"/>
    <Entity id="2" name="crate">
      <Transform Position="1.25 0 0" Rotation="0 0 0 1" Scale="1 1 1"/>
      <Ticker count="3"/>
    </Entity>
  </Entity>
  <Entity id="3" name="camera"><Transform Position="0 2 -6" Rotation="0 0 0 1" Scale="1 1 1"/><MainCamera/></Entity>
</Scene>
```

Field text is the same in every culture: `true`/`false`, decimal integers, the shortest text that reads back as the same float, vectors and quaternions as numbers separated by spaces, an `Entity` field as an `id` of the
file (`2/3` inside an instance), an `AssetRef` as `path|uid://…` ([Field text](../scenes/scenes.md#field-text)). Loading is forgiving (an unknown component or attribute is logged and skipped); what is an error is a document that is not
XML, a root other than `<Scene>`, and a version newer than the engine's.

**Versioning.** The writer produces version 1, and version 2 for a scene that holds a prefab instance, so that an engine that does not know instances refuses the file instead of loading them empty. The reader accepts
1 and 2 and refuses a larger number; a `version` attribute that is missing is accepted although the schema requires it. A new version is made when a change would make an older engine load a file wrongly.

**In a pack.** `--pack --cooked` stores the scene as [cooked XML](#cooked-xml-wxmb) at the same path; every reader takes both forms ([Cooked scenes](../scenes/scenes.md#cooked-scenes)).

**Status.** Implemented. Owning page: [Scenes](../scenes/scenes.md).

### wprf: prefab

**Purpose.** A piece of a scene that is made again and again: one entity with everything below it, saved as XML. A scene or another prefab holds an instance as one element that names the prefab and says only what it changes.
Details: [Prefabs](../scenes/prefabs.md).

**Layout.** The root is `<Prefab>`; the schema is `prefab.xsd` (embedded in `Weft.Ecs`). The entity elements and the field text are those of a [scene](#wscn-scene).

| Part | Meaning |
| --- | --- |
| `<Prefab version uid nextId>` | `version` is required by the schema (1). `uid` is the file's identity. `nextId` is the id the next new entity takes: above every id in the file, never lowered. |
| `<Components>` | optional, as in a scene. |
| `<Entity id name>` | **exactly one**, the root; everything else is below it. Unlike a scene's, an `id` does not change when the file is saved: scenes that instance the prefab name its entities by id. |
| `<Entity prefab="…">`, `<Override …>` | a nested prefab instance, as in a scene. |

```xml
<?xml version="1.0" encoding="utf-8"?>
<Prefab version="1" uid="uid://7h2k4m6p8q0rs" nextId="4">
  <Entity id="1" name="Lamp">
    <Transform Position="0 0 0" Rotation="0 0 0 1" Scale="1 1 1"/>
    <Entity id="2" name="Bulb">
      <Transform Position="0 1.8 0" Rotation="0 0 0 1" Scale="1 1 1"/>
      <Light Color="1 0.9 0.7" Intensity="80" Range="12" InnerCone="0" OuterCone="0" Kind="1"/>
    </Entity>
    <Entity id="3" name="Base"><Transform Position="0 0 0" Rotation="0 0 0 1" Scale="1 1 1"/></Entity>
  </Entity>
</Prefab>
```

**Versioning.** The version is 1. The reader refuses a larger number and accepts a missing `version`; a `nextId` that is missing or not above every id is worked out again, with a warning. A file with no root entity or with two
is an error.

**In a pack.** Stored as [cooked XML](#cooked-xml-wxmb) at the same path by `--pack --cooked` ([Cooked builds](../scenes/prefabs.md#cooked-builds)).

**Status.** Implemented. Owning page: [Prefabs](../scenes/prefabs.md).

### wmat: material

**Purpose.** A material, or an instance of one: the shader template, typed parameters, texture asset references, a few switches, and a `parent` it overrides. A material says only what it sets, so a child lists
only what it changes. The document is read and merged by `MaterialAsset` in `Weft.Content` (`Materials/`); the renderer does not use it yet (it draws the materials of a model as they are in its `.wmdl`), and a model
import does not write `.wmat` files yet.

**Layout.** The root is `<Material>`; the schema is `material.xsd` (embedded in `Weft.Content`). The order of the children is free.

| Part | Meaning |
| --- | --- |
| `<Material version uid>` | `version` is 1. `uid` is the file's identity: the import adds it, and it stays when the file moves. |
| `shader` | the shader template, a `.slang` module, as an [asset reference](assets.md). Required unless there is a `parent`, which then supplies it. |
| `parent` | another `.wmat` as an asset reference: this material starts as a copy of it and changes what it names. |
| `alphaMode`, `alphaCutoff`, `doubleSided` | `opaque` (the default), `mask` or `blend`; the alpha under which a `mask` pixel is not drawn, 0 to 1 (0.5 by default); and whether both faces of a triangle are drawn (false by default). Left out, a child has its parent's. |
| `<Float name value>` | a number. |
| `<Vec2 …>`, `<Vec3 …>`, `<Vec4 …>` | two, three or four numbers separated by spaces. |
| `<Color …>` | a linear color: red green blue, and alpha (1 when left out). |
| `<Int …>`, `<Bool …>` | a whole number (32 bits), `true` or `false`. |
| `<Texture name ref>` | a texture the shader samples: an image (`.png`, `.jpg`), `.ktx2` or `.wtex`, as an asset reference. |

A name starts with a letter or `_` and has up to 64 letters, digits and `_`. It is the name the shader declares; the engine does not check it against the shader. A parameter name is used once, a texture name is
used once, and a parameter and a texture may share a name. The names that mirror what a model's material has today are `baseColor` (color), `metallic`, `roughness`, `normalScale` and `occlusionStrength` (floats), `emissive` (a `Vec3`) and `unlit` (a bool), with the textures `baseColor`, `metallicRoughness`, `normal`, `occlusion` and `emissive`.

```xml
<Material version="1" uid="uid://4k2m9x7q1w3ze" shader="res://shaders/lit.slang" parent="res://materials/base.wmat" alphaMode="mask" alphaCutoff="0.35" doubleSided="true">
  <Color name="baseColor" value="0.8 0.2 0.1 1"/>
  <Float name="roughness" value="0.4"/>
  <Float name="metallic" value="0"/>
  <Vec2 name="uvScale" value="2 2"/>
  <Vec3 name="emissive" value="0 0.5 1"/>
  <Vec4 name="tint" value="1 1 1 0.5"/>
  <Int name="layers" value="3"/>
  <Bool name="receiveShadows" value="false"/>
  <Texture name="baseColor" ref="res://textures/brick.png"/>
  <Texture name="normal" ref="res://textures/brick_n.ktx2|uid://4k2m9x7q1w3zf"/>
</Material>
```

**Parents.** `MaterialAsset.Resolve(assets, path)` lays the chain over itself, from the top parent down: a parameter or texture of the same name is replaced where it stands, a new one is added after, and a switch the
child leaves out is its parent's. The result (`ResolvedMaterial`) has a value for everything and lists the files it was made from. A child cannot change the type of a parameter (a `Float` that a parent defines
cannot be a `Vec3` below it). A parent is found by its path, or by its UID when the file moved. The chain is refused when a parent does not exist or is not a valid material, when it comes back to a material it has
been through (a cycle, named with the paths), or when it is more than 8 parents deep.

**Moving files.** Every attribute whose whole text is an asset reference is found and rewritten when its file is renamed or moved ([Asset identity](assets.md#renaming-and-moving-assets-for-tools)): the `parent`, the `shader` and each
`<Texture ref>`. A UID in a reference is never changed.

**Limits.** A document is at most 1 MiB, has at most 256 parameters (of all types together) and 64 textures, and its names are at most 64 characters. The reader refuses anything else the schema does not describe, a
number that is not finite or too large for a float, and a document with no shader and no parent.

**In a pack.** Stored as [cooked XML](#cooked-xml-wxmb) at the same path by `--pack --cooked`; `MaterialAsset.Load` and `Parse` read both forms.

**Status.** Implemented (version 1). Related page: [Rendering](../../engine/graphics/rendering.md).

### wdat: data record

**Purpose.** One typed record that other assets and scripts refer to with an asset reference: an enemy's stats, a recipe, a level's settings. The root element is the name of the record's **type**, and the document is
checked against the schema that declares that type, one of the `schemas/*.xsd` of the packages that load ([Definitions and schemas](defs.md)). It differs from a [definition](defs.md): definitions are merged tables with an
`id` that mods patch, a `.wdat` is one asset with a UID, found by path or by UID, and is not merged with anything. A script loads one with [`assets:load_data`](assets.md#from-luau). The reader is `DataAsset` in `Weft.Content`
(`Data/`).

**Layout.** XML; the root element is the type's name. This is the one authored format whose root is not always the same, so its row in the table has no root element and no embedded schema (`RootVaries`): the schemas
are the packages'. `version` and `uid` on the root belong to the document and the type's schema is not asked to declare them. Everything else is the type's: its attributes, child elements, defaults and
restrictions. The schema is any schema the engine reads ([Definitions and schemas](defs.md#schemas)).

```xml
<!-- res://packages/core/schemas/enemy.xsd -->
<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
  <xs:element name="Enemy">
    <xs:complexType>
      <xs:sequence>
        <xs:element name="Drop" minOccurs="0" maxOccurs="unbounded">
          <xs:complexType>
            <xs:attribute name="item" type="xs:string" use="required"/>
            <xs:attribute name="chance" type="xs:float" default="1"/>
            <xs:attribute name="icon" type="xs:assetref"/>
          </xs:complexType>
        </xs:element>
      </xs:sequence>
      <xs:attribute name="name" type="xs:string" use="required"/>
      <xs:attribute name="health" type="xs:int" default="10"/>
      <xs:attribute name="spawn" type="xs:vector3"/>
      <xs:attribute name="portrait" type="xs:assetref"/>
    </xs:complexType>
  </xs:element>
</xs:schema>
```

```xml
<!-- res://packages/core/data/goblin.wdat -->
<Enemy version="1" uid="uid://4k2m9x7q1w3ze" name="Goblin" health="30" spawn="0 1 0" portrait="res://ui/goblin.png">
  <Drop item="coin" chance="0.5" icon="res://ui/coin.png"/>
  <Drop item="rusty sword"/>
</Enemy>
```

| Part | Meaning |
| --- | --- |
| `<Type version uid>` | `version` is 1 (a missing one is accepted, a larger one refused). `uid` is the file's identity: the import adds it, and it stays when the file moves. Neither is in the record. |
| the type | a global element of a schema, named like the root. A root that no schema declares is refused (there is no "any record"): the error names the type. The type must be a record (a complex type with attributes and elements); a type that is one value (`<xs:element name="Gold" type="xs:int"/>`) or one list is refused. |
| `xs:assetref` | the engine's own schema type for an [asset reference](assets.md) (`vector3` is the other one): a path, a `uid://…` or `path|uid://…`. Anything else is a mistake in the file, with its line. It reads as the text of the reference. |

**What is checked, and what becomes a table.** The record is what the schemas make of the document: `SchemaSet.Decode`, as for definitions (numbers, booleans, text, `vector3`, lists for what may repeat, nested
records, the defaults of what the file leaves out). Any error in it (a wrong type, a missing required attribute, an element the type does not have, a value outside an enumeration or a facet) refuses the whole document with the
file, the line and the path inside the record (`Enemy.Drop[2].chance`); warnings are ignored. `uid` and `version` are taken off the root before the schema looks at it, so a type may not have attributes of those names.
`DataAsset.Value` is the record; in a script it is a table ([`assets:load_data`](assets.md#from-luau)).

**Moving files.** The references in a data asset are found and rewritten, as in every authored document, when a file they name moves ([Asset identity](assets.md#renaming-and-moving-assets-for-tools)): every
**attribute** whose whole text is an asset reference, whatever the schema calls it (the `portrait` and `icon` above), and a data asset that moves keeps its UID. The text of an element
(`<Cry>res://audio/goblin.ogg</Cry>`) is *not* rewritten: it is reported in the move's warnings, like the paths in `game.wgam`. Write references as attributes. The
reference rewrite does not know which attributes are `xs:assetref`; it reads every attribute that looks like a reference and names the moved file, so a value that merely looks like a path is rewritten too.

**Limits.** A document is at most 1 MiB, has at most 10 000 elements and is nested at most 16 deep (what a script's table holds); a text that is not well-formed, a `DOCTYPE`, damaged cooked bytes and a pattern that
takes too long to check are errors of the document (`ContentException`), not crashes. A big collection of records is not one `.wdat`: it is many, or a [definition](defs.md) file.

**In a pack.** Stored as [cooked XML](#cooked-xml-wxmb) at the same path by `--pack --cooked`; `DataAsset.Load` and `Parse` read both forms, and the schema check runs on a cooked document as on text. The schemas stay in the
packages; a data asset is checked each time it is loaded. A changed `.wdat` is a changed [document](../running/hot-reload.md) for the host; a changed schema reloads the definitions, and the next `load_data` is checked
against the new one.

**Status.** Implemented (version 1). Related page: [Definitions and schemas](defs.md).

### wcur: curve

**Purpose.** A curve of one number over time: keys with a time, a value, an in and an out tangent and the interpolation of the segment that leaves them, and what the curve does before its first key and after its last.
A script loads one with [`assets:load_curve`](assets.md#from-luau) and reads it with `curve:evaluate(t)`, or gives it to [`tween`](../scripting/tweens.md#a-curve-as-the-easing) as the easing; a game uses it for a falloff, a damage
curve, a spawn rate. A colour is three curves, one for each channel. The evaluator is `Curve` in `Weft.Core` (`Numerics/`), the document `CurveAsset` in `Weft.Content` (`Curves/`).

**Layout.** The root is `<Curve>`, with one `<Key>` for each point, in the order of time; the schema is `curve.xsd` (embedded in `Weft.Content`).

| Part | Meaning |
| --- | --- |
| `<Curve version uid>` | `version` is 1 (a missing one is accepted, a larger one refused). `uid` is the file's identity: the import adds it, and it stays when the file moves. |
| `preWrap`, `postWrap` | what the curve does before the first key and after the last: `clamp` (the default: the end value for ever), `loop` or `pingpong`. |
| `<Key time value>` | a point: where it is on the time axis and the value there. Both are required, finite and fit a 32-bit float. At least one key, at most 4096. |
| `in`, `out` | the slope (value per unit of time) the curve arrives at the key with and leaves it with. 0 when left out. Only a `cubic` segment reads them. |
| `interpolation` | how the segment from this key to the **next** is interpolated: `constant`, `linear` (the default) or `cubic`. The last key's is not used. |

```xml
<Curve version="1" uid="uid://4k2m9x7q1w3ze" postWrap="loop">
  <Key time="0" value="0" out="2" interpolation="cubic"/>
  <Key time="0.5" value="1" interpolation="cubic"/>
  <Key time="1" value="0"/>
</Curve>
```

The times strictly increase: a key at the time of the one before it, or earlier, is refused with its line, and so is a number that is NaN, infinite or too large for a float.

**What a curve is.** Between key `a` and the next key `b`, with `dt = b.time - a.time` and `s = (t - a.time) / dt` (0 to 1):

| `a`'s interpolation | Value |
| --- | --- |
| `constant` | `a.value`: a step. At `b.time` the value is `b`'s (the curve is continuous from the right). |
| `linear` | `a.value + (b.value - a.value) * s` |
| `cubic` | the cubic Hermite spline `h00 a.value + h10 dt a.out + h01 b.value + h11 dt b.in`, with `h00 = 2s³ - 3s² + 1`, `h10 = s³ - 2s² + s`, `h01 = -2s³ + 3s²` and `h11 = s³ - s²`. With both tangents 0 it is the smoothstep `3s² - 2s³`; with the slope of a line as both tangents it is that line. It may overshoot the values of its keys. |

At a key's time the value is that key's, exactly. For a time outside the first and last keys the wrap mode decides, on the span from the first key to the last: `clamp` keeps the end value, `loop` repeats the span
(`first + mod(t - first, span)`) and `pingpong` goes along it and back (a triangle wave of period `2 span` that turns at the last key, so it never jumps). A loop does not make its ends meet: a last key
whose value is not the first's leaves a jump at the seam, so give both the same value to get a smooth loop. A curve of one key is that value everywhere.

**Determinism and range.** The evaluator is plain arithmetic in `double` (`+ - * /` and `Math.Floor`, which IEEE defines exactly), with no library function, so every machine gives the same bits. The result is always a
finite number inside the range of a `float`, for any input: a NaN time is taken as the first key's time, an infinite time is the end it goes towards (it does not wrap), and a huge or negative time is wrapped as
well as the precision allows and stays inside the span.

**Moving files.** A curve has no references, so moving it changes only its path: it keeps its UID, and the references to it (a `.wdat` attribute, a scene field) are rewritten ([Asset identity](assets.md#renaming-and-moving-assets-for-tools)).

**Limits.** A document is at most 1 MiB and has at most 4096 keys. The reader refuses anything else the schema does not describe, a time that does not increase, a number that is not finite or too large for a float, a
`DOCTYPE` and damaged cooked bytes (`ContentException`).

**In a pack.** Stored as [cooked XML](#cooked-xml-wxmb) at the same path by `--pack --cooked`; `CurveAsset.Load` and `Parse` read both forms. A changed `.wcur` is a changed [document](../running/hot-reload.md) for the host; a script that
wants the new curve calls `assets:load_curve` again.

**Status.** Implemented (version 1). Related page: [Tweens](../scripting/tweens.md).

### wloc: string table

**Purpose.** The strings of one language: each text has an id (the key a game asks for), and may have a form for each plural category of the language and a note for the translator. A game has one table
for each language it ships, and its packages may each add tables: the tables of one language are merged in the order the packages load. The document is `StringTable` in `Weft.Content` (`Localization/`), the merge and
the lookup are `StringTables`. Choosing the language of the player, choosing a plural form for a number and filling the placeholders in belong to the code that shows text (the `tr()` of the scripts and of the
UI documents, planned); this page is the data they will read.

**Layout.** The root is `<Strings>` with the language in `lang`; below it are `<String>` entries (one text) and `<Plural>` entries (a `<Form>` for each category); the schema is `loc.xsd` (embedded in `Weft.Content`).

| Part | Meaning |
| --- | --- |
| `<Strings version uid lang>` | `version` is 1 (a missing one is accepted, a larger one refused). `uid` is the file's identity: the import adds it, and it stays when the file moves. `lang` is required (below). |
| `<String id note>text</String>` | an entry with one text. The text is the content of the element. `note` is for the translator: where the text is shown, what a placeholder is. |
| `<Plural id note>` | an entry with a text for each plural category the language uses: one `<Form category="…">text</Form>` for each. |
| `<Form category>` | `category` is one of CLDR's `zero`, `one`, `two`, `few`, `many`, `other`. Each at most once; **`other` is required** (it is what a language with one form uses, and what a lookup without a number gives). |

```xml
<Strings version="1" uid="uid://4k2m9x7q1w3ze" lang="fr">
  <String id="menu.play" note="The button of the main menu.">Jouer</String>
  <String id="menu.quit">Quitter</String>
  <Plural id="inventory.coins" note="{count} is the number of coins the player holds.">
    <Form category="one">{count} pièce</Form>
    <Form category="other">{count} pièces</Form>
  </Plural>
  <String id="hud.braces">Utilise {{ et }} pour une accolade, {player}.</String>
</Strings>
```

**Language.** `lang` is a BCP 47 tag in its canonical form, limited to what a game needs: a language in lower case (`fr`, `fil`), then optionally a script with a capital (`Hans`) and a region in capitals or three digits
(`CA`, `419`): `pt-BR`, `zh-Hans`, `zh-Hans-CN`, `es-419`. Variants, extensions, the underscore (`pt_BR`) and other cases (`EN`, `pt-br`) are refused. A tag is a *kind of* the one without its last part (`pt-BR` is a kind
of `pt`), which is what the fallback below uses.

**Ids.** An id is 1 to 128 characters: letters, digits and `_ . : / -`, starting with a letter, a digit or an underscore (`menu.play`, `quest/12:title`). It is ASCII so that it is the same in every tool and a
key in every script, and it is case-sensitive. An id is used once in a table, across `<String>` and `<Plural>` together; the second is refused with both lines.

**Text.** At most 8192 characters; the note at most 1024. Control characters other than a line break and a tab are refused (so are the characters XML cannot hold and a half of a surrogate pair), also in a cooked
document, which no XML parser checked. White space at either end of a text is not kept (the reader trims it, like all the XML of the engine); inside it is kept, line breaks included. An empty element is the empty text.

**Placeholders.** `{name}` is a place the game fills in (`name` is a letter or an underscore, then letters, digits and underscores, at most 64 characters). `{{` and `}}` are a brace that is text. The braces must balance:
an opening brace that is not closed, a closing brace that was not opened, `{}` and `{some thing}` are refused, with the entry and the line. The table stores the text as it is written, braces included. In a plural entry
**every form uses the same placeholders** (the same names, in any order and any number of times): a form that differs is refused and the message lists both sets. The code that shows a plural entry can then fill any
form with the same values, and a tool can check a translation against the original. A form cannot drop `{count}` to say "a coin"; leave the form out and `other` stands for it.

**Plural categories.** The table stores the forms; which category a number is in is the rule of the language (CLDR), and is not decided here. `StringEntry.Form(category)` gives the form of that category, or `other` when the
entry has none for it, and `StringEntry.Text` is the `other` form. A language that uses one form writes only `other`.

**Merging.** `StringTables` collects the tables of the packages, in the order they load (dependencies first: [Packages](../packages/packages.md#finding-solving-and-mounting)): `StringTables.Load(files, packages)` reads each
package's `.wloc` files (the files of one package in the order of their paths) and adds them; `Add(source, table)` adds one. For each language the tables merge by id: **a later table's entry replaces an earlier
one's, whole** (its forms and its note too), and the other ids stay, so a patch package or a mod holds only the strings it changes. What was replaced is reported: `Overrides` lists each id with the package that lost it and the package that
won, the log has a line for each id at the debug level and one for each table at the information level ("`patch` replaces 2 strings of en"). A table that cannot be read is left out, named in `Problems` and in the log as a warning;
it does not stop the others. Tables of other languages never merge (`pt` and `pt-BR` are two languages; the fallback joins them at lookup).

**Lookup and fallback.** `Get(language, id)` (and `Find`, and `Get(language, id, category)` for a plural form) tries, in order: the language asked for, the language it is a kind of and so on up (`zh-Hans-CN`, `zh-Hans`, `zh`),
then the game's default language and its base. The default language is the one given to `StringTables` (the game's manifest does not name one yet, so it is `en`). An underscore in the tag counts as a hyphen (`pt_BR`, as a
system writes it) and case does not matter. A language that has no table, or an id no language of the chain has, gives null.

**Moving files.** A string table has no references, so moving it changes only its path: it keeps its UID, and the references to it (a `.wdat` attribute, a scene field) are rewritten ([Asset identity](assets.md#renaming-and-moving-assets-for-tools)).

**Limits.** A document is at most 8 MiB and has at most 50,000 entries. The reader refuses anything else the schema does not describe, an id used twice, a plural entry without `other` or with the same category twice,
unbalanced braces, forms with different placeholders, control characters, a `DOCTYPE` and damaged cooked bytes (`ContentException`, with the path and the line).

**In a pack.** Stored as [cooked XML](#cooked-xml-wxmb) at the same path by `--pack --cooked`; `StringTable.Load` and `Parse` read both forms. A changed `.wloc` is a changed [document](../running/hot-reload.md) for the host. A
script reads one table with [`assets:load_strings`](assets.md#from-luau), which returns the ids and their texts (the `other` form of a plural entry) of that file alone.

**Status.** Implemented (version 1): the document, the merge and the fallback. Not yet: the player's language, `tr()` and plural selection.

### wfnt: font family

**Purpose.** A font family for the [user interface](../ui/index.md#fonts): the name documents write in `font-family`, one font file for each weight and style it has, and the fonts to look in for a character that the faces do not
have (the arrows, a CJK character, an emoji). The font files are asset references, so a family follows its fonts when they are renamed or moved. The document is `FontFamilyAsset` in `Weft.Content` (`Fonts/`), what a
loader needs from it is `FontFamilies.Resolve`, and `ui:load_font_family` in `Weft.UI` loads it.

**Layout.** The root is `<FontFamily>` with the family's `name`; below it are `<Face>` elements (one to four) and then `<Fallback>` elements (up to sixteen); the schema is `font.xsd` (embedded in `Weft.Content`).

| Part | Meaning |
| --- | --- |
| `<FontFamily version uid name>` | `version` is 1 (a missing one is accepted, a larger one refused). `uid` is the file's identity: the import adds it, and it stays when the file moves. `name` is required: the name in `font-family`. |
| `<Face file weight style>` | one font file. `file` is an [asset reference](assets.md) to a `.ttf` or an `.otf`. `weight` is `regular` (the default) or `bold`; `style` is `normal` (the default) or `italic`. A weight and a style have one face. |
| `<Fallback ref>` | a place to look for a character the faces do not have: a `.wfnt` (another family: all its faces, then its own fallbacks) or one `.ttf` or `.otf`. They are tried in the order written. |

```xml
<FontFamily version="1" uid="uid://4k2m9x7q1w3ze" name="Game Sans">
  <Face file="res://fonts/GameSans-Regular.ttf"/>
  <Face file="res://fonts/GameSans-Bold.ttf" weight="bold"/>
  <Face file="res://fonts/GameSans-Italic.ttf" style="italic"/>
  <Fallback ref="res://fonts/cjk.wfnt"/>
  <Fallback ref="res://fonts/Emoji.otf"/>
</FontFamily>
```

**Name.** 1 to 64 characters: letters and digits of any script, and spaces, underscores, dots, plus signs and hyphens, not starting or ending with a space. Nothing that would end a value in a style sheet
(quotes, commas, semicolons, braces) or is a control character. A name with a space is written in quotes in RCSS (`font-family: "Game Sans"`).

**Weights and styles.** Two weights and two styles, because those are what the UI chooses between (`font-weight: bold`, `font-style: italic`): a family has at most four faces, regular, bold, italic and bold italic.
Numeric weights (a light, a black) are not in version 1: the UI does not select by them yet, so a document that said `weight="300"` would be loading a face that nothing could ask for. They will come with a new version
and the UI that uses them. No size is stored: a document sets `font-size`, and a face is not tied to one (the file holds outlines).

**Fallbacks.** A fallback is another family or a font file; a family brings all its faces, then its own fallbacks. The chain is flattened in order and each font file appears once, so a family that two others
both list is loaded once. Resolving refuses what cannot work (`FontFamilies.Resolve`, with the path of the family that has the problem): a reference that leads to no file, a fallback that is not a family or a font, **a
cycle** (a family that is its own fallback, directly or through others: the message lists the circle, and a cycle is found by the UID as well as by the path), a chain **deeper than 4 families** below the one that is
asked for, and a plan of **more than 64 font files**.

**Moving files.** The `file` and `ref` attributes are references like any other: renaming a font file (or a family listed as a fallback) rewrites them ([Asset identity](assets.md#renaming-and-moving-assets-for-tools)), and
a reference that carries a UID follows the file if it moved without a rewrite. A family file that moves keeps its UID.

**Limits.** A document is at most 64 KB. The reader refuses anything else the schema does not describe, a face that is not a `.ttf` or `.otf`, two faces for one weight and style, more than four faces or
sixteen fallbacks, a name the rules above refuse (also in a cooked document), a `DOCTYPE` and damaged cooked bytes (`ContentException`, with the path and the line).

**In a pack.** Stored as [cooked XML](#cooked-xml-wxmb) at the same path by `--pack --cooked`; `FontFamilyAsset.Load` and `Parse` read both forms. A changed `.wfnt` is a changed [document](../running/hot-reload.md) for the host.
`ui:load_font_family(reference)` loads the family into the UI ([Fonts](../ui/index.md#fonts)).

**Status.** Implemented (version 1). The default size of the first plan is not in the format (see above); numeric weights wait for the UI to select by them.

### wimp: import settings

**Purpose.** The sidecar of a source file: `car.glb.wimp` sits beside `car.glb`, holds the asset's UID, remembers what the importer made of it, and changes how it is imported. See [Sidecars and artifacts](#sidecars-and-artifacts).

**Layout.** The root is `<Import>`; the schema is `import.xsd` (embedded in `Weft.Content`). Every attribute is optional; the order of the child elements is free. The editor edits the attributes below in a [form](../editor/editor.md#import-settings), as text edits that leave the rest of the file as it is.

| Attribute | For | Meaning |
| --- | --- | --- |
| `version` (1) | any asset | the version of this format: 2. A sidecar without it is version 1 |
| `uid` | any asset | the identity of the asset; written by the first import, never changed by hand. It is not part of the import key: minting or changing it imports nothing again. |
| `sourceHash` | any asset | the SHA-256 of the source file as the last import read it, 64 lower-case hexadecimal digits; written by the importer, not part of the key |
| `srgb` (true) | images | colour maps are sRGB; normal maps, roughness and masks are linear |
| `normalMap` (false) | images | the image is a normal map: linear, and encoded for accuracy |
| `group` (`world`) | images, KTX 2 | `world`, `character`, `ui`, `effects` or `lightmap`; written into the `.wtex`. Writing it at all makes a cooked game GPU-cook the standalone image (`ui`: RGBA8); an image without it stays portable |
| `lodBias` (0) | images, KTX 2 | -8 to 8; written into the `.wtex` |
| `channels` (`rgba`) | images, KTX 2 | `rgba` or `r` (a mask: linear, and not together with `normalMap`); written into the `.wtex` |
| `alphaCoverage` (false), `alphaCutoff` (0.5) | images, KTX 2 | the alpha is a coverage the mips keep, against the cutoff (0 to 1); written into the `.wtex`, nothing reads it yet |
| `compression` (`uastc`) | images, textures of models | `uastc` or `none` (8-bit RGBA); a `.ktx2` keeps its own payload |
| `maxSize` (`none`) | images, textures of models | the longest side an image keeps, in pixels: `none`, or a power of two from 32 to 16384; a bigger image is made smaller before its mips are built, keeping its aspect ratio. Not for a `.ktx2`. Written out, `none` also keeps the size against the game's default ([`<ImportDefaults>`](../packages/game-manifest.md)) |
| `rdo` (false) | images, textures of models | optimize the UASTC blocks for the rate: files a few percent smaller, an import more than twice as slow; a normal map never uses it. Written out, `false` also keeps it off against the game's default ([`<ImportDefaults>`](../packages/game-manifest.md)) |
| `mips` (true) | images | build the mip chain |
| `optimize` (true) | models | merge duplicate vertices and reorder for the GPU's vertex cache |
| `preload` (`source`) | sounds | `source` keeps the sound file as it is in the artifact; `pcm` decodes it when it is imported and keeps 16-bit samples |
| `stream` (false) | sounds | the game decodes the sound as it plays; not with `preload="pcm"` |
| `loopStart`, `loopEnd` | sounds | the loop of the sound in frames (whole numbers), from `loopStart` (0 if left out) to the frame before `loopEnd` (the length if left out): replaces the loop the sound file declares |

| Element | For | Meaning | Used by the engine |
| --- | --- | --- | --- |
| `<Variant>` with `<Define name [value]>` children | shaders | one more version of the shader to compile | yes |
| `<SubAsset name uid/>` (up to 4096) | models | a file the import makes from the asset (`material/paint`, `texture/albedo`) and the UID it was given; minted once per name, written by the importer, kept by name through every import | yes: the model importer asks for one per material and texture; the textures are written as `.wtex` files with their UID, and the materials' UIDs are in the model's slots (no `.wmat` is written yet) |
| `<MaterialRemap slot ref/>` | models | use the material asset `ref` (a path relative to `res://`, a virtual path or a `uid://`, a `.wmat`) for the model's material slot `slot` (the glTF material's name, or its index when it has none) | written into the model's `META` (a path and the file's UID as it is at import); not applied to the material yet |
| `<Socket name node position rotation/>` | models | a named attachment point on a node of the model (empty `node` is the root); `position` is `x y z` (default `0 0 0`), `rotation` a quaternion `x y z w` (default `0 0 0 1`) | written into the model's `META` |
| `<Clip name loop start end/>` | animation | a named part of the source's animation, `start`/`end` in seconds | kept, not read by anything |
| `<Lod screenSize reduction/>` | models | a level of detail: from this share of the screen's height, this share of the triangles taken away | kept, not read by anything |
| `<Collision kind [maxHulls] [resolution] [maxVerticesPerHull]/>` | models | the collision shape made at import: `kind` is `none`, `box`, `convex_hull`, `decomposed` or `mesh` (the older `shape="convex"` spelling is read too); `maxHulls` 1 to 1024 (default 16), `resolution` 10000 to 64000000 (default 100000) and `maxVerticesPerHull` 4 to 1024 (default 64) shape a hull and a decomposition ([Collision shapes](import.md#collision-shapes)) | yes: the model importer bakes it into the model's `COLL` block |

```xml
<Import version="2" uid="uid://4k2m9x7q1w3ze" sourceHash="9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08" srgb="false">
  <SubAsset name="material/paint" uid="uid://0123456789abc"/>
  <MaterialRemap slot="paint" ref="materials/paint.wmat"/>
  <Socket name="hand" node="arm.R" position="0 0.1 0" rotation="0 0 0 1"/>
  <Clip name="walk" loop="true" start="0" end="1.5"/>
  <Collision kind="decomposed" maxHulls="8"/>
</Import>
```

```xml
<Import>
  <Variant><Define name="SHADOWS"/><Define name="QUALITY" value="3"/></Variant>
</Import>
```

**Versioning.** The reader accepts version 1 (no `version` attribute) and 2, and refuses a larger number ("written by a newer engine"). The next import of an asset rewrites its sidecar as version 2, in the same file: the
engine edits the text (the root's attributes and the `<SubAsset>` elements), so comments, layout, quotes, line endings and every element it does not use stay character for character; there is no command and no other
migration. The settings, minus the attributes and elements the importer writes (`uid`, `version`, `sourceHash`, `<SubAsset>`), are part of the import key, whose version is `AssetImporter.ImporterVersion` (6): when the
importer changes what it writes, that number goes up and every artifact is made again.

**Limits.** A sidecar over 1 Mi characters, with more than 4096 sub-assets, a repeated UID or name, a UID that is not one, or an unknown element or attribute is refused with a message that names the file.

**Status.** Implemented (version 2): `uid`, `sourceHash`, `<SubAsset>`, `<Variant>`, the settings, `<MaterialRemap>` and `<Socket>` are written or read by the engine (the last two go into the model file; applying a remap is the material
asset's step); `<Collision>` is baked into the model file; `<Clip>` and `<Lod>` are validated and preserved and have no reader yet. Owning page: [Asset import](import.md#settings); the UID: [Asset identity](assets.md#where-a-uid-lives).

### wgam: game manifest

**Purpose.** What a game is called, who made it, which version it is, where the player's files go, its Steam app id and what its window looks like. It is the file `game.wgam` at the root of a game folder.
Details: [The game manifest](../packages/game-manifest.md).

**Layout.** The root is `<Game>`; the schema is `game.xsd` (embedded in `Weft.Content`).

| Part | Meaning |
| --- | --- |
| `<Game name organization version [executable identifier userFolder steamAppId description copyright]>` | `name`, `organization` and `version` (`major.minor.patch`) are required |
| `<EntryScene path/>` | the scene loaded before the packages' scripts run |
| `<Icon path/>` | a square PNG, 256 pixels or more |
| `<Window width height fullscreen resizable/>` | the window the game opens with |

```xml
<Game name="Fixture Game" organization="Weft" version="1.0.0" executable="FixtureGame" identifier="org.weft.fixturegame">
  <EntryScene path="scenes/main.wscn"/>
  <Icon path="icon.png"/>
  <Window width="1280" height="720" fullscreen="false" resizable="true"/>
</Game>
```

**Versioning.** The file has no format version: the schema is the format, and a change that adds an optional attribute or element is compatible. The `version` attribute is the *game's* version, which the `gameVersion`
ranges of mods are checked against. A `game.wgam` that does not match the schema, or breaks a rule it cannot say (a path with `..`, an icon that is not square), is an error of the game: it does not start.

**Status.** Implemented. Owning page: [The game manifest](../packages/game-manifest.md).

### wmod: package manifest

**Purpose.** What a package is (the base game's, or a mod's), what it needs and what it brings. It is the file `mod.wmod` at the root of a package folder, of a `.zip`, or of a Workshop folder. Details:
[Packages and mods](../packages/packages.md).

**Layout.** The root is `<Mod>`; the schema is `mod.xsd` (embedded in `Weft.Content`).

| Part | Meaning |
| --- | --- |
| `<Mod id version [name author description apiVersion gameVersion]>` | `id` (lowercase letters, digits, `_`, up to 64) is the name of the package's folder; `version` is `major.minor.patch`; `apiVersion` (default 1) is the package API it was written for; `gameVersion` is a version range (default any) |
| `<Dependency id [version]/>` | a package that must be there, and a version range of it |
| `<Script path/>` | a `.luau` file run when the package loads, in the order written |
| `<Content path/>`, `<Schema path/>` | a folder of definitions (`.xml`), a folder of schemas (`.xsd`) |

```xml
<Mod id="bigger_crates" name="Bigger Crates" version="1.2.0" author="Ada" apiVersion="1" gameVersion="&gt;=1.0 &lt;3">
  <Dependency id="base_game" version="^1.0"/>
  <Script path="main.luau"/>
  <Content path="data"/>
  <Schema path="schemas"/>
</Mod>
```

**Versioning.** The file has no format version. `apiVersion` is the version of the *package API* (what a script and a definition can rely on), not of this format: a package that needs a newer one than the engine
has does not load, with a reason the game can show. A manifest is never cooked: it stays text so that players and tools can open it.

**Status.** Implemented. Owning page: [Packages and mods](../packages/packages.md).

### wpak: pack

**Purpose.** A game's files in one file or a few: each zstd-compressed when that pays, optionally sealed with AES-256-GCM, with an index of paths. A shipped game's `res://` is its packs. Details, the key and what
encryption does and does not do: [Packs](../packages/packs.md).

**Layout.** One *part* is a file; a pack bigger than its limit goes on in `name_001.wpak`, `name_002.wpak`… (up to 1000 parts; a file is never split). Each part:

| Offset | Size | Field |
| --- | --- | --- |
| 0 | 4 | magic: `WPAK` without a key; with a key the first four bytes of `SHA-256("Weft pack magic" + key)` (changed if that is `WPAK` or 0), so that an encrypted pack has no signature |
| 4 | 4 | format version (`u32`): 1 |
| 8 | 4 | flags: 1 = the index is sealed, 2 = another part follows |
| 12 | 4 | zero |
| 16 | 8 | offset of the index |
| 24 | 8 | stored length of the index |
| 32 | 8 | raw length of the index |
| 40 | 4 | number of files in this part |
| 44 | 4 | zero |
| 48 | 32 | random salt of the part |
| 80 | … | the files' data, each aligned to 16 bytes, then the index |

The **index** is zstd-compressed (level 19) and, with a key, sealed. Raw, it is a `u32` count and, per file: the path (a string), `u8` flags (1 = compressed with zstd, 2 = sealed, 4 = removed: the path is taken away from
the packs below this one, and has no data), `i64` offset, `i64` stored length, `i64` raw length and 16 bytes (the start of the SHA-256 of the raw file). A file is compressed when it has 64 bytes or more and that saves at
least 10%; compression comes first and encryption after. A **sealed** blob is `nonce (12) | tag (16) | ciphertext` (AES-256-GCM), with the file's path as associated data so that it cannot be moved to another path; the key
of a part is `HKDF-SHA256(pack key, salt)`. A later part overrides an earlier one, and a patch pack mounted over a base replaces, adds and removes.

**Versioning.** The version is 1 and the reader takes exactly that: any other number is refused with the version it found. A change of layout makes a new number.

**Planned.** A later version of the index may add a dependency table per file (which other files an asset needs), so that a loader can read what a scene needs before it asks for it. Nothing reads or writes it yet.

**Status.** Implemented. Owning page: [Packs](../packages/packs.md).

### wmdl: model

**Purpose.** A glTF model after import (`ModelData`): ready to load without a glTF parser or any image decoding. Everything small is in one `META` block (the name, the bounds, the textures by UID, the materials with
their parameters, the meshes, the nodes, the lights, the sockets and the kind of the collision shape); the vertices and the indices of each mesh are blocks of their own, compressed with meshoptimizer's lossless codecs (the geometry comes back
bit for bit); a collision shape made of points (hulls or triangles) is one more block, `COLL`; and the pixels are **not in the file**: each texture is a [`.wtex`](#wtex-texture) sub-asset beside it. It is made by `--import` as `imported/<path>.wmdl` ([Asset import](import.md#what-it-makes));
`ContentLoader` loads it, and its textures, in place of the glTF.

**Layout (format version 4).** `WmdlFile` in `Weft.Content`, on the [common container](#the-common-binary-container): magic `WMDL`, format version 4 (version 3, which has no collision shape, is read too: as a model with none). The header's UID is the model's (the sidecar's), and its import hash the
import key's. The blocks are `META`, then for each mesh in order a block of vertices and a block of indices, then `COLL` when the collision shape needs one, **exactly** these:

| Block | Holds | Codec | Alignment |
| --- | --- | --- | --- |
| `META` | everything below | none | 8 bytes |
| `V000`, `V001`… | the vertices of mesh 0, 1…: `Vertex` of 56 bytes (position, normal, tangent with the handedness in `w`, two sets of texture coordinates) | meshoptimizer vertex codec, stride 56; none when the mesh has no vertices | 16 bytes |
| `I000`, `I001`… | the indices of the mesh as `u32` | meshoptimizer index codec, stride 4, when the mesh is a triangle list (a count that is a multiple of 3 and not 0); none otherwise (a strip, a fan, an empty mesh) | 16 bytes |
| `COLL` | only for a collision shape of `convex_hull`, `decomposed` or `mesh`: the points of the hulls one after another (`Vector3` of three `f32`), or the mesh's vertices (`Vector3`) and then its indices (`u32`); the counts are in `META` | zstd (none when zstd would not make it smaller) | 16 bytes |

The kind of a geometry block is a letter and the number of the mesh in three hexadecimal digits (`V0FF`: mesh 255), since a kind has room for four characters. A model has **at most 2047 meshes**: each takes two blocks and a
container has at most 4096 with `META`; a model with more fails its own import (the run goes on with the other assets) with a message that says to merge its primitives. Geometry blocks are aligned to 16 bytes, not 4096: they are compressed and decoded whole,
so nothing can map them, and 4096 bytes of padding for each of the two blocks of every mesh would be the size of the model. As in any container the index codec may start a triangle at another of its corners (the same
triangle, the same winding), so the indices a reader gets are what the codec's decoder gives back, as they were for every version of the file.

`META` is a stream of fields, little-endian, with strings as a `u32` length and UTF-8; a count is a `u32`. A *texture reference* in a material is a byte (0 absent, 1 present) and then the texture index (`i32`), the UV set
(`i32`, 0 or 1: the vertex has two sets, `TEXCOORD_0` and `TEXCOORD_1`), offset and scale (`Vector2` each) and rotation (`f32`).

| Part | Fields |
| --- | --- |
| Header | flags (`u32`, 0), name (string), bounds minimum and maximum (two `Vector3`) |
| Textures | count (at most 4096); per texture: name (string, the glTF image's name), UID (`u64`) of its `.wtex` sub-asset (0 for none) |
| Materials | count (at most 4096); per material: **slot**: UID (`u64`) of the material sub-asset (`material/<name>` in the sidecar; 0 for none) and the **remap** (string: an [asset reference](assets.md), `res://materials/paint.wmat\|uid://…`, a path, or a UID; empty for none); **parameters**: name, base colour factor (`Vector4`), base colour texture reference, metallic factor, roughness factor (`f32`), metallic-roughness texture, normal texture, normal scale, occlusion texture, occlusion strength, emissive factor (`Vector3`), emissive texture, alpha mode (`u8`), alpha cutoff (`f32`), double-sided (bool), unlit (bool); then the **layers** of the glTF extensions ([Materials](../graphics/materials.md#the-gltf-layers)), in this order: clearcoat factor (`f32`), clearcoat texture, clearcoat roughness factor, clearcoat roughness texture, clearcoat normal texture, clearcoat normal scale; sheen colour factor (`Vector3`), sheen colour texture, sheen roughness factor, sheen roughness texture; specular factor, specular texture, specular colour factor (`Vector3`), specular colour texture, index of refraction (`f32`); anisotropy strength, anisotropy rotation (`f32`), anisotropy texture |
| Meshes | count (at most 2047); per mesh: name, material index (`i32`, -1 for none), bounds (two `Vector3`), vertex count (`u32`), index count (`u32`) |
| Nodes | count; per node: mesh index (`i32`), world matrix |
| Lights | count; per light: name, kind (`u8`), colour (`Vector3`), intensity, range, inner cone, outer cone (`f32`), position, direction (`Vector3`) |
| Sockets | count (at most 1024); per socket: name, node name (the sidecar's: empty is the root), position (`Vector3`), rotation (quaternion: four `f32`, x y z w) |
| Collision (version 4) | kind (`u8`: 0 none, 1 box, 2 convex hull, 3 decomposed, 4 mesh); then for a box its center and half extents (two `Vector3`); for a convex hull (one) or a decomposed shape (1 to 1024) the number of hulls (`u32`) and the number of points of each (`u32`, 4 to 1024), which the `COLL` block holds; for a mesh its vertex count and index count (two `u32`, a multiple of 3 indices), which `COLL` holds |

**Decisions.**

- **The collision shape is in the model's space, made at import.** `ModelCollision.Bake` takes every mesh of the model once for each node that places it, applies the node's matrix (turning the triangles round for a node that mirrors),
  merges identical positions and drops degenerate triangles; a box is the bounds of that, a convex hull is V-HACD's QuickHull of its points, a decomposition is V-HACD's, and a mesh is the welded triangles. `COLL`'s counts are in `META` so that a reader allocates nothing
  before the block's size matches them, and the block follows the same expansion limit as geometry. The numbers must be finite, the hulls convex-hull sized (4 to 1024 points), the indices inside the vertices. A version 3 file has no collision field.
- **A mesh has one submesh.** A glTF primitive is a mesh of its own with one material, as `ModelData` has always held it; "submeshes" sharing a vertex buffer would be a change of `ModelData` and of the renderer, not of this file.
- **Nodes are the meshes as the scene places them.** The glTF node hierarchy is flattened by the importer into one world matrix for each mesh instance, and names of nodes are not kept: a socket names the node it
  hangs on by the sidecar's text, which nothing resolves yet. The sidecar's `<Lod>` and `<Clip>` elements are not in the file (nothing reads them), so there is no table of levels of detail.
- **A material slot is its parameters and a pointer.** The parameters are the glTF material as the renderer reads it today. The slot's UID is the sidecar's `material/<name>` sub-asset, which the `.wmat` extraction that
  follows will fill; the remap is the sidecar's `<MaterialRemap slot ref/>` for the glTF material of that name (or of that index when it has no name), resolved at import to a path and the UID the file at that path has then.
  Applying a remap, taking the `.wmat` instead of the parameters, is the material asset's step: a loader gives the parameters either way. A slot name the model does not have is a warning in the log.
- **Textures are sub-assets, one for each glTF texture** that a material uses (an image, a sampler and a colour space: a texture two materials share is one file, stored once). `imported/<path>/<n>.wtex` is texture *n* of
  the model, the portable form of [wtex](#wtex-texture): UASTC, or RGBA8 for `compression="none"` and for a texture under 4 pixels, with the sampler of the glTF in its `META` and `Srgb` in its flags (the loader reads
  both from there). A normal map takes the encoder settings that keep normals accurate. A model finds a texture by its path in the model's folder, and when the file is not there by the UID it lists for it.
- **UIDs are stable.** The UID of a texture is minted by the first import and kept in the sidecar by name; importing again writes the same UIDs, in the sidecar, in the model's `META` and in the header of each file,
  and the same bytes (the encoder is deterministic). Headers carry the UID of their asset and the first 16 bytes of the import key; the importer writes the files before it knows the asset's UID (a first import mints it with the sidecar) and the import key (which hashes
  the sidecar as it will be), so it fills the headers in (`BinaryAsset.Stamp`) once it has them. The sub-asset UIDs are known from the start, and are in the files as they are written. A name the sidecar has lost (the sidecar was deleted) keeps the
  UID its texture file has; the UIDs of materials, which no file carries yet, are minted again.
- **Several files, all or none.** The files of an import are written sidecar first (so that no file carries a UID that the sidecar does not list), then the textures, the model last; before a file is replaced a copy of it
  is kept beside it, and if one write fails the files written before it are put back as they were (and new ones deleted), so that, while the process lives, a model is not left with textures that are not the ones it was
  made with. A process that dies in the middle can leave a model with textures of another import: every file of one import has the same import hash in its header, and `ContentLoader.LoadModel` compares each texture's
  with the model's and refuses a mismatch ("import the model again"); the key (which the sidecar does not change) makes the next run import again unless the interrupted import was a forced one, which the UIDs in the headers
  against the sidecar's catch. Everything that can fail on its own (reading the glTF, encoding a texture, editing the sidecar) happens before the first file is written.

**Hostile input.** The container's checks, and on top of them: every count of `META` is bounded by its limit and by the bytes that are left (an entry takes at least a known number of bytes), so no count makes the
reader allocate for more entries than the file has bytes to hold; a string must be UTF-8 and fit in what is left; `META` must end where its last field does; the blocks must be exactly the ones the meshes ask for, in order, with the codec and the size
that the vertex and index counts imply (checked against the block table before anything is decoded); the geometry may not be more than 512 MiB together (`MaxGeometryBytes`: reading a model allocates about that much
and copies each block once), and a block over 1 MiB may not decode to more than 32 times what it stores (`MaxExpansion`; the vertex codec can make 600 times of a block of one vertex over and over, a real mesh makes under 2, and
the writer refuses a model that the reader would refuse); a material index of a mesh, a texture index of a material, the set of texture coordinates of a texture reference (0 or 1) and a mesh index of a node must point at something the
model has; an enumeration (alpha mode, light kind) must be one this engine knows; each number of a material's layers must be a number within the range its glTF extension gives (a clearcoat or sheen weight or roughness, a specular factor and an anisotropy strength from 0 to 1, a colour from 0 up, an index of refraction of exactly 0, which is `KHR_materials_ior`'s special value, or from 1 to 1000, a rotation within a turn; every other number of a file, in the materials, the bounds, the matrices, the lights, the sockets and the vertices, must be finite: a NaN or an infinity is refused when the file is read and when it is written), so that a damaged file cannot put a NaN in front of a shader (the loader keeps the glTF's values in these ranges, and the writer refuses a material outside them); and, when the geometry is read, no index may point past the vertices of its mesh (a GPU reads whatever an index says). The checksum
of a block is verified every time it is read. Anything wrong is a `ContentException` that names the file.

**Dump.** `--dump` writes the container's block table, then `META`: `name`, `bounds`, `textures` with `texture <n> = <name>, <uid>`, `materials` (`material <n> = <name>, <uid>, …`, a line each (`material <n> clearcoat = …`, `sheen`, `specular`, `anisotropy`) for a layer the material has, and `material <n> remap = …` for a remapped
slot), `meshes` with `mesh <n> = <name>, material <m>, <v> vertices in V000, <i> indices in I000, bounds …`, `nodes`, `lights` and `sockets`. A `META` that does not read says `invalid = ` and why; the table of blocks is still there.

**Versioning.** The format version is 3 and the reader takes exactly that. Version 3 added the materials' layers (clearcoat, sheen, specular, index of refraction, anisotropy: the end of each material's fields above) and the second set of texture coordinates of the vertex (56 bytes instead of 48). A file of version 2, or of version 1 (the layout before the container: its first bytes read as a container
with format version 0), is told to be imported again; there is no reader of either, so no way to keep one working. Importing is cheap to repeat, and the model importer's fingerprint changed with the version, so `--import` does it by itself. A file of a newer version is refused with "update the engine".

**Status.** Implemented (version 3). Owning page: [Asset import](import.md#what-it-makes).

### wshd: shader

**Purpose.** A Slang shader module compiled ahead of time, so that a shipped game never loads the compiler: `imported/<path>.wshd`. One file serves Vulkan and Metal. See
[Compiled ahead of time](../../engine/graphics/graphics.md#compiled-ahead-of-time-shaderbundle) and [Asset import](import.md#shaders).

**Layout (format version 1).** `ShaderBundle`. A single stream, strings and `i32` counts as in `wmdl`.

| Part | Fields |
| --- | --- |
| Header | magic `WSHD` (`u32`), format version (`i32`, 1), shader ABI (`i32`, 2), module name (string), variant count |
| Per variant | the variant's name (its defines sorted by name as `A=1;B=2`; empty for the default one), the reflection (the compiler's description of the shader's parameters and entry points, as text), the compiler's warnings (string), the number of code blobs |
| Per code blob | backend (`u8`: 1 SPIR-V, 2 Metal shading language source, 3 DXIL, reserved: nothing writes it), entry point name (string), length (`i32`) and the code |

A reader takes the code of the backend it runs on and skips the others. The reflection is that of the first backend written (SPIR-V).

**Versioning.** Two numbers. The *format version* (1) is the layout above; the *shader ABI* (2) is what compiled code assumes about the engine (the bindless descriptor layout and the push constants every pipeline
shares), and goes up whenever that changes. A reader takes exactly its own number of each: a bundle of another ABI is refused with "import it again", not left to crash the driver. (A cache of compiled shaders
under the user's folder is a separate private file, `WSHC2`; it is not a format of the engine's content.)

**Planned.** The bundle on the common container: one block per target (SPIR-V, Metal) and one for the reflection, a bumped format version, and a dumper for `--dump`.

**Status.** Implemented. Owning pages: [Asset import](import.md#shaders), [Graphics](../../engine/graphics/graphics.md#compiled-ahead-of-time-shaderbundle).

### Cooked XML (WXMB)

**Purpose.** The tree of any XML document in a binary encoding, so that a shipped game parses no text for its scenes, prefabs, definitions and UID list. `--pack --cooked` stores such a document in place of its source,
at the same path. It is not typed by the reflection registry: it holds the `XmlNode` tree, so it does not depend on which components the engine had when the file was cooked. A tree is read back as it was written.
See [Cooked XML](import.md#cooked-xml).

**Layout (version 1).** `XmlBinary`. Little-endian; a *varint* is an unsigned 32-bit LEB128 (7 bits per byte).

| Part | Fields |
| --- | --- |
| Header, 16 bytes | magic `WXMB` (`u32`), version (`u16`, 1), flags (`u16`, none defined: 0), string count (`u32`), element count (`u32`) |
| Strings | per string: byte length (varint), UTF-8 bytes; in the order the writer first used them; string 0 is the empty string |
| Elements | in document order, root first: name (varint, a string index), line (varint), attribute count (varint), per attribute: name and value (varint string indexes), text (varint string index), child count (varint) |

The same tree always gives the same bytes. The origin of an element is not stored: the reader gives every element the path it was asked to read, so an error still names the file and the line. Every count is checked
against the bytes left before the reader makes room for it, and nesting is limited as in the text parser.

**Versioning.** The reader takes every version from 1 up to the one it knows; a file from a newer engine, version 0, or a flag this engine does not know is refused with "cook again". A text XML file can never be mistaken for it: those begin with `<`, a byte order mark or white space, and `XmlFile.Read` tells them apart by the magic.

**Status.** Implemented. Owning page: [Asset import](import.md#cooked-xml).

### ktx2 textures

**Purpose.** A texture made by other tools, in the standard Khronos container. A `.ktx2` in a game is a **source**: it is imported into a [`.wtex`](#wtex-texture) (`imported/<path>.ktx2.wtex`) with its payload as it
is, and the game loads that. The engine itself writes no `.ktx2` artifact any more, and a [`.wmdl`](#wmdl-model) embeds no texture: a model's textures are `.wtex` sub-assets. A texture is **Basis Universal UASTC** blocks (transcoded at load to BC7, ASTC
4x4 or RGBA8, whichever the GPU samples, with zstd over the levels), and `--dump x.wtex --ktx2 out.ktx2` writes a KTX 2 file from one.

**Layout.** As the KTX 2 specification: an identifier (`«KTX 20»`, then `\r\n\x1A\n`), a header, a level index (the smallest level first in the file), a data format descriptor that says what the bytes are (colour
space included) and the levels. Details of what the importer writes and its settings: [GPU texture compression](import.md#gpu-texture-compression).

**Versioning.** KTX 2 is versioned by Khronos; libktx reads it. The engine's own part is the importer's fingerprint (the encoder settings), which is part of the import key.

**As a source.** The conversion is the *KTX 2 to wtex* rewrap [below](#wtex-texture): UASTC, RGBA8, BC7, BC5, BC4, BC6H and half-float RGBA are accepted; ETC1S, zlib supercompression, 1D textures and the rest are refused, and the
asset's import fails with the reason. What the file does not hold (group, LOD bias, alpha coverage, channels) comes from the `.wimp`: [Settings](import.md#settings).

**Status.** Implemented as a source. Owning page: [Asset import](import.md#ktx-2-files-as-sources).

### wtex: texture

**Purpose.** One container for every texture, in two forms: a **portable** form that import writes (UASTC blocks, transcoded at load as today) and a **GPU** form that export writes (blocks the GPU samples directly,
so there is no transcoding at load).

Why not stay with KTX 2: it already gives a level index with the smallest level first, per-level zstd, key/value data, the colour space in the descriptor, and it can hold BC7, BC5, BC6H and ASTC payloads. What an
own container adds is: the same header, UID, import hash, `--dump` and reader as every other artifact; mips aligned to 4096 bytes (KTX 2 aligns levels to the block size), a **resident tail** (all mips of 64 KiB or less in
one block at the front, so one read gives a usable texture) and typed engine fields instead of key/value strings; and a GPU form that is read without libktx, uploaded straight from the decompressed span into the
staging buffer. The cost is that KTX tools cannot open a `.wtex`; the payload is the same bytes a KTX 2 level holds, so a `.wtex` and a `.ktx2` convert to each other by rewrapping (`--dump x.wtex --ktx2 out.ktx2`).

**Layout.** On the [common container](#the-common-binary-container), magic `WTEX`, format version 1 (`WtexFile` in `Weft.Content`). The header's flags are the texture's flags too, so that a tool that has read only
the first 64 bytes knows whether the file is portable; a file where the two differ is refused.

`META` is 48 bytes, little-endian, the same size in every file of version 1 (a reader refuses any other size):

| Offset | Field | Size | Meaning |
| --- | --- | --- | --- |
| 0 | width | `u32` | of the first level, 1 to 16384 |
| 4 | height | `u32` | of the first level, 1 to 16384 |
| 8 | depth | `u32` | 1 unless the texture is 3D, then 2 to 2048 |
| 12 | layers | `u32` | 1 unless the texture is an array (`Array`), then 1 to 2048 |
| 16 | faces | `u32` | 1, or 6 for a cube map (`Cube`) |
| 20 | mip count | `u32` | 1 to 15, and at most the length of the full chain of the largest of width, height and depth |
| 24 | flags | `u32` | see below |
| 28 | payload | `u8` | 0 `Uastc`, 1 `Rgba8`, 2 `Bc7`, 3 `Bc5`, 4 `Bc4`, 5 `Bc6hU`, 6 `Rgba16f` |
| 29 | texture group | `u8` | 0 `World`, 1 `Character`, 2 `Ui`, 3 `Effects`, 4 `Lightmap`: a quality setting per group |
| 30 | LOD bias | `s8` | how many mip levels the quality setting drops more (positive) or fewer (negative) for this texture |
| 31 | tail mip | `u8` | the first mip level that is in `TAIL`, 0 to mip count minus 1 |
| 32 | alpha cutoff | `f32` | the coverage reference for `AlphaCoverage`, 0 to 1 (0.5 unless the importer says otherwise) |
| 36 | filter | `u8` | 0 nearest, 1 linear |
| 37 | mipmaps | `u8` | 0 or 1: whether the mip levels are sampled |
| 38 | wrap U | `u8` | 0 repeat, 1 mirrored repeat, 2 clamp to edge |
| 39 | wrap V | `u8` | the same |
| 40 | channels | `u8` | 0 `Rgba` (colour and alpha, or a normal), 1 `R` (a mask read from its red channel: a cooked game may keep one channel). Nothing reads it at load; a mask is not `Srgb` and not `NormalMapRG` |
| 41 | reserved | 7 bytes | zero (a reader refuses anything else) |

The sampler fields are hints for a texture used by itself; a model's material slot may override them. Flags (in code `WtexTraits`: an analyzer does not allow a type to be named `…Flags`):

| Bit | Flag | Meaning |
| --- | --- | --- |
| 0 | `Portable` | the file is an import form: a cooked game holds the GPU form of it instead |
| 1 | `Srgb` | the colours are sRGB (the format the GPU samples is an sRGB one) |
| 2 | `NormalMapRG` | a normal map: the first two channels hold the normal |
| 3 | `AlphaCoverage` | the alpha is a coverage that mips keep, against the alpha cutoff |
| 4 | `Premultiplied` | the colour channels are multiplied by alpha |
| 5 | `Hdr` | high dynamic range: set exactly when the payload is `Bc6hU` or `Rgba16f` |
| 6 | `Cube` | set exactly when there are six faces |
| 7 | `Array` | the layers are separate images (without it there is one layer) |

Other combinations are refused: a bit this engine does not know; UASTC without `Portable` (UASTC is only the portable form; the other payloads may be either); `Srgb` for a payload that is not colour (`Bc5`, `Bc4`,
`Bc6hU`, `Rgba16f`) or together with `NormalMapRG`; a mask (`channels` other than `Rgba`) that is `Srgb` or `NormalMapRG`; a cube map that is not square; a 3D texture that is an array or a cube map.

**Levels.** What each payload is, the same bytes a KTX 2 file holds:

| Payload | One block | Vulkan format |
| --- | --- | --- |
| `Uastc` | 4x4 texels in 16 bytes | undefined (`0`): a KTX 2 file says UASTC in its descriptor |
| `Rgba8` | 1 texel in 4 bytes | `R8G8B8A8_UNORM` (37), `_SRGB` (43) |
| `Bc7` | 4x4 in 16 bytes | `BC7_UNORM_BLOCK` (145), `_SRGB_BLOCK` (146) |
| `Bc5` | 4x4 in 16 bytes | `BC5_UNORM_BLOCK` (141) |
| `Bc4` | 4x4 in 8 bytes | `BC4_UNORM_BLOCK` (139) |
| `Bc6hU` | 4x4 in 16 bytes | `BC6H_UFLOAT_BLOCK` (143) |
| `Rgba16f` | 1 texel in 8 bytes | `R16G16B16A16_SFLOAT` (97) |

Level *n* is the texture with width, height and depth halved *n* times (never under 1), and is `ceil(w/bw) * ceil(h/bh) * bytes * depth * layers * faces` bytes: no padding in a row, a level or between its images, which follow
each other layer by layer, then face by face, then slice by slice (as a KTX 2 level does). A reader checks the size of every block against this before it allocates.

**Blocks.** `META`, then `TAIL`, then `MIP<n>` for each level below the tail from the largest of the tail's neighbours down to 0: **exactly** these, in this order, so a file read from its start is progressively usable
(smallest first, as a streamer reads it). A reader refuses a file that has another set of blocks, another order, a codec that is not for pixels (only none and zstd are), flags in a block row, or a block aligned to less
than 4096 bytes.

- `TAIL` holds the levels from the tail mip on, the **smallest first**, one after the other with nothing between them, so that the offset of every level is a multiple of the size of its block (as a buffer offset for an
  upload has to be). A writer puts into the tail every level of 64 KiB or less, and always the last level; so a small texture is only a tail, and a texture of one big level has a tail of that level. A reader takes any tail
  index: the 64 KiB is the writer's rule. The tail is stored as it is (no codec): it is small, read at once, and can be mapped.
- `MIP<n>` holds level *n* (all faces and layers) and is compressed with zstd (level 12 unless the writer is told another, or told 0 for none). The kind has room for one character after `MIP`, so *n* is written as a
  hexadecimal digit: `MIP0` to `MIP9`, `MIPA` to `MIPE` (a texture has at most 15 levels).
- Every block but `META` is aligned to 4096 bytes and holds raw bytes whose CRC-32C is in the table; the CRC is checked every time a level is read.

**Forms.** Import writes the **Portable** form: UASTC, or RGBA8 for `compression="none"` and for textures under 4 pixels (and, later, BC6H or half-float RGBA for HDR). The development runtime, and mods (which are
never cooked), transcode a portable texture at load (`TextureLoader`: the UASTC levels are made into a KTX 2 file in memory and libktx transcodes them to BC7, ASTC 4x4 or RGBA8, whichever the GPU samples; an RGBA8 texture,
and a BC7 one on a GPU with BC, are read as they are).

**Which textures are cooked.** `--pack --cooked` and export rewrite a portable texture to the **GPU form** only when the engine can prove that it is a texture the 3D renderer samples: **a model's texture** (a
sub-asset of an imported model, `imported/<model path>/<n>.wtex`), and **a standalone image whose import settings name a `group`** (`<Import group="world"/>`, or `character`, `effects`, `lightmap`; the
sidecar is what proves it, not the default). **Every other standalone image stays portable in the pack** and loads through libktx exactly as it does in development: the image may be one that the user interface shows, the
interface can only load an image as pixels, and nothing knows which images a document, a script (`set_attribute("src", …)`) or a mod's interface names. So a shipped game and a development run load the same
files the same way, and no setting is needed for the interface. `group="ui"` is the explicit way to say it: the image is cooked to RGBA8, which no GPU needs a format for. The textures that materials name (`.wmat`)
will be the next kind that is proven (nothing loads them yet, and the packer has a place for them in its list of world textures).

The GPU form is made for the **desktop profile** (`TextureCooker`), the form of every target the engine exports for (`linux-x64`, `win-x64`, `osx-arm64`, `osx-x64`: every desktop Vulkan GPU and lavapipe sample BC; the
Metal GPUs of Apple silicon and Intel Macs are documented to as well, but the Metal backend is untested, so BC textures on macOS are **not verified end to end**):

| Portable texture that is proven a world texture | GPU form | `Portable` flag |
|---|---|---|
| UASTC, group `ui` | RGBA8 | cleared |
| UASTC, `normalMap="true"` (two-channel normal map) | BC5 | cleared |
| UASTC, `channels="r"` (a mask) | BC4 | cleared |
| UASTC, anything else (colour, data, anisotropy maps) | BC7 | cleared |
| RGBA8 (`compression="none"`, under 4 pixels) | RGBA8, the pixels as they are | cleared |

A texture that is not 2D (an array, a cube map, a 3D texture: the engine does not load them) is packed as it is, with a warning in the log. Everything else in the file is as it was: the shape, the flags (sRGB, normal map,
alpha coverage), the group, the LOD bias, the sampler, the UID and the import hash. The levels of the GPU form are stored as they are (no zstd per block: the pack compresses the whole file), so that the file is the
same bytes every time and a level is a run of bytes of the file itself. Normal maps flagged `NormalMapRG` transcode to two-channel BC5 (with `forward.slang` reconstructing the Z component from XY in `decodeTangentNormal`), while anisotropy maps stay BC7 so all three channels (XY direction and B strength) are preserved. A `channels="r"` mask that is BC4 samples as `(r, 0, 0, 1)`: in development a GPU with BC samples BC7 of the same image, so a shader that reads the green, blue or alpha of such a
mask sees them only until the game is shipped. A GPU form that the GPU cannot sample (BC7, BC5 or BC4 on a device without BC) is a `ContentException` that names the texture, its form and the `group` setting. Raw BC7 is 8 bits a
texel as raw UASTC is, but UASTC with zstd (and RDO, when the import asked for it) is smaller on disk than raw BC7 by an amount that depends on the image (not measured here); the pack's own compression narrows the difference.

**Reading the GPU form.** `TextureLoader` reads a BC7, BC5, BC4 or RGBA8 file without libktx: the header and the table are checked, every block's CRC is verified, and the texture is a `TextureData` whose levels are *packed*: a
buffer and the offset of each level in it. When no block is compressed (what a cooked game has) the buffer is the file itself and each level's offset is where its block, or its place in the tail, is in the file, so
nothing is copied before the staging buffer; a file with zstd blocks is decoded into one tightly packed buffer instead. The renderer uploads the buffer in one call with a region at each level's offset
(`GraphicsDevice.UploadImage`, which refuses a region that is not inside the data or does not start at a multiple of the bytes of a block of its format; `GpuTextureUpload`). Every offset is a multiple of the bytes of a
block of the format (and of 4), and the levels of the tail are laid out smallest first, each after the one that is smaller, which is what the upload's alignment needs; a file whose levels would not be is read through the
decoded buffer.

**Cache.** Cooking a texture costs a transcode, so the result is kept in `imported/.cooked/<name>.wtex` of the game folder, where `<name>` is the first 16 bytes (32 hexadecimal characters) of the SHA-256 of the portable
file, the profile and the version of the transcoder (`TextureCooker.TranscoderVersion`: the cooker's version, libktx's, and a fingerprint of the table of what each kind of texture becomes, so that changing the table
changes every name): the same texture cooked for the same profile by the same transcoder is read from the file. A cache file is used only when its whole description is what the cooker would write now (the payload, every
flag, the group, channels, sampler and the rest, the UID and the import hash) and its checksums hold; otherwise it is made again. The folder writes a `.gitignore` that ignores everything in it when it is created, so
a game that keeps `imported/` in version control does not keep the cache, and pack paths never hold a name that starts with a dot. The cache is exactly as trusted as the game folder: anyone who can write there can
choose what a cooked game contains. It is never cleaned: an edited texture or a new transcoder leaves the old files, and the folder can be deleted at any time (a later `--clean-cache` option is a possible addition).

**Determinism.** The cooked bytes are the same for the same portable file on the same build of libktx. The libktx build compiles with floating-point contraction off (`-ffp-contract=off`, `/fp:precise`), because the
UASTC to BC7 transcoder breaks ties with float sums that a fused multiply-add rounds differently, so the output is expected to be the same on x86-64, arm64 and with or without FMA; that has not been checked across
architectures here (no per-architecture hash test exists), so a patch pack made on another machine than its base should be verified by comparing the cooked files' hashes.

**KTX 2.** `WtexFile.ToKtx2()` writes the texture as a KTX 2 file and `WtexFile.FromKtx2` and `ReadKtx2` read one; `Weft.Runtime --dump x.wtex --ktx2 out.ktx2` writes the file after the text dump.

- *wtex to KTX 2* (`Ktx2Writer`): the levels are the same bytes, without supercompression, smallest first in the file, each at a multiple of the size of its block, with the Vulkan format of the table above, a type size of 2
  for `Rgba16f` and 1 for the others, `pixelDepth` and `layerCount` 0 when the texture is neither 3D nor an array, and six faces for a cube map. The data format descriptor is the one libktx writes for the format (a
  test compares the bytes), and for UASTC the one its encoder writes for a texture with alpha (the UASTC model, the RGBA channel, the sRGB or linear transfer function, the premultiplied bit; the encoder says RGB for an opaque texture, which a wtex does not remember, and the two transcode the same). What a KTX 2 file does not keep is the engine's own
  fields: the group, LOD bias, alpha cutoff, sampler hints, `NormalMapRG` and `AlphaCoverage`.
- *KTX 2 to wtex*: UASTC (with or without zstd supercompression: libktx inflates it, and the bytes after that are the level), RGBA8, BC7, BC5, BC4, BC6H and half-float RGBA in the formats above; 2D, 3D, cube map and array.
  ETC1S (BasisLZ), zlib, 1D textures, a file that asks for its mips to be generated, and every other Vulkan format are refused. The flags that follow from the file are set: `Portable` for UASTC and RGBA8 (the forms a
  cooked game rewrites), `Srgb` from the Vulkan format (from the transfer function of the descriptor for UASTC), `Premultiplied` from the descriptor, `Hdr`, `Cube` and `Array`; the caller adds the rest, and the group, bias,
  cutoff, channels and sampler (`WtexSettings`). The header and the level index are checked against the limits above and against the sizes of the levels *before* libktx reads the file, so that a hostile file cannot make it inflate
  more than the texture needs.

**Hostile input.** The container's checks (sizes against the length of the file before allocation, blocks in order and not overlapping, a total of at most 4 GiB, a CRC for every block) and, on top of them: every number of
`META` is judged against the limits above before any size is computed from it (no field is trusted: a width of four billion is a refused file, not an allocation), the sizes of the blocks must be exactly the ones the
shape implies (a level over 1 GiB, or levels over 4 GiB together, are refused), and a damaged block is found when its level is read, not when the file is opened. Anything wrong is a `ContentException` that names the file.

**Dump.** `--dump` writes `width`, `height`, `depth`, `layers`, `faces`, `mips`, `payload`, `vk_format`, `form` (`portable` or `gpu`), `flags`, `group`, `lod_bias`, `channels`, `alpha_cutoff`, `sampler`, `tail_mip` and one line per
level (`level 3 = 128x128, 65536 bytes, in TAIL+0`, or in `MIP3`) after the container's block table. A texture whose `META` is not valid says `invalid = ` and why; the table of blocks is still there.

**Versioning.** The format version in the container header; a reader takes the versions it knows (1) and refuses the others, with "Update the engine" for a newer one and "import it again" for an older one.

**Status.** Implemented: the reader, the writer, the conversion to and from KTX 2, the dump, the image import that writes the portable form (a `.png`, `.jpg` or `.ktx2` source: [Asset import](import.md#what-it-makes)), and the
loader (`TextureLoader`, `ContentLoader.LoadTexture`), the cooking of a portable texture to the GPU form (`--pack --cooked` and export, with the cache) including two-channel BC5 normal maps, and the load of the GPU form with a one-buffer upload. Not yet: ASTC as a GPU form, HDR textures. Owning page: [Asset import](import.md#gpu-texture-compression).

### wsnd: sound

**Purpose.** An imported sound: `imported/<path>.wsnd` for an `.ogg`, `.wav`, `.flac` or `.mp3` (`sounds/door.ogg` is imported to `imported/sounds/door.ogg.wsnd`). It says what the import measured and what the
sidecar asked for (the length, the loop points, the loudness, whether to stream), and holds the sound either as the source file was or as decoded samples. The audio system loads a sound through it when there is one
and from the source file when there is not (a game that was never imported, which is a game in development): the same `load_sound` call works in both.

**Layout.** On the [common container](#the-common-binary-container), magic `WSND`, format version 1 (`WsndFile` in `Weft.Content`). The header's flags are the sound's flags too (a file where the two differ is
refused). The file has two blocks, `META` and `DATA`, and no others. `META` is 40 bytes, little-endian, the same size in every file of version 1 (a reader refuses any other size):

| Offset | Field | Size | Meaning |
| --- | --- | --- | --- |
| 0 | sample rate | `u32` | in hertz, 1000 to 384000 |
| 4 | frames | `u32` | the length: a frame is one sample for each channel, 1 to 268 435 456 (2^28, about 1 h 41 min at 44.1 kHz) |
| 8 | loop start | `u32` | with `Loops`: the frame a loop goes back to; otherwise 0 |
| 12 | loop end | `u32` | with `Loops`: the frame **after** the last one of the loop (the end is not played), more than the start and at most the frames; otherwise 0 |
| 16 | loudness | `f32` | the integrated loudness in LUFS, -120 (silence) to +10 |
| 20 | peak | `f32` | the highest absolute sample as a linear amplitude (1 is full scale), 0 to 1 000 000 |
| 24 | flags | `u32` | see below |
| 28 | channels | `u8` | 1 or 2: a source with more is folded down to stereo, as the audio system plays it |
| 29 | payload | `u8` | 0 the source file as it was, 1 decoded 16-bit samples |
| 30 | reserved | 10 bytes | zero (a reader refuses anything else) |

Flags (in code `WsndTraits`):

| Bit | Flag | Meaning |
| --- | --- | --- |
| 0 | `Stream` | decode the sound as it plays (music, long ambience): `load_sound` streams it even when the caller does not ask; only a sound whose payload is the source file can be |
| 1 | `Loops` | the sound has loop points; set exactly when `loop start` and `loop end` are not both 0 |

**`DATA`** holds the payload, stored as it is (no codec: it is already a compressed sound, or samples a streamer can read straight in), aligned to 4096 bytes, with its CRC-32C in the table (checked when it is read):

- *Source file* (payload 0, the default): the bytes of the `.ogg`, `.wav`, `.flac` or `.mp3`, unchanged. The sound is decoded when it is loaded, exactly as a source that was not imported is, by the same decoders, so
  what the import measured is what is heard. 1 byte to 1 GiB.
- *Samples* (payload 1, `preload="pcm"`): 16-bit signed little-endian samples, interleaved, `frames x channels x 2` bytes exactly (a reader refuses any other size). They are the decoder's output (as float) times 32768,
  rounded to the nearest and clamped to the 16-bit range, so a 16-bit WAV comes back sample for sample. Loading needs no decoder; it is for short effects (it is many times the size of an Ogg), and a sound of
  samples cannot have `Stream` (it has no decoder to stream with: `load_sound(path, true)` on one wraps the samples in a WAV header in memory and streams that).

**Loop points.** In frames, from the sidecar's `loopStart` and `loopEnd` when it has either (a missing `loopStart` is 0, a missing `loopEnd` is the length; a loop that is not inside the sound refuses the import), and
otherwise from what the sound file declares itself: the first forward loop of a WAV's `smpl` chunk (WAV says the last frame of the loop and the format here the frame after it, so the end is one more), or the
`LOOPSTART` with `LOOPLENGTH` or `LOOPEND` comments (also written `LOOP_START`…, any case, whole numbers of frames) of an Ogg Vorbis or FLAC file; a start alone ends at the end of the sound. A loop that a file
declares and that is not inside it is left out with a warning in the log: the declaration is a convenience, not a reason to refuse the sound. An MP3 declares none. The audio system keeps the loop on the sound
(`AudioSound.Imported`) but **does not play with it yet**: a looping voice loops the whole sound, as before.

**Loudness.** The integrated loudness of ITU-R BS.1770-4 (what EBU R128 and the streaming services mean by LUFS), measured on what the audio system plays (the decoded float samples, one or two channels, each with
the weight 1): the samples go through the two filters of the standard (the high shelf of the head and the 38 Hz high pass, with the corner frequencies of the standard at every sample rate; under 3.8 kHz the shelf's corner is
moved below the Nyquist frequency), the mean square of each 400 ms block (a block starts every 100 ms; the hop is `rate / 10` frames) is taken, blocks under -70 LUFS are dropped, then blocks more than 10 LU under the
loudness of what is left, and the integrated loudness is that of the blocks that stay. A sound shorter than 400 ms is measured as one block, and silence is -120. It is not the loudness range and not the true
peak. A stereo sine of a peak of 0.1 in both channels reads -20 LUFS, a mono one -23 (a test checks both). It is computed in double precision in a fixed order, so the same sound always measures the same.
Nothing balances sounds by it yet: it is there for the sound events that follow, which set a gain from it.

**Hostile input.** The container's checks and, on top of them: every number of `META` is judged against the limits above before any size is computed from it, the loop must be inside the sound, the flags must agree
with the fields, the size of `DATA` must be what the payload implies (and a source file is at most 1 GiB), and nothing is allocated for a size before it has passed. A damaged payload is found when it is read (its
CRC), not when the file is opened. The decoders only ever see the payload after that, and the audio system stops decoding at the frames `META` says, so a file that lies about its length cannot make it decode more
than that. Importing a source refuses a sound that claims more than 32 channels, has fewer than 1000 or more than 384000 Hz, has no frames, or has more than 2^28 frames; it decodes in chunks and never holds the whole sound as floats. Anything wrong is a
`ContentException` that names the file.

**Dump.** `--dump x.ogg.wsnd` writes `sample_rate`, `channels`, `frames`, `seconds`, `loop` (`441 to 44100` or `none`), `loudness`, `peak`, `stream`, `payload` (`source file` or `pcm16 samples`) and `flags` after the
container's block table. A sound whose `META` is not valid says `invalid = ` and why.

**Versioning.** The format version in the container header; a reader takes the versions it knows (1) and refuses the others, with "Update the engine" for a newer one and "import it again" for an older one. The
importer's fingerprint (`1; wsnd 1; ITU-R BS.1770-4…`) is part of the import key, so changing what it writes makes every sound import again. The header's UID and import hash are left empty, as for models: the UID of a
sound is in its sidecar.

**Status.** Implemented: `AudioImporter` (with the options `preload`, `stream`, `loopStart` and `loopEnd` of the sidecar, see [Asset import](import.md#settings)), the reader, the writer, the dump, and the loading in
`AudioSystem.LoadSound` and `ContentLoader.LoadSound`. Related page: [Audio](../audio/index.md#imported-sounds).

## The common binary container

Every binary artifact the engine makes, apart from packs and cooked XML, shares one container: `.wmdl`, `.wtex`, `.wsnd` and `.wshd`, and the planned `.wanm`, `.wcol`, `.wnav` and `.wbak`. One reader and writer
(`BinaryAsset` and `BinaryAssetWriter` in `Weft.Content`), one place for the UID and the import hash, one `--dump`. **The container is implemented, and [`.wtex`](#wtex-texture) and [`.wmdl`](#wmdl-model) are on it** (`.wshd` is still
version 1 in its own layout, and a version-1 file is not mistaken for a container: see below). The container has no extension and no row in the table of formats: each format on it has its own, and
its magic is the one in the table.

**Header** (64 bytes, little-endian, offsets from the start of the file):

| Offset | Field | Size | Meaning |
| --- | --- | --- | --- |
| 0 | magic | `u32` | four printable ASCII characters: `WMDL`, `WTEX`, `WSND`, `WSHD`… |
| 4 | container version | `u16` | 1 |
| 6 | format version | `u16` | the version of the format inside (of `.wmdl`, of `.wtex`…), at least 1 |
| 8 | flags | `u32` | the format's: the container gives them no meaning |
| 12 | header size | `u32` | 64 |
| 16 | block count | `u32` | 1 to 4096 |
| 20 | block row size | `u32` | 40 |
| 24 | block table offset | `u64` | 64: the table follows the header |
| 32 | UID | `u64` | the asset's UID, copied from the sidecar; 0 = none (the artifact then belongs to a sub-asset that has none, or to a file without a sidecar) |
| 40 | import hash | 16 bytes | the first 16 bytes of the import key: the settings, the source hash and the importer's fingerprint; zero when there is none |
| 56 | header checksum | `u32` | the CRC-32C of bytes 0 to 55 of the header and the whole block table (so of the UID, the import hash, the flags and every row); a reader refuses a file where it does not hold |
| 60 | reserved | 4 bytes | zero (a reader refuses anything else) |

**Block table.** One row of 40 bytes per block, in the order of the file (each block starts at or after the end of the one before, and the first after the table):

| Offset | Field | Size | Meaning |
| --- | --- | --- | --- |
| 0 | kind | `u32` | four printable ASCII characters (`META`, `V000`, `I000`, `MIP3`…); no two blocks have the same |
| 4 | codec | `u8` | 0 none, 1 zstd, 2 meshoptimizer vertex, 3 meshoptimizer index |
| 5 | flags | `u8` | the format's |
| 6 | alignment | `u8` | the block starts at a multiple of two to this power from the start of the file; at most 16 |
| 7 | reserved | `u8` | zero |
| 8 | offset | `u64` | where the stored bytes start |
| 16 | stored size | `u64` | the bytes in the file |
| 24 | raw size | `u64` | the bytes after the codec is undone (the same as the stored size for codec 0) |
| 32 | CRC-32C | `u32` | of the **raw** bytes (Castagnoli, the check value of `123456789` is `0xE3069283`) |
| 36 | stride | `u32` | the mesh codecs: the size of one element in bytes (a multiple of 4 up to 256 for vertices, 2 or 4 for indices); 0 for the others |

Block 0 is always `META`: uncompressed, at most 16 MiB, read in one go, a versioned little-endian structure per format. The other blocks (`V000`…, `I000`…, `MIP3`…) are
aligned to 4096 bytes by default so that a streamer can read or map them directly; a small block that nobody maps asks for less. A zstd block is one frame that states its size. The index codec may start a
triangle at another of its corners (it is the same triangle with the same winding), so the raw bytes of such a block, and its CRC, are what the decoder gives back: the writer decodes once to make them.

**Deterministic.** A writer lays the blocks out in the order they were added (`META` first), each at the next offset its alignment allows, pads with zeros and stores no time stamp: the same input makes the
same bytes. That holds for one version of the zstd and meshoptimizer libraries (an importer's fingerprint should include both); the writer asks meshoptimizer for its vertex codec version 1 at level 2 and
its index codec version 1 itself, so nothing else that the process set changes the bytes. Block order is the format's to choose, since it is the order of the file: a texture puts its small mips first.

**Hostile input.** A file of a mod or a pack is not trusted. A reader checks the header and every row against the length of the file before it allocates anything, and refuses:

- a file shorter than its header or its table, more than 4096 blocks, a table that is not right after the header, and a header or table whose checksum does not hold (so a flipped bit in the UID, the import hash,
  the flags or a row is found, whatever it is in);
- a block outside the file, an offset that is not aligned as the row says, a block that starts before the end of the one before it (so blocks never overlap the header, the table or each other, and the
  table lists them in the order of the file), two blocks of one kind, a first block that is not `META`;
- a raw size over 1 GiB for one block (16 MiB for `META`), and over 4 GiB for all the blocks together: what a program that reads every block can be made to decode;
- a row that does not fit its codec: a stored size that is not the raw size without a codec; a stride that is wrong; a block stored in fewer bytes than the codec can ever make (zstd: 32768 to 1, so at most
  1 GiB from 32 KiB; the vertex codec: a few hundred to one, a thousand for small strides, by its block structure; the index codec: a byte for each triangle and a 16-byte table);
- a zstd block that is not exactly one frame, or whose frame does not say the size the row says (checked before anything is allocated), and a block whose CRC does not match.

`META` and the header are checked when the file is read, a block when it is read, **every time** it is read. What a reader allocates for a block is its raw size, never more than 1 GiB, and only after the row
passed these checks; a block that really is a gibibyte of zeros in 32 KiB does decode to a gibibyte, which is why the total is limited. The padding between blocks, and anything after the last block, are not
checked (the writer writes zeros, and nothing reads them). A block of no bytes has the rules of any other: its offset is aligned, in the order of the file and inside it. Anything wrong is a
`ContentException` that names the file. The reader keeps the memory it is given and does not copy it: `META` and the blocks without a codec are slices of it, so **a file that is memory-mapped must be
mapped read-only and private** (or copied): a mapping that another process can write to can change after a block was checked.

**Not on the container.** A version-1 `.wmdl` (the layout before the container) has the magic `WMDL` and then a 32-bit version, which reads as container version 1 with format version 0: a reader refuses format version 0, so an old file is told to be
imported again and never read as a container. A file with a newer container version is refused with the version it has.

**`--dump`.** `Weft.Runtime --dump <file>` writes an artifact as text on the standard output: for a container the header, the UID, the import hash and one line per block (offset, sizes, CRC and whether it
holds), then `META` as `name = value` lines by the dumper registered for the magic (`AssetDumpers.Register`, one per format, added with the format); a cooked XML file as XML text; a pack as its list of files.
See [the runtime](../running/runtime.md#dumping-an-artifact). `--dump <file.wtex> --ktx2 <out>` writes a texture as a KTX 2 file as well: [wtex](#wtex-texture).

Packs and cooked XML keep their own layouts (above); only their magics follow the naming.

## Planned formats

Everything from here on is *planned: not read by the engine yet*. The text says what each format is meant to hold; the names of elements and attributes are fixed when the format is built, with its schema and its tests.
Authored formats are XML with a root `version`, a `uid` attribute on the root (the asset's identity), an embedded `.xsd`, and are cooked as [cooked XML](#cooked-xml-wxmb) in a shipped pack.

### wphy: physics material

**Purpose.** What a surface does to a body that touches it, and how heavy a body made of it is: friction, restitution, density, and a `surface` name that the game looks up (footstep sounds, impact effects). A body takes the
values by reference when it is made. The document is `PhysicsMaterialAsset` in `Weft.Content` (`PhysicsMaterials/`). The physics library does not reference the content library, so it reads plain numbers: `PhysicsMaterial`
in `Weft.Physics` holds them, `BodyDesc.Material` takes one, and the host turns a document into one (`assets:load_physics_material`). Cooked collision shapes are a separate planned format, [`.wcol`](#wcol-collision-shapes).

**Layout.** The root is `<PhysicsMaterial>` and it has no children: everything is an attribute, all optional. The schema is `phys.xsd` (embedded in `Weft.Content`).

| Part | Meaning |
| --- | --- |
| `<PhysicsMaterial version uid>` | `version` is 1 (a missing one is accepted, a larger one refused). `uid` is the file's identity: the import adds it, and it stays when the file moves. |
| `parent` | another `.wphy` as an [asset reference](assets.md): this material starts as a copy of it and changes what it names. |
| `friction` | how much the surface grips, 0 to 10; 0.5 when neither this material nor a parent says. 0 is ice, 1 rubber on concrete. |
| `restitution` | how much of its speed a body keeps when it bounces, 0 to 1; 0 by default. |
| `density` | kilograms per cubic meter, above 0 and at most 100000; 1000 (water) by default. With the shape's volume it gives a body its mass when the body has no mass of its own. |
| `surface` | the name the game looks the surface up by: a letter, then letters, digits, `_`, `.` and `-`, at most 64 characters. Empty (none) by default. |

```xml
<PhysicsMaterial version="1" uid="uid://4k2m9x7q1w3ze" friction="0.05" restitution="0.1" density="917" surface="ice"/>
```

```xml
<!-- packed snow: everything of the ice above but how it grips and what it is called -->
<PhysicsMaterial version="1" parent="res://physics/ice.wphy" friction="0.4" surface="snow"/>
```

**Parents.** `PhysicsMaterialAsset.Resolve` lays the chain of parents under a material and gives the whole one (`ResolvedPhysicsMaterial`): the nearest document that sets a value decides it, and a value that no document sets is
the default. Zero is a value like any other, so a child can set `friction="0"` over a parent's 0.8. A parent is found by its path, or by its UID when the file moved. A chain is at most 8 parents deep and may not come back to a
material it went through; both are refused with the chain in the message, as for [`.wmat`](#wmat-material).

**What a body does with it.** `BodyDesc.Material` (`desc.material` in a script) is read when the body is made; changing it or the file later changes no body that exists. A value the description sets itself wins over the
material's: `desc.friction = 0.9` beats the material's friction, and so does `desc.density` (a `mass` beats any density, as before). A description with no material and no value has the old defaults (friction 0.5, restitution 0,
density 1000). The surface name is read back with `physics:get_surface(entity)`, which is an empty string for a body that was made without one. Jolt combines the two surfaces of a contact itself (the geometric mean of the two
frictions, the larger of the two restitutions); the format has no combine modes, because the physics code does not offer a choice of them.

**Not in the format (yet).** The sounds and effects of a surface are not references here: the audio library has no sound events yet, so a game looks them up by the `surface` name. Combine modes are left out for the reason above.

**Moving files.** The `parent` is an asset reference, so moving a parent rewrites the children's reference and the UID stays ([Asset identity](assets.md#renaming-and-moving-assets-for-tools)); moving a material rewrites the
documents that name it.

**Limits.** A document is at most 64 KiB. The reader refuses anything the schema does not describe (an out-of-range or non-finite number, an unknown attribute or element, a surface name that is not valid), a parent that is not a
`.wphy` reference, a `DOCTYPE`, and damaged cooked bytes (`ContentException`).

**In a pack.** Stored as [cooked XML](#cooked-xml-wxmb) at the same path by `--pack --cooked`; `PhysicsMaterialAsset.Load` and `Parse` read both forms, and a chain of parents resolves inside the pack. A changed `.wphy` is
a changed [document](../running/hot-reload.md) for the host; a script that wants the new values calls `assets:load_physics_material` again.

**Status.** Implemented (version 1). Related page: [Physics](../physics/physics.md#physics-materials).

### wsfx: sound events

**Purpose.** One thing that happens in the game that makes a sound (a footstep, a door, a shot): the clips it may play, picked at random by weight (never the one that played last when there is another), how loud and how high each play is,
the bus it goes to, its 3D range, a cooldown and a limit of voices. A script plays it with `audio:play_event(path, entity)` ([Sound events](../audio/sound-events.md)). The document is `SoundEventAsset` in `Weft.Content` (`Audio/`).
A `.wsfx` file is one event; a bank of several events, and a second kind of root for mixer snapshots (bus levels), are not part of the format yet.

**Layout.** The root is `<SoundEvent>`, with the settings as attributes (all optional) and one `<Clip>` child for each sound. The schema is `sfx.xsd` (embedded in `Weft.Content`).

| Part | Meaning |
| --- | --- |
| `<SoundEvent version uid>` | `version` is 1 (a missing one is accepted). `uid` is the file's identity: the import adds it, and it stays when the file moves. |
| `bus` | the audio bus the voices play on; `sfx` by default. |
| `is3d`, `loop`, `occlusion` | `true` or `false`: placed in the world (default `true`), starts again when it ends (`false`), muffled by what is in the way (`false`). |
| `volumeMin`, `volumeMax` | the range of the volume multiplier a play picks, `volumeMin` 0 or more and not above `volumeMax`; 1 and 1 by default. |
| `pitchMin`, `pitchMax` | the same for the pitch multiplier, above 0; 1 and 1 by default. |
| `cooldown` | seconds that must pass before the event plays again; a play sooner is dropped. 0 by default. |
| `maxVoices` | how many voices of the event may sound at once; a play over the limit is dropped. 0 (no limit) by default. |
| `minDistance`, `maxDistance` | for a 3D sound, the distance in meters up to which it is at full volume (1 by default) and the one beyond which it is not heard (0, the engine's default). |
| `<Clip path weight>` | a sound file (`res://sounds/step1.wav`) and its weight, above 0 (1 by default). At most 64 clips; an event with none plays nothing. |

```xml
<SoundEvent version="1" uid="uid://4k2m9x7q1w3ze" bus="sfx" volumeMin="0.8" volumeMax="1" pitchMin="0.9" pitchMax="1.1" cooldown="0.15" maxVoices="4" maxDistance="40">
  <Clip path="res://sounds/step1.wav" weight="2"/>
  <Clip path="res://sounds/step2.wav"/>
</SoundEvent>
```

**Making one.** In the editor, *+ > Sound event* in the Assets panel writes a `.wsfx` with no clip and the defaults above written out (see [New](../editor/editor.md#new)); add the clips by editing the file. The asset type of the format is
`soundevent`, so an asset field of that type offers the game's `.wsfx` files.

**Moving files.** A moved `.wsfx` keeps its UID. The `path` of a `<Clip>` is plain text, not an [asset reference](assets.md): moving a sound file does not rewrite it.

**Limits.** A document is at most 256 KiB and has at most 64 clips. The reader refuses a root that is not `<SoundEvent>`, a volume or pitch range that is empty or out of range, a negative cooldown, voice limit or distance, a clip
with no `path` or a weight that is not above 0, and damaged cooked bytes (`ContentException`). Attributes it does not know are ignored.

**In a pack.** Stored as [cooked XML](#cooked-xml-wxmb) at the same path by `--pack --cooked`; `SoundEventAsset.Load` and `Parse` read both forms.

**Status.** Implemented (version 1). Related page: [Sound events](../audio/sound-events.md).

### vshd and wagh: node graphs

**Purpose.** Two formats, one layout. A **visual shader** (`.vshd`, label *Visual shader*) is a graph of material nodes (`MaterialGraphRegistry`) that compiles to Slang and can be a material's shader; an **animation graph** (`.wagh`,
label *Animation graph*) is a graph of animation nodes (`AnimationGraphRegistry`: clips, blends, state machines) that the animation system plays. Both are made of nodes (an id, a type, a position, properties), their pins, the links
between pins, free notes and frames. The layout is generic: it knows which node is linked to which and where an editor draws it, and nothing about what a node type does or whether two pin types fit; the registry of each format owns its node
types and its checks. **The extension says what a graph is**: there is no `kind` attribute, and each format has its own root element and its own asset type, so a field that wants a visual shader never offers an animation graph. The document is
`GraphDocument` in `Weft.Content` (`Graphs/`); it is told its format (`AssetFormats.VisualShader` or `AssetFormats.AnimationGraph`) by whoever reads it: `GraphDocument.Load` takes it from the path's extension, `Parse` from its argument, and a
document whose root is not the format's root is refused. There is no logic graph and no format for one.

**Layout.** The root is `<VisualShader>` in a `.vshd` and `<AnimationGraph>` in a `.wagh`; the schema is `graph.xsd` (embedded in `Weft.Content`, with both roots). The engine writes the nodes, then the links, then the notes, then the frames, and inside a node the pins first; a reader takes the elements in any order.

| Part | Meaning |
| --- | --- |
| `<VisualShader version uid inputLinks>`, `<AnimationGraph …>` | `version` is 1 (a missing one is accepted, a larger one refused). `uid` is the file's identity: the import adds it, and it stays when the file moves. `inputLinks` is how many links an input pin accepts when the pin does not say, 1 to 1024; 1 when left out. |
| `<Node id type x y>` | a node. `id` is its identity in the graph: **an integer or a name** (letters, digits, `_`, `.`, `-`, at most 64 characters), unique; `7` and `base_color` are both ids, and ids are compared as text (`007` is not `7`). `type` is an identifier the format defines (`math.add`, `texture.sample`). `x` and `y` are where an editor draws the node, in graph units, between -1,000,000 and 1,000,000; 0 when left out. |
| `<Pin name direction type links>` | a connection point of a node (at most 64 per node). `name` is an identifier; `direction` is `in` or `out`; `type` is an identifier the format defines (`float`, `vec4`) or left out for an untyped pin. `links` is only for an `in` pin: how many links may end there when that is not the graph's `inputLinks`. |
| `<Property name value>` | a property of a node as text, at most 8192 characters, which the node's type interprets (`0.5`, `1 0 0`, `lerp`, a script's name). The graph never reads it. |
| `<Ref name ref>` | a property of a node that names an asset (a texture, a curve, another graph) as an [asset reference](assets.md). It is the same list as the properties (a node has at most 256 of the two together, and a name is used once among both) and it keeps its place among them. |
| `<Link from fromPin to toPin>` | a link from the output pin `fromPin` of node `from` to the input pin `toPin` of node `to`. |
| `<Comment x y width height text>` | a free-floating note on a rectangle (at most 4096 characters; a line break is written `&#10;`). It belongs to no node. |
| `<Group title x y width height>` | a titled frame (at most 256 characters) that an editor draws behind the nodes inside it. It holds no node, so moving a node in or out of it changes nothing in the file but the node's position. |

**The values of unconnected inputs.** A visual shader node keeps the value of an input pin that has no link in a property named `default.<pin>` (`<Property name="default.roughness" value="0.9"/>`): one to four numbers separated by spaces, the way the pin's type reads them. The compiler uses it for that pin instead of the pin's own default and ignores it when the pin is linked; a node without the property uses the default. It is a property like any other, so no schema change was needed and older files read as before. The visual shader editor draws these as the small fields and colour swatches next to the pins, and uses `<Group>` for the frames it draws around nodes.
```xml
<VisualShader version="1" uid="uid://4k2m9x7q1w3ze">
  <Node id="1" type="texture.sample" x="-240" y="40">
    <Pin name="uv" direction="in" type="vec2"/>
    <Pin name="color" direction="out" type="vec4"/>
    <Ref name="texture" ref="res://textures/rock.png"/>
    <Property name="srgb" value="true"/>
  </Node>
  <Node id="2" type="math.multiply" x="0" y="0">
    <Pin name="a" direction="in" type="vec4"/>
    <Pin name="b" direction="in" type="vec4"/>
    <Pin name="result" direction="out" type="vec4"/>
    <Property name="tint" value="1 0.9 0.8 1"/>
  </Node>
  <Node id="output" type="material.output" x="260" y="0">
    <Pin name="base_color" direction="in" type="vec4"/>
  </Node>
  <Link from="1" fromPin="color" to="2" toPin="a"/>
  <Link from="2" fromPin="result" to="output" toPin="base_color"/>
  <Comment x="-260" y="-120" width="240" height="60" text="Tint the rock&#10;before it is shown"/>
  <Group title="Albedo" x="-280" y="-20" width="620" height="200"/>
</VisualShader>
```

**Rules.** Reading checks the schema and then `GraphDocument.Validate`, which a graph that was built in memory can call as well:

- A node id is used once; a pin name is used once among the `in` pins of a node and once among its `out` pins (an input and an output may share a name); a property name is used once in a node.
- Every link names a node that exists and, on it, an `out` pin at its start and an `in` pin at its end. A link from an input or to an output is refused, with the reason in the message.
- No link is written twice (the same four names).
- An input pin takes at most as many links as it is allowed: the pin's `links`, or else the graph's `inputLinks`, or else one. An output pin takes any number (the total of links is limited, below).
- A link from a node to itself, and loops in general, are **allowed** when reading: a state machine may loop. `GraphDocument.HasCycle()` says whether following the links can come back to a node (it is linear in the size of the graph and does not recurse, so a 4,096-node chain is no problem), for a consumer that needs none (a visual shader, which must be evaluated in order, refuses a graph with a cycle).
- Pin types are not compared: whether `float` fits `vec4` is the registry's rule, not this layout's.

**Decisions.**

- Ids are text. An editor that numbers its nodes writes integers (`"1"`, `"2"`) and one that names them writes names; the format treats both alike, so a graph can hold both.
- Where a limit on input links is written. Most pins take one link and a few take many (a merge, a sum), so the graph states the common number once (`inputLinks`) and a pin states its own when it differs. There is no "unlimited": a pin that takes many says how many, at most 1024.
- Properties are text on purpose: a graph file does not know what its nodes are, so it cannot type a `float` or a `color`; the node's type does. The one typed kind of property is the asset reference, because a rename of the asset has to find it.
- Frames hold no nodes. "In" is geometry, so a frame cannot disagree with the node positions and a merge of two edits cannot leave a node in a frame that does not exist.
- The writer sorts nothing: nodes, links, notes, frames, pins and properties come out in the order of the lists, numbers as the shortest text that reads back as the same float, attributes in a fixed order, two spaces of indent and `\n` line ends. A graph that is read and written gives back its text (a file written by hand in another order is put in this order by the first save), so an editor that saves does not churn the file. `inputLinks` and the `type`, `links` and `uid` attributes that are not set are not written.
- One layout, two formats, and the extension is the format. A `kind` attribute would let a file say it is something its name does not, and let a field list files it cannot use; the extension is known without opening the file (the editor lists by it), and the root element has to agree with it.

**Moving files.** A `<Ref>` is an asset reference like any other: moving the asset it names rewrites the `ref` and the UID stays ([Asset identity](assets.md#renaming-and-moving-assets-for-tools)), and moving a graph rewrites the graphs and other
documents that name it (a graph that uses another as a sub-graph keeps a `<Ref>` to it). Only `<Ref>` is meant for assets: the rewrite works on the text of attributes and so also changes a `<Property value>` that is exactly the old reference, but a loader reads such a property as plain text.

**Limits.** A document is at most 8 MiB, with at most 4096 nodes, 16384 links, 64 pins and 256 properties per node, 1024 notes and 256 frames. Names are identifiers of at most 64 characters, all numbers are finite and within a million units of the origin,
a note or frame has a size above 0, and a property that is not an asset reference is at most 8192 characters. The reader refuses anything the schema does not describe, a reference that is not an asset reference, a `DOCTYPE`, damaged cooked bytes
(`ContentException`), and text that XML cannot hold (a control character or half of a surrogate pair) is refused by `Validate`.

**In a pack.** Stored as [cooked XML](#cooked-xml-wxmb) at the same path by `--pack --cooked`; `GraphDocument.Load` and `Parse` read both forms. A changed `.vshd` or `.wagh` is a changed [document](../running/hot-reload.md) for the host.

**Status.** Implemented (version 1). A `.vshd` is read by the material system and compiled at import ([Custom material shaders](../graphics/custom-material-shaders.md)); a `.wagh` is read by the animation system (`AnimationSystem.SetGraph`, [Animation](../graphics/animation.md)). The editor opens a `.vshd` in the Visual Shader Editor and a `.wagh` in the Animation Graph Editor ([editor](../editor/editor.md)).

### wcol: collision shapes

**Purpose.** The cooked collision shapes of a model: convex hulls, a mesh BVH, in the physics library's binary form. Today shapes are built when a body is made.

**Layout.** On the [common container](#the-common-binary-container), magic `WCOL`; kept apart from a physics material because an authored setting and a cooked result differ.

**Status.** Planned. Related page today: [Physics](../physics/physics.md).

### wanm: animation clip

**Purpose.** A clip: tracks (compressed with meshoptimizer), events and root motion.

**Layout.** On the [common container](#the-common-binary-container), magic `WANM`.

**Status.** Planned. No page yet.

### wfx: particle effect

**Purpose.** A particle effect: emitters, modules and curves (references to `.wcur`).

**Layout.** XML.

**Status.** Planned. No page yet.

### wnav: navigation mesh

**Purpose.** Navigation mesh tiles, as Recast and Detour make them.

**Layout.** On the [common container](#the-common-binary-container), magic `WNAV`.

**Status.** Planned. No page yet.

### wter: terrain

**Purpose.** Terrain: an XML header (size, layers, materials) and binary tile blocks (height, splat).

**Layout.** The one mixed format: how the header and the blocks are stored together is decided when it is built.

**Status.** Planned. No page yet.

### wsky: sky and environment

**Purpose.** A sky: the atmosphere, the sun, a reference to an HDR cube map, fog and ambient light. The parameters are those of the exposure and tone-mapping work ([Exposure and tone mapping](../graphics/tone-mapping.md)).

**Layout.** XML.

**Status.** Planned. No page yet.

### wpp: post-process volume

**Purpose.** A volume of post-processing: exposure, tone mapping, bloom and the like, with a blend shape and a priority. The parameter set is fixed with the renderer's post-processing, which is why the format waits.

**Layout.** XML.

**Status.** Planned. Related page today: [Exposure and tone mapping](../graphics/tone-mapping.md).

### wsav: save slot

**Purpose.** A save slot: its version, the game's version, migrations, the scene payload and the script data. It belongs to the library that saves games.

**Layout.** XML.

**Status.** Planned. No page yet.

### wwld: world

**Purpose.** A world made of cells that stream in: bounds and a `.wscn` per cell, and load distances.

**Layout.** XML.

**Status.** Planned. No page yet.

### wbak: baked lighting

**Purpose.** Baked lighting: lightmap atlases (references to `.wtex`) and probe or spherical-harmonics volumes.

**Layout.** On the [common container](#the-common-binary-container), magic `WBAK`.

**Status.** Planned. No page yet.

## Files that belong to no asset

These are caches and records that the tools write; they have no UID and no schema of their own in the table above.

- **`imported/index.xml`**: which source each artifact came from and which files it was made from, so that only what changed is imported again. The root is `<Imports version>`, and `version` is
  `AssetImporter.ImporterVersion` (6). The reader does not check it: the number is also part of every import key, so a new one makes every artifact stale. Each `<Import source artifact key>` has `<Dependency path/>`
  children and, for an import that made more than one file, a `<SubAsset name path/>` for each of the others (a model's textures). A missing or damaged index is read as empty, and everything is imported again. The index is a cache that a merge or a mod can have damaged, and what it names is deleted and moved, so an entry is
  only taken when it has the shape the importer writes: the artifact is `imported/<source>` and an extension, and a sub-asset is a file of one name in `imported/<source>/`; nothing else is an entry. The importer deletes files, never folders
  (but the folder of an asset, when it has no file left), and never a file that another entry it keeps owns (compared without regard to case or to how a name is spelled in Unicode, since a file system may not tell them apart).
- **`imported/assets.xml`**: the list of UIDs and paths of the imported assets and of their sub-asset files (`res://imported/models/car.gltf/0.wtex`, with the UID of the file's header), sorted by path: `<Assets version="1">` with `<Asset uid path/>` children. It is a copy of what the sidecars and the authored documents
  hold, to make lookups fast; a pack carries it as cooked XML, and in a cooked pack it is the only record of the imported assets' UIDs. A missing, damaged or newer list is read as empty.

```xml
<Imports version="6">
  <Import source="models/car.gltf" artifact="imported/models/car.gltf.wmdl" key="9c1e…">
    <Dependency path="models/car.bin"/>
    <SubAsset name="texture/wood.png" path="imported/models/car.gltf/0.wtex"/>
  </Import>
</Imports>
```

```xml
<Assets version="1">
  <Asset uid="uid://4k2m9x7q1w3ze" path="res://models/car.gltf"/>
</Assets>
```
