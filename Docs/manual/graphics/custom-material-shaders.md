# Custom material shaders

A `.wmat` material ([Materials](materials.md)) can use a custom **shader**—either a visual shader graph (`.vshd`) or a Slang file (`.slang`)—to compute surface properties per pixel instead of sampling the standard material textures and factors. The engine still shades the output with the standard PBR BSDF, lighting, shadows, and exposure.

## Slang material shader contract

A custom shader defines one pure function, `evaluateMaterialGraph`. Create a starter via **New > Shader** (`.slang`) or **New > Visual shader** (`.vshd`) in the Asset Browser.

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

**Required and forbidden contents:**

- **Must include `"common.slang"`** (declares `Material`, `MaterialGraphOutput`, `gTextures`, `gSamplers`, and engine helpers). Additional engine headers (such as `bsdf.slang`) are safe to include. Only engine shader headers can be included; `#include` of project files fails import.
- **Must define `evaluateMaterialGraph(...)` with a body** and have **no `[shader("...")]` entry points**. Files with entry points are treated as ordinary shaders and cannot be assigned to a material.
- **Must not contain** vertex/fragment entry points, push constants, `#define USE_MATERIAL_GRAPH`, or `#include` of pass files (`forward.slang`, `depth.slang`, `shadow.slang`). The engine prepends your source to each required pass automatically.

### Inputs and outputs

| Parameter | Description |
| --- | --- |
| `material` | GPU material parameters (`baseColor`, `emissiveMetallic`, `shading` = roughness / normal scale / occlusion strength / alpha cutoff) and bindless texture/sampler indices. |
| `worldPos` | Pixel world position **relative to the camera** (camera is at origin). |
| `worldNormal` | Normalized geometric world normal (flipped toward the viewer on back faces of double-sided materials). |
| `viewDir` | Unit vector from the pixel toward the camera. |
| `uv0`, `uv1` | Raw vertex UV sets (`KHR_texture_transform` is not applied automatically). |

`MaterialGraphOutput` returns `baseColor` (linear 0–1), `alpha`, `metallic` (0–1), `roughness` (0–1, clamped to at least 0.045), `normal` (world space; zero/NaN falls back to `worldNormal`), `occlusion` (0–1, multiplied with frame AO), and `emissive` (cd/m²).

### What remains on the material

The shader replaces base color, metallic-roughness, occlusion, emissive, and base normal map evaluation. The material still controls:

- `unlit` (outputs `baseColor` directly), `doubleSided`, and alpha mode (`opaque`, `mask` with cutoff, or `blend` using `alpha`).
- Extra BSDF layers: clearcoat (and its normal map), sheen, specular, IOR, and anisotropy (using the mesh's vertex tangent frame).

### Material texture slots

Access material textures via `gTextures` and `gSamplers` using these bindless slot indices (empty slots contain a white texel):

| Graph slot | Texture index | Sampler index | Color space |
| --- | --- | --- | --- |
| `baseColor` | `material.textures0.x` | `material.samplers0.x` | sRGB |
| `metallicRoughness` | `material.textures0.y` | `material.samplers0.y` | linear |
| `normal` | `material.textures0.z` | `material.samplers0.z` | linear |
| `occlusion` | `material.textures0.w` | `material.samplers0.w` | linear |
| `emissive` | `material.textures1.x` | `material.samplers1.x` | sRGB |

In a visual shader, a `texture.sample` node's `texture` property sets a default texture used when the material leaves that slot empty (first node per slot wins; unknown slot names fall back to `baseColor`).

### Depth and shadows

- **Opaque and blended materials** use standard depth prepass and shadow pipelines (the shader does not alter silhouettes).
- **Alpha-masked materials** compile custom depth prepass and shadow-map variants from your shader so cut-outs match across passes. In shadow passes, `viewDir` is the camera's view direction and `worldNormal` faces the camera so double-sided alpha cutouts match the screen.
- **Ray-traced shadows limitation:** Shadow rays cannot execute custom material shaders; alpha cut-outs for [ray-traced shadows](ray-traced-shadows.md) use only `baseColor` texture alpha × material alpha. Custom alpha logic casts solid ray-traced shadows.

## Visual Shader Editor

Create a graph with **New > Visual shader** (`.vshd`) in the Assets panel, then double-click it or click **Open in Visual Shader Editor** in the Inspector.

![The Inspector for a visual shader: its name and path, and the button Open in Visual Shader Editor](../../assets/screenshots/graphics/vshd-inspector.png){ width="345" }

A new `.vshd` starts with **Color**, **Sample Texture**, and **Surface Output**:

![A new visual shader: the Color node linked to Surface Output, a Sample Texture node, the preview sphere and the status Compiles, 3 nodes, 1 link](../../assets/screenshots/graphics/vshd-new.png){ width="900" }

- **Canvas:** Drag the background with the middle mouse button to pan; `F` shows the selected nodes, or the whole graph. Pins are colored by type and filled when linked; unlinked pins use `default.<pin>`.
- **Preview:** Interactive sphere, cube, or plane preview on the right; updates automatically after edits.
- **Status bar:** Displays *Compiles* or the first error (click an error to select its node).
- **Toolbar:** Save (`Ctrl+S`), Undo/Redo, Add a node (`Space`), Duplicate (`Ctrl+D`), Put the selected nodes in a frame, Show the selected nodes (`F`), Map, and **View the generated code**.

**Adding and linking nodes:** Press `Space`/`Tab` or right-click to search nodes, or drag a link off any pin onto empty canvas to filter compatible nodes and connect automatically:

![Dragging a link off the rgb pin of Sample Texture and letting go: "Add a node for rgb", with mul typed and Multiply found under Math](../../assets/screenshots/graphics/vshd-link-drop.png){ width="293" }

**Example — tint a texture:**

1. Drop a texture on **Sample Texture** from the Assets panel, or press its button to pick one: the node shows it.
2. Drag from `Sample Texture.rgb` onto empty space, type `mul`, and press Enter to insert **Multiply** (`a` connected).
3. Link `Color.rgb` to `Multiply.b`, and `Multiply.result` to `Surface Output.baseColor`.
4. Pick a tint in **Color** and press `Ctrl+S` to save and hot-reload all materials using this shader.

![The graph after the steps: Color and Sample Texture, which shows a brick texture, both feed Multiply, whose result goes to Surface Output's baseColor; the preview sphere has the bricks](../../assets/screenshots/graphics/vshd-editor-graph.png){ width="900" }

**Frames:** Select nodes and click **Put the selected nodes in a frame** to group them visually (drag title to move together, drag corner to resize, right-click to rename/delete; no effect on compiled output).

![Color and Sample Texture inside a frame titled Frame](../../assets/screenshots/graphics/vshd-frame.png){ width="900" }

**Generated code:** Click **View the generated code** to inspect or copy the Slang generated from the graph. Visual shaders save only plain XML (`.vshd`, see [File formats](../assets/formats.md)); no `.slang` file is written beside them.

![The Generated code window: the Slang function evaluateMaterialGraph, with n_tex_rgb multiplied by n_color_rgb and written to output.baseColor](../../assets/screenshots/graphics/vshd-generated-code.png){ width="760" }

**Assigning to a material:** Drop the `.vshd` or `.slang` onto a `.wmat` material's **Shader** field in the Inspector. Materials with a visual shader show an **Edit Visual Shader** button.

## Hot reload, compilation, and shipping

- **Background compilation & fallback:** Custom pipelines compile off the render thread; while building (or if a shader is missing or fails to compile), the material renders with standard shading and logs one warning. Material thumbnails and previews automatically update when the shader or its referenced textures change.
- **Hot reload:** Saving a `.vshd` in the Visual Shader Editor or editing a `.slang` file on disk in the editor or `--watch` mode automatically recompiles and swaps the shader in place.
- **Precompiled artifacts:** Shipped NativeAOT games include no shader compiler. Importing (`Weft.Runtime --import`, editor import, or `--export --cooked`) compiles each material shader (`.slang` and `.vshd`) into `imported/<path>.wshd` containing SPIR-V and Metal variants for `forward`, `depth`, `shadow`, and `forwardrt` passes. Artifacts invalidate automatically when the shader source, referenced engine shader headers, or Slang ABI changes.
- **Export validation:** Before writing files, `--export` and the editor's Export window verify that every game material's custom shader has an up-to-date `.wshd` artifact and defines `evaluateMaterialGraph`. Run `--import` or export with `--cooked` (on a build with the Slang compiler) to generate missing artifacts.
