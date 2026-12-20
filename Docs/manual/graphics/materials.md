# Materials: the BSDF

Every lit surface in the renderer is shaded with one BSDF, written once in `Source/Weft.Rendering/Shaders/bsdf.slang`. The forward pass lights its pixels with it (`forward.slang`), and a path
tracer that checks the renderer against a reference will call the same functions, which is what makes it a valid reference. This page describes the BSDF, how it keeps its energy
(multiple-scattering compensation and the DFG table it needs), and the units and conventions. `Weft.Rendering/BsdfMath.cs` is its twin on the CPU, written the same way, and the tests compare the
shader with it.

The material layout is glTF's metallic-roughness: base color, metallic, roughness, and the occlusion and emissive terms (see [Rendering](../../engine/graphics/rendering.md)), and the layers of the glTF extensions clearcoat, sheen, specular, ior and anisotropy,
which are more lobes of the same BSDF ([The glTF layers](#the-gltf-layers)).

## Runtime `.wmat` materials

Models carry their own embedded materials, and entities can override them with a `.wmat` material asset via `ModelRenderer.Material` (or `RenderScene.MaterialOverride` in C#).

- **Loading:** `materials:load(path)` in Luau (or `MaterialLibrary.Load` in C#) resolves a `.wmat` path or `uid://…` to a stable id.
- **Inheritance:** A `.wmat` can set `parent="res://…"` to inherit parameters, textures, `alphaMode`, `alphaCutoff`, and `doubleSided` from its parent chain, overriding only what it lists.
- **Standard BSDF parameters:** `baseColor` (`Color`/`Vec4`/`Vec3`), `metallic` (`Float`), `roughness` (`Float`), `normalScale` (`Float`), `occlusionStrength` (`Float`), `emissive` (`Vec3`/`Color`), `unlit` (`Bool`), plus R1.2 extensions (`clearcoat`, `clearcoatRoughness`, `clearcoatNormalScale`, `sheenColor`, `sheenRoughness`, `specular`, `specularColor`, `ior`, `anisotropyStrength`, `anisotropyRotation`).
- **Standard texture slots:** sRGB (`baseColor`, `emissive`, `sheenColor`, `specularColor`) and linear (`metallicRoughness`, `normal`, `occlusion`, `clearcoat`, `clearcoatRoughness`, `clearcoatNormal`, `sheenRoughness`, `specular`, `anisotropy`).
- **Hot reload:** Editing a `.wmat`, any parent in its chain, its shader file or a referenced texture reloads the affected GPU materials in place under their existing ids.
- **Shader (optional):** `shader` is optional on `.wmat`; omitting it uses the parent's shader or the built-in PBR BSDF. Both `.slang` files and `.vshd` visual shaders are accepted: see [Custom material shaders](custom-material-shaders.md) for what such a shader contains, how it is built and when it is reloaded.
- **Editor inspector:** Selecting a `.wmat` in the Asset Browser shows a live 256×256 preview sphere and edits its shader, parent, alpha mode, sidedness, BSDF parameters, and texture slots live. Clearing `Shader` reverts to the built-in PBR BSDF, new `.wmat` materials can be created from the Asset Browser **New** menu without needing a `.slang` shader, and an inline **Edit Visual Shader** button opens the Visual Shader Editor when `Shader` points to a `.vshd`.
- **Visual shaders (`.vshd`):** Authoring a visual shader (`const.*`, `input.*`, `texture.sample`, `math.*` -> `output.surface`) in the ImNodes **Visual shader** editor compiles deterministic Slang (`evaluateMaterialGraph`) alongside the `.vshd` on save; the material that uses the visual shader is shaded by it ([Custom material shaders](custom-material-shaders.md)).

## What the parameters look like

A material is a handful of numbers; this is what they do to a sphere. The pictures are made with `.wmat` files and one `ModelRenderer.Material` each.

```xml
<!-- res://materials/copper_rough.wmat -->
<Material version="1">
  <Color name="baseColor" value="0.95 0.64 0.54 1"/>
  <Float name="metallic" value="1"/>
  <Float name="roughness" value="0.55"/>
</Material>
```

```lua
local sphere = world:create_entity("sphere")
world:set(sphere, world:component("Transform"), { Position = Vector3(0, 1, 0), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
world:set(sphere, world:component("ModelRenderer"), {
	Model = models:load("res://models/sphere.glb"),
	Material = materials:load("res://materials/copper_rough.wmat"),   -- replaces the model's own material
})
```

### Metallic and roughness

![A grid of 25 spheres with the same copper base color: metallic from 0 to 1 across, roughness from 0.05 to 1 down](../../assets/screenshots/graphics/materials-metallic-roughness.jpg){ width="720" }

*Metallic from 0 (left) to 1 (right) in five steps, roughness 0.05, 0.25, 0.5, 0.75 and 1 (top to bottom), `baseColor` 0.95 0.64 0.54. The top row's bright dot is the sun; a rough surface spreads it, a metal tints it with the base color.*

A non-metal reflects 4 % of the light at a straight look and shows its `baseColor` as diffuse color; a metal has no diffuse color and reflects with its `baseColor`. Values between 0 and 1 are for the transition (a dust on a metal), not for a material that is "a bit metallic".

### Alpha, emissive and sidedness

![An opaque red sphere, a blended blue sphere through which a red cube is seen, a masked panel of round leaves with a leaf-shaped shadow, and an orange emissive sphere](../../assets/screenshots/graphics/materials-alpha-emissive.jpg){ width="720" }

*`alphaMode` opaque, blend, mask and an emissive material.*

- `alphaMode="blend"` (here `baseColor` 0.2 0.5 1 0.4) draws the surface over what is behind it. A blended surface does not cast a shadow (see [Shadows](shadows.md)).
- `alphaMode="mask"` with `<Texture name="baseColor" ref="res://textures/leaves.png"/>` draws only the pixels whose alpha is at least `alphaCutoff` (0.5): sharp edges, no sorting, and the shadow has the same holes. `doubleSided="true"` for a panel that is seen from both sides.
- `<Vec3 name="emissive" value="80000 30000 3000"/>` adds light of its own, in cd/m² ([the units](tone-mapping.md#units-light-is-photometric)): a lit white surface in sunlight is about 25 000, so a glowing material needs tens of thousands. It does not light other surfaces by itself; put a light there too.

### Normal maps

![Two brick walls lit from the side, the left one with only a base color texture, the right one with a normal map as well: the mortar and the bricks have relief](../../assets/screenshots/graphics/materials-normal-map.jpg){ width="720" }

*The same two textures (made for this page, not from a photograph): `<Texture name="baseColor" ref="res://textures/brick_color.png"/>`, and on the right also `<Texture name="normal" ref="res://textures/brick_normal.png"/>`.*

A normal map changes the direction the light sees without changing the geometry, so it shows in the lighting only and is lit by every light; it needs the model to have texture coordinates (and tangents, which the importer makes for a model that has none).
`normalScale` scales how strong it is.

### The layers: clearcoat and sheen

![Four spheres: a red one, the same with a clearcoat that adds a small sharp highlight, a dark purple one, and the same with a sheen that brightens its rim](../../assets/screenshots/graphics/materials-layers.jpg){ width="720" }

*`clearcoat` 1 with `clearcoatRoughness` 0.03 on a rough red base, and `sheenColor` 0.9 0.8 1 with `sheenRoughness` 0.4 on a rough purple one.*

These are the glTF layers described [below](#the-gltf-layers), set in a `.wmat` by the parameters of [the list above](#runtime-wmat-materials).

### Try it

1. Make `res://materials/copper_rough.wmat` and put it on the sphere of [A first scene](index.md#a-first-scene).
2. Change `metallic` to 0, then `roughness` to 0.05: the surface goes from a metal to a glossy plastic.
3. Add `alphaMode="blend"` to the `<Material>` and a fourth number to `baseColor` (`0.95 0.64 0.54 0.3`).
4. Duplicate it as a child material (`parent="res://materials/copper_rough.wmat"`) that only changes `roughness`: the parent's other values stay.

## Making a material in the editor

In the Assets panel, **+ > Material** makes a `.wmat` in the folder shown, with its name open for editing. Select it: the Inspector shows a preview sphere, the shader and parent, the alpha mode, and the surface values.

![The new material's inspector: a lit red sphere, then Shader (None), Parent (None), Alpha mode, Double sided and the Surface values Base color, Alpha, Metallic, Roughness, Normal scale, Occlusion strength, Emissive, Unlit, and the texture slots](../../assets/screenshots/graphics/material-inspector-full.png){ width="345" }

A material with no shader uses the built-in PBR one. A value is a slider or a number (drag it, or double click to type), a colour has a swatch, and a texture slot is a file field that takes a texture dragged from the Assets panel. The file is written when an edit is finished (a drag is written when you let go), and the sphere follows every change.

To use it, drag the `.wmat` onto the **Material** field of an entity's *Model renderer* (the field says *None* until then; the small cross clears it):

![The Model renderer of the WaterBottle: Model is WaterBottle.glb and Material is Lacquer.wmat](../../assets/screenshots/getting-started/first-game-material-assigned.png){ width="345" }

**Try it: a red lacquer bottle.**

1. In `Assets`, **+ > Material**, type `Lacquer` and press Enter.
2. Select it and set *Base color* to `0.85 0.12 0.10`, *Metallic* to `0.02` and *Roughness* to `0.28`.
3. Select an entity that has a model and drag `Lacquer.wmat` onto its *Material* field. The model, every part of it, is drawn with the material ([a part at a time](#one-material-for-each-part-of-a-model) needs *Material slots*).
4. Make a second material with *Parent* set to `Lacquer` and a different *Base color*: it inherits everything else, and a value it sets itself is highlighted.

The file the editor wrote for step 2 is small, because it lists only what differs from the defaults:

```xml
<Material version="1" uid="uid://azqkqbnjn81t6">
  <Color name="baseColor" value="0.85 0.12 0.1 1"/>
  <Float name="metallic" value="0.024"/>
  <Float name="roughness" value="0.276"/>
</Material>
```

## One material for each part of a model

`ModelRenderer.Material` replaces **every** material of the model. A model with several materials (the toy car has `ToyCar`, `Fabric` and `Glass`) can be restyled part by part with the **`MaterialSlots`** component instead. A model's *slots* are its materials, in the order of the file; each is named by its material and numbered from 0, and every mesh that uses a material is drawn with the slot's `.wmat` when the slot has one.

![The toy car with its own materials, a dark green car with flames, and the same car after two slots were replaced: a glossy blue body and tinted glass, the red cloth as it was](../../assets/screenshots/graphics/material-slots-before-after.jpg){ width="720" }

*Left: the model's own materials. Right: `MaterialSlots` with `Candy.wmat` in the slot `ToyCar` (a blue clearcoat) and `Smoke.wmat` in `Glass` (a blended dark blue); `Fabric` is not overridden.*

**Which material a mesh gets**, in this order:

1. the slot's own material, when the entity's `MaterialSlots` has one for it;
2. else `ModelRenderer.Material`, the one that replaces every slot, when it is set;
3. else the model's own material.

A slot that is 0 (empty) is not overridden. A slot the model does not have is ignored, so one `MaterialSlots` can stay on an entity when its model is swapped for another. Blending, alpha cutoff, double-sidedness, a [custom shader](custom-material-shaders.md) and the shadow of the mesh all follow the material the mesh is drawn with, as they do for `ModelRenderer.Material`.

### In a scene

`MaterialSlots` is a component like any other: a scene writes only the slots that are set, as `Slot0` to `Slot15`, each a [material reference](../assets/assets.md) (`path|uid`).

```xml
<Entity id="3" name="ToyCar">
  <ModelRenderer Model="res://models/ToyCar.glb|uid://ecmvxwatswhj8"/>
  <MaterialSlots Slot0="res://materials/Candy.wmat|uid://azqkqbnjn81t6" Slot2="res://materials/Smoke.wmat"/>   <!-- slot 1, Fabric, keeps its own -->
  <Transform Position="0 0 0" Rotation="0 0 0 1" Scale="30 30 30"/>
</Entity>
```

A scene from before the component loads unchanged: an entity without `MaterialSlots` is drawn as it was. In a [prefab](../scenes/prefabs.md) the component is saved with the rest, and an instance that sets one slot keeps only that slot as an override (`<MaterialSlots Slot1="..."/>` in the instance's element), so the other slots keep following the prefab.

### In the editor

Select an entity that has a *Model renderer* and use **Add component > Material slots**. The component lists **one row for each material of the model**, named as the model names its material, and nothing for the slots the model does not have:

![The Inspector: the Model renderer with ToyCar.glb, and Material slots with the rows ToyCar (Candy.wmat), Fabric (Fabric (model's own), grey) and Glass (Smoke.wmat)](../../assets/screenshots/graphics/material-slots-inspector.png){ width="345" }

An empty row is grey and says which material the model has there; drag a `.wmat` from the Assets panel onto a row or press it to pick one, and the small cross puts the slot back. Every change is one step of **Edit > Undo**. A model with two materials of one name (or of none) gets rows named `0: Material`, `1: Material` (or `Slot 1`). The component has room for 16 slots; a model with more keeps its own materials for the rest, and the Inspector says so.

**Drop a material on the model.** The quickest way: drag a `.wmat` from the Assets panel over the model in the Viewport (the [picture in the editor chapter](../editor/editor.md#the-viewport) shows it). The mesh under the pointer is outlined, and a tooltip says where the material would go, such as `ToyCar > Glass`. Let go and the slot of that mesh gets the material (the *Material slots* component is added if the entity has none); the entity is selected, and it is one step of **Edit > Undo**. **Hold Shift** while you let go (`ToyCar > all materials`) to replace every material of the model with it, which sets the *Material* of the *Model renderer* and leaves the slots alone. Other meshes that use the same material are drawn with it too, since a slot is a material, not a mesh. A drop on an entity without a model, on empty space, or on a slot beyond the first 16 changes nothing, and the tooltip says why. On a [prefab](../scenes/prefabs.md) instance the change is an override of that instance, like an edit in the Inspector.

The mesh under the pointer is found with a ray against the box of each mesh of the model, so a thin part is hit where its box is, a little outside a curved or tilted shape.

### From Luau

The component's fields are `Slot0` to `Slot15`; scripts can set them as any other field (`world:set(entity, MaterialSlots, { Slot2 = material })` changes only that field). A slot is easier to find by its name, so `models` can look it up and set it:

```lua
local car = models:load("res://models/ToyCar.glb")
local Transform, ModelRenderer = world:component("Transform"), world:component("ModelRenderer")
local entity = world:create_entity("car")
world:set(entity, ModelRenderer, { Model = car })

print(models:slot_count(car))              --> 3
print(models:slot_name(car, 2))            --> Glass
print(models:slot_index(car, "Glass"))     --> 2, or -1 for a name the model does not have

local candy = materials:load("res://materials/Candy.wmat")
models:set_material_slot(world, entity, "ToyCar", candy)   -- by name: the first slot with that name
models:set_material_slot(world, entity, 2, materials:load("res://materials/Smoke.wmat"))   -- by index, counted from 0
models:set_material_slot(world, entity, "Glass", 0)        -- 0 puts the slot back
```

`set_material_slot` adds the `MaterialSlots` component when the entity has none and returns `true`; it returns `false`, and changes nothing, when the entity has no `ModelRenderer`, the model has no such slot (or it is beyond the 16 that can be replaced). `world:get(entity, MaterialSlots).Slot2` reads a slot back (a material id, 0 for none).

### Why a component of numbered fields

A component is a block of numbers of a fixed size, so a list of any length cannot be one field. `MaterialSlots` is a second component with sixteen asset fields rather than a list for these reasons: it needs no new kind of field, every part of the engine that handles components (the scene files, [prefab](../scenes/prefabs.md) overrides, undo, the Inspector, scripts) handles it unchanged, `ModelRenderer` and the scenes made before keep their meaning, and 16 materials are more than a game model has in practice. The C# side is `MaterialSlots.Get(slot)` and `Set(slot, id)`, and `ModelLibrary.MaterialNamesOf(model)` is the names.

## Conventions

- Directions point **away from the surface**: `N` is the normal, `V` goes toward the viewer, `L` toward the light, and `H = normalize(L + V)`. `NoV`, `NoL`, `NoH` and `VoH` are their dot products.
- A BSDF's value `f` is per steradian and **does not include the cosine** `NoL`: the caller multiplies by it. The luminance a light adds is `f * illuminance * NoL`, with the light's illuminance
  (lux on a surface perpendicular to the light: the sun's lux, a point light's candela over distance squared, see [Exposure and tone mapping](tone-mapping.md)); `f` in 1/sr times lux is cd/m².
- **Roughness** is glTF's perceptual roughness `r` (0 is a mirror, 1 is fully rough). The GGX functions take `alpha = r * r`, never below `0.002` (a perfect mirror has a delta lobe that no point light
  can show; the forward pass also keeps `r` at 0.045 or more).
- **Base color** is linear. A metal's base color is its reflectance at normal incidence (`f0`); what is not metal reflects 4 % (`f0 = 0.04`, a refractive index of 1.5) and has a diffuse color of
  `baseColor * (1 - metallic)`.

## The lobes

A surface has a diffuse lobe and a specular lobe.

**Specular:** the Cook-Torrance microfacet lobe `D * V * F`, with GGX for the normal distribution (Walter, Marschner, Li and Torrance, *Microfacet Models for Refraction through Rough Surfaces*,
2007), Smith's height-correlated masking-shadowing (Heitz, *Understanding the Masking-Shadowing Function in Microfacet-Based BRDFs*, 2014) folded into the visibility term, and Schlick's Fresnel
(*An Inexpensive BRDF Model for Physically-based Rendering*, 1994) from `f0` at normal incidence to `f90` at grazing angles (`f90` is 1 for a metallic-roughness material; it is a parameter of the
surface so that `KHR_materials_specular` can lower it):

```
D(H)        = alpha² / (π (NoH² (alpha² - 1) + 1)²)        (evaluated as alpha² / (π (sin²θH + alpha² cos²θH)²), the same, with sin²θH from |N × H|²)
V(NoV, NoL) = G2 / (4 NoL NoV) = 0.5 / (NoL sqrt(NoV² (1 - alpha²) + alpha²) + NoV sqrt(NoL² (1 - alpha²) + alpha²))
F(VoH)      = f0 + (f90 - f0) (1 - VoH)⁵
```

**Diffuse:** Lambert's `diffuseColor / π`, as the engine always had it, times a weight that takes the light the specular lobe reflects out of the diffuse one (below). The glTF specification
describes the same two lobes (its appendix on the BRDF).

The BSDF is `f = diffuse + specular * specularScale`, where `specularScale` and the diffuse weight come from the energy of the surface at the angle it is seen from.

## Energy and the multiple-scattering compensation

A microfacet model computes the light that bounces **once** off a microfacet. On a rough surface some of that light is blocked by the neighbouring facets and would have bounced a second time,
which the model drops, so a rough metal comes out darker than it should: the albedo of the roughest GGX seen head on is exactly `1 - ln 2 = 0.31`, so it loses more than two thirds of the light.
(`BsdfMathTests` integrates this and compares with that number.)

The renderer gives that light back with the closed form of Fdez-Aguera (*A Multiple-Scattering Microfacet Model for Real-Time Image-Based Lighting*, 2019), which is built on the split-sum
integrals of Karis (*Real Shading in Unreal Engine 4*, 2013). Two other methods are common. Turquin's (*Practical multiple scattering compensation for microfacet models*, 2019) scales the lobe by
`1 + f0 (1 / Ess - 1)` and needs only the table `Ess`. Kulla and Conty's (*Revisiting Physically Based Shading at Imageworks*, 2017) adds a separate lobe and needs a second, one-dimensional table
(the average albedo) besides `Ess`. For a white metal Fdez-Aguera's and Turquin's scales are both `1 / Ess`; Fdez-Aguera's also accounts for the Fresnel average of a coloured metal and of a dielectric, and
gives how much is left for the diffuse lobe from the same quantities, which is why it is used.

Two things differ from the paper by choice (a third, in the ambient term, is described [below](#in-the-forward-pass)):

- The paper gives the compensation for image-based lighting (the multiple-scattered light is diffuse-like and is multiplied by the irradiance). Here the same ratio is used as a **scale of the
  specular lobe for punctual lights** too, which the paper does not cover (it is the approach of Turquin's paper, with Fdez-Aguera's Fresnel-aware ratio), so that the sun and the point lights agree
  with the ambient term and with the furnace.
- The single-scattering albedo is Karis's plain `FssEss = f0 · A + f90 · B`. The paper writes the first term with a roughness-dependent Fresnel (`kS = f0 + (max(1 - roughness, f0) - f0) (1 - NoV)⁵`)
  in place of `f0`; that is a fit to make smooth dielectrics reflect less at grazing angles and is not needed with a table that already integrates the Fresnel exactly, so it is left out. The
  lobe the lights see and the albedo the ambient term uses then come from the same `A` and `B`.

For a view angle `NoV` and a roughness, two numbers `A` and `B` (next section) give the **single-scattering albedo**: what the specular lobe reflects of a uniform white environment, seen from there.

```
Ess    = A + B                          the albedo of a lobe whose Fresnel is 1
Ems    = 1 - Ess                        the light that is not reflected after one bounce
FssEss = f0 · A + f90 · B               the albedo of the single-scattering lobe, with the real Fresnel
Favg   = f0 + (f90 - f0) / 21           the Fresnel averaged over the hemisphere (Schlick's, cosine weighted)
FmsEms = FssEss · Ems · Favg / (1 - Favg · Ems)     what bounces more than once, summed over every number of bounces
```

- The **specular lobe is scaled** by `1 + FmsEms / FssEss = 1 + Ems · Favg / (1 - Favg · Ems)`, per color channel. A mirror has `Ems = 0` and is not changed; for a white metal `Favg = 1` and the scale is
  `1 / Ess`, so the lobe reflects exactly what arrives.
- The specular lobes together reflect `specularAlbedo = FssEss + FmsEms` of a white environment; the **diffuse lobe gets what is left**, `diffuseWeight = 1 - specularAlbedo`. A white dielectric is
  therefore at 1 in a white environment, with or without the compensation, and no surface can reflect more than it receives.

`RenderSettings.Debug = DebugView.SingleScattering` shades without the compensation (the scale is 1 and the weight is `1 - FssEss`), to see what it adds: rough metals are darker there, the more the rougher.

### The DFG table

`A` and `B` depend only on `NoV` and the roughness, so a table of them serves every material (a "DFG" table, from the three terms of the BRDF it integrates; Karis's *split sum*):

```
A = ∫ (1 - (1 - VoH)⁵) · D · V · NoL dL
B = ∫      (1 - VoH)⁵   · D · V · NoL dL          (over the hemisphere of light directions L)
```

so that `f0 · A + f90 · B` is the albedo of a Schlick Fresnel `f0 + (f90 - f0)(1 - VoH)⁵`, which can be written `f0 (1 - (1 - VoH)⁵) + f90 (1 - VoH)⁵`. They are integrated by importance sampling GGX's normals (`bsdfImportanceSampleGgx`): with the density `D · NoH / (4 VoH)`
of the light direction, the weight of a sample is `V · NoL · 4 VoH / NoH`, and the `D` cancels.

- **What it is:** a 128 x 128 texture, `R16G16B16A16_SFLOAT` (a storage-image format every device has to support, declared in the shader, so no optional device feature is needed), `A` in red and `B` in green, and in blue the albedo of the sheen layer's lobe
  ([KHR_materials_sheen](#khr_materials_sheen): it has the same two axes, with the sheen's roughness in place of the base's). Texel `(x, y)` holds `NoV = x / 127` (kept off 0, at 0.001, so that the view vector of the integration is not degenerate) and roughness `y / 127`, so the edges of the table are
  exact values; a lookup at `(NoV, roughness)` reads it at `((NoV, roughness) · 127 + 0.5) / 128` with a linear sampler (`sampleDfg` in `common.slang`).
- **How it is made:** by a compute shader (`dfg.slang`), once per device, the first time a `SceneRenderer` is created; every renderer of the device shares the table (`DfgLut.Acquire` counts them and
  frees the table with the last), and it is read through the bindless heap (`GpuFrameData.DfgTexture` and `DfgSampler`). It takes 2048 points of a Hammersley set per texel; that is 33 million
  samples, a few milliseconds on a GPU and a fraction of a second on a software rasterizer. When `dfg.slang` or `bsdf.slang` is edited while the program runs, the table is generated again in place (a compile error goes to `ShaderLibrary.Errors` and the old table stays). If it cannot be made (a lost device), the renderer's constructor throws and nothing stays allocated.
- **How accurate it is:** `BsdfMath.IntegrateDfg` is the same integration on the CPU in double precision, with the same sample points. The tests compare every texel of the GPU's table with it (the worst
  differ by 0.0006 on a software rasterizer and 0.0011 on a discrete GPU: the rounding of a half float and the GPU's trigonometry; the tolerance is 0.002), the CPU integration with a brute-force quadrature that does not use importance sampling (within 0.004 at its
  worst, for rough surfaces seen at a grazing angle; the tolerance is 0.005), and with the closed form `1 - ln 2` at `alpha = 1`, `NoV = 1`. The *shader's* BSDF is checked against `BsdfReference`, a second
  implementation in the tests that shares no formula with the shader or the twin (D in its tangent form, V from Smith's Lambda function, the albedo integrated over the half vector): the specular lobe's albedo
  agrees to 0.0005 (tolerance 0.003) from roughness 0.05 to 1 and from NoV 0.05 to 1, and the `A + B` the renderer reads from the table is that integral's `Ess` to within 0.007 (tolerance 0.01; the bilinear
  lookup is least accurate at grazing angles).

The same table completes the split sum of [image-based lighting](sky-and-ibl.md#image-based-lighting), the reflection of a sky or an environment map.

## In the forward pass

The forward pass builds the surface (`makeBsdfSurface`), reads the tables (`sampleBsdfLookups`) and computes the energy (`bsdfEnergy`) once per pixel. For each light (the sun and the lights of the pixel's cluster) it then evaluates `evaluateBsdf(surface, energy, N, V, L)` and multiplies by the light's illuminance and `NoL`. In a world with a
[`SkyEnvironment`](sky-and-ibl.md) the light from every other direction comes from the sky (`bsdfImageBased`). Without one it is the two-colour hemisphere (`RenderScene.AmbientSky` and `AmbientGround`: radiances in cd/m², see [Exposure and tone mapping](tone-mapping.md)); `bsdfAmbient` adds:

- the **diffuse** part: the ambient color around the normal times `diffuseColor * diffuseWeight` and the occlusion map (the occlusion, `1 + strength · (texture - 1)`, is kept between 0 and 1: a file with a strength above 1 would otherwise make it negative);
- the **specular** part: the ambient color toward which the surface mostly reflects (the mirror direction for a smooth surface, bending toward the normal as the roughness grows: the "dominant
  direction" of Lagarde and de Rousiers in *Moving Frostbite to Physically Based Rendering*, 2014) times `specularAlbedo`, with a **specular occlusion** that hides less than the occlusion map does on a
  smooth surface seen head on (same paper; its formula takes the GGX `alpha`, as the paper's does).

The ambient term also differs from the paper's image-based listing in how the multiple-scattered part is lit: the paper multiplies the multiple-scattered part (`FmsEms`) by the *irradiance*
(diffuse-like light), here all of `specularAlbedo`, `FssEss + FmsEms`, is multiplied by the radiance toward the dominant direction. With the two-colour hemisphere (a gradient) and a rough metal the two are nearly
the same. Under a sky the environment is not a gradient, and `bsdfImageBased` lights the multiple-scattered part with the irradiance, as the paper does.

In a **white furnace** (uniform white ambient light, nothing else) the ambient term is exactly the surface's albedo, which is how the tests look at the energy: no surface reflects more than 1, a white
dielectric reflects 1 (to 0.2 percent), a white metal 1 with the compensation (the tests enforce 1 percent over roughness 0.05 to 1 and NoV 0.05 to 1; the worst measured is 0.67 percent) and `0.31` to `0.99`
without it. No albedo is above 1.015 anywhere in that set.

### What changed in the image

Before the BSDF module the ambient term was `ambient * (diffuseColor + f0 * 0.5)`: a rough metal reflected half of its `f0` and a smooth dielectric gained energy (a white dielectric came to 1.02
in a white environment). Now:

- a rough metal is brighter under ambient light and under lights (the compensation), and glossy dielectrics reflect the sky at grazing angles (the Fresnel in `FssEss`);
- the diffuse lobe's weight changed from `1 - F(VoH)` (the Fresnel at the half vector, per light) to `1 - specularAlbedo(NoV)` (what the specular lobes reflect of the whole hemisphere, seen from the
  viewer). They are close head on for a smooth dielectric but not for a rough one: at roughness 1 and `NoV = 1` the diffuse lobe is 2.8 percent brighter than before (0.987 against 0.96), and at a grazing view
  (`NoV` 0.05, roughness 0.3) the weight is about 0.61 where it was 0.96, so the diffuse color of a dielectric seen at a grazing angle is **darker** than before.

The golden image of the tests (`Golden/forward_plus.png`) was regenerated for that. The mean difference to the earlier image is 0.6 of 255 and the worst channel 37; 330 pixels differ by more than 8,
about 280 of them brighter (the gold box, and the grazing surfaces' reflection of the sky) and about 50 darker. The worst pixel is a **darker** one: the blue box's face seen at a grazing angle went from
(39, 99, 210) to (46, 87, 173), because of the new diffuse weight and not because of the sky.

## Where the code is

| What | Where |
|---|---|
| The BSDF: GGX, Fresnel, importance sampling, energy, evaluation, ambient | `Source/Weft.Rendering/Shaders/bsdf.slang` (no resources: plain numbers in and out, so it serves a path tracer too) |
| The DFG table generation | `Shaders/dfg.slang`, `DfgLut.cs` |
| The table lookups | `sampleDfg` and `sampleBsdfLookups` in `Shaders/common.slang` |
| The forward pass | `Shaders/forward.slang` |
| The CPU twin | `BsdfMath.cs` (the layers too) |
| The material the shader reads | `Material` in `common.slang`, `GpuMaterial` in `GpuStructs.cs`, `GpuModel.MakeMaterial`; the loader `GltfLoader.cs`, `MaterialData` in `ModelData.cs`, the file `Models/WmdlFile.cs` |
| Tests | `Tests/Weft.Rendering.Tests/BsdfTests.cs` (maths, the table), `BsdfShaderTests.cs` (the shader functions, the furnace and the energy on the GPU), `BsdfReference.cs` (the independent second implementation), `BsdfForwardTests.cs` (the renderer against the twin: furnace, occlusion, the sun), and for the layers `BsdfLayerTests.cs` (the twin: the sheen table against a quadrature, the specular and ior formulas, anisotropic GGX against its independent forms, the energy of every layer in a furnace and under lights), `BsdfLayerShaderTests.cs` (the shader against the twin on 300 random surfaces, the sheen channel of the table, the layout of the material), `BsdfLayerForwardTests.cs` (one sphere for each extension, with its textures, rendered and compared with the twin; a plain material and one with every layer at its default draw the same bytes), and in `Tests/Weft.Content.Tests` `GltfMaterialExtensionTests.cs` and `WmdlFileTests.cs` |

The shaders compile to Metal shading language like the others (`MetalShaderTests` compiles every engine shader), though the Metal output has not been run on a GPU. The DFG table is an RGBA16F storage
image, which Metal can write on every GPU the engine supports (read-write textures of that format need tier 2, which Apple's GPUs from the A14 and M1 have).

## The glTF layers

A material may have, besides the metallic-roughness base, the layers of five glTF extensions. They are in the BSDF (`bsdf.slang`), in the CPU twin, in `ModelData`'s `MaterialData`, in the `.wmdl` (format version 3, [wmdl](../assets/formats.md#wmdl-model))
and in the shader's `Material`. A layer that is off (a weight of 0, a colour of black, the default values) costs nothing: the material's flags (`FLAG_CLEARCOAT`, `FLAG_SHEEN`, `FLAG_ANISOTROPY`, `FLAG_SPECULAR`) tell the shader to skip it and to leave
its textures unread, and a material without layers is shaded exactly as it was (the golden image of the forward pass did not change, and a test draws a material with every layer at its default and a plain one and compares the bytes).
`transmission` and `volume` are not read yet (the loader ignores them with a note in the log), nor are `iridescence` and the others.

Textures of the layers are read as the extensions say, and as a glTF file may share one image between several of them (a different channel of it for each): the clearcoat's weight is the red of its texture and its roughness the green of
its own, the sheen's colour the RGB of an sRGB texture and its roughness the alpha of another, the specular's weight the alpha and its colour the RGB (sRGB), and the anisotropy's direction the red and green of a linear texture with its strength in the blue. Each
texture has its own `KHR_texture_transform`, in the material's table of transforms.

### Order of the layers and their energy

From the top: the **clearcoat**, then the **sheen**, then the **base** (the diffuse lobe and the specular lobe, with the specular colour, the index of refraction and the anisotropy). This is the order of the glTF extensions' specifications
(*KHR_materials_clearcoat*, *KHR_materials_sheen*). Each layer **dims what is under it by what it reflects of a white environment**, so that the sum cannot exceed 1 (the clearcoat and the specular colour keep that exactly; the sheen's lobe is not normalised and the anisotropic lobe's compensation is an estimate, both
described below):

```
f = (f_base * sheenScale + f_sheen) * (1 - coatAlbedo) + f_coat
```

where `coatAlbedo` is the clearcoat lobe's directional albedo times its weight, and `sheenScale = 1 - max(sheenColor) * E_sheen`, with `E_sheen` the sheen lobe's albedo (kept at 1 or less).

**A deliberate deviation from the clearcoat specification, with its numbers.** *KHR_materials_clearcoat* dims what is under the coat by `1 - clearcoat * F(NoVc)`, the Fresnel term alone. Here the dimming is `1 - coatAlbedo`, the albedo of the coat's lobe
(`f0 * A + B` from the DFG table at the coat's roughness, with the same multiple-scattering compensation as the base), which is what actually leaves the layer below, so that `base * (1 - coatAlbedo) + coat <= 1` for every coat. For a smooth coat the
two are the same to three decimals (a coat of roughness 0.05: 0.040, 0.070, 0.355 and 0.783 at `NoV` 1, 0.5, 0.2 and 0.05); a rough coat reflects less than its Fresnel term says (it spreads the light over the sphere and loses part of it to its own masking), so the base under it keeps more:

| coat roughness | `NoV` | the specification's dimming `F(NoV)` | here, the coat's albedo |
|---|---|---|---|
| 0.05 | any | 0.040 / 0.070 / 0.355 / 0.783 | the same to 3 decimals |
| 0.3 | 0.2 | 0.355 | 0.255 |
| 0.3 | 0.05 | 0.783 | 0.393 |
| 1.0 | 0.05 | 0.783 | 0.066 |

At roughness 1 and `NoV` 0.05 the base under a rough coat is `(1 - 0.066) / (1 - 0.783)` = 4.3 times brighter at the silhouette than in the Khronos sample viewer, and a coat of roughness 0.3 is 2.8 times brighter there. A comparison with a render of
*ClearCoatTest*-like models will differ at the silhouettes of rough coats and nowhere else; this is the choice to keep (it is what makes the layer conserve energy), and not one to put back to the Fresnel term.
**The emission is under the coat too**: `emissive * (1 - coatAlbedo)`, the same dimming (the specification's is `1 - clearcoat * F(NoVc)`, the same difference as above).
The light passes through the clearcoat's interface twice and bends there, which changes the angle at which it meets the layer below; like the specifications, the BSDF ignores that.

The coat's highlight uses the cosine of the light with the **coat's** normal (`NoLc`), not the base's: where a bump-mapped base faces away from a light that the coat's smooth normal faces, the coat's highlight is still there (`bsdfLit` multiplies each lobe by its own cosine).

In a white furnace the ambient light of a surface is the sum above with each lobe's albedo; with the lights the integral of the BSDF over the hemisphere is the same quantity. The tests check both for every layer, alone and together (below).

### KHR_materials_clearcoat

A second, clear, dielectric layer (index 1.5, so `f0 = 0.04`) over everything else, with its own roughness: a GGX lobe like the base's, `weight * F(VoH) * D * V`, with `F` Schlick's from 0.04 to 1 and the same `D` and `V`
as the base (above), at the clearcoat's roughness (`clearcoatRoughnessFactor` times the green of its texture; the renderer keeps it at 0.045 or more) and weight (`clearcoatFactor` times the red of its texture).
**Its normal** is the interpolated *geometric* normal of the mesh, not the base layer's normal map: glTF says the clearcoat has its own bumps or none, so a car's clearcoat stays smooth over a bump-mapped paint. With a
`clearcoatNormalTexture` (tangent space, scaled like the base's normal map by its `scale`) the clearcoat has the bumps of that map. The clearcoat's lobe uses cosines taken with its own normal (`NoVc`, `NoLc`, `NoHc`,
and `BsdfLookups.coatDfg`, read at `NoVc`); in the ambient light the reflection toward its dominant direction and its specular occlusion use that normal and roughness too.

### KHR_materials_sheen

A layer of fibres (cloth, velvet) that reflects most at grazing angles. Its lobe is `sheenColor * D_Charlie * V_Neubelt`, with Charlie's distribution of Estevez and Kulla (*Production Friendly Microfacet Sheen BRDF*, 2017),
`D = (2 + 1 / alpha) sin(theta_H)^(1 / alpha) / (2 pi)` with `alpha = sheenRoughness^2` (the roughness is kept at 0.07 or more: the power is `1 / alpha`), and the visibility of Neubelt and Pettineo (*Crafting a Next-Gen Material Pipeline for
The Order: 1886*, 2013), `V = 1 / (4 (NoL + NoV - NoL NoV))`, kept at 1 or less as the extension does. `sheenColorFactor` is multiplied by the RGB of its texture (sRGB) and `sheenRoughnessFactor` by the alpha of its own.

**Albedo scaling.** The sheen lobe reflects light, so the base under it must lose it: `sheenScale = 1 - max(sheenColor) * E(NoV, sheenRoughness)`, with `E` the albedo of `D * V * NoL` over the hemisphere, which is
`bsdfIntegrateSheen`. The extension takes the smaller of the scalings at the view angle and at the light's angle for each light; `evaluateBsdf` does too, with `E` at the light read from the
table by the forward pass (`BsdfAngles.sheenAlbedoL`), **each kept at 1 or less** (the view's and the light's alike). A caller that does not fill it (a test, a path tracer that does not need it) gets the scaling at the view angle alone.

**The table.** `E` depends on `NoV` and the sheen's roughness only, the two axes of the DFG table, so it is the **third channel of the same texture** (`dfg.slang` writes it in blue, from `bsdfIntegrateSheen`; no second texture, binding or generation
pass was needed). Charlie's distribution cannot be sampled by its normals, so the integration uses the same Hammersley points as the DFG's, over the hemisphere of light directions uniformly in the cosine of their angle with the normal (2048 points). A texel `(x, y)`
holds the albedo at `NoV = x / 127` and sheen roughness `y / 127` (clamped to 0.07 at least), and a lookup is read exactly as the DFG's (`sampleDfgSheen`). `BsdfMath.IntegrateSheen` is the twin in double precision and
`BsdfReference.SheenAlbedo` a plain quadrature over the light directions that shares nothing with either: the table agrees with the quadrature to 0.01 (plus 3 percent), and the GPU's channel with the twin's to 0.004 at the worst texel.
Charlie's lobe is **not normalised**: smooth fibres seen at a grazing angle reflect more than arrives. The table holds up to 1.92 (at `NoV` 0.001 and roughness 0.07); at `NoV` 0.05 it is 1.06 at roughness 0.07, 1.19 at 0.1, 1.17 at 0.15 and about 1.05 from 0.3 up.
The lobe is **used as it is, as in the Khronos sample viewer**: it is not rescaled where its albedo is above 1 (a rescale would halve the rim of a smooth sheen at the silhouette), and it is not reciprocal-corrected. The departure that remains from the specification is in the
dimming: `1 - max(sheenColor) * E` would be below 1 - max(sheenColor) (negative for a white sheen) where `E` is above 1, so `E` is kept at 1 for it, and the dimming stays between 0 and 1. A white sheen on a white base seen at a grazing angle can therefore reflect up to 1.2 of what arrives
(the sheen alone: its colour times `E`); the ambient light is exact (`sheenColor * min(E, 1)`).

In the ambient light the sheen layer reflects the diffuse (cosine-convolved) radiance, `sheenColor * E`, as its lobe is a diffuse-like one.

### KHR_materials_specular and KHR_materials_ior

The dielectric's reflectance at normal incidence comes from the index of refraction, `f0 = ((ior - 1) / (ior + 1))^2` (0.04 for the default 1.5), tinted by `specularColorFactor` times the RGB of its texture (sRGB; the product is kept at 1 or less),
and scaled by `specularFactor` times the alpha of its texture, which is also the reflectance at grazing angles `f90` (1 for a metal, the weight for a dielectric, the mix of the two for a material in between):

```
f0  = mix(min(f0_ior * specularColor, 1) * specular, baseColor, metallic)
f90 = mix(specular, 1, metallic)
```

This is how the glTF sample implementation and the extensions' text define it; `BsdfSurface` has carried `f90` since the BSDF was made, and the energy (`f0 * A + f90 * B`, `Favg`) already used it. With `ior = 1.5`, a white specular colour and a weight of 1 the surface is the plain one (a test), and
the shader does not even take this path (`FLAG_SPECULAR` is off). The diffuse lobe is dimmed by the **largest channel** of what the specular reflects of a white environment (`BsdfSurface.dimByMax`, as the extension says: `1 - max3(F)`), the same for all three channels, so that a saturated specular colour does not shift the diffuse's hue
(with `f0 = (0.5, 0, 0)` the red, green and blue diffuse are dimmed together; a per-channel dimming would turn a red-and-green diffuse yellow-green). A material without the extension keeps the per-channel dimming of the energy model.
The loader keeps `specularFactor` in 0 to 1, `ior` at 1 to 1000 and `specularColorFactor` from 0 (it may be above 1: the product is capped). **An `ior` of exactly 0 is allowed**: *KHR_materials_ior* gives it a special meaning (the specular-glossiness compatibility mode: the effective index is infinite and the Fresnel term is 1), which the formula gives as it is, `((0 - 1) / (0 + 1))^2 = 1`, so `f0 = min(specularColor, 1) * specular`
and a converted specular-glossiness asset keeps its specular colour; a value between 0 and 1 (or below 0) is not an index of refraction and is kept at 1 with a warning.

### KHR_materials_anisotropy

The specular lobe is stretched along a direction in the tangent plane, as brushed metal or hair is. The direction is `(cos rotation, sin rotation)` in the mesh's tangent frame, or the red and green of `anisotropyTexture` (as a vector, rotated by the rotation) with its
blue multiplying `anisotropyStrength`. The frame is made perpendicular to the (normal-mapped) normal: `T = normalize(T' - N (N . T'))`, `B = N x T` (`bsdfSetAnisotropy`), which is why such a material needs the mesh's tangents (the loader generates them where the file has none).

The roughness along the tangent grows toward 1 with the square of the strength: `alpha_T = mix(alpha, 1, strength^2)` and `alpha_B = alpha`. The lobe is Burley's anisotropic GGX (*Physically-Based Shading at Disney*, 2012),

```
D = 1 / (pi alpha_T alpha_B ((ToH / alpha_T)^2 + (BoH / alpha_B)^2 + NoH^2)^2)
```

with the height-correlated Smith visibility of Heitz (*Understanding the Masking-Shadowing Function in Microfacet-Based BRDFs*, 2014) in its anisotropic form: where the isotropic one has `alpha^2 (1 - NoX^2)` under the root, this has
`alpha_T^2 ToX^2 + alpha_B^2 BoX^2`: `V = 0.5 / (NoL sqrt(NoV^2 + a_v) + NoV sqrt(NoL^2 + a_l))` with `a_x = alpha_T^2 ToX^2 + alpha_B^2 BoX^2` (`BsdfAngles` carries `ToV` to `BoH`, which were there for this). The tests check that `D` integrates to 1,
reduces to the isotropic one for equal alphas and agrees with the tangent form of the distribution and with Smith's Lambda written independently (`BsdfReference`).

**The anisotropy texture is data**: its red and green are a direction and its blue a strength, so it is read as linear (never sRGB: the loader asks for the linear format and a test checks it), and the importer encodes it like a normal map, which keeps directions accurate. An image shared with another use is one texture for both.

**Energy: an estimate, and what it costs.** The DFG table is made for isotropic lobes. An anisotropic one reads it at the roughness whose `alpha` is the **root mean square of the two** (`bsdfLookupRoughness`) and gets its compensation scale from that. The albedo of a stretched lobe depends on the azimuth of the view around
the tangent frame, which a table of isotropic lobes cannot follow (a strength of 1 at roughness 0.2 reflects 0.79 seen along the tangent at `NoV` 0.2 and 0.53 along the bitangent), so the estimate is too low for some views and too high for others, and **the lights do not see the furnace's 1**. A white anisotropic metal reflects of a white
environment, under lights (the lobe's albedo integrated over the half vector independently of the engine, times the scale), between **0.59 and 1.12** over roughness 0.045 to 0.5, strength 0.3 to 1, `NoV` 0.05 to 1 and every azimuth of the view: up to 12 percent more than arrives at the views where the
estimate is low (a strength of 1 seen along the tangent at `NoV` 0.5, or a weak anisotropy at roughness 0.045 seen along the bitangent at a grazing angle) and down to 0.59 where it is high (a strength of 1 at roughness 0.2 seen along the bitangent at a grazing angle). The estimate of the single-scattering albedo itself is off by up to 0.36 there; the compensation's scale
turns that into the gains above. The **ambient** term uses the table's own value and is exactly the furnace (1 for a white metal), so under ambient and direct light the same surface disagrees by that much. Of the means of the two alphas that were tried
the root mean square has the smallest error in the albedo that results (the arithmetic and geometric means gain up to 12 and 5 percent and lose more). **A table that knows the view's azimuth** (a third axis, for the angle between the view and the tangent, and the strength) is the fix, and the future one.
The tests (`AnAnisotropicWhiteMetalUnderLightsReflectsBetweenTheBoundsOfTheRmsEstimateAtEveryViewAzimuth`) pin the bounds 0.55 to 1.13 on that grid. The ambient light of an anisotropic surface is the isotropic one (the
reflection vector is not bent toward the tangent frame, as the extension suggests for image-based lighting), since the ambient light here is a two-colour hemisphere.

### Texture coordinates and tangents

A texture of a material says which set of texture coordinates it reads (glTF's `texCoord`, and the one of `KHR_texture_transform` that overrides it): the vertex has two, `TEXCOORD_0` and `TEXCOORD_1` (56 bytes, [wmdl](../assets/formats.md#wmdl-model)). The forward pass and the depth prepass
of alpha-masked materials read the second set for the textures whose bit is set in the material's mask (`Material::textures1.z`: bit `SLOT_*`), and then apply the texture's transform to it. An ambient occlusion map with `texCoord` 1, the usual case, is honoured; a model that has no
`TEXCOORD_1` gives its materials the first set in its place. A `texCoord` above 1 is read as 0, with a warning at load. The mesh's tangents, which the normal maps and the anisotropic lobe use, are MikkTSpace ([Content](../../engine/content/loading.md#tangents)) with the handedness glTF says.

**Back faces.** Seen from behind (a double-sided material), the shading frame is the front's turned over: the normal, the tangent **and** the bitangent are negated (as in the Khronos sample viewer), so the base normal map, the clearcoat's normal map and the direction of the anisotropy are not mirrored: a brush at 40 degrees to the
tangent is at 40 degrees from behind too. (Before, only the normal was negated, which mirrored them.) A test renders the back of an anisotropic wall and of a normal-mapped, clearcoated one against the twin.
**Mirrored instances** (a negative determinant in the node's matrix) are a known limitation: the tangent's `w` is not multiplied by the sign of the determinant, so a mirrored model's bitangent is mirrored. The importer flattens the glTF hierarchy into one matrix per mesh, so it happens for a model with a negative scale on a node; the fix is the sign of the
determinant in the instance's data (and the winding of the faces, which a mirrored instance reverses) and is left for the step that touches the instances.
**Normal maps.** Base normal maps and `clearcoatNormalTexture` decode their tangent-space X and Y from the red and green channels in `decodeTangentNormal` (`z = sqrt(saturate(1 - dot(xy, xy)))`, `xy` scaled by the texture's normal scale), so two-channel `BC5` normal maps and RGB normal maps evaluate identically in `forward.slang`. Anisotropy maps remain `BC7` so their blue strength channel is kept.

**Degenerate tangents**: a tangent that is zero (a mesh whose tangents are missing) or lies along the normal (a normal-mapped normal in the tangent plane) is replaced by any perpendicular vector (`orthogonalTangent`), so that nothing is NaN; and the final color is made finite (a NaN is dark) before the 65,504 clamp.

### In the forward pass

`forward.slang` builds the surface from the material in this order: the base, then the specular override, the anisotropy (the frame), the clearcoat (and its normal), the sheen. It calls `sampleBsdfLookups` with both `NoV` and the clearcoat's (`NoVc`),
and for each light fills `BsdfAngles` with the coat's cosines and the sheen's albedo at `NoL`; the light's contribution is `bsdfLit`, each lobe with the cosine of its own normal. The emission is multiplied by `1 - coatAlbedo`. Only the layers a material has are evaluated: a plain material pays for two extra tests.

### What is not done

- **Transmission and volume** (screen-space refraction) are the next step; **iridescence** and **KHR_materials_dispersion** after that. A file that uses them is shown without them and the log says so once.
- **Under image-based lighting** the clearcoat reflects the environment at its own roughness, and the sheen is lit by the irradiance rather than by a prefiltering of its own; the clearcoat's own multiple scattering stays with its reflection.
- The BSDF is checked on a **software rasterizer** (Mesa's lavapipe); the Metal build of the shaders compiles (`MetalShaderTests` compiles every engine shader) but has not been run on a GPU, and no discrete GPU has been used for these layers.

## Adding another layer

`bsdf.slang` is written so that a layer can be added without changing its callers (the forward pass, a path tracer):

- `BsdfSurface` holds the parameters of every lobe; a layer adds members and a setter (`bsdfSetClearcoat`, `bsdfSetSheen`, `bsdfSetAnisotropy` are the examples).
- `BsdfLookups` is what `bsdfEnergy` takes instead of a single table value: the base lobe's DFG, the clearcoat's (at its own roughness and angle) and the sheen's albedo, filled by the one helper `sampleBsdfLookups` in `common.slang`. A layer that needs a table adds a member and a line there.
- `BsdfEnergy` is what the lobes reflect of a white environment, so that a layer can dim the ones under it; `BsdfValue` has one member per lobe, and `evaluateBsdf` the order of the layers.

Importance sampling is of the distribution of normals (`bsdfImportanceSampleGgx`), which is what the DFG table needs; a path tracer wants sampling of the visible normals and a function that picks a lobe, which are additions. The diffuse weight depends on `NoV` only, so
the BSDF is not reciprocal, which a unidirectional path tracer does not mind.
