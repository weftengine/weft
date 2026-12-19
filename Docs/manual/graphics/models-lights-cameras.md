# Models, lights and cameras

A `RenderScene` is one model with its own lights. A game draws *entities*: any number of models, each placed by an entity, lit by light entities, seen through a camera entity. The pieces:

- **`GpuModel`** is a `ModelData` on the GPU: its vertex, index and material buffers, its textures in the bindless heap, and a record per mesh instance (`ModelNode`: its matrices without the translation, its box,
  its first index). It is placed any number of times at no cost but one instance record per mesh. `renderer.CreateModel(data)` makes one; a `RenderScene` is a `GpuModel` plus an origin, a sun and lights.
- **`ModelLibrary`** gives models ids: `Load(path)` returns the same id for the same path, however many entities show it, and reads the model through the virtual file system (imported `.wmdl` when there is one).
  Ids exist before there is a GPU, because a game's scripts run before the renderer is made: the model is read and uploaded the first time a frame needs it (`Attach(renderer, caps)` says where), a file that does not
  load is logged once and draws nothing, and `Reload(path)` swaps a changed file in under the same id (the runtime does it for the `--watch` run, after the importer). `Detach()` frees the GPU side before the device goes.
  Scripts see the library as the global `models`: `models:load("res://packages/car/car.glb")` (or `models:load("uid://…")`, see [asset identity](../assets/assets.md#from-luau)). It reads any mounted path, as `audio` does: the engine's classes do not know which mod called them.
- **Components** (`Components.cs`, all visible to scripts and, later, the editor): `ModelRenderer { Model }` draws the model at the entity's `WorldTransform` (position, rotation and scale place every mesh);
  `Light { Color, Intensity, Range, InnerCone, OuterCone, Kind }` is a point, spot or (kind 0) directional light shining along the entity's -Z, and the first directional one is the sun;
  `SkyEnvironment` is the [sky and its light](sky-and-ibl.md) (the first one found; its maps come from an `EnvironmentLibrary`);
  `CameraComponent { FovDegrees, Near, ClusterFar }` is a lens, and the entity that also has the `MainCamera` tag is the eye. The lights a model came with move with its entity.
- **`RenderWorld(world, models, environments)`** reads those entities when a frame is rendered (queries over `WorldTransform`, so what the systems moved this frame is what is drawn; nothing is copied or kept in sync) and
  `SceneRenderer.Render(frame, renderWorld, camera, target)` draws it. `renderWorld.TryGetMainCamera(camera)` fills a `Camera` from the main camera entity (roll is ignored: yaw, then pitch).
  `DefaultSunDirection`, `DefaultSunColor` and the ambient colours are what a world without a directional light uses.

Both kinds of scene go through one renderer core. It gathers *placements* (a model, a double-precision position, a rotation, a scale) and lights, writes one `GpuInstance` per mesh instance with the placement's rotation and scale
composed in (normals take `S^-1 * R`, so non-uniform scale lights correctly) and its translation relative to the camera, builds the boxes from the same numbers, culls, and draws by pass. A draw binds its model's index buffer when
the model changes and pushes the model's vertex and material addresses, so many models share one frame without sharing buffers.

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

`RenderWorldTests` check, on a GPU, that an entity draws what a scene of the same model draws, that five entities share one model (draw counts), that scale and rotation place the model, that lights and the sun
light the world, that an unknown or removed id draws nothing, that a model 3 000 km out looks the same as at the origin, that the main camera entity drives the camera, and that models load once per path and reload in place;
`WorldRenderingTests` run a game folder with a model, a light and a camera through `--headless --screenshot`.
