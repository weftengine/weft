# Custom material shaders

A material (a `.wmat`, see [Materials](materials.md)) can have a **shader** of its own: a material graph (`.wgph`, made in the editor's material graph panel) or a Slang file (`.slang`) that says what the surface looks like at each pixel,
instead of the material's textures and factors. The engine shades what the shader gives with the same BSDF as every other material, lit by the same lights, shadowed and exposed in the same way.
Everything that is not the surface's own color (the layers of the material, the alpha mode, the sidedness) stays the material's.

## What a shader is

A shader is Slang source that defines one function. A graph is compiled to it (`MaterialGraphCompiler`); a `.slang` file is it as you wrote it.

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

What a `.slang` material shader has to contain, exactly:

- `#include "common.slang"`, which declares `Material` (the material as the GPU has it: its factors, and the bindless indices of its textures and samplers), `MaterialGraphOutput` (below), the bindless arrays
  `gTextures` and `gSamplers`, and the helpers of the engine's shaders. You can include more of the engine's shaders (`bsdf.slang`, for the BSDF's functions); they are all safe to include twice.
- A function with exactly the signature above, called `evaluateMaterialGraph`. It must have no side effects and depend only on its arguments, the material and the textures.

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
the shadows all discard the same pixels. In the shadow passes the `viewDir` you are given is the camera's, not the light's, and `uv0` and `worldPos` are those of the pixel the shadow map is drawing.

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
- **Rebuilt when an engine shader changes.** A module made from your source depends on `forward.slang` (or the pass's file) and what they include; editing one of them rebuilds the pipelines of every custom material in the background, and the old ones stay
  in use until the new ones are ready. A build that fails leaves the old ones, logs, and shows in `ShaderLibrary.Errors` (the dev overlay).
- **Reloaded when the shader's file changes.** The shader file (and the textures its graph names) is one of the files the material is made from, as a parent material and the textures of its slots are: `MaterialLibrary.Reload(path)`
  reloads the materials that use it, a changed `.wgph` is reported by the hot reloader as a changed document, and a changed `.slang` by `ShaderLibrary.NotifyChanged` (which the material library listens to).
  The editor's material graph panel calls `Reload` on the graph it saved.

A shipped game (NativeAOT, with no shader compiler) cannot build these pipelines from source: its materials with a custom shader are drawn as materials without one, with a warning in the log.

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
| The materials that load a shader | `MaterialLibrary` (`BuildResource`, `Reload`) |
| Thumbnails | `Source/Weft.Editor/Thumbnails/ProjectThumbnailContent.cs`, `ThumbnailGpu.cs` |
| Tests | `Tests/Weft.Content.Tests/MaterialShaderTests.cs` (the resolver and the compiler's bindings), `Tests/Weft.Rendering.Tests/CustomMaterialShaderTests.cs` (composition, drawing, the prepass and the shadows, the tangent frame, the pipelines' lifetime, reloading), `Tests/Weft.Editor.Tests/ThumbnailContentTests.cs` and `ThumbnailGpuTests.cs` |
