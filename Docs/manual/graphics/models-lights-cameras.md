# Models, lights and cameras

A `RenderScene` is one model with its own lights. A game draws *entities*: any number of models, each placed by an entity, lit by light entities, seen through a camera entity. The pieces:

- **`GpuModel`** is a `ModelData` on the GPU: its vertex, index and material buffers, its textures in the bindless heap, and a record per mesh instance (`ModelNode`: its matrices without the translation, its box,
  its first index). It is placed any number of times at no cost but one instance record per mesh. `renderer.CreateModel(data)` makes one; a `RenderScene` is a `GpuModel` plus an origin, a sun and lights.
- **`ModelLibrary`** gives models ids: `Load(path)` returns the same id for the same path, however many entities show it, and reads the model through the virtual file system (imported `.wmdl` when there is one).
  Ids exist before there is a GPU, because a game's scripts run before the renderer is made: the model is read on a background thread and uploaded the first time a frame needs it (`Attach(renderer, caps)` says where; the entity is not drawn until it is there, see [Model streaming](model-streaming.md)), a file that does not
  load is logged once and draws nothing, and `Reload(path)` swaps a changed file in under the same id (the runtime does it for the `--watch` run, after the importer). `Detach()` frees the GPU side before the device goes.
  Scripts see the library as the global `models`: `models:load("res://packages/car/car.glb")` (or `models:load("uid://…")`, see [asset identity](../assets/assets.md#from-luau)). It reads any mounted path, as `audio` does: the engine's classes do not know which mod called them.
- **Components** (`Components.cs`, all visible to scripts and, later, the editor): `ModelRenderer { Model, Material }` draws the model at the entity's `WorldTransform` (position, rotation and scale place every mesh; `Material` replaces all of the model's materials);
  `MaterialSlots { Slot0 … Slot15 }` replaces them one at a time, see [one material for each part of a model](materials.md#creating-and-assigning-a-material);
  `Light { Color, Intensity, Range, InnerCone, OuterCone, Kind }` is a point, spot or (kind 0) directional light shining along the entity's -Z, and the first directional one is the sun;
  `SkyEnvironment` is the [sky and its light](sky-and-ibl.md) (the first one found; its maps come from an `EnvironmentLibrary`);
  `CameraComponent { FovDegrees, Near, ClusterFar }` is a lens, and the entity that also has the `MainCamera` tag is the eye. The lights a model came with move with its entity.
- **`RenderWorld(world, models, environments)`** reads those entities when a frame is rendered (queries over `WorldTransform`, so what the systems moved this frame is what is drawn; nothing is copied or kept in sync) and
  `SceneRenderer.Render(frame, renderWorld, camera, target)` draws it. `renderWorld.TryGetMainCamera(camera)` fills a `Camera` from the main camera entity (roll is ignored: yaw, then pitch).
  `DefaultSunDirection`, `DefaultSunColor` and the ambient colours are what a world without a directional light uses.

Both kinds of scene go through one renderer core. It gathers *placements* (a model, a double-precision position, a rotation, a scale) and lights, writes one `GpuInstance` per mesh instance with the placement's rotation and scale
composed in (normals take `S^-1 * R`, so non-uniform scale lights correctly) and its translation relative to the camera, builds the boxes from the same numbers, culls, and draws by pass. The record holds the addresses of the model's vertices and materials and the place of its indices, so many models share one frame without sharing buffers.

A placement can carry material overrides: one for every material (`ModelRenderer.Material`) and one for each slot (`MaterialSlots`, which `RenderWorld` resolves to loaded materials when it gathers; the entries go into one list that is reused from frame to frame, so a frame allocates nothing for them).
A mesh instance takes the override of its material's slot, else the one for every slot, else the model's own: the choice is made where its draw is made, so the material's draw class, sidedness, custom shader and its shadow all follow it, and the draws of
one model with different materials sort and batch like draws of different models.

**In the runtime.** `--game` and `--run` draw the world through its main camera when it has one, with the ImGui frame over it; the scene renderer is not even made (and its shaders not compiled) until then, so a script that
only has panels keeps drawing them over the plain background, exactly as before. Without a GPU (`--headless` without `--screenshot`) ids and entities exist and nothing is drawn.

```lua
local Transform, ModelRenderer = world:component("Transform"), world:component("ModelRenderer")
local CameraComponent, MainCamera = world:component("CameraComponent"), world:component("MainCamera")

local car = models:load("res://packages/garage/car.glb")
local e = world:create_entity("car")
world:set(e, Transform, { Position = Vector3(0, 0, 0), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
world:set(e, ModelRenderer, { Model = car })

local eye = world:create_entity("eye")
world:set(eye, Transform, { Position = Vector3(0, 1.5, 6), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
world:set(eye, CameraComponent, { FovDegrees = 60, Near = 0.05, ClusterFar = 100 })
world:add(eye, MainCamera)
```

## Levels of detail

A mesh of more than 4096 triangles (not skinned, without morph targets) is imported with its **levels of detail**, when the model's `optimizeMeshes` setting is on (the default, see [Importing](../assets/import.md)): the mesh cut into clusters of up to 128 triangles, and coarser versions of it, each with about half the triangles of the one before. The renderer draws each cluster at the coarsest level whose difference from the mesh would cover under a pixel on the screen, so a big mesh far away costs a fraction of its triangles, and up close it is drawn as it is. Nothing is to be done for it: the levels are made by the import, the choice is the renderer's, frame by frame, and the levels meet without cracks.

The dev overlay's *Lighting* section shows the clusters and triangles drawn, a *LOD error* slider (0 draws every mesh whole) and a *Mesh clusters* view that gives each cluster a colour. Shadows use the levels the camera sees; ray tracing (shadows, reflections, global illumination, the path tracer) uses the meshes whole. How it works is in [Cluster levels of detail](../../engine/graphics/cluster-lod.md).

## Lights

A `Light` entity shines along its own -Z (the way glTF lights and cameras do). `Kind` is 0 for the sun (a directional light: its position does not matter, only its direction), 1 for a point light and 2 for a spot light.
The numbers are physical: the sun in **lux**, point and spot lights in **candela** (see [Exposure and tone mapping](tone-mapping.md#units-light-is-photometric)).

| Kind | `Intensity` | Reach | Typical |
|---|---|---|---|
| 0, sun | lux | everywhere | sunny day 100 000, overcast 10 000, full moon 0.1 |
| 1, point | candela | `Range` metres (0: until it falls below a faint threshold) | a candle 1, a bulb 80 to 800, a streetlamp 3 000 |
| 2, spot | candela | `Range`, inside the cone | a torch 500 to 5 000 |

The script below lights a small night scene with one of each light: a point light in front of the cube and a spot light over the cone, both casting shadows ([Shadows](shadows.md)), and a very dim blue sun for the moon.

```lua
local Transform = world:component("Transform")
local ModelRenderer = world:component("ModelRenderer")
local Light = world:component("Light")
local CameraComponent = world:component("CameraComponent")
local MainCamera = world:component("MainCamera")
local SkyEnvironment = world:component("SkyEnvironment")

local function place(name, position, scale, rotation)
	local e = world:create_entity(name)
	world:set(e, Transform, { Position = position, Rotation = rotation or Quat.identity, Scale = scale or Vector3(1, 1, 1) })
	return e
end
local function show(name, path, position, scale, rotation)
	local e = place(name, position, scale, rotation)
	world:set(e, ModelRenderer, { Model = models:load(path) })
end
local function euler(pitch, yaw) return Quat.euler(Vector3(math.rad(pitch), math.rad(yaw), 0)) end

show("floor", "res://models/plane.glb", Vector3(0, 0, 0), Vector3(1000, 1, 1000))
show("wall", "res://models/cube.glb", Vector3(0, 2, -4), Vector3(14, 4, 0.3))
show("cube", "res://models/cube.glb", Vector3(-3, 0.6, -1), Vector3(1.2, 1.2, 1.2), euler(0, 25))
show("ball", "res://models/sphere.glb", Vector3(0, 0.6, -1), Vector3(1.2, 1.2, 1.2))
show("cone", "res://models/cone.glb", Vector3(3, 0.75, -1), Vector3(1.2, 1.5, 1.2))

-- Night: a very dim sun (0.5 lux, bluish: moonlight) and the sky around it.
local moon = place("moon", Vector3(0, 10, 0), nil, euler(-50, 30))
world:set(moon, Light, { Color = Vector3(0.6, 0.7, 1), Intensity = 0.5, Kind = 0, CastsShadows = false })
world:set(place("sky", Vector3(0, 0, 0)), SkyEnvironment, { Source = 0, GroundAlbedo = Vector3(0.3, 0.3, 0.3) })

-- A point light: candela, shines in every direction, reaches 7 m.
local lamp = place("lamp", Vector3(-3, 2.6, 0.5))
world:set(lamp, Light, { Color = Vector3(1, 0.65, 0.3), Intensity = 900, Range = 7, Kind = 1, CastsShadows = true })

-- A spot light: the same, inside a cone. It shines along its entity's -Z, so pitch it down.
local spot = place("spot", Vector3(3, 3.6, 1.2), nil, euler(-70, 0))
world:set(spot, Light, { Color = Vector3(0.7, 0.85, 1), Intensity = 2500, Range = 10, Kind = 2,
	InnerCone = math.rad(12), OuterCone = math.rad(30), CastsShadows = true })

local eye = place("eye", Vector3(0, 2.6, 6.5), nil, Quat.lookAt((Vector3(0, 0.7, -1) - Vector3(0, 2.6, 6.5)):normalized(), Vector3(0, 1, 0)))
world:set(eye, CameraComponent, { FovDegrees = 55, Near = 0.1, ClusterFar = 100 })
world:add(eye, MainCamera)
```

![A cube, a sphere and a cone at night: the cube is lit by a warm point light, the cone by a blue spot light, and both cast shadows on the floor and the wall](../../assets/screenshots/graphics/light-kinds.jpg){ width="720" }

*The warm light on the left is the point light, the blue pool on the right is the spot light's cone. The picture is taken with a fixed exposure of EV 5 (a renderer setting, see [Exposure](tone-mapping.md#exposure)): with the default automatic exposure the same scene looks much the same, a little brighter: a dark scene is left dark, see the comparison there.*

### Range and the spot cone

A point or spot light fades to exactly nothing at its `Range`. Here is the same light at three ranges above a plain floor.

![Three point lights of equal intensity with ranges of 2.5, 5 and 9 metres: the larger the range the wider the lit disc on the floor](../../assets/screenshots/graphics/light-range.jpg){ width="720" }

*Three point lights of 600 candela, 2 m above the floor, with `Range` 2.5, 5 and 9. (The small bright dots are the emissive spheres that mark the lights.)*

`InnerCone` and `OuterCone` are angles in radians (`math.rad(12)`): the spot is at full strength inside the inner cone and fades to nothing at the outer one. A wide gap is a soft edge, no gap is a hard one.

`SourceRadius` (meters, 0 by default) is the size of the lamp. It only matters for [ray-traced shadows](ray-traced-shadows.md), where a lamp of radius 0.2 casts a soft-edged shadow; with shadow maps it changes nothing.

![Three spot lights pointing down: a narrow one, a soft one with the inner cone at 0 degrees, and a hard-edged one with the cones 29 and 30 degrees](../../assets/screenshots/graphics/spot-cones.jpg){ width="720" }

*The same spot light with inner and outer cones of 6 and 12 degrees, 0 and 30, and 29 and 30.*

## Cameras

`CameraComponent.FovDegrees` is the **vertical** field of view. A small one is a telephoto lens (objects look flat and close together), a large one a wide angle (the world stretches out from the middle). `Near` is the nearest distance that is drawn
(`ClusterFar` is how far the light-culling clusters reach: nothing is clipped at it). Keep `Near` as large as the game allows: it gives the depth buffer more precision.

![The same row of spheres and cubes seen with a field of view of 20, 50 and 90 degrees from the same place](../../assets/screenshots/graphics/camera-fov.jpg){ width="720" }

*One camera position, three `FovDegrees`.*

## Try it

1. Run the script above (the four models are the ones of [A first scene](index.md#a-first-scene)).
2. Move the spot light's entity to `Vector3(-3, 3.6, 1.2)` and see what its cone covers; raise `Range` of the point light to 12 to see it reach the wall.
3. Change `FovDegrees` of the eye to 25 and then 90.
4. Make `Kind = 0` light with `Intensity = 100000` instead of the moon and the lamp's 900 candela and the torch's 2 500 are nothing next to the sun, and the shadows are the sun's.

`RenderWorldTests` check, on a GPU, that an entity draws what a scene of the same model draws, that five entities share one model (draw counts), that scale and rotation place the model, that lights and the sun
light the world, that an unknown or removed id draws nothing, that a model 3 000 km out looks the same as at the origin, that the main camera entity drives the camera, and that models load once per path and reload in place;
`WorldRenderingTests` run a game folder with a model, a light and a camera through `--headless --screenshot`.
