# Content loading

`Weft.Content` provides the virtual file system and CPU-side model/texture loaders (no GPU types except `PixelFormat`). XML definitions, packs, and mods build on it.

## File system

`VirtualFileSystem` exposes a unified path view (`scheme://a/b/c.txt`) to engine code and mod scripts:

| Prefix | Holds | Writable |
| --- | --- | --- |
| `res://` | Game content: folders, packs, and patch packs | No |
| `user://` | Per-machine saves, settings, and downloaded mods | Yes |
| `mod://<id>/` | One mod's files | No |

Mount `IFileSource` implementations (`DirectorySource`, `ZipSource`, or packs) via `Mount(prefix, source)`:

```csharp
var vfs = new VirtualFileSystem();
vfs.Mount("res://", new DirectorySource("Content"));
vfs.Mount("user://", new DirectorySource(VirtualFileSystem.DefaultUserDirectory("Acme", "Truck"), writable: true));
vfs.Mount("mod://cool", new ZipSource("mods/cool.zip"));

byte[] bytes = vfs.ReadAllBytes("res://textures/ground.png");
string text = vfs.ReadAllText("mod://cool/mod.wmod"); // UTF-8, no BOM
foreach (string file in vfs.EnumerateFiles("res://defs", "*.xml", recursive: true)) { ... } // ordinal order
vfs.WriteAllText("user://saves/slot1.xml", xml); // user:// only
```

- **Layering:** Lookups check matching mounts **last-mounted first** so mods and patch packs override earlier mounts (sources can also remove/tombstone files). Prefixes nest (`res://mods/cool` over `res://`) and synthesize virtual directories (`mod://`).
- **Path rules:** Lowercase scheme, `/` separators, plain segments—no `.`, `..`, empty segments, `\ : * ? " < > |`, control chars, trailing dots/spaces, or Windows device names (`nul`, `con.txt`). Violations throw `VfsException` (`IOException`) on read/write and return `false` for `Exists`. Always **case-sensitive** on every OS (use lowercase by convention).
- **Writes and moves:** Missing reads throw `FileNotFoundException`. Writable mounts flush to a unique hidden temp file and rename atomically (symlinks written through; hard links replaced). `CanWrite(path)` checks writability; `Move(from, to)` renames without overwriting within a source or copies/deletes across sources ([renaming assets](../../manual/assets/assets.md)).
- **Safety & helpers:** `EnumerateFiles` takes `maxDepth` and `maxDirectories` against symlink cycles; invalid zip entries are skipped with a warning; `DirectorySource` follows OS symlinks (do not mount untrusted folders). `VfsPath` provides strict `Parse` and lenient `Normalize`/`Combine`/`DirectoryOf` (`..` clamps at scheme root); `TryGetPhysicalPath` resolves OS paths for folder-backed files.

### Consumers

| Subsystem | Integration |
| --- | --- |
| **Scripts** | `LuauVmOptions { Files = new VfsScriptFiles(vfs) }` + `vm.AddRoot("res://")`: supports `require("./x")`, `.luaurc`, `init.luau`, and virtual paths in errors/`OwnerOfModule`. |
| **Models** | `ContentOptions.ReadFile = vfs.ReadAllBytes` with `ModelLoader.Load("res://models/car.gltf", options)` (glTF, FBX, OBJ and COLLADA); reads external `.bin`, `.mtl` and images relative to the model. |
| **Textures** | Pass `vfs.ReadAllBytes(path)` to `ImageDecoder`, `Ktx2Loader`, or `TextureLoader` (`.wtex` / KTX 2). `maxSize` / `ContentOptions.MaxTextureSize` (`0` = unlimited) downscale before mips via `ImageDecoder.Downscale` (linear-light area filter; [Asset import](../../manual/assets/import.md#model-settings)). A file is measured from its header before anything is allocated: an image over 16384 x 16384 pixels (`maxPixels`), or a KTX 2 file whose levels are not in it or are bigger than a 2D texture of that size, is a `ContentException`. |
| **Shaders** | Not VFS-backed yet; Slang compiles from real files beside the executable. |

Engine file extensions (`.wscn`, `.wprf`, `.wmdl`, etc.) are listed in [Paths and file names](../../manual/assets/paths-and-files.md#file-names).

## glTF models

```csharp
ModelData model = GltfLoader.Load("Models/Sponza/Sponza.gltf", new ContentOptions
{
    TextureCaps = new TextureCaps(Bc: device.SupportsBc, Astc: device.SupportsAstc),
});
```

`GltfLoader` reads `.gltf` (plus `.bin`/images) and `.glb`, converting the **default scene** into `ModelData`:

- **`Meshes`:** One `MeshData` per used primitive—56-byte `Vertex[]` (position, normal, tangent+handedness, UV0, UV1), `uint[]` indices, material index, bounds. Shared meshes load once.
- **`Instances`:** Node placements with hierarchy world matrices (`System.Numerics` row-vector convention).
- **`Materials`:** Metallic-roughness PBR (`TextureRef`s with UV set and `KHR_texture_transform`), `KHR_materials_emissive_strength`, alpha mode/cutoff, double-sided, `unlit`, `clearcoat`, `sheen`, `specular`, `ior`, and `anisotropy` ([Materials](../../engine/graphics/bsdf.md#lobes-and-layering)). Out-of-range values clamp with a warning; no-op layers and their textures are dropped. Unsupported *used* extensions log a note; unsupported *required* extensions throw `ContentException`.
- **`Textures`:** Upload-ready; images reused as both sRGB and linear become two entries.
- **`Lights`:** `KHR_lights_punctual` in world space (position, direction, color, intensity in lux/candela, range, cone angles).

Missing normals become flat normals; missing tangents use MikkTSpace (below). `OptimizeMeshes` (default on) runs meshoptimizer vertex deduplication and cache/fetch reordering. Both work on skinned meshes and on meshes with morph targets too: a vertex keeps its joints, weights and deltas, and two that differ in them are not merged. `BuildClusters` adds [cluster LODs](../graphics/cluster-lod.md) to static meshes over 4,096 triangles. Strips/fans expand to lists; points/lines skip with a warning. `TEXCOORD_0`/`1` are read (missing/out-of-range falls back to `TEXCOORD_0`). Draco and `EXT_meshopt_compression` throw `ContentException`, and so does a model over `ContentOptions.MaxVertices` (16 Mi by default) or with an image over `MaxImagePixels`.

### FBX, OBJ and COLLADA

`ModelLoader.Load` picks by extension: glTF goes to `GltfLoader`, `.dae` to `ColladaConverter` (below), `.fbx` and `.obj` to `FbxConverter`, which reads them with [ufbx](../native/native-libraries.md#ufbx-weftnativeufbx) and writes a `.glb` in memory that `GltfLoader` then reads. Skins, clips, deferred textures, optimization and limits so have one implementation. ufbx never opens a file: the bytes and the `.mtl` libraries come through `ContentOptions.ReadFile`, and its two allocators are capped (256 bytes for each vertex of `MaxVertices`, 4 GB at most). ufbx converts axes and units in the geometry, moves geometric transforms and pivots into it, and compensates for the way FBX inherits scale; clips are baked to 30 keys a second and only what differs from the rest pose is written.

`ColladaConverter` (`Source/Weft.Content/Collada`) does the same for `.dae`. It is all C#: a game reads the models of mods, so a damaged or hostile file may be refused but must not be able to corrupt memory. It applies the file's unit and up axis to vertices, node transforms, bind matrices and keys (no node is added to turn or scale the model), cuts polygons into triangles, gives smooth normals to corners that have none, and samples each animated node's transforms at every key into translation, rotation and scale. It refuses a document type, elements more than 600 deep, nodes more than 512 deep or more than 65,536 of them once the instanced ones are counted (which also ends nodes that instance each other), and animations of more than 2,000,000 keys. Because a few lines of XML can name one part any number of times, each shared thing (an array, a node, an instance, a skin, an effect) is read once, at most 65,536 meshes are shown, and what still repeats is counted against a budget that grows with the file's size (`ColladaDocument.Spend`): a file that asks for more is refused.

The keys of imported FBX, OBJ and COLLADA files include the version of what reads them, ufbx or the COLLADA reader (`IAssetImporter.FingerprintFor`), so a new one imports those again and leaves glTF alone. What is read is listed in [Asset import](../../manual/assets/import.md#fbx-obj-and-collada).

### Tangents

Existing `TANGENT` attributes are kept. Meshes missing them with normal maps, clearcoat normal maps, or anisotropy receive **MikkTSpace** tangents (`MikkTSpace` in `Weft.Content`, matching Blender/Substance/xNormal; notice in `Legal/THIRD_PARTY_NOTICES.md`).

- **Convention:** glTF tangent space (`bitangent = cross(normal, tangent.xyz) * w`, computed with `1 - v` for top-left image origin; unmirrored UVs have `w = +1`).
- **Averaging & splits:** Angle-weighted vertex averaging; mirrored/opposing UVs split vertices (deduplicated later by meshoptimizer). Degenerate geometry/UVs fall back to neighbor tangents or a perpendicular vector—never `NaN`.
- **Determinism & limits:** Pure software math yields identical bytes across machines. Triangles-only, non-recursive, merges >256-tri fans into one space to avoid quadratic cost, normalizes by largest component, and caps at `MikkTSpace.MaxTriangles` (16,777,216).

### Collision shapes

Models can bake collision via sidecar `<Collision kind="..."/>` ([Asset import](../../manual/assets/import.md#model-settings)). `ModelCollision.Bake` builds the shape, `ModelImporter` embeds it in `.wmdl` (`META` + `COLL`; [binary formats](../../engine/content/binary-formats.md#wmdl-model-v9)), and `ContentLoader.LoadModelCollision` / `WmdlFile.ReadCollision` reads it without textures:

```csharp
ModelCollision shape = new ContentLoader(files).LoadModelCollision("res://models/crate.glb");
PhysicsShape physics = ModelPhysics.CreateShape(shape); // Weft.Host: box, hull, compound, or mesh
```

- **Kinds:** Combines all placed node instances in model space (flipping mirrored windings, merging duplicates, dropping degenerates). Supports **Box**, **Mesh** (max 16,777,216 verts/tris), and **Convex hull** / **Decomposed** via native `vhacd` ([V-HACD](../native/native-libraries.md#v-hacd-weftnativevhacd), required only at import for those kinds).
- **Decoupled & validated:** Stored as plain numbers (Jolt-version-independent; `ModelPhysics` bridges to `PhysicsShape.FromHulls`). Loads check kind, 4–1,024 points/hull, exact `COLL` size (<=32× compressed), finite values, and valid indices (throwing `ContentException`). Added in `.wmdl` v4 (v3 reads as no collision).
- **Caching:** Sidecar text feeds the import key; `AssetLibrary.LoadPhysicsShape` caches one adopted `PhysicsShape` per path for the session.

## Textures

- **PNG, JPEG, BMP, TGA:** Decoded by `stb_image` to RGBA8 with box-filtered mips (sRGB averaged in linear light; alpha linear).
- **KTX 2 (`.ktx2` / `KHR_texture_basisu`):** Loaded via `libktx` keeping existing mips; Basis Universal transcodes to BC7 (`TextureCaps.Bc`) -> ASTC 4×4 (`TextureCaps.Astc`) -> RGBA8.
- **`TextureData` & PNG write:** `PixelFormat` follows material usage (sRGB for base color/emissive, linear otherwise). `Png.Encode(width, height, rgba)` writes PNGs for screenshots and tests.
