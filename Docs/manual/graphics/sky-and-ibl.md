# Sky and image-based lighting

A world with a **`SkyEnvironment`** has a sky behind it, and that sky lights it from every direction. The sky is either the Earth's atmosphere around the sun, computed on the GPU, or an **environment
map** (an `.hdr` picture of everything around). Either way the same two things light the surfaces: a cube map **prefiltered by roughness** for reflections and the **irradiance** as nine spherical harmonic
coefficients for matte light.

## Using it

Add the component to any entity; it needs nothing else, and the first one found in the world is the sky.

```lua
local Light, Transform, SkyEnvironment = world:component("Light"), world:component("Transform"), world:component("SkyEnvironment")

-- A sun (a Light of kind 0, shining along its entity's -Z): about 130 000 lux above the air.
local sun = world:create_entity("sun")
world:set(sun, Transform, { Position = Vector3(0, 0, 0), Rotation = Quat.axisAngle(Vector3(1, 0, 0), math.rad(-45)), Scale = Vector3(1, 1, 1) })
world:set(sun, Light, { Color = Vector3(1, 1, 1), Intensity = 130000, Range = 0, InnerCone = 0, OuterCone = 0, Kind = 0 })

-- The atmosphere around it.
local sky = world:create_entity("sky")
world:set(sky, SkyEnvironment, { Source = 0, Map = 0, BrightnessStops = 0, Rotation = 0, GroundAlbedo = Vector3(0.3, 0.3, 0.3) })

-- Or an environment map instead: the same component with another source.
local map = environments:load("res://skies/studio.hdr")
world:set(sky, SkyEnvironment, { Source = 1, Map = map, BrightnessStops = 13, Rotation = 0, GroundAlbedo = Vector3(0, 0, 0) })
```

In C#, `SkyEnvironment.Atmosphere()` and `SkyEnvironment.FromMap(id)` make the two, and a single-model `RenderScene` takes one in `RenderScene.Sky` (with the map's data in `RenderScene.SkyMap`). The editor
adds the atmosphere when you add the component.

| Field | Meaning |
| --- | --- |
| `Source` | 0 the atmosphere, 1 an environment map (`SkySource`) |
| `Map` | the environment map, an id from `environments` (an asset field: scenes save its path and UID, see [asset fields](../../engine/core/ecs.md#asset-fields)) |
| `BrightnessStops` | the sky and its light, in stops: 1 doubles them. It does not change the sun's light |
| `Rotation` | turns the map about +Y, in radians, counterclockwise seen from above (the atmosphere is turned by the sun) |
| `GroundAlbedo` | what the atmosphere's ground reflects, 0 to 1 a channel; the Earth's is about 0.3 |

**Without a `SkyEnvironment` nothing changes**: the background is `RenderSettings.SkyColor` and the ambient light is the two colours `AmbientSky` and `AmbientGround`. Scenes made before there was a sky,
the editor's viewport, its thumbnails and its previews look as they did. A sky replaces both. A `SkyEnvironment` whose map is missing or does not load is no sky (the log says why, once).

Two things follow from the units:

- **The atmosphere needs a sun.** Its light is the sun's, scattered. In a world with no directional light (and a black `RenderWorld.DefaultSunColor`) the sky is black, as at night.
- **The sun's lux is given above the atmosphere** when the sky is the atmosphere: the light that reaches a surface is coloured and dimmed by the air it came through (white and about 13 % less at noon,
  orange and much less near the horizon, nothing once the disk has set). With an environment map, or with no sky, the sun's light is used as given.

An environment map's values are read as cd/m². Many pictures are scaled so that 1 is some ordinary brightness; next to a sun in lux such a map needs `BrightnessStops` (13 stops is 8192 cd/m² for a value of 1).
The [auto-exposure](tone-mapping.md#exposure) measures the sky's pixels along with the surfaces (a plain `SkyColor` background is not measured).

## Environment maps

A source file is a **Radiance `.hdr`** picture in the equirectangular layout, twice as wide as it is tall: the top row looks up (+Y), the bottom down, and the middle column looks along -Z with +X to its
right. `--import` makes it a `.wtex` **cube map** of half floats with its mips, whose faces are about a quarter of the picture's width (a power of two from 16 to 1024); the artifact is what a game ships, and
a cooked pack holds it as it is. A game run from source folders without an import decodes the picture when it is first drawn. See [assets](../assets/assets.md) for importing and
`Weft.Content.Environments.EnvironmentData` for the data (`EnvironmentData.FromRadiance` makes a map in code; `environments.Add` gives it an id).

The reader takes `32-bit_rle_rgbe` pictures, flat or run-length encoded by row, in either row order. It refuses the older run-length scheme, XYZE pictures and column orders other than `+X`; `EXPOSURE` and
`COLORCORR` header lines are not applied. A file is untrusted input: a picture over 16384 x 8192 or 32 megapixels is refused from its size line, and every row is checked against the bytes that are there
**before** the picture is allocated.

Memory is 8 bytes a texel on the GPU and as much in main memory (the library keeps the data): about 17 MB each for faces of 512 (a 2048 x 1024 picture), 67 MB for 1024.

## The atmosphere

The model and the three tables are Sébastien Hillaire's *A Scalable and Production Ready Sky and Atmosphere Rendering Technique* (2020), with Eric Bruneton's mapping of the transmittance table. A planet of
radius 6360 km carries 100 km of air:

| | per km at sea level (red, green, blue) | with altitude `h` (km) |
| --- | --- | --- |
| Rayleigh scattering (the air) | 0.005802, 0.013558, 0.0331 | `exp(-h / 8)` |
| Mie scattering, absorption (haze) | 0.003996, 0.0044 | `exp(-h / 1.2)`; Cornette-Shanks phase, `g = 0.8` |
| Ozone absorption | 0.00065, 0.001881, 0.000085 | `max(0, 1 - abs(h - 25) / 15)` |

The world's `y = 0` is the ground and one world unit is a metre; the sky is seen from the camera's height (kept between 1 m and the top of the air). The computations work with the altitude rather than the
distance from the planet's centre, which a float holds only to half a metre.

1. **Transmittance** (256 x 64): what is left of light along every ray to space, `exp(-∫ extinction)` in 40 steps that are short near the start. `AtmosphereMath` is the same integral on the CPU, which
   colours the sun's light.
2. **Multiple scattering** (32 x 32, by the sun's height and the altitude): the light that has bounced twice, gathered from 64 directions with the ground's reflection, `L2`, and all further bounces as the series
   `L2 / (1 - f)`, where `f` is the share that a bounce passes on.
3. **Sky view** (192 x 108): the sky from the camera, by the angle from straight up (the horizon in the middle of the table, where it has the most texels) and the angle around from the sun: 32 steps of single
   scattering with the Rayleigh and Mie phases, plus the multiple scattering, plus the sunlit ground where a ray hits it.

All three are **for a sun of unit illuminance**. The sun's colour and lux multiply when they are read, so changing them computes nothing. The sun's disk (radius 0.2679 degrees) is drawn into the background
with the transmittance of the ray that sees it; it is not in the lighting cube map, because the sun is the directional light.

## Image-based lighting

The surfaces are lit by the **split sum** (Brian Karis, 2013): the environment prefiltered by roughness, times the response of the surface from the
[DFG table](materials.md#the-dfg-table) that the point and sun lights use for their energy compensation.

**Specular.** A cube map whose mips are rougher and smaller: faces from 64 to 256 texels (128 for the atmosphere), mips down to 8, mip `i` of `n` holding perceptual roughness `i / (n - 1)`; a lookup reads
mip `roughness · (n - 1)`. A compute shader (`ibl.slang`) makes each texel by GGX importance sampling around its direction (the view taken along the normal), each sample read from the source mip that covers
about the solid angle it stands for (Colbert and Křivánek's filtered importance sampling, 2007). 128 samples a texel for the atmosphere, 256 for a map; mip 0 is the environment itself.

**Diffuse.** Nine spherical harmonic coefficients (Ramamoorthi and Hanrahan, 2001), projected on the GPU over every texel of a 32-texel level and convolved with the cosine lobe (factors 1, 2/3 and 1/4 by
band). They hold the irradiance over π: for a uniform environment, its radiance. `IblMath` has the same projection and evaluation on the CPU.

**Putting it together** (`bsdfImageBased`, after Fdez-Agüera, *A Multiple-Scattering Microfacet Model for Real-Time Image-based Lighting*, 2019): what leaves after one bounce, `FssEss`, takes the prefiltered
radiance toward the dominant reflection direction; what bounced more than once, `FmsEms`, leaves in every direction and takes the irradiance; the diffuse lobe takes the irradiance with the weight the
[BSDF](materials.md) gives it. Sheen takes the irradiance, and the clearcoat the prefiltered radiance at its own roughness. The occlusion map and the specular occlusion apply as they do to the two-colour ambient light.

## What is computed when

The renderer makes the sky's resources the first time it draws one, and keeps them.

| What changed | What is computed |
| --- | --- |
| nothing, or the sun's colour or lux, `BrightnessStops`, `Rotation` | nothing |
| the sun's height | the sky-view table, that frame |
| the sun's direction by more than about 0.1 degrees, the camera's altitude by more than 50 m (and 5 %), the ground's albedo | the lighting cube map again, **spread over 7 frames**: the capture, one specular mip a frame, the irradiance |
| the first sky, the source, the map | everything, that frame |

A capture in progress goes into a second set of specular map and irradiance, which replaces the first when it is complete, so no frame is lit by half of one. A sun that keeps moving is captured again as soon
as the previous capture is done: the lighting is up to some 14 frames behind the sun, while the background is never behind. The atmosphere's resources are under 4 MB.

## Limits

- **No reflection of the scene.** Surfaces reflect the sky even where geometry is in the way; only the occlusion map darkens them. Local reflection probes and screen-space effects are not there yet.
- **No aerial perspective**: distant geometry is not hazed.
- **The ground under the atmosphere's horizon is lit by the sun only**, not by the sky, so it is dark at dusk. A scene usually has ground of its own over it.
- **One sky** for the whole world, with no blending between two.
- **A map with a very small, very bright sun** can give grainy rough reflections, and next to a `Light` for the same sun the world is lit by it twice: keep the sun in the `Light` and out of the map.
- A map is prefiltered in the frame that first shows it: a short hitch for a large one.
- Checked on a **software rasterizer** (Mesa's lavapipe). The shaders compile for Metal and have not been run on it.

## Tests

`SkyMathTests` (CPU): the spherical harmonics against environments with known irradiance, the mips' roughness mapping, the transmittance against the closed form straight up, and the tables' mappings.
`SkyTests` (GPU): a **white furnace** under an environment map (no surface reflects more than 1, a white metal reflects 1 at every roughness, the irradiance and every texel of every mip are 1), the GPU's
irradiance and prefiltered mips against sums on the CPU, the transmittance table against `AtmosphereMath`, the sky's colours by the sun's height, the share of the sky in the light on the ground, the map's
orientation and rotation, and that an amortised capture ends exactly as a fresh one. `EnvironmentImportTests` make their own `.hdr` files, damaged and oversized ones included.
