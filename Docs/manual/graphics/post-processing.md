# Post-processing

Weft includes screen-space and temporal post-processing effects—**GTAO** (ambient occlusion), **TAA** (temporal anti-aliasing), **Bloom**, and **colour grading** (white balance, contrast, lift/gamma/gain, saturation, vignette, LUT, and film grain)—configured per scene through the `PostProcess` component, bounded by player settings where applicable, and inspectable live via the `F1` dev overlay.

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

## Colour grading

Colour grading runs inside the [tone mapping](tone-mapping.md) pass with no extra render pass, so both the forward renderer and the path tracer are graded while the game's UI (drawn later) is left untouched. Every field is neutral at `0`, so leaving them out keeps the image identical.

In linear HDR light after bloom is added and before the tone mapper, the pass applies: white balance (`Temperature`, `Tint`), `Contrast` around mid grey (`0.18`), `Lift` / `Gamma` / `Gain`, `Saturation`, and `Vignette`. After the tone mapper and sRGB encoding, it applies the `Lut` lookup table and per-frame `Grain`.

| Field | Default | Description |
| --- | --- | --- |
| `Temperature` | `0.0` | White-balance temperature in `[-1, 1]`; positive warms the picture, negative cools it while keeping neutral grey luminance. |
| `Tint` | `0.0` | White-balance tint in `[-1, 1]`; positive shifts towards magenta, negative towards green. |
| `Contrast` | `0.0` | Power curve around mid grey `0.18` in `[-1, 1]` with exponent `1 + Contrast` (at least `0.01`). |
| `Lift` | `(0, 0, 0)` | Per-channel linear shadow offset (`+ 0.18 * Lift`), each channel in `[-1, 1]`. |
| `Gamma` | `(0, 0, 0)` | Per-channel midtone curve `pow(c, 1 / (1 + Gamma))` (`1 + Gamma` at least `0.1`), each channel in `[-1, 1]`. |
| `Gain` | `(0, 0, 0)` | Per-channel linear highlight multiplier (`* (1 + Gain)`), each channel in `[-1, 1]`. |
| `Saturation` | `0.0` | Blends from Rec.709 luminance by `1 + Saturation` in `[-1, 1]`; `-1` is black and white. |
| `Vignette` | `0.0` | Darkens towards the corners following the picture's aspect ratio, in `[0, 1]`; `1` makes the corners black. |
| `VignetteSoftness` | `0.0` (`0.5`) | Falloff width of the vignette in `[0, 1]`; `0` uses the default `0.5`, higher values give a wider fade. |
| `Lut` | `0` | Texture asset id from `textures:load(path)` (or picked in the Inspector) for a 3D colour lookup strip. |
| `LutFade` | `0.0` | Blends the LUT out in `[0, 1]`; `0` applies the LUT in full, `1` leaves the picture unchanged. |
| `Grain` | `0.0` | Per-frame film grain strength in `[0, 1]`, weaker in bright areas and zero-mean so average brightness stays put. |

### Making and importing a LUT

A LUT is a horizontal 8-bit PNG strip of `N` slices of `N × N` pixels, either **256 × 16** (`N = 16`) or **1024 × 32** (`N = 32`), holding display-encoded sRGB colours:

- Within each slice, **red** increases from `0` at the left edge to `255` at the right edge.
- **Green** increases from `0` at the top edge to `255` at the bottom edge.
- **Blue** increases from `0` in the leftmost slice to `255` in the rightmost slice.

To author a look, start from a neutral strip (where each pixel `(b * N + r, g)` holds `(r, g, b)` scaled to `0..255`), open it alongside a reference screenshot in an image editor, apply the same colour adjustments to both, and save the strip as a lossless PNG.

When importing assets for a packed or shipped build, add a `.wimp` sidecar next to the LUT image (for example `grade.png.wimp`) so the importer keeps the strip as plain linear numbers with no mip chain, no downscaling, and no block compression:

```xml
<Import srgb="false" mips="false" compression="none" maxSize="none"/>
```

An image of any other dimensions is reported once in the log with its path and size and ignored.

```lua
local lut = textures:load("res://textures/grade.png")
local post = world:create_entity("post")
world:set(post, world:component("PostProcess"), {
	Gtao = true, GtaoRadius = 0.75, GtaoStrength = 1.0,
	Taa = true, TaaBlendFactor = 0.1,
	Bloom = true, BloomIntensity = 0.04, BloomThreshold = 1.0, BloomSoftKnee = 0.5,
	Temperature = 0.15,
	Contrast = 0.1,
	Saturation = -0.1,
	Vignette = 0.35,
	VignetteSoftness = 0.5,
	Lut = lut,
	LutFade = 0.0,
	Grain = 0.1,
})
```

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

- **Player settings ([Settings](../settings/index.md)):** `graphics.gtao`, `graphics.taa`, `graphics.bloom`, and `graphics.shadows` all default to `true` and persist in `user://settings.xml`. Player toggles act as **upper bounds** over `PostProcess`—if a player disables `graphics.gtao`, scenes cannot force it on. (Player toggles never override exposure, tone mapping, or colour grading.)
- **Dev overlay (`F1`):** Toggle GTAO, TAA, Bloom, and the *Ambient occlusion* debug view live. Note that an active `PostProcess` component re-applies its three switches each frame; the overlay's exposure slider always adds on top.
