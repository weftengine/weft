# Terrain

A **terrain** is a heightmap-based ground surface stored as a **`.wter`** document with companion PNG maps and placed in scenes via the **`Terrain`** component. Terrains automatically build static physics collision, feed navigation bakes, and answer height and material queries from Luau.

## Creating and sculpting in the editor

Use **Create > Terrain** in the Hierarchy to write `Terrain.wter` and a flat `Terrain.heights.png` (256 m square, 257 samples, height 0) next to the scene (or in `res://` if unsaved) and spawn a `Terrain` entity. **New > Terrain** in the Assets panel creates the files without an entity. External edits to the PNG maps hot-reload when running with `--watch` ([Hot reload](../running/hot-reload.md)).

Select a terrain entity and enable **Sculpt** in the Inspector (or the viewport toolbar terrain button). The brush draws two slope-following rings (full strength inside the inner ring, fading to zero at the outer ring):

- **Left-drag**: Apply brush (holding still keeps sculpting).
- **Ctrl + wheel**: Change brush radius.
- **Escape**: Exit terrain tool (transform gizmos hide while active).

![The editor with the terrain tool: the brush rings on a hilly ground, and its settings in the Inspector](../../assets/screenshots/terrain/terrain-brush-tool.jpg)

| Setting | Description |
|---|---|
| **Brush** | Active sculpting or painting operation. |
| **Radius** | Outer reach from cursor in metres. |
| **Strength** | Effect intensity (`0`–`1`). |
| **Falloff** | Softness ratio (`0` hard edge, `1` smooth fade from center). |
| **Layer** | Target layer index for *Paint layer*. |

| Brush | Action |
|---|---|
| **Raise** / **Lower** | Adds or subtracts height, clamped to `minHeight`..`maxHeight`. |
| **Smooth** | Averages heights with neighbors to soften bumps and ridges. |
| **Flatten** | Pulls heights toward the elevation under your initial click. |
| **Paint layer** | Increases the selected layer's weight while normalizing others to sum to `1` (creates `*.splat.png` if missing). |
| **Cut holes** / **Fill holes** | Removes ground where brush weight ≥ 0.5 (hard edge) or restores it (creates `*.holes.png` if missing). |

![The raise brush building a ridge](../../assets/screenshots/terrain/brush-raise.gif)
*Raise: drag to build a ridge.*

![The lower brush digging a trench](../../assets/screenshots/terrain/brush-lower.gif)
*Lower: dig a trench.*

![The smooth brush softening a ridge](../../assets/screenshots/terrain/brush-smooth.gif)
*Smooth: soften sharp edges.*

![The flatten brush making a level platform](../../assets/screenshots/terrain/brush-flatten.gif)
*Flatten: level to the first click's height.*

![The paint brush laying a grey rock layer](../../assets/screenshots/terrain/brush-paint.gif)
*Paint layer: paint rock over grass.*

![The hole brush cutting a round hole](../../assets/screenshots/terrain/brush-cut.gif)
*Cut holes.*

![The fill brush closing the hole](../../assets/screenshots/terrain/brush-fill.gif)
*Fill holes.*

- **Undo & save**: Each mouse stroke is one **Undo/Redo** step and rebuilds collision on release. Edits stay in memory (preserved across Play/Stop) until **File > Save** writes modified PNGs and `.wter` changes; external edits while unsaved edits exist are ignored with a warning.
- **Heightmap import/export**: **Import heightmap...** in the Inspector resamples any greyscale PNG (16-bit recommended; 8-bit has only 256 steps) to `samples` as one undo step (black = `minHeight`, white = `maxHeight`). **Export heightmap...** writes a 16-bit PNG including unsaved edits.

## Terrain component

The entity's position is the terrain's **`-x/-z` corner** extending along `+x` and `+z` for `size` metres; **rotation and scale are ignored**. Multiple entities can share one `.wter` asset or tile side by side.

| Property | Default | Description |
|---|---|---|
| `Asset` | none | Path to the `.wter` document. |
| `CollisionLayer` | `0` | Static body layer (`0`–`13`); collides with all layers. |
| `PhysicsMaterial` | none | `.wphy` [physics material](../physics/physics.md) for friction, restitution, and surface name. |
| `NoShadows` | `false` | Disables shadow casting. |
| `Disabled` | `false` | Disables rendering, collision, and Luau queries. |

```xml
<Entity id="1" name="ground">
  <Transform Position="-128 0 -128" Rotation="0 0 0 1" Scale="1 1 1"/>
  <Terrain Asset="res://levels/hills.wter"/>
</Entity>
```

## The .wter document and map files

```xml
<Terrain version="1" uid="uid://4k2m9x7q1w3ze" size="512" samples="513" minHeight="-10" maxHeight="200">
  <Heights file="hills.heights.png"/>
  <Splat file="hills.splat.png"/>
  <Splat file="hills.splat2.png"/>
  <Holes file="hills.holes.png"/>
  <Layer material="res://materials/grass.wmat" tiling="8"/>
  <Layer material="res://materials/rock.wmat"/>
</Terrain>
```

| Attribute | Default | Description |
|---|---|---|
| `version` | `1` | Format version (optional `uid` identifies the asset). |
| `size` | `256` | Side length in metres (`> 0`, max `100000`). |
| `samples` | `257` | Vertices per side: `129`, `257`, `513`, `1025`, `2049`, `4097`, or `8193` (spacing = `size / (samples - 1)`). |
| `minHeight`, `maxHeight` | `-32`, `96` | World height in metres for black (`0`) and white (`65535`) pixels (`-100000`..`100000`). |

| Element | Count | Attributes |
|---|---|---|
| `<Heights>` | 1 | `file` (relative PNG path, never `res://` or leading `/`). |
| `<Splat>` | 0–2 | `file` (first = layers `0`–`3`, second = layers `4`–`7`). |
| `<Holes>` | 0–1 | `file` (hole mask PNG). |
| `<Layer>` | 0–8 | `material` (`.wmat` path or `uid://`), `tiling` (metres per texture repeat, default `4`, max `10000`). |

Elements must appear in the order above; document max size is 64 KB.

| Map file (convention) | Format | Layout |
|---|---|---|
| `*.heights.png` | 16-bit non-interlaced greyscale (8-bit accepted) | Exactly `samples × samples`; row 0 is `-z`, col 0 is `-x`. |
| `*.splat.png`, `*.splat2.png` | 8-bit RGBA, any size up to 8193 a side | R/G/B/A = weights for 4 layers. |
| `*.holes.png` | Greyscale (8-bit on save), any size up to 8193 a side | `0` (black) = hole; non-zero = solid ground. |

PNGs that a `.wter` beside them names (or that are named like its maps) are **Terrain maps**: skipped by the texture importer and texture pickers. An export packs every map a `.wter` names as it is. In the Assets panel the maps go where their terrain goes: moving or deleting a `.wter` moves or deletes them too, and renaming it keeps their names.

## Rendering and layers

![A hill and a valley painted with grass, rock and sand, and the long shadow of the hill](../../assets/screenshots/terrain/terrain-layers-shadow.jpg)

- **Continuous LOD & culling**: Nearby terrain renders densely while distant patches smoothly simplify (up to 2048 patches; inspect `terrain: N patches` and *Mesh clusters* in the dev overlay). Hills occlude geometry behind them.
- **Up to 8 layers (4 per pixel)**: Each `.wmat` layer repeats color, normal, and roughness textures every `tiling` metres (with texture streaming). Splat weights normalize to `1` (layer `0` fills unpainted areas), and each pixel blends its **top 4 strongest layers**.
- **Holes**: Visual holes cut cleanly at pixel resolution.

## Ray tracing

With [ray tracing](../../engine/graphics/ray-tracing.md) enabled (RT shadows, reflections, AO, GI, or path tracing), terrains are traced as a coarser mesh (every second sample or coarser on large maps) shaded by a single 512×512 averaged layer-color texture rather than full tiled detail.

![A path-traced view of hills painted with grass, rock and sand](../../assets/screenshots/terrain/terrain-path-traced.jpg)
*Path tracer: coarse terrain mesh with averaged layer colors.*

![The same view with ray-traced shadows, reflections and ambient occlusion](../../assets/screenshots/terrain/terrain-ray-traced.jpg)
*Ray-traced shadows, reflections, and AO over rasterized terrain.*

## Physics and navigation

Terrains automatically create a static height-field body (rebuilt on position or map changes), split into triangles from the `-x/-z` corner:

- Collision holes remove any triangle touching a hole vertex (up to 1 grid cell wider than visual pixels).
- Standard [physics queries](../physics/physics.md) hit the terrain and read `PhysicsMaterial` surface names.
- [Navigation](../navigation/navigation.md) bakes walk over terrain slopes within `MaxSlope` and exclude holes.

## From Luau

The global `terrain` queries all enabled terrains in world metres (returning the highest where terrains overlap, or `nil` outside bounds; pass optional `entity` to target one terrain):

| Query | Returns |
|---|---|
| `terrain:height_at(x, z, entity?)` | Bilinear world `y` height, or `nil`. |
| `terrain:normal_at(x, z, entity?)` | Unit upward surface normal, or `nil`. |
| `terrain:layer_at(x, z, entity?)` | `layer, weight, material` for the dominant layer (`0`-based), or `nil`. |

```lua
local y = terrain:height_at(player.x, player.z)
if y and player.y < y + 0.1 then
	local _, _, material = terrain:layer_at(player.x, player.z)
	if material == "res://materials/sand.wmat" then play_footstep("sand") end
end
```

`height_at` evaluates the smooth bilinear surface; physics raycasts hit the height-field triangles (typically within a few centimetres).

## Limits

- Max `8193 × 8193` samples (~128 MB heights, ~270 MB during collision build) for one terrain. A larger world is several terrains side by side, each placed by its entity's position (which is double precision); the engine does not match their levels of detail where two meet, and does not load and free them with distance.
- Heightmaps must be non-interlaced PNGs.
- Single height per `(x, z)` (no overhangs/caves); collision holes are vertex-granular.
- Ray-traced shadows use the coarser RT mesh (slight grazing-angle offset); `NoShadows` skips RT shadow rays, but the ground is still seen by ray-traced reflections, light probes and ambient occlusion, and still blocks path-traced light.
- No triplanar mapping (steep cliffs stretch textures); max 4 blended layers per pixel.
