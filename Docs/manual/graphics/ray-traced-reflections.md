# Ray-traced reflections and ambient occlusion

On hardware ray-tracing GPUs (NVIDIA RTX, AMD RDNA 2+, Intel Arc), Weft can trace **reflections** of scene geometry and **ambient occlusion** rays directly, replacing sky-only reflections and depth-based GTAO. Both share acceleration structures with [ray-traced shadows](ray-traced-shadows.md) and the [path tracer](path-tracer.md).

Both features are off by default. On unsupported GPUs (or Metal, where ray tracing is not yet implemented), enabling them logs one notice and falls back automatically to [sky IBL](sky-and-ibl.md) and [GTAO](post-processing.md)—no game-side hardware checks are needed.

## Enabling and tuning

Toggle via [Settings](../settings/index.md) or the `F1` dev overlay (*Ray-traced reflections*, *Ray-traced AO*; startup logs print `Ray tracing: available` or the reason it is unavailable):

```lua
settings:set("graphics.ray_traced_reflections", true)
settings:set("graphics.ray_traced_ao", true)
settings:set("graphics.ray_traced_ao", false) -- reverts to GTAO if graphics.gtao is true
```

| Feature / Setting | Default | Behavior |
| --- | --- | --- |
| `graphics.ray_traced_reflections` | `false` | Traces specular reflection rays on surfaces with roughness `<= 0.5` (fades smoothly into sky IBL between `0.35` and `0.5`). |
| `graphics.ray_traced_ao` | `false` | Traces 1 hemisphere AO ray per pixel/frame (up to `GtaoRadius`, default `0.75` m) darkened by `GtaoStrength` and smoothed by GTAO's 3×3 bilateral filter. Runs regardless of `graphics.gtao`. |

## What changes

- **Reflections:** Smooth surfaces reflect actual scene geometry—including objects behind the camera, off screen, or occluded—lit by the sun, one sampled local light, and sky IBL (misses fall back to the sky). Alpha-masked geometry (leaves, fences) reflects with its base-color alpha cutouts.
- **Ambient occlusion:** Detects contacts from thin, occluded, and off-screen geometry that screen-space GTAO misses. The *Ambient occlusion* debug view (`F1`) displays the ray-traced buffer when active.

## Noise and TAA

Both effects trace **1 ray per pixel per frame** for rough reflections and AO, relying on [TAA](post-processing.md#temporal-anti-aliasing-taa) (and GTAO's spatial filter for AO) to converge smoothly:

- Mirror-smooth surfaces (roughness `0`) are noise-free.
- With TAA disabled, rough reflections (~0.3) shimmer and RT AO shows a fixed dot pattern; keep TAA enabled when using ray-traced reflections or AO.

## Performance

Measured on an RTX 4080 SUPER at 1080p (atrium scene, TAA on):

| Enabled | Forward pass | Other passes | Total GPU frame |
| --- | --- | --- | --- |
| None (GTAO + shadow maps) | 2.87 ms | — | 4.76 ms |
| RT reflections | 4.29 ms | AS build `0.09` ms | 6.18 ms |
| RT AO | 2.80 ms | RT AO `0.24` ms (replaces GTAO `0.26` ms), AS `0.09` ms | 4.75 ms |
| RT reflections + RT AO + RT shadows | 4.40 ms | RT AO `0.22` ms, AS `0.09` ms (removes `1.04` ms shadow cascades) | 5.30 ms |

Reflection cost runs in the forward pass and scales with the **screen coverage of smooth surfaces** and scene light count.

## Limits

- **Single bounce:** Reflected surfaces are shaded directly + sky IBL only (no mirror-in-mirror reflections; indoor reflections lack GI/AO occlusion on the reflected hit).
- **Base layer only:** Clearcoat and anisotropic layers continue using environment IBL reflections.
- **No transparent surfaces in reflections:** Alpha-blended meshes are invisible to reflection rays (objects behind them reflect instead).
- **Standard material hits only:** Reflection rays evaluate base material textures/alpha, not [custom material shaders](custom-material-shaders.md).
- **Full-resolution, no dedicated denoiser:** Cost scales directly with screen resolution.
- **Fixed AO radius:** Objects closer than `GtaoRadius` occlude equally; crevices wider than `GtaoRadius` are unaffected.

For engine implementation details, see [Ray tracing](../../engine/graphics/ray-tracing.md#ray-traced-reflections).
