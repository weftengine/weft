# Sky and image-based lighting

Adding a `SkyEnvironment` component to any entity gives the world a sky background and physically based image-based lighting (IBL): a roughness-prefiltered specular cube map for reflections and spherical-harmonic irradiance for diffuse ambient light. The first `SkyEnvironment` found in the world is active.

## Setup

Choose either a procedural Earth **atmosphere** (`Source = 0`) driven by the directional sun light, or an equirectangular **environment map** (`Source = 1`). Without a `SkyEnvironment`, scenes fall back to a flat background color and two-tone ambient lighting.

```lua
local Light, Transform, SkyEnvironment = world:component("Light"), world:component("Transform"), world:component("SkyEnvironment")

-- Directional sun shining along -Z (lux above the atmosphere)
local sun = world:create_entity("sun")
world:set(sun, Transform, { Position = Vector3(0, 0, 0), Rotation = Quat.axisAngle(Vector3(1, 0, 0), math.rad(-45)), Scale = Vector3(1, 1, 1) })
world:set(sun, Light, { Color = Vector3(1, 1, 1), Intensity = 130000, Kind = 0 })

-- Procedural atmosphere
local sky = world:create_entity("sky")
world:set(sky, SkyEnvironment, { Source = 0, GroundAlbedo = Vector3(0.3, 0.3, 0.3) })

-- Or an .hdr or .exr environment map
local map = environments:load("res://skies/studio.hdr")
world:set(sky, SkyEnvironment, { Source = 1, Map = map, BrightnessStops = 13, Rotation = 0 })
```

| Field | Default | Description |
| --- | --- | --- |
| `Source` | `0` | `0` = procedural atmosphere, `1` = environment map. |
| `Map` | `0` | Environment asset id from `environments:load(...)` (saved by path/UID in scenes). Missing/invalid maps disable the sky with one log warning. |
| `BrightnessStops` | `0` | Scales sky and IBL brightness in stops (`+1` doubles). Does not affect direct sun light. |
| `Rotation` | `0` | Rotates an environment map around `+Y` in radians (CCW from above). Ignored by atmosphere. |
| `GroundAlbedo` | `0.3 0.3 0.3` | Diffuse ground reflectance (`0`–`1` per channel) used in atmosphere multiple scattering. |

**Units and metering:** Sky pixels emit luminance in **cd/m²** and are metered by [auto-exposure](tone-mapping.md#auto-exposure) (unlike the plain fallback sky).

## Procedural atmosphere

The atmosphere implements Hillaire's physical sky model (6,360 km planet radius, 100 km atmosphere with Rayleigh air scattering, Mie haze, ozone absorption, and multiple scattering) evaluated from camera altitude (`y = 0` is sea level, 1 unit = 1 m).

- **Requires a sun:** Without a directional `Light` (`Kind = 0`), the atmosphere is black.
- **Above-atmosphere lux:** In atmosphere mode, the sun's `Intensity` represents illuminance above the atmosphere; transmittance automatically dims and warms light reaching surfaces (~13% loss at noon, orange near the horizon, zero after sunset).
- **Animating time of day:** Rotate the sun entity (pitches downward along `-Z`):

```lua
-- Animate sun from 40° to 2° below horizon over 2 seconds
local function set_sun_height(deg)
	world:set(sun, Transform, {
		Position = Vector3(0, 10, 0),
		Rotation = Quat.euler(Vector3(math.rad(-deg), math.rad(150), 0)),
		Scale = Vector3(1, 1, 1),
	})
end
tween.value(40, -2, 2, set_sun_height, { ease = "sine_in_out" })
```

![Three moments of the script: the sun high with a blue sky and short shadows, the sun on the horizon with an orange sky and a long shadow, and the sky just after sunset](../../assets/screenshots/graphics/sky-sunset-sequence.jpg){ width="720" }
*Sun setting over 2 seconds with automatic exposure adapting across orders of magnitude.*

![Four views of the same scene with the sun 60, 25, 6 degrees above the horizon and 2 degrees below it: a blue sky and short shadows, long shadows and a bright sun, an orange horizon, and a purple dusk](../../assets/screenshots/graphics/sky-times-of-day.jpg){ width="720" }
*Atmosphere at 60°, 25°, 6°, and -2° sun elevation (120,000 down to 3,000 lux).*

## Environment maps (`.hdr`, `.exr`)

Provide an equirectangular image (2:1 aspect, `+Y` up, center column `-Z`, `+X` right), at most 16384 wide, 8192 tall and 32 megapixels (8192 × 4096), in one of two formats:

| Format | Read | Refused |
| --- | --- | --- |
| Radiance **`.hdr`** | `32-bit_rle_rgbe`; `EXPOSURE` and `COLORCORR` lines are ignored | XYZE colors, the old run-length encoding |
| OpenEXR **`.exr`** | 16 and 32-bit floats, scanlines or tiles; no compression, RLE, ZIP, PIZ, PXR24, B44 | DWAA, DWAB, HTJ2K and Zstandard compression, deep pixels, luminance/chroma, over 1 GiB with all channels |

An `.exr` can hold several pictures. The engine reads the channels `R`, `G` and `B`, else those of the first layer that has all three (`sky.R`, `sky.G`, `sky.B`), else `Y` as gray. Colors of other primaries (ACES, for example) are converted when the file names them (`chromaticities`). `.exr` files are environment maps only, not textures of materials.

- **Importing & memory:** `--import` converts them into half-float `.wtex` cube maps (face size ≈ width/4, power of two from 16 to 1024). A 512-face cube map uses ~17 MB VRAM and ~17 MB RAM (~67 MB each at 1024).
- **Matching exposure:** Normalized HDRIs where pixel values sit near `1.0` look dim beside a 100,000 lux sun; raise `BrightnessStops` (`13` multiplies by 8,192 cd/m²).

![The same scene lit by an environment map at BrightnessStops 11 and 13, and at 13 turned half a revolution](../../assets/screenshots/graphics/sky-environment-map.jpg){ width="720" }
*Environment map at `BrightnessStops` 11 and 13, then rotated by `math.pi` (fixed EV 13).*

## Image-based lighting and update cadence

Surfaces evaluate multi-scattering split-sum IBL (prefiltered GGX specular cube map + 9-coefficient SH diffuse irradiance, with occlusion, sheen, and clearcoat).

| Change | GPU work |
| --- | --- |
| Sun color/lux, `BrightnessStops`, `Rotation` | None (applied on read) |
| Sun elevation only | Rebuilds sky-view table that frame |
| Sun angle > ~0.1°, altitude > 50 m (and 5%), or `GroundAlbedo` | Re-captures and prefilters IBL **spread across 7 frames** into a double-buffered set (no tearing; lighting lags a continuously moving sun by up to ~14 frames) |
| First sky, `Source`, or `Map` change | Full rebuild on that frame (may cause a brief hitch for large maps) |

## Limits

- **Sky-only reflections by default:** Surfaces reflect the sky even indoors unless occluded; enable [ray-traced reflections](ray-traced-reflections.md) for local scene reflections (local probes and SSR are not supported).
- **Far hills are not hazy by themselves:** add a [`Fog`](fog.md) with a `Haze`.
- **Dark below-horizon ground:** The atmosphere's synthetic ground is lit only by direct sunlight, not sky light; cover it with scene geometry.
- **Single active sky:** No blending between multiple `SkyEnvironment` components.
- **Avoid double suns:** Do not pair an environment map containing a bright solar disk with a separate directional sun `Light` (very small bright spots in maps can also produce grainy rough reflections).
