# Fog and haze

A `Fog` component on any entity puts fog in the world: a mist that lies in a valley, a thick fog that hides the end of the street, smoke, or only the blue haze that makes far hills look far. The first `Fog` found in the world is active; where its entity is does not matter.

![The same columns in clear air, in a ground mist at noon, and in a mist with a low sun behind it that glows orange](../../assets/screenshots/graphics/fog.jpg){ width="720" }
*Clear air, a mist on the ground at noon, and a mist before a low sun.*

In the editor: **+** in the Hierarchy, then **Light > Fog**; its fields are in the Inspector. In a script:

```lua
local Fog = world:component("Fog")

local fog = world:create_entity("fog")
world:set(fog, Fog, {
	Visibility = 300,               -- metres
	Height = 0, Thickness = 40,     -- thickest up to y = 0, about a third as dense every 40 m higher
	Color = Vector3(0.95, 0.95, 0.95),
	SunGlow = 0.6,
	Haze = 1,
})
```

| Field | Default (editor) | Description |
| --- | --- | --- |
| `Visibility` | `300` | How far one sees, in metres: a dark thing is all but gone at this distance. Smaller is thicker, `0` is no fog. |
| `Height` | `0` | The height in the world up to which the fog is at its thickest. |
| `Thickness` | `40` | How fast it thins out above `Height`: about a third as dense every so many metres higher. `0` is a fog that is the same at every height. |
| `Color` | `0.95 0.95 0.95` | The share of the light the fog sends on. `0 0 0` is the default near white, a dark grey is smoke. |
| `StartDistance` | `0` | How far from the camera the fog begins, in metres. |
| `AlwaysVisible` | `0` | The share of what is far away that always shows through, `0` to `1`. |
| `SunGlow` | `0.6` | How much brighter the fog is around the sun, `0` to `0.95`. |
| `Haze` | `1` | The haze of the air, as how many times the Earth's. `0` is none. |

A field that a script leaves out is `0`, not the editor's default.

## The light in the fog

The fog has no brightness of its own. The sun and the sky light it, so it is bright at noon, orange around a low sun and dark at night without a script changing it. Point and spot lights do not light it. The automatic exposure measures the fog like everything else, so a picture full of it is a middle grey: set a positive [exposure compensation](tone-mapping.md#auto-exposure) for a white one.

To let a fog come and go, change `Visibility` over time:

```lua
-- From a clear morning to a thick fog in 30 seconds.
world:set(fog, Fog, { Visibility = 5000, Thickness = 40, SunGlow = 0.6, Haze = 1 })
tween.field(world, fog, Fog, "Visibility", 80, 30)
```

## The haze of the air

Air itself hides what is far away: a hill at 20 km is pale and blue, and warm toward a low sun. `Haze = 1` is the air of the Earth and shows from a few kilometres on. In a small world, `5` to `20` makes the hills at the end of the map look distant. The haze is over surfaces and particles only: the sky of a [`SkyEnvironment`](sky-and-ibl.md) has crossed the air already. Its heights are those of the atmosphere: `y = 0` is sea level.

For the haze alone, set `Visibility = 0`.

## What it covers

- Models, terrain, blended surfaces, custom material shaders, unlit surfaces and particles.
- The sky, an environment map and the flat background colour. A ground mist leaves the sky overhead clear; with `Thickness = 0` the fog has no top and hides it all.
- [Ray-traced reflections](ray-traced-reflections.md) and the [path tracer](path-tracer.md).

It has no pass that marches through the air: its cost is a few instructions for each pixel.

## Limits

- **Walls do not keep it out.** Fog is indoors too. For rooms, raise `StartDistance` or `Visibility` while the player is inside.
- **No shadows and no shafts of light in the fog.**
- **It is even:** no wisps and no wind. Add [particles](particle-effects.md) for those.
- **One fog:** two `Fog` components are not blended.
- **In the path tracer** the fog is between the camera and what it sees; the light that bounces between surfaces is not dimmed by it.
- **Debug drawing** and the user interface are not fogged.
