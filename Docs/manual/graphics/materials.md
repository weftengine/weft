# Materials: the BSDF

Every lit surface in the renderer is shaded with one BSDF, written once in `Source/Weft.Rendering/Shaders/bsdf.slang`. The forward pass lights its pixels with it (`forward.slang`), and a path
tracer that checks the renderer against a reference will call the same functions, which is what makes it a valid reference. This page describes the BSDF, how it keeps its energy
(multiple-scattering compensation and the DFG table it needs), and the units and conventions. `Weft.Rendering/BsdfMath.cs` is its twin on the CPU, written the same way, and the tests compare the
shader with it.

The material layout is glTF's metallic-roughness: base color, metallic, roughness, and the occlusion and emissive terms (see [Rendering](rendering.md)). More glTF extensions (clearcoat, sheen,
specular, ior, anisotropy) are added as more lobes of the same BSDF; see [Adding a layer](#adding-a-layer).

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

- **What it is:** a 128 x 128 texture, `R16G16B16A16_SFLOAT` (a storage-image format every device has to support, declared in the shader, so no optional device feature is needed), `A` in red and `B` in green. Texel `(x, y)` holds `NoV = x / 127` (kept off 0, at 0.001, so that the view vector of the integration is not degenerate) and roughness `y / 127`, so the edges of the table are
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
| The CPU twin | `BsdfMath.cs` |
| Tests | `Tests/Weft.Rendering.Tests/BsdfTests.cs` (maths, the table), `BsdfShaderTests.cs` (the shader functions, the furnace and the energy on the GPU), `BsdfReference.cs` (the independent second implementation), `BsdfForwardTests.cs` (the renderer against the twin: furnace, occlusion, the sun) |

The shaders compile to Metal shading language like the others (`MetalShaderTests` compiles every engine shader), though the Metal output has not been run on a GPU. The DFG table is an RGBA16F storage
image, which Metal can write on every GPU the engine supports (read-write textures of that format need tier 2, which Apple's GPUs from the A14 and M1 have).

## Adding a layer

`bsdf.slang` is written so that the glTF extensions can be added without changing its callers (the forward pass, a path tracer):

- `BsdfSurface` holds the parameters of every lobe: `f90` is there already (`KHR_materials_specular`, `ior`), and so is an optional tangent frame (`tangent`, `bitangent`, set with `bsdfSetFrame`; zero means isotropic)
  that `BsdfAngles` carries as the dot products `ToV`, `BoV`, `ToL`, `BoL`, `ToH` and `BoH` for an anisotropic lobe. The Fresnel, the split-sum albedo (`f0 · A + f90 · B`) and the Fresnel average already use `f90`.
- `BsdfLookups` is what `bsdfEnergy` takes instead of a single table value: it holds the base lobe's DFG now, and a clearcoat's (at its own roughness) and a sheen table's values are added to it, filled by the one helper
  `sampleBsdfLookups` in `common.slang`. A layer that needs a table adds a member and a line in that helper.
- `BsdfEnergy` is what the lobes reflect of a white environment, so that a layer can dim the ones under it; `BsdfValue` has one member per lobe.

None of the layers is written yet: only `f90` and the carrying of the frame are, with tests that show the result is the old one for `f90 = 1` and an isotropic surface. Importance sampling is of the distribution of normals
(`bsdfImportanceSampleGgx`), which is what the table needs; a path tracer wants sampling of the visible normals and a function that picks a lobe, which are additions. The diffuse weight depends on `NoV` only, so the BSDF is not
reciprocal, which a unidirectional path tracer does not mind.
