# Custom material shaders

A material (a `.wmat`, see [Materials](materials.md)) can have a **shader** of its own: a visual shader (`.vshd`, made in the editor's Visual Shader Editor) or a Slang file (`.slang`) that says what the surface looks like at each pixel,
instead of the material's textures and factors. The engine shades what the shader gives with the same BSDF as every other material, lit by the same lights, shadowed and exposed in the same way.
Everything that is not the surface's own color (the layers of the material, the alpha mode, the sidedness) stays the material's.

## What a shader is

A shader is Slang source that defines one function. A visual shader is compiled to it (`MaterialGraphCompiler`); a `.slang` file is it as you wrote it.

```slang
#include "common.slang"

MaterialGraphOutput evaluateMaterialGraph(Material material, float3 worldPos, float3 worldNormal, float3 viewDir, float2 uv0, float2 uv1)
{
    MaterialGraphOutput o;
    o.baseColor = float3(0.8, 0.2, 0.1);
    o.alpha = 1.0;
    o.metallic = 0.0;
    o.roughness = 0.5;
    o.normal = worldNormal;
    o.occlusion = 1.0;
    o.emissive = float3(0.0, 0.0, 0.0);
    return o;
}
```

In the editor, **New > Shader** in the Asset Browser writes a starter like this one (a test imports it, so it always compiles), and **New > Visual shader** a `.vshd` with a colour, a texture sample and the surface output.

Saving a visual shader writes the `.vshd` only: the importer compiles the graph to Slang itself (`MaterialShader.Resolve`), so no `.slang` appears beside it. The editor's *View the generated code* button shows the Slang the graph compiles to, read-only, and its side panel previews the material on a sphere, a cube or a plane. The value of an input pin that has no link is the node's `default.<pin>` property (see [formats](../assets/formats.md)).

What a `.slang` material shader has to contain, exactly:

- `#include "common.slang"`, which declares `Material` (the material as the GPU has it: its factors, and the bindless indices of its textures and samplers), `MaterialGraphOutput` (below), the bindless arrays
  `gTextures` and `gSamplers`, and the helpers of the engine's shaders. You can include more of the engine's shaders (`bsdf.slang`, for the BSDF's functions); they are all safe to include twice.
  **Only the engine's shaders can be included**: a live compile (the editor, a development run) looks for includes in the engine's shader folder and nowhere else, so the import looks there too, and a `#include` of a file of your project
  fails the import (and names the file) instead of compiling for the shipped game and not in the editor. Put what several shaders share in the shader itself, or make a visual shader of it.
- A function with exactly the signature above, called `evaluateMaterialGraph`. It must have no side effects and depend only on its arguments, the material and the textures.

What makes a `.slang` file a material shader is decided by one rule (`MaterialShaderSyntax`), which the importer, the resolver and the export check all use: it **defines** `MaterialGraphOutput evaluateMaterialGraph(...)` (a body, not a prototype or a call)
and has **no entry point** (`[shader("...")]`). Comments and the contents of strings do not count, so a library module that only mentions the function in a comment is a library module, not a shader, and imports nothing. A file with an
entry point is an ordinary shader module (it is imported and compiled as it is) and can never be a material's shader: a material that names it is shaded as a material without a shader, and the problem says why.

What it must **not** contain: a vertex or fragment entry point, push constants, a `#include` of a pass (`forward.slang`, `depth.slang`, `shadow.slang`) and a `#define USE_MATERIAL_GRAPH`. The engine puts your source in front of the
file of each pass that needs it, which brings the entry points and what they read. A file that does not define the function does not compile, and neither does one that declares a second
`forwardVs` or `forwardFs`.

The arguments:

| | |
|---|---|
| `material` | The material: `material.baseColor`, `material.emissiveMetallic`, `material.shading` (x roughness, y normal scale, z occlusion strength, w alpha cutoff), the texture slots below. See `Material` in `common.slang`. |
| `worldPos` | The position of the pixel, in world space **relative to the camera** (the engine draws camera-relative: the camera is at zero). |
| `worldNormal` | The geometric normal, normalized, in world space, turned toward the viewer for the back face of a double-sided material. It is not the material's normal map. |
| `viewDir` | The unit vector from the pixel to the camera. |
| `uv0`, `uv1` | The texture coordinates of the first and the second set. They are not transformed (a material's texture transform, `KHR_texture_transform`, is not applied to what a shader samples). |

What it returns (`MaterialGraphOutput`, in `common.slang`): `baseColor` (linear, 0 to 1), `alpha`, `metallic` and `roughness` (0 to 1; the roughness is kept at 0.045 or more), `normal` (world space; a zero or NaN normal is
replaced by the geometric one), `occlusion` (0 to 1, multiplied with the ambient occlusion of the frame) and `emissive` (cd/m2, as glTF's emissive strength is).

### What stays the material's

The shader replaces the base color texture and factor, the metallic-roughness, occlusion and emissive textures and factors, and the normal map. It does not replace:

- `unlit`: an unlit material shows the shader's `baseColor` as it is.
- The alpha mode and its cutoff: `blend` blends by the shader's `alpha`, `mask` discards the pixels whose `alpha` is under the cutoff, `opaque` ignores it.
- `doubleSided`.
- The layers: clearcoat (and its normal map), sheen, specular and ior, and anisotropy, as the material has them. The tangent frame they use is the mesh's own (its vertex tangents, turned over for a back
  face), exactly as for a material without a shader: an anisotropic material with a shader is shaded like the same material with the same values and no shader.

The shader's `normal` is the normal of the base layer; the clearcoat's is the geometric one (or its own normal map's), as for any material.

### Textures

A shader reaches the material's textures through the slots of the `Material`: the bindless index of a slot's texture is in `material.textures0`, `textures1`, and so on, and the index of its sampler in `samplers0`, and so on.
`texture.sample` nodes of a graph use these five:

| Slot | Texture | Sampler | Color space |
|---|---|---|---|
| `baseColor` | `material.textures0.x` | `material.samplers0.x` | sRGB |
| `metallicRoughness` | `material.textures0.y` | `material.samplers0.y` | linear |
| `normal` | `material.textures0.z` | `material.samplers0.z` | linear |
| `occlusion` | `material.textures0.w` | `material.samplers0.w` | linear |
| `emissive` | `material.textures1.x` | `material.samplers1.x` | sRGB |

A material without a texture in a slot has the engine's white texel there. A `texture.sample` node can name a **default texture** (its `texture` property) for its slot: it is used when the material does not name one itself for the
slot, and the first node of a slot wins. The compiler reports these (`MaterialGraphCompileResult.Textures`, the nodes that lead to the output), and `MaterialShader.Resolve` loads them with the color space of the table, which
is `MaterialMapper.IsSrgb`, the one rule for every place that loads a material's textures. A slot name that is not in the table samples `baseColor`.

### Depth and shadows

The depth prepass and the shadow maps draw opaque geometry with the engine's own pipelines, and blended geometry not at all: the shader does not change their silhouette. An **alpha-masked** material's silhouette is
what its alpha cuts out, so for it the engine builds the depth prepass and shadow variants from the same source as well (`depth.slang` and `shadow.slang` with your function in front of them): the forward pass, the prepass and
the shadows all discard the same pixels. In the shadow passes the `viewDir` you are given is the camera's, not the light's, and `uv0` and `worldPos` are those of the pixel the shadow map is drawing. `worldNormal` is turned
toward the camera there too (by which side of the surface the camera is on: `dot(normal, viewDir)`, since `SV_IsFrontFace` in a shadow map is the light's), so that a double-sided masked material whose alpha reads the normal cuts the same holes
in the shadow as on the screen; for a vertex normal that disagrees with the winding this is only as exact as the interpolated normal.

## In the editor: the visual shader editor

*+ > Visual shader* in the Assets panel makes a `.vshd`; select it and press *Open in Visual Shader Editor* (or double click it). The editor opens as a tab next to the Viewport.

![The Inspector for a visual shader: its name and path, and the button Open in Visual Shader Editor](../../assets/screenshots/graphics/vshd-inspector.png){ width="345" }

A new graph is a **Color**, a **Sample Texture** and the **Surface Output**, with the colour linked to the output's base colour:

![A new visual shader: the Color node linked to Surface Output, a Sample Texture node, the preview sphere and the status Compiles, 3 nodes, 1 link](../../assets/screenshots/graphics/vshd-new.png){ width="900" }

- The **canvas** (left) holds the nodes. Drag the background to pan. A pin is a circle coloured by its type and **filled when it has a link**.
- The **preview** (right) draws the material on a sphere, a cube or a plane. It follows the graph a moment after each edit, and you can turn the object by dragging on it.
- The **status line** under the canvas says *Compiles* or shows the first error; click the error to select the node it names.
- The **toolbar** has Save, Undo, Redo, Add node (Space), Frame the selected nodes, Duplicate (Ctrl+D), Minimap and, at the right, **View the generated code**.

**Adding a node.** Right click the canvas, or press Space or Tab over it: a search lists the nodes by category, and typing filters them. The quickest way is to **drag a link off a pin and let go on the empty canvas**: the search then lists only the nodes that fit that pin, and the one you pick is placed there and linked.

![Dragging a link off the rgb pin of Sample Texture and letting go: "Add a node for rgb", with mul typed and Multiply found under Math](../../assets/screenshots/graphics/vshd-link-drop.png){ width="300" }

**Try it: tint a texture.**

1. Open a new visual shader. Drag a link from the `rgb` pin of *Sample Texture* onto the empty canvas, type `mul` and press Enter: a **Multiply** node appears, with the texture on its `a` input.
2. Drag from the `rgb` pin of *Color* to the `b` input of the Multiply.
3. Drag from the Multiply's `result` to the `baseColor` input of *Surface Output*: the old link is replaced.
4. Click the white swatch of the *Color* node, choose a tint, and watch the sphere. The *Sample Texture* node reads the material's *Base color map* slot (its list says `baseColor`), so what the sphere shows of the texture depends on the material that uses the shader.
5. Press Ctrl+S (or the Save button). The status line says *Saved*, and every material that uses the graph is reloaded.

![The graph after the steps: Color and Sample Texture both feed Multiply, whose result goes to Surface Output's baseColor](../../assets/screenshots/graphics/vshd-editor-graph.png){ width="900" }

**Frames.** Select some nodes (drag a box on the empty canvas) and press *Frame the selected nodes*: a titled frame is drawn round them. Drag its title to move it with the nodes inside, drag its corner to resize it, and right click it to rename or delete it. It is only a note for the reader: it changes nothing in the compiled shader.

![Color and Sample Texture inside a frame titled Frame](../../assets/screenshots/graphics/vshd-frame.png){ width="900" }

**The generated code.** *View the generated code* opens a read-only window with the Slang that the graph compiles to, the same text the importer compiles into `imported/<path>.wshd`. The graph above reads:

![The Generated code window: the Slang function evaluateMaterialGraph, with n_tex_rgb multiplied by n_color_rgb and written to output.baseColor](../../assets/screenshots/graphics/vshd-generated-code.png){ width="762" }

```slang
float3 n_n4_result = (n_tex_rgb) * (n_color_rgb);
MaterialGraphOutput output;
output.baseColor = n_n4_result;
```

The window has a *Copy* button. The file the graph is saved in is plain XML (`<VisualShader>`, one `<Node>` for each node and one `<Link>` for each link: see [File formats](../assets/formats.md)), so a diff of two versions can be read.

**Using it.** Make a material (*+ > Material*), and drop the `.vshd` on its **Shader** field, or pick it from the field's list. A material that uses a visual shader has an *Edit Visual Shader* button in its inspector.

## How it is built

`MaterialShader.Resolve(files, assets, material)` (in `Weft.Content`) is the one place that reads a material's shader. It returns the shader's file, its Slang source, its default textures and every file all that was made from (the shader,
then those textures). The material library of the renderer and the editor's thumbnails both use it, so they agree on what a material's shader is and on what is wrong with it. A shader that cannot be used (the file is missing or damaged,
the graph has no `output.surface` or does not compile, a texture cannot be found) never throws: the problems are listed in `MaterialShader.Problems`, the library logs each as a warning once per time the material is built, and the
material is shaded as a material without a shader.

The renderer puts the source together with each pass (`MaterialShaderCompiler`): your source, then `#define USE_MATERIAL_GRAPH 1`, then `#include "forward.slang"` (or `depth.slang`, `shadow.slang`). With the define, the pass calls
`evaluateMaterialGraph` where it would sample the material's textures; the headers all have `#pragma once`, so there is nothing to strip from your source and its lines keep their numbers in the compiler's messages.
`ShaderLibrary.CompileSource` compiles such a module that does not come from a file, looking for its includes next to a file you name (`shaders://forward.slang`); it knows nothing about the passes.

The compiled pipelines belong to the renderer (`CustomShaderCache`), not to a material:

- **Built on another thread.** `SceneRenderer.CreateMaterial` starts the build and returns; the Slang compile and the pipeline creation never run on the frame (as for the engine's own pipelines, `ReloadablePipelines`). Until the build has
  finished (and been applied, at the start of a frame) the material is drawn as a material without a shader (standard shading, standard depth and shadows: all three agree). A thumbnail, which is drawn once and kept, waits for the build.
- **Shared and counted.** Materials with the same source (and the same alpha masking) share one build. When the last material that uses it is disposed (or reloaded with another shader), the pipelines are handed to the next frame to free,
  which destroys them once the frames in flight that may draw with them are done. Nothing grows with the number of times a graph is saved.
- **Registered under a name of its own.** What a shader tells the shader library (the files its modules depend on, its compile error in `ShaderLibrary.Errors`) is under a name that belongs to that one `CustomShader`: the same source is built for an opaque and a masked material, by
  the editor's viewport and its thumbnail renderer that share one library, and again after it was freed, and freeing one never forgets or clears what another registered. A shader that nothing holds any more but that has not been freed yet is held again, as the same build, when a material is made from
  the same source (a graph saved and undone); while it waits to be freed it does not rebuild for an engine shader's change (that would have to be waited for by whoever frees it), and rebuilds when it is held again if one changed.
- **Rebuilt when an engine shader changes.** A module made from your source depends on `forward.slang` (or the pass's file) and what they include; editing one of them rebuilds the pipelines of every custom material in the background, and the old ones stay
  in use until the new ones are ready. A build that fails leaves the old ones, logs, and shows in `ShaderLibrary.Errors` (the dev overlay). A shader whose first build failed (a broken engine shader, say) has no pipelines yet and is built again when the pass's file, or a file beside it, is fixed: a module that has not compiled depends on the pass file and on the engine shader files it could include.
- **Reloaded when the shader's file changes.** The shader file (and the textures its graph names) is one of the files the material is made from, as a parent material and the textures of its slots are: `MaterialLibrary.Reload(path)`
  reloads the materials that use it, a changed `.vshd` is reported by the hot reloader as a changed document (imported again first, see below), and a changed `.slang` by `ShaderLibrary.NotifyChanged` (which the material library listens to; it
  reloads on the thread that raised it, which is the one that polls the reloader and renders). The hot reloader's `ShadersChanged` reaches a renderer's library through one connection, `ScriptSession.WatchShaders(library)`: the runtime's
  library (`CreateShaderLibrary`) and the editor's viewport renderer (whose library the session does not make) both use it, so an edit to a `.slang` shader in a text editor changes the material in the editor's viewport as it does in a watched
  run. The Visual Shader Editor calls `Reload` on the visual shader it saved.

## In a shipped game

A shipped game (NativeAOT) has no shader compiler, so a custom shader reaches it **compiled**, the way the engine's own shaders do. Importing the game (`Weft.Runtime --import`, the editor's import, and the import a cooked export makes
in a copy of the game) makes one artifact for each material shader: `imported/<shader file>.wshd`, for a `.slang` file that defines `evaluateMaterialGraph` and for a `.vshd`. It holds the shader put together with
each of the engine's passes (`forward`, `depth` and `shadow`), for SPIR-V and for Metal shading language, so that an alpha-masked material has its prepass and shadow variants too. (An animation graph, `.wagh`, is not
imported, and neither is a `.slang` library module with no entry point; a visual shader that does not compile has no artifact, and every material that uses it warns when it loads.)

The artifact says what it was made from, and is imported again when any of it changes:

- the shader's Slang source (for a graph, what it compiles to), so editing the `.slang` file or the graph;
- the engine shaders it is put together with: the importer's fingerprint holds a hash of `forward.slang`, `depth.slang`, `shadow.slang` and what they include, directly or not (`common.slang`, `bsdf.slang`...: `MaterialShaderCompiler.EngineKey`), so editing one of them imports every material shader again.
  Another shader of the folder (the dev tools' `imgui.slang`, the UI's `ui.slang`) is not part of it, which is what lets the import (which looks at the program's `Shaders` folder, with all of them) and a watched run from the repository (which mounts the renderer's source folder alone as `shaders://`) agree on the key. The hash is worked out again only when one of
  those files changed (its length or time), not for each asset or each material;
- the Slang version and the shader ABI, as for any shader.

`MaterialShaderCompiler.Compile` takes the artifact first, and compiles only when there is none and the compiler is there. An artifact is taken when it was made from the source the renderer has. Where the compiler is (the editor, a
development build) it must also have been made with the engine shaders as they are now, otherwise it is compiled as before; so editing an engine shader in development never draws with a stale artifact. Where the compiler is not, the artifact is what the
game has, and is taken as it is.

A cooked export carries the artifacts (`imported/` is packed). The `.slang` source of an imported shader is replaced by its artifact, as for any imported asset (`MaterialShader.Precompiled`: the material library loads the shader from the
artifact alone). A `.vshd` stays in the pack as a cooked document, since the visual shader's compiled source and its default textures are read from it; the artifact is found by what the graph compiles to. The game draws the material as the editor does.

When a material's shader has no artifact (or one made from another source) and nothing can compile it, the material library logs **one warning** when the material is loaded, naming the material and the shader and what is missing, and draws the
material with the standard shading, as for a shader that does not compile (it is logged, not put in `ShaderLibrary.Errors`: that is for shaders that failed to build, which the dev overlay shows; this one is never built). It never repeats per frame.

### The export check

An export looks at the materials of the game before it writes anything (`MaterialShaderExportCheck`, which `GameExporter.Export` calls itself, so that no way of exporting can skip it): it throws an `ExportException` that lists a material whose custom shader is not imported, or is out of
date, so `Weft.Runtime --export` prints the lines and exits with code 2, and the editor's export job ends as failed with them, writing nothing. The editor's Export window shows the same lines early, as an **error**, once it has looked at the materials (a look that only reads
the materials and their shaders, not every asset, for an export that is not cooked, and that stops when you start the export or close the window); starting an export before the look has ended, or after a file changed, is still refused by the exporter. It matters when:

- the export is **not cooked**: the project is packed as it is, so its artifacts must already be there and current (import the game first, or export it cooked);
- the export is **cooked** and runs where there is no shader compiler (a NativeAOT `Weft.Runtime` that does not have the Slang libraries): the import in the copy cannot make the artifact; import the game where the compiler is, then export;
- the shader is a `.slang` file that does not define `evaluateMaterialGraph` (in code, not in a comment), which cannot be imported at all. (A file with an entry point is an ordinary shader, and a material that names it is shaded without a shader, with the problem logged when it loads.)

A cooked export where the compiler is has nothing to report: it makes the artifacts itself. The check reads the materials of the game folder only (not those of mods), and leaves out the folders an export never packs (`GameExporter.NeverPacked`).

### Visual shaders stay imported

A `.vshd` is an authored asset: its UID is written into the file (by the import, for a file that has none, or for a copy of another visual shader), and that is not an edit: the import key leaves the root's `uid` out. Saving a graph in the editor (a node moved,
a value changed) is noticed by the hot reloader, which imports the project again before it tells the material library, so the graph's artifact is never left out of date by a save, and a non-cooked export right after it is not refused. Re-importing
a graph from the asset browser keeps its row in `imported/assets.xml`.

## Thumbnails

The thumbnail and the preview of a material in the editor draw the sphere with the material's shader. The thumbnail's cache key includes the contents of the shader file and the files of the textures its graph names (the stamp of each file),
so editing either makes the thumbnail again.

## Where the code is

| What | Where |
|---|---|
| The graph's compiler and its texture bindings | `Source/Weft.Content/Materials/MaterialGraphCompiler.cs` (`MaterialGraphTexture`, `SampledSlots`) |
| The resolver | `Source/Weft.Content/Materials/MaterialShader.cs`; the color space of the slots, `MaterialMapper.IsSrgb` |
| `MaterialGraphOutput` and `Material` | `Source/Weft.Rendering/Shaders/common.slang` |
| The passes' use of the shader | `USE_MATERIAL_GRAPH` in `forward.slang`, `depth.slang`, `shadow.slang` |
| Putting them together, the pipelines and their lifetime | `Source/Weft.Rendering/MaterialShaders.cs` (`MaterialShaderCompiler`, `CustomShader`, `CustomShaderCache`), `ShaderLibrary.CompileSource`, `ReloadablePipelines` |
| The artifact: made, read, checked | `ShaderImporter` (`ImportMaterialShader`), `MaterialShaderArtifact`, `ShaderLibrary.LoadMaterialArtifact`, `MaterialShaderCompiler.Compile` |
| The syntax of a material shader | `Source/Weft.Content/Materials/MaterialShaderSyntax.cs` |
| The export check | `Source/Weft.Export/MaterialShaderExportCheck.cs` (called by `GameExporter.Export`), `Source/Weft.Editor/Exporting/ImportScan.cs` (the early look) |
| The materials that load a shader | `MaterialLibrary` (`BuildResource`, `Reload`) |
| Thumbnails | `Source/Weft.Editor/Thumbnails/ProjectThumbnailContent.cs`, `ThumbnailGpu.cs` |
| Tests | `Tests/Weft.Content.Tests/MaterialShaderTests.cs` (the resolver and the compiler's bindings), `Tests/Weft.Rendering.Tests/CustomMaterialShaderTests.cs` (composition, drawing, the prepass and the shadows, the tangent frame, the pipelines' lifetime, reloading), `Tests/Weft.Rendering.Tests/MaterialShaderArtifactTests.cs` (import, invalidation, no compiler, a cooked pack), `Tests/Weft.Export.Tests/MaterialShaderExportCheckTests.cs` and `ExporterShaderCheckTests.cs`, `Tests/Weft.Editor.Tests/ExportRealTests.cs`, `ExportShaderCheckTests.cs`, `MaterialShaderReloadTests.cs` and `MaterialGraphImportTests.cs`, `Tests/Weft.Editor.Tests/ThumbnailContentTests.cs` and `ThumbnailGpuTests.cs` |
