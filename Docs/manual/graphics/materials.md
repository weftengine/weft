# Materials: the BSDF

Every lit surface in the renderer is shaded with one BSDF, written once in `Source/Weft.Rendering/Shaders/bsdf.slang`. The forward pass lights its pixels with it (`forward.slang`), and a path
tracer that checks the renderer against a reference will call the same functions, which is what makes it a valid reference. This page describes the BSDF, how it keeps its energy
(multiple-scattering compensation and the DFG table it needs), and the units and conventions. `Weft.Rendering/BsdfMath.cs` is its twin on the CPU, written the same way, and the tests compare the
shader with it.

The material layout is glTF's metallic-roughness: base color, metallic, roughness, and the occlusion and emissive terms (see [Rendering](rendering.md)), and the layers of the glTF extensions clearcoat, sheen, specular, ior and anisotropy,
which are more lobes of the same BSDF ([The glTF layers](#the-gltf-layers)).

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

The same table is what image-based lighting will use for the specular reflection of an environment map.

## In the forward pass

The forward pass builds the surface (`makeBsdfSurface`), reads the tables (`sampleBsdfLookups`) and computes the energy (`bsdfEnergy`) once per pixel. For each light (the sun and the lights of the pixel's cluster) it then evaluates `evaluateBsdf(surface, energy, N, V, L)` and multiplies by the light's illuminance and `NoL`. The ambient light is the
two-colour hemisphere (`RenderScene.AmbientSky` and `AmbientGround`: radiances in cd/m², see [Exposure and tone mapping](tone-mapping.md)); `bsdfAmbient` adds:

- the **diffuse** part: the ambient color around the normal times `diffuseColor * diffuseWeight` and the occlusion map (the occlusion, `1 + strength · (texture - 1)`, is kept between 0 and 1: a file with a strength above 1 would otherwise make it negative);
- the **specular** part: the ambient color toward which the surface mostly reflects (the mirror direction for a smooth surface, bending toward the normal as the roughness grows: the "dominant
  direction" of Lagarde and de Rousiers in *Moving Frostbite to Physically Based Rendering*, 2014) times `specularAlbedo`, with a **specular occlusion** that hides less than the occlusion map does on a
  smooth surface seen head on (same paper; its formula takes the GGX `alpha`, as the paper's does).

The ambient term also differs from the paper's image-based listing in how the multiple-scattered part is lit: the paper multiplies the multiple-scattered part (`FmsEms`) by the *irradiance*
(diffuse-like light), here all of `specularAlbedo`, `FssEss + FmsEms`, is multiplied by the radiance toward the dominant direction. With the two-colour hemisphere (a gradient) and a rough metal the two are nearly
the same; when an environment map is prefiltered and used here, the multiple-scattered part should move to the irradiance.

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

A material may have, besides the metallic-roughness base, the layers of five glTF extensions. They are in the BSDF (`bsdf.slang`), in the CPU twin, in `ModelData`'s `MaterialData`, in the `.wmdl` (format version 3, [wmdl](../content/formats.md#wmdl-model))
and in the shader's `Material`. A layer that is off (a weight of 0, a colour of black, the default values) costs nothing: the material's flags (`FLAG_CLEARCOAT`, `FLAG_SHEEN`, `FLAG_ANISOTROPY`, `FLAG_SPECULAR`) tell the shader to skip it and to leave
its textures unread, and a material without layers is shaded exactly as it was (the golden image of the forward pass did not change, and a test draws a material with every layer at its default and a plain one and compares the bytes).
`transmission` and `volume` are not read yet (the loader ignores them with a note in the log), nor are `iridescence` and the others.

Textures of the layers are read as the extensions say, and as a glTF file may share one image between several of them (a different channel of it for each): the clearcoat's weight is the red of its texture and its roughness the green of
its own, the sheen's colour the RGB of an sRGB texture and its roughness the alpha of another, the specular's weight the alpha and its colour the RGB (sRGB), and the anisotropy's direction the red and green of a linear texture with its strength in the blue. Each
texture has its own `KHR_texture_transform`, in the material's table of transforms.

### Order of the layers and their energy

From the top: the **clearcoat**, then the **sheen**, then the **base** (the diffuse lobe and the specular lobe, with the specular colour, the index of refraction and the anisotropy). This is the order of the glTF extensions' specifications
(*KHR_materials_clearcoat*, *KHR_materials_sheen*). Each layer **dims what is under it by what it reflects of a white environment**, so that the sum cannot exceed 1:

```
f = (f_base * sheenScale + f_sheen) * (1 - coatAlbedo) + f_coat
```

where `coatAlbedo` is the clearcoat lobe's directional albedo times its weight, and `sheenScale = 1 - max(sheenColor) * E_sheen`, with `E_sheen` the sheen lobe's albedo. The specifications give the
dimming of the base layers for a clearcoat as `1 - clearcoat * F(NoV)` (the Fresnel term alone) and for a sheen as a lookup of the sheen's albedo; here the clearcoat uses its lobe's albedo
(from the DFG table at its own roughness, with the same multiple-scattering compensation as the base), which is what actually leaves the layer below, so that a rough coat on a bright base conserves energy where the Fresnel term alone would not.
The light passes through the clearcoat's interface twice and bends there, which changes the angle at which it meets the layer below; like the specifications, the BSDF ignores that.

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
`bsdfIntegrateSheen`. The extension takes the smaller of the scalings at the view angle and at the light's angle for each light (so that the BSDF stays reciprocal); `evaluateBsdf` does too, with `E` at the light read from the
table by the forward pass (`BsdfAngles.sheenAlbedoL`). A caller that does not fill it (a test, a path tracer that does not need it) gets the scaling at the view angle alone.

**The table.** `E` depends on `NoV` and the sheen's roughness only, the two axes of the DFG table, so it is the **third channel of the same texture** (`dfg.slang` writes it in blue, from `bsdfIntegrateSheen`; no second texture, binding or generation
pass was needed). Charlie's distribution cannot be sampled by its normals, so the integration uses the same Hammersley points as the DFG's, over the hemisphere of light directions uniformly in the cosine of their angle with the normal (2048 points). A texel `(x, y)`
holds the albedo at `NoV = x / 127` and sheen roughness `y / 127` (clamped to 0.07 at least), and a lookup is read exactly as the DFG's (`sampleDfgSheen`). `BsdfMath.IntegrateSheen` is the twin in double precision and
`BsdfReference.SheenAlbedo` a plain quadrature over the light directions that shares nothing with either: the table agrees with the quadrature to 0.01 (plus 3 percent), and the GPU's channel with the twin's to 0.004 at the worst texel.
Charlie's lobe is **not normalised**: smooth fibres seen at a grazing angle reflect up to 1.9 of what arrives (the table's largest value is 1.9, at its grazing-most texels; the quadrature gives 1.06 at `NoV` 0.05 and the smallest roughness). Where the table says more than 1 the lobe is scaled by
`1 / E` (`BsdfEnergy.sheenLobeScale`) and the albedo used for the dimming is 1, so the sheen alone never reflects more than its color.

In the ambient light the sheen layer reflects the diffuse (cosine-convolved) radiance, `sheenColor * E`, as its lobe is a diffuse-like one.

### KHR_materials_specular and KHR_materials_ior

The dielectric's reflectance at normal incidence comes from the index of refraction, `f0 = ((ior - 1) / (ior + 1))^2` (0.04 for the default 1.5), tinted by `specularColorFactor` times the RGB of its texture (sRGB; the product is kept at 1 or less),
and scaled by `specularFactor` times the alpha of its texture, which is also the reflectance at grazing angles `f90` (1 for a metal, the weight for a dielectric, the mix of the two for a material in between):

```
f0  = mix(min(f0_ior * specularColor, 1) * specular, baseColor, metallic)
f90 = mix(specular, 1, metallic)
```

This is how the glTF sample implementation and the extensions' text define it; `BsdfSurface` has carried `f90` since the BSDF was made, and the energy (`f0 * A + f90 * B`, `Favg`) already used it. With `ior = 1.5`, a white specular colour and a weight of 1 the surface is the plain one (a test), and
the shader does not even take this path (`FLAG_SPECULAR` is off). The loader keeps `specularFactor` in 0 to 1, `ior` in 1 to 1000 (an `ior` below 1 would be a negative reflectance), and `specularColorFactor` from 0 (it may be above 1: the product is capped).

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

**Energy.** The DFG table is made for isotropic lobes. An anisotropic one reads it at the roughness whose `alpha` is the **root mean square of the two** (`bsdfLookupRoughness`). Measured against the albedo of the lobe integrated over the half vector
(`BsdfReference.AnisotropicEss`, view along the tangent), over roughness 0.2 to 0.7, strength 0.3 to 1 and `NoV` 0.2 to 1, the table's value is off by 0.06 at the worst; the geometric mean of the alphas is off by 0.42 and the arithmetic mean by 0.14 for the most stretched lobe, so the root mean square is
used. It is an estimate: the albedo of a stretched lobe depends on the azimuth of the view as well (a strength of 1 at roughness 0.2 reflects 0.78 seen along the tangent at `NoV` 0.2 and 0.53 along the bitangent), which a table of the isotropic lobe cannot follow, so an anisotropic metal
in a white furnace reflects between 0.6 and 1.09 of what arrives in the tests: up to 9 percent *more* than it should for the strongest anisotropy, where the estimate is too low and the compensation too generous. The ambient light of an anisotropic surface is the isotropic one (the
reflection vector is not bent toward the tangent frame, as the extension suggests for image-based lighting), since the ambient light here is a two-colour hemisphere.

### Texture coordinates and tangents

A texture of a material says which set of texture coordinates it reads (glTF's `texCoord`, and the one of `KHR_texture_transform` that overrides it): the vertex has two, `TEXCOORD_0` and `TEXCOORD_1` (56 bytes, [wmdl](../content/formats.md#wmdl-model)). The forward pass and the depth prepass
of alpha-masked materials read the second set for the textures whose bit is set in the material's mask (`Material::textures1.z`: bit `SLOT_*`), and then apply the texture's transform to it. An ambient occlusion map with `texCoord` 1, the usual case, is honoured; a model that has no
`TEXCOORD_1` gives its materials the first set in its place. A `texCoord` above 1 is read as 0, with a warning at load. The mesh's tangents, which the normal maps and the anisotropic lobe use, are MikkTSpace ([Content](../content/content.md#tangents)) with the handedness glTF says.

### In the forward pass

`forward.slang` builds the surface from the material in this order: the base, then the specular override, the anisotropy (the frame), the clearcoat (and its normal), the sheen. It calls `sampleBsdfLookups` with both `NoV` and the clearcoat's (`NoVc`),
and for each light fills `BsdfAngles` with the coat's cosines and the sheen's albedo at `NoL`. Only the layers a material has are evaluated: a plain material pays for two extra tests.

### What is not done

- **Transmission and volume** (screen-space refraction) are the next step; **iridescence** and **KHR_materials_dispersion** after that. A file that uses them is shown without them and the log says so once.
- **Clearcoat and sheen in the reflection of an environment map** use the same single reflected radiance as the base (there is no environment map yet: the ambient light is a two-colour hemisphere).
- The BSDF is checked on a **software rasterizer** (Mesa's lavapipe); the Metal build of the shaders compiles (`MetalShaderTests` compiles every engine shader) but has not been run on a GPU, and no discrete GPU has been used for these layers.

## Adding another layer

`bsdf.slang` is written so that a layer can be added without changing its callers (the forward pass, a path tracer):

- `BsdfSurface` holds the parameters of every lobe; a layer adds members and a setter (`bsdfSetClearcoat`, `bsdfSetSheen`, `bsdfSetAnisotropy` are the examples).
- `BsdfLookups` is what `bsdfEnergy` takes instead of a single table value: the base lobe's DFG, the clearcoat's (at its own roughness and angle) and the sheen's albedo, filled by the one helper `sampleBsdfLookups` in `common.slang`. A layer that needs a table adds a member and a line there.
- `BsdfEnergy` is what the lobes reflect of a white environment, so that a layer can dim the ones under it; `BsdfValue` has one member per lobe, and `evaluateBsdf` the order of the layers.

Importance sampling is of the distribution of normals (`bsdfImportanceSampleGgx`), which is what the DFG table needs; a path tracer wants sampling of the visible normals and a function that picks a lobe, which are additions. The diffuse weight depends on `NoV` only, so
the BSDF is not reciprocal, which a unidirectional path tracer does not mind.
