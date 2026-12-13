# Post-processing

Around the depth prepass and forward lighting pass, `SceneRenderer` supports optional screen-space and temporal post-processing passes controlled through `RenderSettings` and the dev overlay:

- **GTAO (Ground-Truth Ambient Occlusion):** computes crevice and contact darkening from the depth prepass before the forward pass shades ambient and IBL light.
- **TAA (Temporal Anti-Aliasing):** accumulates Halton sub-pixel jittered frames into a persistent `RGBA16F` history buffer.
- **Bloom:** extracts bright HDR highlights through a multi-mip downsample and tent-upsample chain and composites them before tone mapping.

## Ground-Truth Ambient Occlusion (`Gtao`)

`gtao.slang` runs two compute passes directly after the depth prepass (`computeGtao` and `denoiseGtao`):

1. **Horizon integration:** Reconstructs view-space positions and surface normals from the reverse-Z depth buffer, marches three horizon slice directions per pixel using interleaved gradient noise, and integrates cosine-weighted visibility within `RenderSettings.GtaoRadius`.
2. **Spatial denoise:** Applies a depth-preserving 3×3 bilateral filter to smooth per-pixel noise without bleeding across object silhouettes.

The forward pass multiplies the ambient occlusion term (`material.occlusion *= gtao`) on opaque and alpha-masked geometry, feeding directly into the BSDF's diffuse ambient and specular occlusion terms. Set `RenderSettings.Debug = DebugView.AmbientOcclusion` (or select **Ambient occlusion** in the dev overlay) to inspect the denoised GTAO buffer.

## Temporal Anti-Aliasing (`Taa`)

`taa.slang` eliminates sub-pixel edge and specular aliasing by applying a 16-sample Halton(2, 3) sub-pixel projection jitter (`PostProcessMath.ApplyJitter`) across consecutive frames while keeping cluster bounds unjittered:

- **Camera-relative reprojection:** Reconstructs camera-relative world positions from the closest depth in each 3×3 neighborhood, adds the double-precision camera translation delta `(camera.Position - prevCameraPosition)` narrowed to single precision, and projects with the previous frame's unjittered `ViewProj` matrix so TAA stays exact thousands of kilometres from the origin. Dynamic moving geometry does not yet emit per-object motion vectors; moving silhouettes rely on the YCoCg neighborhood variance clamp to suppress ghosting.
- **5-tap Catmull-Rom + YCoCg variance clipping:** Samples the persistent history buffer sharply and clamps reprojected history against the 3×3 neighborhood's YCoCg mean and standard deviation (`± 1.25σ`) to reject disocclusion ghosting.
- **Luminance-weighted blend:** Weights current and historical samples by `1 / (1 + luma)` (`RenderSettings.TaaBlendFactor`) to prevent bright specular highlights from flickering.
- When `RenderSettings.DebugDraw` is active, debug lines are rendered onto a transient copy after TAA so overlays do not streak into temporal history. Viewport resizes or disabling TAA reset the history automatically.

## Bloom (`Bloom`)

`bloom.slang` builds a physically based half-resolution mip chain (`PostProcessMath.BloomMipCount`, up to six levels):

- **13-tap downsample:** The first mip applies a soft-knee threshold (`RenderSettings.BloomThreshold`, `RenderSettings.BloomSoftKnee`) and Karis weighting across 2×2 filter quads to prevent single-pixel HDR fireflies from blowing up.
- **3×3 tent upsample:** Progressively filters coarser mips back up to half resolution with additive blending (`bloomDown` + `bloomUp`).

The final mip 0 bloom image is added into the HDR color multiplied by `RenderSettings.BloomIntensity` inside `tonemap.slang` right before GT7 or PBR Neutral tone mapping so highlights compress naturally into the display's gamut.

## Settings reference

All three effects default to `false` on `RenderSettings` so callers opt in as needed:

- `Gtao` (`false`), `GtaoRadius` (`0.75` m), `GtaoStrength` (`1.0`).
- `Taa` (`false`), `TaaBlendFactor` (`0.1`).
- `Bloom` (`false`), `BloomIntensity` (`0.04`), `BloomThreshold` (`1.0`), `BloomSoftKnee` (`0.5`).
