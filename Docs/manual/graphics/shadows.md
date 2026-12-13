# Shadows

Real-time shadows are rendered into reverse-Z `D32Sfloat` depth maps before the forward pass:

- **Directional sun shadows:** 4 stabilized cascades in a `2DArray` depth texture.
- **Local light shadows:** spot (1 tile) and point lights (6 cube-face tiles) packed into a shared `2D` atlas.

## Directional cascaded shadow maps

The sun's view frustum is split into four cascades along the view depth using the Practical Split Scheme
(`RenderSettings.ShadowSplitLambda`, blending logarithmic and uniform spacing from `Camera.Near` to `RenderSettings.ShadowDistance`).

Each cascade fits a minimal bounding sphere around its perspective slice so world-space texel size stays constant when the camera rotates. The cascade center is snapped to world-space texel increments in double precision (`Camera.Position` offset included before projecting) so moving the camera near or thousands of kilometres from the origin produces no texel shimmering.

The forward pass evaluates a 3×3 quadratic B-spline PCF filter with normal-offset bias (`RenderSettings.ShadowNormalBias`) and constant reverse-Z depth bias (`RenderSettings.ShadowDepthBias`), blends across the outer 10 % of each cascade boundary, and fades smoothly at the end of `ShadowDistance`.

## Local spot and point shadow atlas

Shadow-casting point and spot lights are sorted each frame by distance from the camera and packed into `RenderSettings.LocalShadowAtlasSize` using square tiles of `RenderSettings.LocalShadowTileSize`.

- **Spot lights** allocate 1 tile with a perspective projection matching `Light.OuterCone`.
- **Point lights** allocate 6 tiles (`+X, -X, +Y, -Y, +Z, -Z`) with a slight guard-band FOV so PCF samples cleanly across face boundaries without bleeding into neighboring atlas tiles.
- If a point light's 6 tiles do not fit in the remaining atlas budget, remaining spot lights can still claim single tiles.

Only opaque and alpha-masked geometry (`shadowVs` / `shadowMaskFs`) casts shadows; blended geometry is excluded. Both directional cascades and local atlas tiles perform CPU AABB caster culling before recording draws.

## Component and settings controls

Set `Light.CastsShadows` on a `Light` entity (enabled by default for `Light.Sun`, disabled by default for `Light.Point` and `Light.Spot`). On standalone `RenderScene` instances, `SunCastsShadows` and `LocalLightsCastShadows` default to `false`.

`RenderSettings` exposes:

- `Shadows`: master toggle (`true` by default).
- `ShadowMapSize`: per-cascade resolution (`2048`).
- `ShadowDistance`: maximum directional shadow distance (`150` m).
- `ShadowSplitLambda`: split distribution factor (`0.75`).
- `LocalShadowAtlasSize` / `LocalShadowTileSize`: local shadow atlas and tile dimensions (`2048` / `512`).
- `ShadowNormalBias` / `ShadowDepthBias`: normal-offset texel bias and reverse-Z depth bias (`1.5` / `0.0005`).

Set `RenderSettings.Debug = DebugView.ShadowCascades` (or select **Shadow cascades** in the dev overlay) to visualize cascade boundaries (red, green, blue, yellow).
