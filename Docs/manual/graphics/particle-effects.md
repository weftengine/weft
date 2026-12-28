# Particle effects

A particle effect is a `.wfx` XML document containing 1 to 16 GPU-simulated **emitters** (fire, smoke, sparks, dust). Play effects on entities with the `ParticleEmitter` component or spawn one-shots from Luau with `effects:play`.

![A fire and drifting sparks in the Sponza atrium](../../assets/screenshots/graphics/particle-fire.jpg){ width="720" }
*Additive flame and spark emitters exposed alongside the lit scene. Sponza by Frank Meinl, Katica Putica and others at Intel, CC BY 4.0.*

For GPU implementation details, see [Particles](../../engine/graphics/particles.md).

## Effect files (`.wfx`)

Create one via **New > Particle effect** in the Asset Browser. All elements and attributes inside `<Emitter>` are optional (`<Emitter/>` spawns a small white puff). Angles are in degrees, colors are linear `r g b [a]` (RGB may exceed 1), and vectors are `x y z`. Out-of-range numbers clamp with a warning; unknown tags/attributes or > 16 emitters fail to load. `.wfx` files carry a `uid` and hot-reload on save (along with referenced `.wcur` curves).

```xml
<?xml version="1.0" encoding="utf-8"?>
<Effect version="1" uid="uid://6c3d8f2h5j9ka">
  <Emitter name="Flame" capacity="512" duration="2" loop="true">
    <Spawn rate="40"/>
    <Shape kind="cone" radius="0.1" angle="12"/>
    <Lifetime min="0.6" max="1.1"/>
    <Speed min="1" max="2"/>
    <Size min="0.2" max="0.35"/>
    <Forces gravity="0 0.8 0" drag="0.6"/>
    <Color value="1 0.5 0.1 1" intensity="2000"/>
    <ColorOverLife>
      <Stop t="0" color="1 1 1 0"/>
      <Stop t="0.2" color="1 1 1 1"/>
      <Stop t="1" color="1 0.3 0.1 0"/>
    </ColorOverLife>
    <SizeOverLife><Key time="0" value="0.5"/><Key time="1" value="1.5"/></SizeOverLife>
    <Render blend="additive"/>
  </Emitter>
</Effect>
```

## Emitter reference

### `<Emitter>` attributes

| Attribute | Default | Range | Description |
| --- | --- | --- | --- |
| `name` | empty | string | Emitter label. |
| `capacity` | `256` | `1`–`65536` | Max live particles (excess drops; reserves pool slots while playing). |
| `space` | `world` | `world`, `local` | World leaves particles behind; local moves them with entity. |
| `duration` | `1` | `>= 0.01` | Spawn duration (s) per cycle (`delay + duration`). |
| `loop` | `true` | bool | Repeat cycles. |
| `delay` | `0` | `>= 0` | Wait time (s) before spawning and between loops. |
| `prewarm` | `false` | bool | Populate looping emitter on start (up to `duration` or max lifetime). |
| `seed` | `0` | int | Deterministic seed (`0` uses entity seed). |

### `<Emitter>` child elements

| Element | Attributes `(default, range)` |
| --- | --- |
| `<Spawn>` | `rate` /s (`10`, `0`–`100000`); `rateOverDistance` /m along entity motion (`0`, `0`–`100000`). Up to 16 `<Burst>`. |
| `<Burst>` | `time` s (`0`, `< duration`); `count` (`10`, `0`–`65536`); `cycles` (`1`, `0`–`65535`, `0` = ∞); `interval` s (`0.1`, `>= 0.01`). |
| `<Shape>` | `kind` (`point`, `sphere`, `hemisphere`, `box`, `cone`, `circle`; `point`); `radius` m (`0.5`); `angle` deg (`25`, `0`–`90`); `size` (`1 1 1`); `surface` (`false`); `arc` deg (`360`). Outward (`+Y` for box/cone). |
| `<Lifetime>` | `min`, `max` s (`1`, `0.01`–`600`). |
| `<Speed>` | `min`, `max` m/s (`1`, `-1000`–`1000`); `inheritVelocity` (`0`, `0`–`1`; `world` space only). |
| `<Size>` | `min`, `max` m (`0.1`, `0`–`1000`). |
| `<Rotation>` | `min`, `max` angle and `spinMin`, `spinMax` deg/s (`0`). |
| `<Forces>` | `gravity` `x y z` (`0 0 0`); `drag` (`0`, `0`–`1000`); `noise` curl strength ~m/s² (`0`, `0`–`1000`); `noiseFrequency` swirls/m (`1`, `0.001`–`1000`); `noiseScroll` m/s (`0`). |
| `<Collision>` | `kind` (`none`, `depth`; `none`); `bounce` (`0.5`), `friction` (`0`), `lifetimeLoss` (`0`) (`0`–`1`); `radiusScale` (`1`, `0`–`10`). |
| `<Color>` | `value` RGBA (`1 1 1 1`); `intensity` RGB multiplier (`1`, `>= 0`). `value * intensity` = cd/m². |
| `<ColorOverLife>` | Up to 16 `<Stop t="0..1" color="r g b [a]"/>` multiplied over age. |
| `<SizeOverLife>`, `<SpeedOverLife>` | Multiplier over age `0..1`: up to 4096 `<Key time value in out interpolation/>` or `curve="res://…/x.wcur"`, drawn in the [Curve Editor](../editor/curves.md). Default `1`. |
| `<Render>` | `blend` (`additive`, `alpha`, `premultiplied`; `additive`); `texture` (default soft dot); `flipbook` cols/rows (`1 1`, `1`–`64`); `fps` (`0`); `frameOverLife` (`false`); `randomFrame` (`false`); `facing` (`camera`, `velocity`, `horizontal`; `camera`); `stretch` per m/s (`0`, `0`–`100`); `softness` depth fade m (`0.1`, `0`–`100`); `lit` (`false`); `sort` (`none`, `depth`; `none`). |

## Rendering, motion, and collision

Particles render as quads after blended surfaces and TAA (keeping them sharp), contribute to bloom and auto-exposure, and use `softness` to fade cleanly near scene geometry. They do not cast shadows and do not appear in ray-traced reflections, GI, or the path tracer.

- **Facing & stretch:** `camera` billboards toward the camera; `horizontal` lies flat on XZ (rotated around `+Y`); `velocity` aligns length along screen-space motion with length `size * (1 + stretch * speed)` (falls back to `camera` when stationary or moving along the view axis).

![Sparks stretched along their flight in the Sponza atrium](../../assets/screenshots/graphics/particle-sparks-stretch.jpg){ width="720" }
*Sparks using `facing="velocity"` and `stretch="1.5"`. Sponza by Frank Meinl, Katica Putica and others at Intel, CC BY 4.0.*

- **Sorting:** Set `sort="depth"` on `alpha` and `premultiplied` emitters to prevent shimmering (sorts far-to-near within each emitter; `additive` needs no sorting). Cost scales with `capacity`.
- **Curl noise:** `noise` applies a divergence-free swirling field (`0.5` gentle drift, `5` strong gust) shared in world space (or rotated with a `local` emitter).
- **Depth collision:** `<Collision kind="depth">` bounces `world`-space particles off the camera's depth buffer without physics colliders (`radiusScale * size` sets collision thickness, clamped to 5–100 cm; speeds `< 0.2` m/s rest instead of bouncing). Off-screen or occluded surfaces cannot collide.

![Sparks falling and bouncing on the atrium floor](../../assets/screenshots/graphics/particle-sparks-bounce.jpg){ width="720" }
*Sparks bouncing on the floor with `<Collision kind="depth" bounce="0.45">`. Sponza by Frank Meinl, Katica Putica and others at Intel, CC BY 4.0.*

- **Lit particles:** Set `lit="true"` on `alpha`/`premultiplied` emitters (leave `intensity` at `1`) to shade particles via half-Lambert lighting from the sun (with shadows), local lights (unshadowed), sky IBL, and GI. Reserve for smoke/dust rather than massive spark counts.

![Smoke lit by the sun, bright above and grey where a column shades it](../../assets/screenshots/graphics/particle-lit-smoke.jpg){ width="720" }
*Lit alpha smoke (`lit="true"`, `sort="depth"`) shaded by the sun and columns. Sponza by Frank Meinl, Katica Putica and others at Intel, CC BY 4.0.*

### Photometric brightness (`intensity`)

`value * intensity` is luminance in **cd/m²** (nits), exposed with the rest of the scene:

| Effect type | Typical `intensity` (`value` ≈ 1) |
| --- | --- |
| Faint glow in a dark room, unlit dust | 1–20 |
| Embers, magic, interior screens | 50–500 |
| Flames, torches, campfires | 1,000–10,000 |
| Sparks, muzzle flashes, daylight fire | 10,000+ |

## `ParticleEmitter` component

Attach `ParticleEmitter` to an entity (cone/box shapes point along entity `+Y`). In XML: `<ParticleEmitter Effect="mod://core/fx/fire.wfx"/>`.

| Field | Default | Description |
| --- | --- | --- |
| `Effect` | none | `.wfx` asset to play. Changing it restarts with the new effect. |
| `Paused` | `false` | Freezes simulation and spawning. |
| `DestroyWhenDone` | `false` | Destroys the entity once spawning ends and all particles expire. |
| `SpawnScale` | `1` | Multiplies spawn rates and burst counts (`<= 0` treated as `1`). |
| `Seed` | `0` | Per-entity deterministic seed. |

## In the editor

Effects preview live in the Viewport while editing (except inside [prefab](../scenes/prefabs.md) stages; `DestroyWhenDone` restarts after a pause instead of deleting).

![A torch and a campfire playing in the Viewport, with the torch's cone drawn as lines](../../assets/screenshots/graphics/particle-emitter-viewport.jpg){ width="720" }
*Live Viewport preview showing the selected emitter's cone shape.*

- **Preview filter:** Use the Viewport **Show** menu (or **Effects** menu) to choose **Off**, **Selected** (default; selected entities and children), or **All**.

![The Show list: Navigation meshes and Particle effects (preview), each with Off, Selected and All](../../assets/screenshots/editor/viewport-show-list.png){ width="215" }

- **Inspector controls:** **Restart**, **Pause/Resume** (editor-only preview state), and **Stop** (`Shift+Click` clears live particles immediately), plus live GPU particle count and effect summary.

![The Inspector of a ParticleEmitter, with Restart, Pause and Stop under the Effect, a line saying how many particles are alive and one describing the effect](../../assets/screenshots/graphics/particle-emitter-inspector.png){ width="262" }

- **Creating & editing:** Use **Entity > Effects > Particle emitter** (or drag a `.wfx` into the Viewport). Double-click a `.wfx` in the Assets panel to edit in your text editor; saving hot-reloads the preview.

![The Create menu open on Effects, with Particle emitter](../../assets/screenshots/editor/create-effects-menu.png){ width="520" }

## Luau scripting

The global `effects` service loads and controls particle emitters. Particles follow `game.set_time_scale`.

```lua
local ParticleEmitter = world:component("ParticleEmitter")
local torch = world:create_entity("torch")
world:set(torch, ParticleEmitter, { Effect = effects:load("mod://core/fx/fire.wfx") })

-- One-shot effect (auto-destroys when finished)
local spark = effects:play("mod://core/fx/sparks.wfx", position)

effects:stop(torch)          -- stop spawning; live particles finish
effects:stop(torch, true)    -- stop and clear immediately
effects:restart(torch)       -- restart from beginning
print(effects:is_playing(torch))
```

| Function | Description |
| --- | --- |
| `effects:load(path)` | Loads `.wfx` and returns its cached id (errors if missing). |
| `effects:play(effect, position, rotation?)` | Spawns an entity with `ParticleEmitter` + `DestroyWhenDone` and returns it. |
| `effects:restart(entity)` | Clears live particles and restarts the effect. |
| `effects:stop(entity, clear?)` | Stops spawning; clears live particles if `clear` is `true`. |
| `effects:is_playing(entity)` | `true` while spawning or particles remain alive (including when paused). |

## Settings and budget

- **`graphics.particles`** (default `true`): Disables particle rendering globally while simulations continue running ([Settings](../settings/index.md)).
- **Global pool:** All active emitters share a single GPU pool (524,288 particles by default). Keep emitter `capacity` tight; effects exceeding remaining pool capacity are skipped (logged once) until slots free up. Inspect live counts and dropped effects in the `F1` dev overlay.
