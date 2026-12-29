# View modes

A view mode shows one part of how the picture is made: the light alone, the triangles, how rough the materials are, how often each pixel is painted. Use one to find out why something looks wrong, or why it is slow.

![Nine pictures of the same courtyard: the final picture, unlit, wireframe, shaded wireframe, lighting only, world normals, overdraw, levels of detail and texture density](../../assets/screenshots/graphics/view-modes.jpg){ width="1000" }
*One place in nine views. "Sponza 2022" by Frank Meinl, Katica Putica, Cristiano Siqueira, Timothy Heath, Justin Prazen, Sebastian Herholz, Bruce Cherniak and Anton Kaplanyan, Intel, CC BY 4.0.*

## Choosing a view

- **In the editor**: the second list of the [Viewport's bar](../editor/viewport.md#the-bar-of-the-viewport), or `Alt+1` to `Alt+5` for the most common ones. The choice stays when you play the game and stop it. While the game plays, the keys are the game's: use the list.
- **In a running game**: the **Lighting** section of the [dev overlay](../running/devtools.md) (`F1`), under **View**.
- **From a script**: `debug_draw.set_view("wireframe")`, until it is set again. `"final"` is the usual picture, and `debug_draw.views()` lists all the names.

```lua
-- F9 goes from view to view.
local views = debug_draw.views()
local at = 1
input.map:add_action("next_view", { "world" }, { "F9" })
input.contexts = { "world" }
input.action_fired:connect(function(action)
	if action == "next_view" then
		at = at % #views + 1
		debug_draw.set_view(views[at])
	end
end)
```

## The views

| View | Name in scripts | What it shows |
| --- | --- | --- |
| **Final picture** | `final` | The scene as the game shows it. |
| **Unlit** | `unlit` | The base color of the materials, without any light. |
| **Wireframe** | `wireframe` | The edges of the triangles, a color for each mesh. |
| **Shaded wireframe** | `shaded_wireframe` | The scene, with the edges of its triangles over it. |

### Light

| View | Name in scripts | What it shows |
| --- | --- | --- |
| **Lighting only** | `lighting` | Every surface is a plain grey: only the lights, the shadows and the sky are left. |
| **Detail lighting** | `detail_lighting` | The same, with the normal maps. |
| **Reflections** | `reflections` | Every surface is a mirror: what there is to reflect. |
| **Ambient occlusion** | `ambient_occlusion` | How much ambient light corners and creases get. |
| **Shadow cascades** | `shadow_cascades` | Which [cascade](shadows.md) of the sun's shadow each pixel uses. |
| **Single scattering** | `single_scattering` | Rough metals without the light that bounces more than once in them. |

### Surfaces

| View | Name in scripts | What it shows |
| --- | --- | --- |
| **World normals** | `normals` | Where the surfaces face, with the normal maps: red is x, green is y (up), blue is z. |
| **Roughness**, **Metalness** | `roughness`, `metallic` | Black is 0, white is 1. |
| **Material occlusion** | `material_occlusion` | The occlusion textures of the materials. |
| **Emission** | `emissive` | What the surfaces give off, as bright as the camera sees it. |
| **Depth** | `depth` | Black at the camera, half grey at 20 metres, white far away. |

### Cost

| View | Name in scripts | What it shows, and what to do about it |
| --- | --- | --- |
| **Lights per cluster** | `light_count` | How many lights reach each part of the picture: blue is one, green about five, red eight or more; black has none. Give the lights in a red part a shorter range. |
| **Overdraw** | `overdraw` | How many surfaces and particles lie over each other, the hidden ones too: dark red is one, orange ten, white many. Large, see-through particles are the usual cause of white. |
| **Levels of detail** | `lod_levels` | White is the mesh as it was made; red, orange, yellow, green, cyan and blue are coarser and coarser. A large mesh that is white far away was not imported with levels of detail, or has too few triangles for them. |
| **Mesh clusters** | `clusters` | Each cluster of a mesh in a color of its own. |
| **Texture density** | `texture_density` | How many texels of the base color texture lie on a metre: blue is 32, green 256, red 2048. Neighbors of very different colors look unequally sharp. Grey has no texture. |
| **Mipmap levels** | `mip_levels` | Which level of the base color texture each pixel needs, in the colors of the levels of detail. Magenta is a level that is not loaded: the [texture memory](texture-streaming.md) is too small, or it is still coming. |

The wireframe and the overdraw show masked materials (leaves, fences) without their holes. The [path tracer](path-tracer.md) is off while a view is on.

## Bounds and frozen culling

Two switches go with any view. They are in the editor's **Show** list and in the dev overlay.

- **Bounds of meshes** (`debug_draw.show_bounds(true)`) draws the box around every mesh. The engine draws a mesh when its box can be seen, so a box much larger than its mesh costs time.
- **Freeze the culling** (`debug_draw.freeze_culling(true)`) holds what is left out of the picture, and the levels of detail of the meshes, as they are for this place. Fly away and look back: what is missing was not drawn. The light blue lines are the edges of what the camera saw.

![A row of spheres and pillars as wireframes with yellow boxes around them; light blue lines spread from where the camera was](../../assets/screenshots/graphics/view-modes-frozen.jpg){ width="720" }
*The culling is frozen for the game's camera, and the editor's camera looks at it from the side.*

Meshes hidden behind others are drawn while the culling is frozen, and the ground of a [terrain](../terrain/terrain.md) still takes its levels of detail from where the camera is now.

The boxes and the lines of [physics](../physics/physics.md#debug-drawing) and [navigation](../navigation/navigation.md) are drawn over any view too: a wireframe with the colliders over it shows how well they fit.
