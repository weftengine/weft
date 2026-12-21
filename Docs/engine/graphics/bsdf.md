# BSDF and material shading

Every lit surface in `Weft.Rendering` is shaded by one BSDF in `Source/Weft.Rendering/Shaders/bsdf.slang`, mirrored on the CPU in `Weft.Rendering/BsdfMath.cs` for unit tests.

## Lobes and layering

The BSDF implements glTF 2.0 metallic-roughness plus `KHR_materials_clearcoat`, `KHR_materials_sheen`, `KHR_materials_specular`, `KHR_materials_ior`, and `KHR_materials_anisotropy`:

1. **Base**: Lambertian diffuse (attenuated by `1 - metallic`) + GGX microfacet specular (anisotropic when `anisotropyStrength > 0`).
2. **Sheen**: Charlie/LTC-style grazing lobe over the base diffuse/specular.
3. **Clearcoat**: Secondary GGX dielectric lobe (`ior = 1.5`) on top, attenuating underlying lobes by `1 - F_coat`.

## Energy conservation and DFG LUT

Single-scattering GGX loses energy at high roughness. `DfgLut.cs` precomputes a 2D `R16G16B16A16Sfloat` lookup table (`(NoV, roughness)`) storing directional albedo and multi-scattering compensation terms, sampled in both direct lighting (`forward.slang`) and image-based lighting.

## Custom material shaders

Custom `.slang` and `.vshd` shaders define `MaterialGraphOutput evaluateMaterialGraph(...)` (`common.slang`), which replaces texture sampling and parameter evaluation while feeding into the same BSDF and forward/shadow passes.
