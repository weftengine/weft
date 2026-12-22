# Post-processing

Around the depth prepass and forward lighting pass, `SceneRenderer` supports optional screen-space and temporal post-processing passes controlled through `RenderSettings` and the dev overlay:

- **GTAO (Ground-Truth Ambient Occlusion):** computes crevice and contact darkening from the depth prepass before the forward pass shades ambient and IBL light.
- **TAA (Temporal Anti-Aliasing):** accumulates Halton sub-pixel jittered frames into a persistent `RGBA16F` history buffer.
- **Bloom:** extracts bright HDR highlights through a multi-mip downsample and tent-upsample chain and composites them before tone mapping.

A scene of boxes and a sphere against a wall, with the three effects one at a time (all pictures: 960 x 540 on a software rasterizer, a sun at 25 000 lux, the post-processing the only thing that changes):

## Ground-Truth Ambient Occlusion (`Gtao`)

`gtao.slang` runs two compute passes directly after the depth prepass (`computeGtao` and `denoiseGtao`):

1. **Horizon integration:** Reconstructs view-space positions and surface normals from the reverse-Z depth buffer, marches three horizon slice directions per pixel using interleaved gradient noise, and integrates cosine-weighted visibility within `RenderSettings.GtaoRadius`.
2. **Spatial denoise:** Applies a depth-preserving 3×3 bilateral filter to smooth per-pixel noise without bleeding across object silhouettes.

The forward pass multiplies the ambient occlusion term (`material.occlusion *= gtao`) on opaque and alpha-masked geometry, feeding directly into the BSDF's diffuse ambient and specular occlusion terms. Set `RenderSettings.Debug = DebugView.AmbientOcclusion` (or select **Ambient occlusion** in the dev overlay) to inspect the denoised GTAO buffer. On a card that can trace rays, `RenderSettings.RayTracedAo` makes the same buffer with rays instead of the horizon march and the 3×3 filter follows it unchanged: see [Ray-traced reflections and ambient occlusion](ray-traced-reflections.md).

![The same scene without and with ambient occlusion: with it the contact between the boxes, the sphere and the floor and the wall is darkened](../../assets/screenshots/graphics/post-gtao.jpg){ width="720" }

*`Gtao` false and true. Look at the corner where the blue cube meets the wall, under the sphere and between the stacked cubes: the occlusion darkens the places where ambient light cannot reach.*

## Temporal Anti-Aliasing (`Taa`)

`taa.slang` eliminates sub-pixel edge and specular aliasing by applying a 16-sample Halton(2, 3) sub-pixel projection jitter (`PostProcessMath.ApplyJitter`) across consecutive frames while keeping cluster bounds unjittered:

- **Camera-relative reprojection:** Reconstructs camera-relative world positions from the closest depth in each 3×3 neighborhood, adds the double-precision camera translation delta `(camera.Position - prevCameraPosition)` narrowed to single precision, and projects with the previous frame's unjittered `ViewProj` matrix so TAA stays exact thousands of kilometres from the origin. Dynamic moving geometry does not yet emit per-object motion vectors; moving silhouettes rely on the YCoCg neighborhood variance clamp to suppress ghosting.
- **5-tap Catmull-Rom + YCoCg variance clipping:** Samples the persistent history buffer sharply and clamps reprojected history against the 3×3 neighborhood's YCoCg mean and standard deviation (`± 1.25σ`) to reject disocclusion ghosting.
- **Luminance-weighted blend:** Weights current and historical samples by `1 / (1 + luma)` (`RenderSettings.TaaBlendFactor`) to prevent bright specular highlights from flickering.
- When `RenderSettings.DebugDraw` is active, debug lines are rendered onto a transient copy after TAA so overlays do not streak into temporal history. Viewport resizes or disabling TAA reset the history automatically.

![A crop of the edge of a cube, enlarged: jagged stair steps without temporal anti-aliasing, a smooth edge with it](../../assets/screenshots/graphics/post-taa.png){ width="720" }

*`Taa` false and true: the same 160 x 90 pixels, enlarged 3.5 times. The edge of the blue cube is a staircase without it.*

## Bloom (`Bloom`)

`bloom.slang` builds a physically based half-resolution mip chain (`PostProcessMath.BloomMipCount`, up to six levels):

- **13-tap downsample:** The first mip applies a soft-knee threshold (`RenderSettings.BloomThreshold`, `RenderSettings.BloomSoftKnee`) and Karis weighting across 2×2 filter quads to prevent single-pixel HDR fireflies from blowing up.
- **3×3 tent upsample:** Progressively filters coarser mips back up to half resolution with additive blending (`bloomDown` + `bloomUp`).

The final mip 0 bloom image is added into the HDR color multiplied by `RenderSettings.BloomIntensity` inside `tonemap.slang` right before GT7 or PBR Neutral tone mapping so highlights compress naturally into the display's gamut.

![A bright emissive sphere on a wall, without a glow and with bloom: the light spreads around the sphere](../../assets/screenshots/graphics/post-bloom.jpg){ width="720" }

*`Bloom` false and true. The sphere is an emissive material (60 000, 40 000 and 12 000 cd/m²): bloom spreads what is brighter than `BloomThreshold` after the exposure.*

## Activating and tuning post-processing

The core `SceneRenderer` defaults (`new RenderSettings()`) keep `Gtao`, `Taa`, and `Bloom` off for standalone low-level rendering passes and reproducible rendering tests. Games, the runtime, the editor, and the viewer enable and control them in three layers:

1. **Player settings ([`settings`](../settings/index.md)):** `graphics.gtao`, `graphics.taa`, `graphics.bloom`, and `graphics.shadows` all default to `true` in `EngineSettings`, driving both the runtime (`WorldView`) and the editor viewport (`ViewportRenderer`) and persisting in `user://settings.xml`. `Samples/Viewer` also enables all three by default.
2. **Per-scene `PostProcess` component:** Add a `PostProcess` component to any entity in a `.wscn` scene (or from C#/Luau) to customize `Gtao`, `GtaoRadius`, `GtaoStrength`, `Taa`, `TaaBlendFactor`, `Bloom`, `BloomIntensity`, `BloomThreshold`, and `BloomSoftKnee`; the same component sets the camera's **exposure** and the **tone mapper** (`ExposureMode`, `ExposureCompensation`, `Ev100`, `Aperture`, `ShutterSeconds`, `Iso`, `MinEv100`, `MaxEv100`, `AdaptationSpeedBright`, `AdaptationSpeedDark`, `Tonemapper`: see [Exposure and tone mapping](tone-mapping.md#exposure-and-tone-mapping-in-a-scene)). Player toggles (`graphics.*`) act as upper bounds so players can still disable any effect in options; they do not gate the exposure or the tone mapper, which belong to the scene.
3. **Dev overlay (`F1`):** Press `F1` in the runtime or viewer (or inspect the Lighting section) to toggle `GTAO`, `TAA`, `Bloom`, and `DebugView.AmbientOcclusion` live at runtime. (In a scene that has a `PostProcess` component, the scene sets the three switches again every frame; the exposure slider is separate and does work.)

### A scene's PostProcess component, from a script

The component can come from a scene file or a script (a world has one). On any entity of the scene above, with every effect tuned:

```lua
local post = world:create_entity("post")
world:set(post, world:component("Transform"), { Position = Vector3(0, 0, 0), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
world:set(post, world:component("PostProcess"), {
	Gtao = true, GtaoRadius = 1.5, GtaoStrength = 1.5,
	Taa = true, TaaBlendFactor = 0.1,
	Bloom = true, BloomIntensity = 0.3, BloomThreshold = 0.5, BloomSoftKnee = 0.5,
})
-- all off: Gtao = false, Taa = false, Bloom = false
-- the exposure and tone mapper are fields of the same component: ExposureMode = 0 (auto), ExposureCompensation = 1 (stops), Tonemapper = 0 (GT7); left out, they are these values
```

![The same scene twice: with the PostProcess component set to all off, and with it set to the strong values of the script](../../assets/screenshots/graphics/post-process-component.jpg){ width="720" }

*`PostProcess` all off (left) and with the values above (right): darker contact shadows, a smooth edge and a strong glow around the lamp.*

## Settings reference

On raw `RenderSettings` (`new RenderSettings()`):

- `Gtao` (`false`), `GtaoRadius` (`0.75` m), `GtaoStrength` (`1.0`).
- `Taa` (`false`), `TaaBlendFactor` (`0.1`).
- `Bloom` (`false`), `BloomIntensity` (`0.04`), `BloomThreshold` (`1.0`), `BloomSoftKnee` (`0.5`).

On `PostProcess.Default` (scene component / editor inspector defaults) and `EngineSettings`, `Gtao`, `Taa`, and `Bloom` all default to `true` with the same numeric defaults above.

The exposure fields of `PostProcess` are all 0 by default, which means automatic exposure, no compensation, the GT7 tone mapper and the renderer's own numbers (see the table in [Exposure and tone mapping](tone-mapping.md#exposure-and-tone-mapping-in-a-scene)); a scene file written before they existed loads with those. On raw `RenderSettings`: `ExposureMode` (`Auto`), `Exposure` (`1`, a factor), `Ev100` (`12`), `MinEv100` (`-6`), `MaxEv100` (`20`), `AdaptationSpeedBright` (`3`), `AdaptationSpeedDark` (`1`), `AutoDarkSceneBias` (`0.5`) and `Tonemapper` (`Gt7`).

## Try it

1. Run the scene of [A first scene](index.md#a-first-scene) and press F1: the checkboxes GTAO, TAA and Bloom are live, and the *View* menu has *Ambient occlusion* to show the occlusion alone.
2. Add the `PostProcess` entity above with `Bloom = true` and `BloomThreshold = 0.5`, then give a material an `emissive` of `60000 40000 12000`.
3. Set `settings:set("graphics.gtao", false)`: a player's toggle beats the scene, because the setting is an upper bound.
