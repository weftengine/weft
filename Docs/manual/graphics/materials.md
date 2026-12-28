# Materials

Weft uses a physically based metallic-roughness BSDF matching glTF 2.0 (plus clearcoat, sheen, specular, IOR, and anisotropy). Models carry embedded materials; you can override them with `.wmat` assets.

For BSDF math and shader-pass internals, see [BSDF](../../engine/graphics/bsdf.md).

## Creating and assigning a material

In the [Assets panel](../editor/assets-panel.md), click **New > Material** to create a `.wmat` file. Select it to edit it in the [Inspector](../editor/graphs.md#material-inspector), under a picture of it that you can turn.

![The material's inspector: a lit red ball, then Shader (None), Parent (None), Alpha mode, Double sided and the Surface values Base color, Alpha, Metallic, Roughness, Normal scale, Occlusion strength, Emissive, Unlit, and the texture slots](../../assets/screenshots/graphics/material-inspector-full.png){ width="345" }

To assign a material:
- Drag a `.wmat` onto **Model renderer > Material** in the Inspector (replaces all materials on the model).
- Or drag a `.wmat` directly onto a mesh in the [Viewport](../editor/viewport.md#dropping-materials-on-models) to assign a single slot via **Material slots** (hold **Shift** to replace all materials).

![The Model renderer of the WaterBottle: Model is WaterBottle.glb and Material is Lacquer.wmat](../../assets/screenshots/getting-started/first-game-material-assigned.png){ width="345" }

## `.wmat` format and inheritance

```xml
<Material version="1" parent="res://materials/base.wmat">
  <Color name="baseColor" value="0.95 0.64 0.54 1"/>
  <Float name="metallic" value="1"/>
  <Float name="roughness" value="0.55"/>
</Material>
```

- **`parent`**: optional `res://` or `uid://` path; inherits parameters, textures, `alphaMode`, `alphaCutoff`, and `doubleSided`. Materials that name the same texture file share it, so variants of a parent cost no texture memory of their own.
- **`shader`**: optional `.slang` or `.vshd` [custom material shader](custom-material-shaders.md); omit to use the built-in PBR BSDF.

### Parameters

| Parameter | Type | Default | Notes |
| --- | --- | --- | --- |
| `baseColor` | `Color` | `1 1 1 1` | Linear/sRGB base colour and alpha |
| `metallic` | `Float` | `0` | `0` = dielectric, `1` = metal |
| `roughness` | `Float` | `0.5` | `0.05` (mirror) to `1` (matte) |
| `normalScale` | `Float` | `1` | Normal map strength |
| `occlusionStrength` | `Float` | `1` | Ambient occlusion strength |
| `emissive` | `Vec3` | `0 0 0` | Emissive radiance in cd/m² (sunlit white ≈ 25,000) |
| `unlit` | `Bool` | `false` | Skip lighting |
| `clearcoat` / `clearcoatRoughness` | `Float` | `0` / `0` | Clearcoat layer |
| `sheenColor` / `sheenRoughness` | `Color` / `Float` | `0 0 0` / `0` | Fabric sheen layer |
| `specular` / `specularColor` / `ior` | `Float` / `Color` / `Float` | `1` / `1 1 1` / `1.5` | Dielectric specular |
| `anisotropyStrength` / `anisotropyRotation` | `Float` | `0` / `0` | Anisotropic highlights |

**Texture slots:** sRGB (`baseColor`, `emissive`, `sheenColor`, `specularColor`) and linear (`metallicRoughness`, `normal`, `occlusion`, `clearcoat`, `clearcoatRoughness`, `clearcoatNormal`, `sheenRoughness`, `specular`, `anisotropy`).

## Parameter reference

![A grid of 25 spheres with the same copper base color: metallic from 0 to 1 across, roughness from 0.05 to 1 down](../../assets/screenshots/graphics/materials-metallic-roughness.jpg){ width="720" }
*Metallic 0 → 1 (left to right) and roughness 0.05 → 1 (top to bottom).*

![An opaque red sphere, a blended blue sphere through which a red cube is seen, a masked panel of round leaves with a leaf-shaped shadow, and an orange emissive sphere](../../assets/screenshots/graphics/materials-alpha-emissive.jpg){ width="720" }
*`alphaMode`: `opaque`, `blend` (no shadows), `mask` (`alphaCutoff`), and `emissive`.*

![Two brick walls lit from the side, the left one with only a base color texture, the right one with a normal map as well: the mortar and the bricks have relief](../../assets/screenshots/graphics/materials-normal-map.jpg){ width="720" }
*Base colour only (left) vs. base colour + normal map (right).*

![Four spheres: a red one, the same with a clearcoat that adds a small sharp highlight, a dark purple one, and the same with a sheen that brightens its rim](../../assets/screenshots/graphics/materials-layers.jpg){ width="720" }
*Clearcoat and sheen layers.*

## From Luau

```lua
local mat = materials:load("res://materials/copper_rough.wmat")
world:set(entity, world:component("ModelRenderer"), {
	Model = models:load("res://models/sphere.glb"),
	Material = mat,
})
```

A `.wmat` is read in the background the first time something is drawn with it, and until it is ready the model keeps its own material (a terrain layer is grey), so no frame waits for its textures.

Editing a `.wmat`, its parent, its shader, or any referenced texture hot-reloads the material in place. The inspector follows the file too, so a `.wmat` can be edited in both places: a change made in the inspector goes on top of what the file says. The inspector writes the whole file again, so XML comments in it are not kept.
