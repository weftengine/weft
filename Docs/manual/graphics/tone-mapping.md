# Exposure and tone mapping

Weft lights scenes in physical photometric units, exposes the HDR image like a camera (automatically or manually), and tone maps the exposed result to sRGB for display.

```
lights (lux, cd) → forward pass (cd/m²) → × exposure → HDR image → tone mapper (GT7 / PBR Neutral) → sRGB
                                              ▲              │
                                              └── auto-exposure histogram (next frame)
```

## Photometric units

Lighting follows glTF (`KHR_lights_punctual`) physical units:

| Source | Unit | Notes |
| --- | --- | --- |
| Sun (`Light`, `Kind = 0`) | **lux** | Illuminance facing the sun (above atmosphere when using an atmosphere [sky](sky-and-ibl.md)). Sunny day: ~100,000; overcast: ~10,000; full moon: ~0.1. |
| Point / Spot (`Light`, `Kind = 1, 2`) | **candela** | Inverse-square falloff windowed smoothly to 0 at `Range` (default culling radius stops at 0.05 lux, max 500 m; set `Range` explicitly in very dark scenes). |
| Emissive materials & particles | **cd/m²** (nits) | Added directly to surface luminance. |
| Sky / Environment map (`SkyEnvironment`) | **cd/m²** | Atmosphere scales with sun lux; `.hdr` maps scale via `BrightnessStops`. Metered by auto-exposure. |
| Unlit materials, plain sky background, debug lines | **display-referred** | Unaffected by exposure and excluded from auto-exposure metering. |

A matte surface of albedo `a` lit head-on by `E` lux has luminance `E · (a / π)` cd/m² (100,000 lux on an 0.8 wall ≈ 25,000 cd/m²).

## Exposure (`EV100`)

Camera exposure is controlled by **EV100** (exposure value at ISO 100):

```
EV100 = log2(N² / t) − log2(ISO / 100)
```

where `N` is aperture (f-stop) and `t` is shutter time in seconds. Each EV step is one stop (doubling/halving light). Typical values: sunny day ~14.6–15, overcast ~12, lit room ~5–8.

The renderer multiplies scene luminance by `1 / (1.2 · 2^EV100)` before writing the HDR buffer so `1.0` represents sensor saturation (values clamp at 65,504 to prevent half-float overflow).

## Configuring in a scene (`PostProcess`)

Configure exposure and tone mapping on any entity's `PostProcess` component (first one found applies; see [Post-processing](post-processing.md)). Removing `PostProcess` restores engine defaults. Player graphics settings (`graphics.gtao`, `graphics.taa`, `graphics.bloom`) do not override exposure or tone mapping.

![The exposure and tone mapping fields of the PostProcess component in the editor's Inspector: a drop-down for the exposure mode and one for the tone mapper, and number fields](../../assets/screenshots/graphics/exposure-inspector.png){ width="345" }
*Exposure and Tone mapping sections of `PostProcess` in the Inspector.*

| Field | Values / Meaning | Default (`0` if omitted) |
| --- | --- | --- |
| `ExposureMode` | `0` = Auto, `1` = Fixed, `2` = Camera | `0` (Auto) |
| `ExposureCompensation` | Exposure bias in **stops** (`+1` = 2× brighter, `-1` = 2× darker), applied on top of any mode | `0` |
| `Ev100` | Target EV100 for `Fixed` mode (ignored in `Auto` and `Camera`) | `0` (set explicitly for Fixed) |
| `Aperture`, `ShutterSeconds`, `Iso` | Physical camera parameters for `Camera` mode | `0` → f/8, `1/125` s, ISO 100 |
| `MinEv100`, `MaxEv100` | EV100 clamp range for `Auto` mode | `0` → `-6` to `20` |
| `AdaptationSpeedBright`, `AdaptationSpeedDark` | `Auto` adaptation rates (per second) toward brighter / darker scenes | `0` → `3` / `1` |
| `Tonemapper` | `0` = GT7, `1` = PBR Neutral | `0` (GT7) |

```xml
<Entity id="3" name="post">
  <PostProcess ExposureMode="2" Aperture="8" ShutterSeconds="0.008" Iso="100"
               ExposureCompensation="0.5" Tonemapper="1"/>
</Entity>
```

```lua
world:set(world:create_entity("post"), world:component("PostProcess"), {
	ExposureMode = 0,          -- 0 auto, 1 fixed, 2 camera
	ExposureCompensation = 1,  -- +1 stop brighter
	MinEv100 = -2,
})
```

![The night scene of the lights page three times: darker, as the automatic exposure chooses, and brighter](../../assets/screenshots/graphics/exposure-postprocess.jpg){ width="720" }
*`ExposureCompensation` at `-1`, `0`, and `+1` stops with automatic exposure.*

![Six colored spheres and four emissive spheres at three exposures: dark and gray at -2 stops, well exposed at 0, and washed out to white at +2 stops](../../assets/screenshots/graphics/exposure-compensation.jpg){ width="720" }
*Fixed `Ev100 = 14` at `-2`, `0`, and `+2` stops compensation (emissive spheres: 300 to 300,000 cd/m²).*

## Auto-exposure

Auto-exposure runs entirely on the GPU via a 256-bin log2 luminance histogram (`2⁻¹⁰` to `2¹⁸` cd/m²), feeding the next frame without CPU readback:

- **Trimmed metering:** Ignores the darkest 10% and brightest 10% of lit pixels so small lamps or dark corners do not skew exposure. Excludes empty background and opaque unlit pixels (blended unlit surfaces are measured with what is behind them). When nothing lit is on screen, the exposure stays as it is.
- **Smooth adaptation:** Moves toward target EV100 exponentially—faster when adapting to bright light (`3/s`) than darkness (`1/s`). The first frame snaps immediately after its histogram resolves. *Limitation:* camera cuts within Auto mode adapt smoothly rather than snapping.

![Four pictures of the same scene: automatic exposure keeps a sun of 100 000 lux and one of 2 000 lux looking alike, while a fixed exposure makes the second one almost black](../../assets/screenshots/graphics/auto-exposure.jpg){ width="720" }
*Top: Auto exposure under 100,000 vs 2,000 lux sun. Bottom: Fixed `Ev100 = 14`.*

### Dark-scene bias

A pure light meter turns moonlit nights into mid-gray daytime. Below an average scene luminance of **10 cd/m²** (EV100 ≈ 6.3), Weft automatically under-exposes by `0.5` stops per stop below 10 cd/m² so nights stay genuinely dark while bright lamps still glare. Adjust night brightness with `ExposureCompensation` (it is applied after metering, so auto-exposure does not fight it).

![The night scene of the lights page with a fixed exposure of EV 5 and with automatic exposure: both dark, with a warm pool and a blue pool of light](../../assets/screenshots/graphics/light-exposure.jpg){ width="720" }
*Fixed EV 5 vs default Auto exposure with dark-scene bias (settles near EV 4.3 instead of blowing out lamps).*

## Tone mapping

| Tone mapper | Value | Characteristics |
| --- | --- | --- |
| **GT7** (default) | `0` | Polyphony Digital's Gran Turismo 7 SDR operator (250 cd/m² paper white). Operates in Rec.2020 and blends ICtCp chroma preservation (60%) to prevent hue shifts while smoothly desaturating intense highlights toward white. HDR10 swapchain output is not yet implemented. |
| **PBR Neutral** | `1` | Khronos PBR Neutral. Leaves colors below its compression knee untouched so authored albedos stay faithful; ideal for product views or stylized art. |

![The same scene with GT7 and with PBR Neutral: GT7 rolls the bright colors off towards white, PBR Neutral keeps the mid-tones closer to their base colors](../../assets/screenshots/graphics/tonemappers.jpg){ width="720" }
*GT7 (smooth highlight roll-off to white) vs PBR Neutral (faithful mid-tone colors).*

## Choosing settings

| Goal | Setup |
| --- | --- |
| Realistic outdoor/indoor transitions | `ExposureMode = 0` (Auto) with `MinEv100` / `MaxEv100` bounds |
| Brighter or darker mood | Set `ExposureCompensation` (stops) on `PostProcess` |
| Constant brightness regardless of view | `ExposureMode = 1` (Fixed) with `Ev100` (15 sunny, 12 overcast, 5–8 indoors) |
| Physical lens control | `ExposureMode = 2` (Camera) with `Aperture`, `ShutterSeconds`, `Iso` |
| Quick interactive testing | Press `F1` in the runtime to use the dev overlay's *Exposure* slider (adds on top of scene exposure) |
