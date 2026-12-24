# Terrain

A **terrain** is a square of ground made from a heightmap: hills, valleys and plains that are too big and too smooth to build from models. It is one file, a **`.wter`** document, with PNG maps beside it, and one
**`Terrain`** component on an entity that puts it in the scene. The ground collides like any static body (balls roll on it, characters walk on it, the navigation bake reads it), scripts ask it for heights and
what the ground is made of, and the editor creates one for you.

## Making a terrain in the editor

**Create > Terrain** in the Hierarchy writes two files next to the open scene (in `res://` when the scene has no file yet) and makes an entity that uses them:

- `Terrain.wter`, the document;
- `Terrain.heights.png`, a flat heightmap.

A second terrain is `Terrain 2.wter`, and an existing file is never overwritten. The entity is called `Ground` (an entity cannot be named like a component, and the component is called `Terrain`). The new terrain is 256 metres square with 257
heights along each side, flat at height 0, and has no layers yet. **New > Terrain** in the Assets panel makes the same two files without an entity. Select the entity and the viewport outlines the box that holds the ground.
You can also add the component to any entity from **Add Component**, and pick its `.wter` file in the Inspector.

Shape and paint it in the viewport with the [terrain tool](#sculpting-and-painting). You can also edit the PNG maps in an image editor, or write them from a tool: a game run with `--watch` follows when the
files change (see [Hot reload](../running/hot-reload.md)).

## Sculpting and painting

Select an entity with a terrain and switch on **Sculpt** in the Inspector, under *Terrain tool* (or press the terrain button in the viewport's toolbar). The brush is drawn on the ground as two rings that follow the
slope: inside the inner one the brush works at full strength, and it fades to nothing at the outer one. **Hold the left button** and drag to paint. **Ctrl + wheel** changes the radius, **Escape** switches the tool off, and
while it is on the move, rotate and scale handles are hidden.

![The editor with the terrain tool: the brush rings on a hilly ground, and its settings in the Inspector](../../assets/screenshots/terrain/terrain-brush-tool.jpg)

| Setting | Meaning |
|---|---|
| **Brush** | What it does (below). |
| **Radius** | How far from the cursor it reaches, in metres. |
| **Strength** | How much it does at full weight, 0 to 1. Holding the button still keeps working. |
| **Falloff** | The share of the radius over which it fades out: 0 is a hard edge, 1 fades from the centre. |
| **Layer** | For *Paint layer*: which of the terrain's layers to paint. |

### Raise and lower

*Raise* adds height under the brush, *Lower* takes it away. Heights stop at the terrain's `minHeight` and `maxHeight`.

![The raise brush building a ridge](../../assets/screenshots/terrain/brush-raise.gif)
*Raise: drag to build a ridge.*

![The lower brush digging a trench](../../assets/screenshots/terrain/brush-lower.gif)
*Lower: the same the other way.*

### Smooth

*Smooth* moves every height toward the average of its neighbours, which takes off bumps and hard edges.

![The smooth brush softening a ridge](../../assets/screenshots/terrain/brush-smooth.gif)
*Smooth: two passes over a ridge.*

### Flatten

*Flatten* pulls the ground toward the height under your **first click**, so a drag makes a level platform at that height.

![The flatten brush making a level platform](../../assets/screenshots/terrain/brush-flatten.gif)
*Flatten: the height of the first click is kept.*

### Paint a layer

*Paint layer* raises the weight of the chosen layer and lowers the others, so the four (or eight) weights of a place always add up to 1. A terrain that had no splat map gets one (`name.splat.png`) and its document
names it.

![The paint brush laying a grey rock layer](../../assets/screenshots/terrain/brush-paint.gif)
*Paint layer: rock over grass.*

### Holes

*Cut holes* removes the ground where the brush's weight is at least a half (a hole has no soft edge), and *Fill holes* puts it back: the brush points at a hole as if the ground were there. A terrain that had no
map of holes gets one (`name.holes.png`).

![The hole brush cutting a round hole](../../assets/screenshots/terrain/brush-cut.gif)
*Cut holes.*

![The fill brush closing the hole](../../assets/screenshots/terrain/brush-fill.gif)
*Fill holes.*

### Undo, save and reload

One **stroke**, from pressing the button to letting it go, is one step of **Edit > Undo** (and Redo). Edits are kept in memory until you save the scene: an unsaved terrain marks the scene as changed (the `*` by its
name), and **File > Save** writes the maps that changed beside the `.wter` file (and the document itself when painting or cutting gave it a new map). Playing and stopping keeps the unsaved edits, and the game you play
sees them; opening or creating another scene throws them away. The files the editor writes itself are not read back as changes. If another program changes a terrain that has unsaved edits, the editor keeps yours and logs a
warning. The collision of the ground is rebuilt when a stroke ends, not while you drag.

### Importing and exporting from the Inspector

**Import heightmap...** replaces the heights with a greyscale PNG, 16-bit (or 8-bit, with only 256 steps), of any size: it is resampled to the terrain's `samples` with its corners kept, black being `minHeight` and
white `maxHeight`. It is one undo step. **Export heightmap...** writes the heights, unsaved edits included, as a 16-bit PNG of `samples` by `samples`.

## The Terrain component

The entity's position is the terrain's **-x/-z corner**: the ground spreads from there along +x and +z for `size` metres, and heights are relative to the entity's height. The entity's **rotation and scale are ignored**: a terrain is
axis-aligned and its size and height range are the asset's. Several entities may name one `.wter` file, and several terrains may stand in one scene (tiles of a bigger world).

| Field | Default | Meaning |
|---|---|---|
| `Asset` | none | The `.wter` file. A scene stores its path. With none, nothing is drawn or collided with. |
| `CollisionLayer` | 0 | The collision layer of the ground, 0 to 13 (the layers of `Collider.Layer`). The ground collides with every layer. |
| `PhysicsMaterial` | none | A [`.wphy` physics material](../physics/physics.md) for the ground: friction, restitution and the surface name that queries give back. With none, the usual friction. |
| `NoShadows` | false | True stops the terrain casting shadows. |
| `Disabled` | false | True switches the terrain off: it is not drawn, has no body and answers no query. |

```xml
<Entity id="1" name="ground">
  <Transform Position="-128 0 -128" Rotation="0 0 0 1" Scale="1 1 1"/>
  <Terrain Asset="res://levels/hills.wter"/>
</Entity>
```

## The .wter document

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

Every attribute is optional, and a missing one has the value below.

| Attribute | Default | Meaning |
|---|---|---|
| `version` | 1 | The format's version. |
| `uid` | none | The asset's identity, written when the file is made (see [Asset identity](../assets/assets.md)). |
| `size` | 256 | The side of the square in metres, above 0 and at most 100000. |
| `samples` | 257 | The heights along each side: a power of two plus one, from 129 to 8193 (129, 257, 513, 1025, 2049, 4097, 8193). The distance between two heights is `size / (samples - 1)`: 1 metre for the defaults. |
| `minHeight` | -32 | The height in metres of a black pixel of the heightmap. |
| `maxHeight` | 96 | The height in metres of a white pixel. It has to be above `minHeight`. Both are between -100000 and 100000. |

| Element | Count | Attributes |
|---|---|---|
| `<Heights>` | exactly 1 | `file`: the heightmap, a PNG beside the document. Required. |
| `<Splat>` | 0 to 2 | `file`: a map of layer weights. The first holds layers 0 to 3, the second layers 4 to 7. Required. |
| `<Holes>` | 0 or 1 | `file`: the map of holes. Required. |
| `<Layer>` | 0 to 8 | `material`: the layer's material, a `.wmat` file (a path, a `uid://`, or both as `path\|uid://`). Required. `tiling`: metres of terrain that one repeat of the material's textures covers, above 0 and at most 10000; default 4. |

A `file` is a path **relative to the `.wter` file** (`maps/hills.heights.png`), never `res://...` or one that starts with `/`, and it has to be a PNG. The elements go in the order above. A document is at most 64 KB. A document
that breaks a rule is refused with a message that names the file and the line, and the game goes on without that terrain.

## Map files

The maps are named after the document, so that a folder of terrains stays readable:

| File | What it is | Pixels |
|---|---|---|
| `hills.heights.png` | The heights | 16-bit greyscale, **exactly** `samples` by `samples`. Black is `minHeight`, white is `maxHeight`: 65536 steps between them. Row 0 is the -z edge, column 0 the -x edge. |
| `hills.splat.png` | The weights of layers 0 to 3 | 8-bit RGBA, any size: red is layer 0, green layer 1, blue layer 2, alpha layer 3. |
| `hills.splat2.png` | The weights of layers 4 to 7 | The same, for layers 4 to 7. |
| `hills.holes.png` | The holes | Greyscale, any size: a black pixel (0) is a hole, any other grey is ground. |

The names above are the editor's convention; the document is what names the files, and any PNG beside it will do. A PNG named like a map whose `.wter` is beside it (`hills.heights.png` with `hills.wter`) is **not a texture**: the
importer leaves it alone (no `.wimp` file, no imported copy), the Assets panel calls it a "Terrain map", and texture pickers do not list it. A packed or exported game carries the maps as they are, with the `.wter`.

### Importing a heightmap

Heightmaps from terrain tools and from public elevation data come as 16-bit greyscale PNGs, which is what `Heights` reads. The quickest way is **Import heightmap...** in the Inspector (above). To use one as the terrain's own file:

1. Resample it to a size the document accepts: 129, 257, 513, 1025, 2049, 4097 or 8193 pixels square (a heightmap of any other size is refused with a message that gives its size and the size the document asks for).
2. Save it beside the `.wter` file as `name.heights.png`, 16-bit greyscale and **not interlaced**.
3. Set `minHeight` and `maxHeight` to the heights that black and white stand for in metres, and `size` to the width of the area.

An 8-bit greyscale heightmap is accepted too, but it has only 256 steps (a 128 m range comes out in terraces of half a metre), so export 16 bits when you can. The holes map is saved as an 8-bit PNG when the editor writes it.

## Layers

A terrain is painted with up to **eight layers**. A layer is a [material](../graphics/materials.md) (`.wmat`): its colour, normal and roughness textures are what covers the ground where the layer has weight, repeated every
`tiling` metres. The splat maps say where: each pixel gives the weight of four layers, the weights are blended smoothly between pixels (a map of any size is stretched over the whole terrain), and they are **normalized**:
layers the terrain does not have are dropped and what is left is divided by its sum, so they always add up to 1. Where nothing is painted (or the terrain has no splat map at all) layer 0 has all the weight.

## How it is drawn

![A hill and a valley painted with grass, rock and sand, and the long shadow of the hill](../../assets/screenshots/terrain/terrain-layers-shadow.jpg)

A terrain is drawn with the rest of the scene: it is lit by the sun and the lights like any model, it casts and receives the sun's shadows (unless `NoShadows` is set), and a box standing behind a hill is hidden by it, so the
engine does not draw what the hill covers. You do nothing for it. A few things worth knowing:

- **Distance:** the ground near the camera is drawn with many small triangles and the ground far away with few, and the change from one to the other is a slow slide, not a pop. A 1 km terrain with 1025 heights takes about 90
  patches in view; the cost is the pixels you see, not the size of the terrain. A terrain may be 100 km wide and be seen from far above.
- **Layers:** a pixel of ground is made of the **four layers with the most weight** there. With 8 layers, a fifth layer that is never among the four strongest does not show, which is invisible when layers are painted in
  soft transitions. Each layer repeats its colour, normal and roughness textures every `tiling` metres, and the normals blend so that the grain of the rock is kept where it meets grass. Layer textures are loaded by the
  [texture streaming](../../engine/graphics/texture-streaming.md) like any other: far ground uses smaller copies.
- **Holes:** a hole is cut out of the picture at its pixel, even if the collision is cut a height at a time (see below).
- **The overlay:** with the dev overlay on, its Lighting section gives `terrain: N patches`, and the *Mesh clusters* view colours each patch by its level of detail. If the number of patches reaches the limit of 2048, the
  levels switch to coarser ranges and the line says "capped".

## Ray tracing

With [ray tracing](../../engine/graphics/ray-tracing.md) on (ray-traced shadows, reflections or ambient occlusion, the path tracer, or global illumination volumes), the terrain is part of the traced scene: hills cast
shadows on themselves and on models, light bouncing off the ground takes its colour, and the path tracer draws it. The rays see a **coarser ground** than the screen: every second height (wider terrains use
fewer still), with one colour image of 512 by 512 pixels over the whole terrain made from the average colour of each layer. So a reflection or a path-traced picture shows the ground without the detail of its textures.

![A path-traced view of hills painted with grass, rock and sand](../../assets/screenshots/terrain/terrain-path-traced.jpg)
*The path tracer: the layers' colours, without the texture detail.*

![The same view with ray-traced shadows, reflections and ambient occlusion](../../assets/screenshots/terrain/terrain-ray-traced.jpg)
*Ray-traced shadows, reflections and ambient occlusion over the ordinary picture.*

## Physics and navigation

A terrain is a **static body** made when the scene starts, and made again when the document, one of its maps or the entity's position changes (a hot reload included), so the ground you see is the ground you stand on. A
terrain is a height field: the ground between four neighbouring heights is two triangles, split from the corner nearest the -x/-z edge to the opposite one, the same triangles that rays and the [Luau queries](#from-luau) meet.

- A hole is **cut a height at a time**: every triangle that has a hole for a corner is gone, so a hole is a little bigger than its pixels, by up to one grid cell (a metre for the default terrain). Holes in a map of 1 pixel per
  metre are exact to the metre.
- The body is a normal static body for everything else: [physics queries](../physics/physics.md) hit it, the `PhysicsMaterial` field gives it a surface, and bodies of any layer collide with it.
- A [navigation](../navigation/navigation.md) bake reads it like any static collision: the mesh follows the slopes, ground steeper than the volume's `MaxSlope` is not walkable, and holes are not ground.
- There is no overhang or cave: a terrain has one height at each point.

## From Luau

The global `terrain` answers questions about the ground in world coordinates (metres, x and z). It looks at every terrain in the scene that is switched on; where terrains overlap it answers for the highest.

| Call | Returns |
|---|---|
| `terrain:height_at(x, z, entity)` | The height of the ground (world y) at the point, bilinear between the four nearest heights; nil where no terrain is. |
| `terrain:normal_at(x, z, entity)` | The unit normal, pointing up; nil where no terrain is. Flat ground is `(0, 1, 0)`. |
| `terrain:layer_at(x, z, entity)` | `layer, weight, material`: the layer with the greatest weight (0 for the first layer of the terrain), its weight from 0 to 1, and its material's path (nil for a terrain with no layers). All nil where no terrain is. |

The optional `entity` limits the question to the terrain of that entity. A point **outside** every terrain has no ground: the answer is nil, not the height of the nearest edge.

```lua
local y = terrain:height_at(player.x, player.z)
if y and player.y < y + 0.1 then
    local layer, weight, material = terrain:layer_at(player.x, player.z)
    if material == "res://materials/sand.wmat" then play_footstep("sand") end
end
```

`terrain:height_at` is the smooth ground; a ray or a shape cast from `physics` meets the triangles of the body, which differ from it by less than a few centimetres on a smooth map.

## Limits

- At most 8193 by 8193 heights per terrain. A terrain that size takes 128 MB for the heights and about 270 MB while its collision is made: prefer several smaller terrains placed side by side.
- Heightmaps are read as non-interlaced PNGs only.
- The collision of holes is a height at a time (see above), and there is no overhang.
- The ground that rays see is coarser than the one on screen (above), so a ray-traced shadow can differ from the hill by about one step of the coarse mesh, mostly along a shadow that grazes the slope.
- A terrain with `NoShadows` is skipped by the ray-traced shadow rays, but it still blocks light in the path tracer, where shadows are part of the light itself.
- It has no triplanar mapping (a cliff stretches the textures of its layer), and at most four layers per pixel.
