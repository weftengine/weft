# Post-processing

Weft includes three screen-space and temporal post-processing effects—**GTAO** (ambient occlusion), **TAA** (temporal anti-aliasing), and **Bloom**—configured per scene through the `PostProcess` component, bounded by player settings, and inspectable live via the `F1` dev overlay.

## Ground-Truth Ambient Occlusion (`Gtao`)

Computes crevice and contact darkening from the depth prepass via horizon integration plus a depth-preserving 3×3 bilateral denoise, then multiplies into ambient and IBL lighting on opaque and alpha-masked geometry. On ray-tracing GPUs, `graphics.ray_traced_ao` replaces the horizon pass with [ray-traced AO](ray-traced-reflections.md). Inspect the buffer via **View > Ambient occlusion** in the `F1` dev overlay.

![The same scene without and with ambient occlusion: with it the contact between the boxes, the sphere and the floor and the wall is darkened](../../assets/screenshots/graphics/post-gtao.jpg){ width="720" }
*`Gtao` off (left) vs on (right), darkening box corners and floor contacts.*

## Temporal Anti-Aliasing (`Taa`)

Removes edge and specular aliasing by applying a 16-sample Halton sub-pixel jitter and blending frames into an `RGBA16F` history buffer with camera-relative reprojection (accurate thousands of kilometres from the origin), 5-tap Catmull-Rom sampling, YCoCg variance clamping (`±1.25σ`), and luminance-weighted blending (`1 / (1 + luma)`). Debug overlays draw after TAA so lines never ghost; viewport resizes reset history automatically. *Limitation:* moving dynamic objects do not yet emit per-object motion vectors and rely on neighborhood clamping to suppress ghosting.

![A crop of the edge of a cube, enlarged: jagged stair steps without temporal anti-aliasing, a smooth edge with it](../../assets/screenshots/graphics/post-taa.png){ width="720" }
*3.5× zoom showing `Taa` off (left) vs on (right).*

## Bloom (`Bloom`)

Extracts bright HDR highlights above `BloomThreshold` (with soft-knee roll-off and Karis firefly suppression) through up to six half-resolution downsample/upsample mips, then adds the result into HDR color right before [tone mapping](tone-mapping.md).

![A bright emissive sphere on a wall, without a glow and with bloom: the light spreads around the sphere](../../assets/screenshots/graphics/post-bloom.jpg){ width="720" }
*`Bloom` off (left) vs on (right) around an emissive sphere.*

## Configuring in a scene (`PostProcess`)

Attach a `PostProcess` component to any entity in a scene (or create it from Luau; one applies per world). The same component also controls [exposure and tone mapping](tone-mapping.md#configuring-in-a-scene-postprocess).

| Field | Default | Description |
| --- | --- | --- |
| `Gtao` | `true` | Enable screen-space ambient occlusion. |
| `GtaoRadius` | `0.75` | World-space occlusion search radius in metres. |
| `GtaoStrength` | `1.0` | Occlusion darkening strength. |
| `Taa` | `true` | Enable temporal anti-aliasing. |
| `TaaBlendFactor` | `0.1` | Current-frame blend weight (lower = smoother, higher = less lag). |
| `Bloom` | `true` | Enable HDR bloom. |
| `BloomIntensity` | `0.04` | Additive bloom strength before tone mapping. |
| `BloomThreshold` | `1.0` | Exposed HDR luminance threshold where bloom begins. |
| `BloomSoftKnee` | `0.5` | Soft transition width around `BloomThreshold`. |

```lua
local post = world:create_entity("post")
world:set(post, world:component("Transform"), { Position = Vector3(0, 0, 0), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
world:set(post, world:component("PostProcess"), {
	Gtao = true, GtaoRadius = 1.5, GtaoStrength = 1.5,
	Taa = true, TaaBlendFactor = 0.1,
	Bloom = true, BloomIntensity = 0.3, BloomThreshold = 0.5, BloomSoftKnee = 0.5,
})
```

![The same scene twice: with the PostProcess component set to all off, and with it set to the strong values of the script](../../assets/screenshots/graphics/post-process-component.jpg){ width="720" }
*`PostProcess` all off (left) vs tuned values above (right).*

## Player settings and dev overlay

- **Player settings ([Settings](../settings/index.md)):** `graphics.gtao`, `graphics.taa`, `graphics.bloom`, and `graphics.shadows` all default to `true` and persist in `user://settings.xml`. Player toggles act as **upper bounds** over `PostProcess`—if a player disables `graphics.gtao`, scenes cannot force it on. (Player toggles never override exposure or tone mapping.)
- **Dev overlay (`F1`):** Toggle GTAO, TAA, Bloom, and the *Ambient occlusion* debug view live. Note that an active `PostProcess` component re-applies its three switches each frame; the overlay's exposure slider always adds on top.
