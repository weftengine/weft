# Content loading

`Weft.Content` is how the engine gets its files: the virtual file system (below), and the readers that turn model and texture files into plain CPU data that the
renderer uploads (no GPU types except the `PixelFormat` enum). XML definitions, packs and mods build on the file system and come next.

## File system

A `VirtualFileSystem` gives the engine, and the scripts of mods, one view of where files are. Paths are `scheme://a/b/c.txt`:

| Prefix | Holds | Writable |
| --- | --- | --- |
| `res://` | the game's content: its folders, and its packs and patch packs over them | no |
| `user://` | what the player's machine keeps for the game: saves, settings, downloaded mods | yes |
| `mod://<id>/` | one mod's own files | no |

The program decides what is mounted where, with `Mount(prefix, source)`; a source is an `IFileSource`: a `DirectorySource` (a folder, read-only unless asked to be writable),
a `ZipSource` (a zipped mod), and later a pack. A path is looked up in every source mounted at a prefix of it, **the one mounted last first**, so a mod's folder or a patch
pack overrides what is under it. A source can also *remove* a file (a patch pack does): it is gone for everything mounted before that source. Prefixes nest
(`res://mods/cool` over `res://`), and a folder that only exists because something is mounted below it (`mod://`) is listed.

```csharp
var vfs = new VirtualFileSystem();
vfs.Mount("res://", new DirectorySource("Content"));
vfs.Mount("user://", new DirectorySource(VirtualFileSystem.DefaultUserDirectory("Acme", "Truck"), writable: true));
vfs.Mount("mod://cool", new ZipSource("mods/cool.zip"));

byte[] bytes = vfs.ReadAllBytes("res://textures/ground.png");
string text = vfs.ReadAllText("mod://cool/mod.wmod");                 // UTF-8, without a byte order mark
foreach (string file in vfs.EnumerateFiles("res://defs", "*.xml", recursive: true)) { ... }   // sorted by ordinal order
vfs.WriteAllText("user://saves/slot1.xml", xml);                     // user:// only; res:// is read-only
```

Rules that keep a path meaning the same everywhere (and a script inside its mounts): a path has a lowercase scheme, `/` separators, and segments that are plain names: no
`.` or `..`, no empty segment, no `\ : * ? " < > |` or control characters, nothing that ends in a dot or a space, and no Windows device name (`nul`, `con.txt`). A path
that breaks a rule is a `VfsException` (an `IOException`) when it is read or written, and simply not there for `Exists` and its kin. Paths are **case-sensitive**,
even on a file system that is not (a texture asked for as `Ground.PNG` would load on Windows and fail on Linux): write them as they are on disk, in lowercase by convention.
Only a writable source takes a write, a missing file is a `FileNotFoundException`, and a write goes to a hidden temporary file of a unique name, is flushed to the disk and is renamed over the target, so that a crash or a full disk leaves the old file whole (a symbolic link is written through and stays a link; a file with several hard links is replaced by a new file). `EnumerateFiles` takes `maxDepth` and `maxDirectories` for a folder that may hold links leading back to a folder above them. Zip entries whose
names break the rules are skipped (with a warning), so no entry can name a place outside the zip. A `DirectorySource` follows links inside its folder as the OS does: do not
mount a folder that you do not trust to be free of links.

`CanWrite(path)` says whether a write would be accepted, and `Move(from, to)` moves a file to a path that has nothing yet (inside one folder source it is a single rename that
refuses to replace anything; between two sources it is a copy and a delete). Tools use them to rename an asset (see [renaming and moving assets](../../manual/assets/assets.md)).

`VfsPath` has the helpers: `Parse` (strict), and lenient `Normalize`, `Combine`, `DirectoryOf` for resolving what a file refers to, where `..` climbs but stops at the root of the scheme.
`TryGetPhysicalPath` gives the real path of a file that a folder holds (to watch it, or for a library that only takes paths).

### What reads through it

- **Scripts:** `new LuauVm(new LuauVmOptions { Files = new VfsScriptFiles(vfs) })` and `vm.AddRoot("res://")` (or `"mod://cool"`): `require("./x")`, `.luaurc` aliases and `init.luau`
  work on virtual paths, and chunk names, errors and `OwnerOfModule` see them (`res://main.luau:12`).
- **Models:** `ContentOptions.ReadFile = vfs.ReadAllBytes` and `GltfLoader.Load("res://models/car.gltf", options)`. The textures and the external `.bin` buffers a model refers to are
  read through it too (cgltf is given our allocator and file reader), relative to the model, so a model in a pack or a zip loads like one on disk.
- **Textures:** `ImageDecoder`, `Ktx2Loader` and `TextureLoader` (an imported `.wtex`, or a KTX 2 file) take bytes: pass them `vfs.ReadAllBytes(path)`. `ImageDecoder.Decode(…, maxSize)` and `ContentOptions.MaxTextureSize` make an image whose longest side is over the limit smaller as it is decoded, before its mips are built (`ImageDecoder.Downscale`, an area filter that averages sRGB colours in linear light; the importer's `maxSize` setting is what sets them, see [Asset import](../../manual/assets/import.md#model-settings)); 0, the default, keeps every size.
- Not yet: shaders. Slang compiles from real files and finds its imports itself, so the engine's shaders stay next to the program.

The names of the engine's own file formats (`.wscn`, `.wprf`, `.wmdl`...) are in [Paths and file names](../../manual/assets/paths-and-files.md#file-names).

## glTF models

```csharp
ModelData model = GltfLoader.Load("Models/Sponza/Sponza.gltf", new ContentOptions
{
    TextureCaps = new TextureCaps(Bc: device.SupportsBc, Astc: device.SupportsAstc),
});
```

`GltfLoader` reads `.gltf` (with its `.bin` and images) and `.glb`, and turns the **default scene** into a `ModelData`:

- `Meshes` — one `MeshData` per glTF primitive that the scene uses: `Vertex[]` (56 bytes: position, normal, tangent+handedness, UV0 and UV1 — the
  struct the vertex shader pulls from a buffer), `uint[]` indices, a material index and bounds. A mesh used by several nodes is loaded once.
- `Instances` — each mesh placed in the world with its node hierarchy's world matrix (`System.Numerics` row-vector convention).
- `Materials` — glTF's metallic-roughness model: factors and `TextureRef`s (texture index, UV set, `KHR_texture_transform`), emissive already
  multiplied by `KHR_materials_emissive_strength`, alpha mode and cutoff, double-sided, `KHR_materials_unlit`, and the layers of `KHR_materials_clearcoat`,
  `KHR_materials_sheen`, `KHR_materials_specular`, `KHR_materials_ior` and `KHR_materials_anisotropy` (what they mean is in [Materials](../../engine/graphics/bsdf.md#lobes-and-layering)). A value outside the range its
  extension gives is kept in it, with one warning for each kind in the log; a layer that does nothing (a clearcoat of 0, a sheen of black) is not kept, nor are its textures. Other `KHR_materials_*` extensions
  (transmission, volume, iridescence…) that the file only *uses* are ignored with one note in the log for the file, listing them; an extension the file *requires* and the loader does not read is an error (a `ContentException` naming it: glTF says such a file must not be shown), one it reads is not.
- `Textures` — decoded and ready to upload (below). The same image used as a base color (sRGB) and as a normal map (linear) is two entries.
- `Lights` — `KHR_lights_punctual` lights in world space (position, direction, color, intensity in lux or candela, range, cone angles).

What the file leaves out is filled in as glTF specifies: no normals gives flat normals; a normal-mapped material without tangents gets them
computed with MikkTSpace ([below](#tangents)); so is one whose material has an anisotropic lobe or a clearcoat normal map. By default (`OptimizeMeshes`) meshoptimizer merges duplicate vertices and reorders both buffers for the vertex cache and
memory fetch, keeping exactly the same triangles. With `BuildClusters` (what a model import sets with `optimizeMeshes`) a static mesh of more than 4096 triangles then gets its [cluster levels of detail](../graphics/cluster-lod.md), its indices put in the order of its clusters. Triangle strips and fans become lists; points and lines are skipped with a warning. `TEXCOORD_0` and
`TEXCOORD_1` are read (a texture's `texCoord` of 1 reads the second; a mesh without it has the first in its place; a `texCoord` above 1 reads the first, with one warning). Draco and `EXT_meshopt_compression` models are refused with an error that says so; any problem with a file is a
`ContentException` naming the file.

### Tangents

A normal map is a map of directions in the surface's tangent space, so the mesh needs the tangent space the map was made in. A file with a `TANGENT` attribute keeps it. One without it, and a material that needs tangents
(a normal map, a clearcoat normal map, an anisotropic lobe), gets **MikkTSpace** tangents (`MikkTSpace` in `Weft.Content`, a C# port of Morten S. Mikkelsen's algorithm, which Blender, Substance, xNormal and the other tools that bake normal maps use, so a
map baked by one of them lights the mesh as it was meant to; the licence notice is in `Legal/THIRD_PARTY_NOTICES.md`). The convention is glTF's: `tangent.xyz` is the direction in which `u` grows, and `w` the handedness, so
that the bitangent is `cross(normal, tangent.xyz) * w` and points the way the green channel of the map points, which is *up* in the image: the direction in which `v` decreases, glTF's origin being the top left corner (the algorithm is run
with `1 - v`; a mesh whose mapping is not mirrored has `w = +1`). The tangent of a vertex is the average of the tangents of the triangles around it, weighted by their angle at it; triangles whose mapping is mirrored or
whose tangents are exactly opposite get tangent spaces of their own, which **splits the vertex** (the loader's vertex count can go up for a mesh with mirrored UV islands; meshoptimizer then merges what is identical). A triangle with no area, or
whose UVs have none, has no tangent space of its own and takes the neighbouring ones' or, with none, any vector perpendicular to the normal: nothing is NaN. The result depends on nothing but the mesh: the same bytes on every machine
(the port's angles are computed in software, not by the C library). The port differs from the original in being for triangles only, in not recursing (a fan of 200,000 triangles around a vertex is fine), in taking every group of more than 256 triangles around one vertex as one tangent
space (the original compares them two by two, which takes as long as the square of their number), in refusing more than 16,777,216 triangles (`MikkTSpace.MaxTriangles`; the loader says which mesh) so that every size in it is far from the limit of an integer, in normalising vectors by their largest component (a normal of length 1e30 or 1e-30 is still a direction), and in that fallback; 300,000 triangles take a second or two.

### Collision shapes

A model can be imported with a collision shape (the sidecar's `<Collision kind="…"/>`, [Asset import](../../manual/assets/import.md#model-settings)). `ModelCollision.Bake(model, settings)` makes it from the loaded `ModelData` and
`ModelImporter` writes it into the `.wmdl` ([layout](../../engine/content/binary-formats.md#wmdl-model-v5): a kind in `META`, and a `COLL` block for hulls and triangles); `ContentLoader.LoadModelCollision(path)` reads it back without loading the model's
textures, and `WmdlFile.ReadCollision()` does the same for a file you have.

```csharp
ModelCollision shape = new ContentLoader(files).LoadModelCollision("res://models/crate.glb");
PhysicsShape physics = ModelPhysics.CreateShape(shape);   // Weft.Host: a box, a hull, a compound of hulls or a mesh
```

- **The geometry** is every mesh once for each node that places it, in the model's space, with the node's matrix applied (a mirroring node has its triangles turned round), identical positions merged and degenerate triangles dropped.
- **Box** is the bounds of that geometry. **Mesh** is the merged triangles (at most 16 777 216 vertices and as many triangles). **Convex hull** and **decomposed** run in the `vhacd` native library
  ([V-HACD](../native/native-libraries.md#v-hacd-weftnativevhacd)); without it next to the program, importing a model that asks for them fails with a message that says so, and a box or a mesh still works.
- **It is stored as numbers, not as a Jolt shape**: the file does not depend on Jolt's version, and a game that never loads the shape never starts Jolt. `Weft.Physics` knows nothing of `.wmdl`; `ModelPhysics` in `Weft.Host` joins the two,
  and `PhysicsShape.FromHulls` takes plain arrays of points.
- **Reading** is checked like the rest of the file: the kind is known, a hull has 4 to 1024 points, the `COLL` block is exactly the size `META`'s counts imply (and is not more than 32 times its stored size), every number is finite and
  every index is inside the vertices. A damaged shape is a `ContentException`, not a crash in the physics world.
- **Versions.** Collision came with format version 4; a version 3 file is read as a model with no shape, and every model is imported again anyway because the model importer's fingerprint carries the format version.
- **Caching.** The shape is part of the import key through the sidecar's text, like any setting. `AssetLibrary.LoadPhysicsShape` makes one `PhysicsShape` for each model path and keeps it for the session (adopted, so a script
  that lets go of it does not destroy it); a model imported again shows after the game reloads.

## Textures

PNG, JPEG, BMP and TGA go through stb_image to RGBA8 with a full mip chain, built with a box filter; sRGB images are averaged in linear light, as
the GPU's filtering does, and alpha never is. **KTX 2** files (the glTF `KHR_texture_basisu` extension, or any `.ktx2`) are read by libktx, and
Basis Universal data is transcoded at load to what the GPU has: BC7 (`TextureCaps.Bc`), else ASTC 4x4 (`TextureCaps.Astc`), else RGBA8. The file's
own mip levels are kept. A `TextureData` carries the `PixelFormat` (the sRGB variant for base color and emissive, linear for the rest — decided by how
the material uses it, not by the file), the size, the bytes of every mip, and the sampler state (filter, mipmaps, wrap).

`Png.Encode(width, height, rgba)` writes a PNG, for screenshots and test files.
