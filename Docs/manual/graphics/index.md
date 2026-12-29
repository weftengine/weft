# Graphics

![The New Sponza hall at noon, lit by the sun and the sky, with ambient occlusion and anti-aliasing](../../assets/screenshots/graphics/sponza-noon.jpg){ width="720" }

*The demo game at noon: a model, a sun with shadows, an atmosphere that lights the hall, and the post-processing of this section. "Sponza 2022", Intel, CC BY 4.0.*

How a game's picture is made, from the point of view of the person making the game. How the renderer itself is built (the GPU API, the render graph, Forward+) is in [Engine development](../../engine/graphics/graphics.md).

| To do this | Read |
| --- | --- |
| Put models in the world, light them and look through a camera | [Models, lights and cameras](models-lights-cameras.md) |
| Understand the surface model and the glTF material layers | [Materials](materials.md) |
| Write your own material shader, in Slang or as a visual shader | [Custom material shaders](custom-material-shaders.md) |
| Play skeletal animation | [Animation](animation.md) |
| Have a character walk, run and jump by what a script says | [Animation graphs](animation-graphs.md) |
| Make fire, smoke, sparks and other particles | [Particle effects](particle-effects.md) |
| Light a scene with the sun, spot and point lights | [Shadows](shadows.md) |
| Set the sky, the atmosphere and the ambient light | [Sky and image-based lighting](sky-and-ibl.md) |
| Add fog, ground mist and the haze of the air | [Fog and haze](fog.md) |
| Control exposure and the final look | [Exposure and tone mapping](tone-mapping.md) |
| Have light bounce around a room (light probes) | [Global illumination](global-illumination.md) |
| Add ambient occlusion, temporal anti-aliasing and bloom | [Post-processing](post-processing.md) |
| See one part of the picture alone: the light, the triangles, the overdraw | [View modes](view-modes.md) |
| Draw lines and shapes for debugging | [Debug drawing](debug-drawing.md) |
| Keep large textures within the video memory | [Texture streaming](texture-streaming.md) |
| Load big models without a hitch, and give back the ones nobody draws | [Model streaming](model-streaming.md) |

The editor edits materials and node graphs in [the material inspector and visual shader editor](../editor/graphs.md).

## A first scene

A picture is made of entities: models placed by entities, lights, a sky, and one camera. This script, as a package's `main.luau`, makes everything on this page's list in about forty lines. It needs four models in `res://models/`
(any `.glb`: here a plane, a cube, a sphere and a cone; the examples of this manual use the small ones in [`Docs/assets/examples/models`](https://github.com/weftengine/weft/tree/main/Docs/assets/examples/models), made for the documentation).

```lua
local Transform = world:component("Transform")
local ModelRenderer = world:component("ModelRenderer")
local Light = world:component("Light")
local CameraComponent = world:component("CameraComponent")
local MainCamera = world:component("MainCamera")
local SkyEnvironment = world:component("SkyEnvironment")

-- An entity with a position, rotation and scale.
local function place(name, position, scale, rotation)
	local e = world:create_entity(name)
	world:set(e, Transform, { Position = position, Rotation = rotation or Quat.identity, Scale = scale or Vector3(1, 1, 1) })
	return e
end

-- Models are loaded by path; each one is drawn wherever an entity with a ModelRenderer puts it.
local function show(name, path, position, scale, rotation)
	local e = place(name, position, scale, rotation)
	world:set(e, ModelRenderer, { Model = models:load(path) })
	return e
end

show("ground", "res://models/plane.glb", Vector3(0, 0, 0), Vector3(1000, 1, 1000))
show("cube", "res://models/cube.glb", Vector3(-1.5, 0.5, 0))
show("ball", "res://models/sphere.glb", Vector3(0, 0.5, 0))
show("cone", "res://models/cone.glb", Vector3(1.5, 0.5, 0))

-- The sun is a light of kind 0 that shines along its entity's -Z. 100 000 lux is a sunny day.
local sun = place("sun", Vector3(0, 10, 0), nil, Quat.euler(Vector3(math.rad(-40), math.rad(35), 0)))
world:set(sun, Light, { Color = Vector3(1, 0.97, 0.9), Intensity = 100000, Kind = 0, CastsShadows = true })

-- The sky: the atmosphere around the sun, which also lights everything from every direction.
local sky = place("sky", Vector3(0, 0, 0))
world:set(sky, SkyEnvironment, { Source = 0, GroundAlbedo = Vector3(0.3, 0.3, 0.3) })

-- The eye: a camera entity that also has the MainCamera tag.
local eye = place("eye", Vector3(0, 2.2, 6), nil, Quat.euler(Vector3(math.rad(-15), 0, 0)))
world:set(eye, CameraComponent, { FovDegrees = 50, Near = 0.1, ClusterFar = 100 })
world:add(eye, MainCamera)
```

![A cube, a sphere and a cone on a plane under a low sun, with the shadows of the sun](../../assets/screenshots/graphics/first-scene.jpg){ width="720" }

*What the script draws, in the runtime (`--game`). Without the `SkyEnvironment` the background would be the plain `SkyColor`, and the ambient light two flat colors.*

The same scene can be built in the editor ([Scenes](../scenes/scenes.md)) and saved as a `.wscn`; the script is the shortest way to see every piece.

## What a frame is made of

The renderer draws a frame as a list of passes. The ones you control are the shadows, the ambient occlusion, the anti-aliasing and the bloom (the `graphics.*` [settings](../settings/index.md) and a scene's `PostProcess` component); the
others follow from what the scene has.

![The passes of a frame in order: skinning, shadow maps, depth prepass, light culling, ambient occlusion, forward, temporal anti-aliasing, exposure, bloom, debug draw and tone mapping](../../assets/diagrams/render-passes.svg){ width="900" }

*The passes of a frame. The dev overlay (F1) lists them with their GPU time: see [Runtime](../running/runtime.md#the-dev-overlay-in-an-image).*

The renderer leaves out what cannot be seen: the models outside the camera's view, and, since the frame before left a picture of its depth, those hidden behind the opaque things in front of them (occlusion culling). Both are automatic and change nothing in the picture; there is nothing to set, and the dev overlay's *draws* line says how many it left out (*culled* for those out of view, *occluded* for those hidden). How it works, for those who build on the engine: [Rendering](../../engine/graphics/rendering.md).

## Try it

1. Save the script above as `packages/main/main.luau` of a game folder (with a `mod.wmod` that lists it, see [Packages and mods](../packages/packages.md)), copy four `.glb` models into `models/`, and run `Weft.Runtime --game <folder>`.
2. Change the sun's pitch (`-40`) to `-5` and the sky turns to a sunset: [Sky and image-based lighting](sky-and-ibl.md).
3. Set `CastsShadows = false` on the sun: [Shadows](shadows.md).
4. Add a `Light` of kind 1 or 2 at night: [Models, lights and cameras](models-lights-cameras.md).
5. Run with `--headless --screenshot out.png --frames 30` to render the same picture without a window.
