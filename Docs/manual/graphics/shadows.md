# Shadows

This page is about shadow maps, which every card draws. On a card that can trace rays, [ray-traced shadows](ray-traced-shadows.md) replace them with softer shadows and no limit of lights.

Real-time shadows are rendered into reverse-Z `D32Sfloat` depth maps before the forward pass:

- **Directional sun shadows:** 4 stabilized cascades in a `2DArray` depth texture.
- **Local light shadows:** spot (1 tile) and point lights (6 cube-face tiles) packed into a shared `2D` atlas.

## What shadows do

A scene with a sun, a row of columns and three objects, drawn with shadows off and on:

![The same scene without shadows (the objects float on the floor) and with them (each object has a shadow of the sun)](../../assets/screenshots/graphics/shadows-off-on.jpg){ width="720" }

*`graphics.shadows` false and true. The scene is a sun at 32 degrees above the horizon, a plane, six cylinders and a cube, a sphere and a cone.*

From a script, shadows are a player setting (see [Settings](../settings/index.md)); in a scene each light says whether it casts:

```lua
-- the first scene of the manual (index.md#a-first-scene), with its sun's CastsShadows = true
settings:set("graphics.shadows", false)      -- all shadows off, for the player who needs the frames
settings:set("graphics.shadows", true)
```

`CastsShadows = true` on the sun costs one depth render of the scene per cascade (4); on a point light six of its own (see below), so keep it for the lights the player sees the shadows of.

## Directional cascaded shadow maps

The sun's view frustum is split into four cascades along the view depth using the Practical Split Scheme
(`RenderSettings.ShadowSplitLambda`, blending logarithmic and uniform spacing from `Camera.Near` to `RenderSettings.ShadowDistance`).

Each cascade fits a minimal bounding sphere around its perspective slice so world-space texel size stays constant when the camera rotates. The cascade center is snapped to world-space texel increments in double precision (`Camera.Position` offset included before projecting) so moving the camera near or thousands of kilometres from the origin produces no texel shimmering.

The forward pass evaluates a 3×3 quadratic B-spline PCF filter with normal-offset bias (`RenderSettings.ShadowNormalBias`) and constant depth bias (`RenderSettings.ShadowDepthBias`, a part of the width the cascade covers, so a tower far away does not change it), blends across the outer 10 % of each cascade boundary, and fades smoothly at the end of `ShadowDistance`.

## Local spot and point shadow atlas

Shadow-casting point and spot lights are sorted each frame by distance from the camera and packed into `RenderSettings.LocalShadowAtlasSize` using square tiles of `RenderSettings.LocalShadowTileSize`.

- **Spot lights** allocate 1 tile with a perspective projection matching `Light.OuterCone`.
- **Point lights** allocate 6 tiles (`+X, -X, +Y, -Y, +Z, -Z`) with a slight guard-band FOV so PCF samples cleanly across face boundaries without bleeding into neighboring atlas tiles.
- If a point light's 6 tiles do not fit in the remaining atlas budget, remaining spot lights can still claim single tiles.

Only opaque and alpha-masked geometry (`shadowVs` / `shadowMaskFs`) casts shadows; blended geometry is excluded. The GPU culls the casters of every cascade and of every light against its volume, so only what a shadow map can see is drawn into it.

A scene with very many mesh instances (hundreds of thousands) leaves room for fewer shadow-casting local lights: the closest ones keep their shadows and the rest are lit without. (The room is a fixed budget of draw commands, about 40 MiB; 50 000 instances leave room for 35 lights, which is more than the atlas holds at its default size. A detailed mesh drawn by [clusters](../../engine/graphics/cluster-lod.md) counts once for each cluster its distance asks for: a few when it is far, a hundred or more up close. The log says so when lights go without.)

### Cascades, in color

The four cascades are split by distance from the eye, so that near objects get the most texels. The debug view paints each cascade (red nearest, then green, blue and yellow):

![The scene of the previous picture with each of the four shadow cascades painted a different color, the nearest red](../../assets/screenshots/graphics/shadow-cascades.jpg){ width="720" }

*`DebugView.ShadowCascades` (the dev overlay's "Shadow cascades"): red nearest, then green, blue and yellow.*

### Resolution

`ShadowMapSize` is the resolution of each cascade. A small one makes the edge of a shadow blocky and soft; the filter and the bias hide some of it.

![A close view of a cube's shadow edge with a shadow map of 256 texels, soft and blocky, and of 2048, sharp](../../assets/screenshots/graphics/shadow-map-size.jpg){ width="720" }

*The edge of the cube's shadow at `ShadowMapSize` 256 and 2048 (the default).*

## Component and settings controls

Set `Light.CastsShadows` on a `Light` entity (enabled by default for `Light.Sun`, disabled by default for `Light.Point` and `Light.Spot`). On standalone `RenderScene` instances, `SunCastsShadows` and `LocalLightsCastShadows` default to `false`.

`RenderSettings` exposes:

- `Shadows`: master toggle (`true` by default).
- `ShadowMapSize`: per-cascade resolution (`2048`).
- `ShadowDistance`: maximum directional shadow distance (`150` m).
- `ShadowSplitLambda`: split distribution factor (`0.75`).
- `LocalShadowAtlasSize` / `LocalShadowTileSize`: local shadow atlas and tile dimensions (`2048` / `512`).
- `ShadowNormalBias` / `ShadowDepthBias`: normal-offset texel bias and depth bias (`1.5` / `0.0005`).

Set `RenderSettings.Debug = DebugView.ShadowCascades` (or select **Shadow cascades** in the dev overlay) to visualize cascade boundaries (red, green, blue, yellow).

## Spot and point light shadows

![A night scene lit by a point light and a spot light, first without shadows and then with them: the shadows of the cube, the column and the cone appear](../../assets/screenshots/graphics/local-light-shadows.jpg){ width="720" }

*The night scene of [Models, lights and cameras](models-lights-cameras.md#lights), with `CastsShadows` false and true on the point and the spot light.*

## Try it

1. Run [A first scene](index.md#a-first-scene) and press F1 for the dev overlay and choose *Shadow cascades* to see the splits.
2. Set `CastsShadows = false` on the sun, then put it back and call `settings:set("graphics.shadows", false)` instead: the same picture by two routes (the setting is the master switch).
3. Add a point light with `CastsShadows = true` next to the cone and see the cone's second shadow.
