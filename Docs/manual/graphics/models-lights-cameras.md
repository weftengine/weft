# Models, lights and cameras

Games render scenes from ECS entities combining `Transform` with `ModelRenderer`, `Light`, `SkyEnvironment`, and `CameraComponent` + `MainCamera`. The runtime initializes the 3D renderer automatically once a world has a main camera (in `--headless` without `--screenshot`, entities still run without GPU rendering).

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

## Models

Load models with `models:load(path)` (accepts mounted paths or `uid://…`; see [Asset identity](../assets/assets.md#from-luau)). Calling `load` for the same path returns the same cached id, so multiple entities share GPU geometry automatically. Models stream on a background thread and appear once uploaded ([Model streaming](model-streaming.md)); in `--watch` mode, modified files reload in place under the same id.

- **`ModelRenderer`**: `{ Model, Material }` renders the model at the entity's `WorldTransform`. Setting `Material` overrides every material slot on the model. Embedded glTF lights move with the entity.
- **`MaterialSlots`**: `{ Slot0 … Slot15 }` overrides individual material slots (takes precedence over `ModelRenderer.Material`; see [Materials](materials.md#creating-and-assigning-a-material)).
- **Large worlds:** Positions are evaluated in double precision relative to the camera, so entities placed thousands of kilometres from the origin render without jitter.

### Automatic cluster LODs

Non-skinned meshes with > 4,096 triangles automatically build **cluster levels of detail** during import when `optimize` is enabled (the default; see [Importing](../assets/import.md)). The renderer selects per-cluster LODs each frame so geometric error stays below one pixel without cracks.

- Inspect cluster/triangle counts, adjust the *LOD error* slider (`0` disables LOD), or choose the *Levels of detail* or *Mesh clusters* [view](view-modes.md) in the `F1` dev overlay (*Lighting*).
- Shadow maps follow camera LODs; ray-traced effects (shadows, reflections, GI, path tracer) always use full-resolution meshes.

## Lights

A `Light` entity shines along its local `-Z` axis (matching glTF). All intensities use physical [photometric units](tone-mapping.md#photometric-units). The first directional light (`Kind = 0`) acts as the sun.

| `Kind` | Type | `Intensity` unit | Reach | Typical values |
| --- | --- | --- | --- | --- |
| `0` | Directional (sun) | **lux** | Infinite (position ignored) | Sunny day `100000`, overcast `10000`, full moon `0.1` |
| `1` | Point | **candela** | `Range` m (`0` = auto threshold) | Candle `1`, bulb `80`–`800`, streetlamp `3000` |
| `2` | Spot | **candela** | `Range` m inside cone | Flashlight / torch `500`–`5000` |

In the editor, **Entity > Light** makes one of each. The Viewport outlines what a selected light reaches: a sphere, or a cone with a second circle where it begins to fade.

Other `Light` fields: `Color` (linear RGB), `CastsShadows` (bool; see [Shadows](shadows.md)), `InnerCone` / `OuterCone` (where a spot light begins to fade and where it ends, as angles from its middle: radians in a script and in a scene file, degrees in the Inspector; an `OuterCone` of `0` is 45°), and `SourceRadius` (metres, default `0`; produces soft penumbras only with [ray-traced shadows](ray-traced-shadows.md)).

```lua
local Transform, Light = world:component("Transform"), world:component("Light")
local function euler(p, y) return Quat.euler(Vector3(math.rad(p), math.rad(y), 0)) end

-- Warm shadow-casting point light
local lamp = world:create_entity("lamp")
world:set(lamp, Transform, { Position = Vector3(-3, 2.6, 0.5), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
world:set(lamp, Light, { Color = Vector3(1, 0.65, 0.3), Intensity = 900, Range = 7, Kind = 1, CastsShadows = true })

-- Blue shadow-casting spot light pitched downward (-Z)
local spot = world:create_entity("spot")
world:set(spot, Transform, { Position = Vector3(3, 3.6, 1.2), Rotation = euler(-70, 0), Scale = Vector3(1, 1, 1) })
world:set(spot, Light, { Color = Vector3(0.7, 0.85, 1), Intensity = 2500, Range = 10, Kind = 2,
	InnerCone = math.rad(12), OuterCone = math.rad(30), CastsShadows = true })
```

![A cube, a sphere and a cone at night: the cube is lit by a warm point light, the cone by a blue spot light, and both cast shadows on the floor and the wall](../../assets/screenshots/graphics/light-kinds.jpg){ width="720" }
*Warm point light (left) and blue spot light (right) casting shadows at night.*

### Range and spot cones

A frame is lit by at most 1,024 point and spot lights, and each part of the picture by at most 64 of them. A world can have more: those that reach into the view and then the closest to the camera are lit.

Point and spot lights attenuate smoothly to zero at `Range`:

![Three point lights of equal intensity with ranges of 2.5, 5 and 9 metres: the larger the range the wider the lit disc on the floor](../../assets/screenshots/graphics/light-range.jpg){ width="720" }
*600 cd point lights 2 m above the floor with `Range` 2.5, 5, and 9 m.*

Spot lights are full intensity inside `InnerCone` and fade to zero at `OuterCone` (both in radians):

![Three spot lights pointing down: a narrow one, a soft one with the inner cone at 0 degrees, and a hard-edged one with the cones 29 and 30 degrees](../../assets/screenshots/graphics/spot-cones.jpg){ width="720" }
*Spot cones: 6°/12° (narrow), 0°/30° (soft edge), and 29°/30° (hard edge).*

## Cameras

Attach `CameraComponent` and the `MainCamera` tag to the active camera entity (roll is ignored; camera orientation uses yaw and pitch).

| Field | Description |
| --- | --- |
| `FovDegrees` | **Vertical** field of view in degrees (low = telephoto, high = wide angle). |
| `Near` | Near clip distance in metres. Keep as large as practical to maximize depth precision. |
| `ClusterFar` | Maximum distance for clustered light culling (does not clip geometry). |

![The same row of spheres and cubes seen with a field of view of 20, 50 and 90 degrees from the same place](../../assets/screenshots/graphics/camera-fov.jpg){ width="720" }
*Same camera position with `FovDegrees` set to 20, 50, and 90.*
