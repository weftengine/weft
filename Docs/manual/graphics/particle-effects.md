# Particle effects

A particle effect is a `.wfx` file: one to 16 **emitters** that each spawn small quads (fire, smoke, sparks, dust) and say how they move, change colour and size over their life, and are drawn. An entity plays an effect through a `ParticleEmitter` component, or a script plays one with `effects:play`.

![A fire and drifting sparks in the Sponza atrium](../../assets/screenshots/graphics/particle-fire.jpg){ width="720" }
*One additive flame emitter (2000 particles at most) and fifty small spark emitters in the atrium; the lit scene and the particles go through the same exposure. Sponza by Frank Meinl, Katica Putica and others at Intel, CC BY 4.0.*

The particles are simulated and drawn on the graphics card, so thousands of them cost very little (a flame of 400 particles a second, with 50 small effects beside it, takes about a twentieth of a millisecond on a high-end card). How: [Particles](../../engine/graphics/particles.md) in the engine manual.

!!! note "What is drawn today"
    Everything in the tables below that sets where particles are born, how they move under `gravity` and `drag`, and how they look (`color`, `intensity`, `colorOverLife`, `sizeOverLife`, `speedOverLife`, the three `blend` modes, `texture` with a `flipbook`, `softness`) is played. A few settings are in the file format already but have no effect yet: `facing` and `stretch` (particles always face the camera), `sort` (particles are not sorted), `noise` and its `noiseFrequency` and `noiseScroll`, `<Collision>`, `lit`, `inheritVelocity` and `rateOverDistance`. They are read and kept (an effect that has them is not rejected), and are for a later version of the renderer.

## An effect file

Make one with **New > Particle effect** in the Asset Browser: it is a small orange puff. Every element and attribute but `<Emitter>` is optional, and an `<Emitter/>` with nothing in it is a small white puff.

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
      <Stop t="0.15" color="1 1 1 1"/>
      <Stop t="1" color="1 0.3 0.1 0"/>
    </ColorOverLife>
    <SizeOverLife>
      <Key time="0" value="0.5"/>
      <Key time="1" value="1.5"/>
    </SizeOverLife>
    <Render blend="additive"/>
  </Emitter>
</Effect>
```

A number outside its range is brought into it, and the engine logs a warning once for that file and attribute. A file that is not an effect at all (an unknown element or attribute, a number that is not a number, more than 16 emitters) does not load, and the log says where. Angles are in degrees, colours are linear (red, green, blue, optionally alpha; red, green and blue may go above 1), and `Vec3` values are `x y z`.

## Emitters

An `<Emitter>` has these attributes, and the children below.

| Attribute | Default | Range | Meaning |
| --- | --- | --- | --- |
| `name` | empty | | A name to tell emitters apart. |
| `capacity` | 256 | 1 to 65536 | The most particles of this emitter alive at once. Spawns past it are dropped. |
| `space` | `world` | `world`, `local` | `world`: a particle stays where it was spawned when the entity moves. `local`: particles move with the entity. |
| `duration` | 1 | 0.01 and up | Seconds the emitter spawns for in each cycle. |
| `loop` | `true` | | Start again when the duration is over. |
| `delay` | 0 | 0 and up | Seconds before the emitter begins (and between cycles of a loop). |
| `prewarm` | `false` | | A looping emitter starts as if it had already run for one duration (or for the longest particle life, when that is shorter). |
| `seed` | 0 | | The emitter's seed for random choices; 0 leaves it to the entity's. |

A loop's cycle is `delay` plus `duration`: the emitter spawns during the duration and rests during the delay.

| Child | Attributes (default, range) |
| --- | --- |
| `<Spawn>` | `rate` particles per second (10, 0 to 100000); `rateOverDistance` particles per metre the entity moves (0, 0 to 100000). Holds up to 16 `<Burst>`. |
| `<Burst>` | `time` seconds into the cycle (0, 0 and up); `count` particles (10, 0 to 65536); `cycles` how many times it repeats, 0 for forever (1, 0 to 65535); `interval` seconds between repeats (0.1, 0.01 and up). A burst whose time is at or after `duration` never fires. |
| `<Shape>` | `kind` (`point`, `sphere`, `hemisphere`, `box`, `cone`, `circle`; `point`); `radius` metres (0.5); `angle` cone half angle (25, 0 to 90); `size` of a box, `x y z` (1 1 1); `surface` spawn on the surface only (`false`); `arc` the part of a circle, sphere, hemisphere or cone that is used (360, 0 to 360). Particles go outward, or up for a box and a cone. |
| `<Lifetime>` | `min`, `max` seconds (1, 0.01 to 600). |
| `<Speed>` | `min`, `max` metres per second (1, -1000 to 1000); `inheritVelocity` the part of the entity's own velocity a particle starts with (0, 0 to 1). |
| `<Size>` | `min`, `max` metres (0.1, 0 to 1000). |
| `<Rotation>` | `min`, `max` start angle and `spinMin`, `spinMax` turn per second, all in degrees (0). |
| `<Forces>` | `gravity` `x y z` acceleration in the world's axes, `0 -9.8 0` is the Earth's (0 0 0); `drag` (0, 0 to 1000); `noise` strength of a curl noise (0, 0 to 1000); `noiseFrequency` swirls per metre (1, 0.001 to 1000); `noiseScroll` how fast the pattern moves (0). |
| `<Collision>` | `kind` (`none`, `depth`: bounce off what the frame's depth shows; `none`); `bounce` (0.5), `friction` (0), `lifetimeLoss` (0), each 0 to 1; `radiusScale` (1, 0 to 10). |
| `<Color>` | `value` the start colour (`1 1 1 1`); `intensity` multiplies red, green and blue, for glowing particles (1, 0 and up). The colour times the intensity is a luminance in cd/m2, like an emissive material's, so the camera's exposure applies to it: see [How bright](#how-bright). |
| `<ColorOverLife>` | Up to 16 `<Stop t="0..1" color="r g b [a]"/>`: the particle's colour is multiplied by this gradient as it ages. |
| `<SizeOverLife>`, `<SpeedOverLife>` | A multiplier over the particle's age (0 to 1): up to 4096 `<Key time value in out interpolation/>`, or `curve="res://…/x.wcur"` to share a [curve file](../assets/formats.md#implemented-formats). Constant 1 by default. |
| `<Render>` | `blend` (`additive`, `alpha`, `premultiplied`; `additive`); `texture` an image (the engine's soft dot); `flipbook` columns and rows of the texture (1 1, each 1 to 64); `fps` frames per second (0); `frameOverLife` play the frames over a particle's life; `randomFrame` start each particle on a frame of its own; `facing` (`camera`, `velocity`, `horizontal`; `camera`); `stretch` length per metre per second for `velocity` facing (0, 0 to 100); `softness` fade distance near a surface (0.1, 0 to 100); `lit` lit by the scene's lights (`false`); `sort` (`none`, `depth`; `none`). |

**How particles are drawn.** Every particle is a quad that faces the camera. `additive` adds its light to the picture (fire, sparks, glows: it never darkens), `alpha` blends it over the picture by its transparency (smoke, dust), `premultiplied` takes a colour that already has its transparency in it. Particles are hidden by the scene in front of them and, with `softness`, fade out near a surface they cross (without it their quads cut hard lines into walls and floors). They are drawn after the scene's blended surfaces and anti-aliasing, so they are sharp and do not smear, and they glow through the bloom and count in the auto-exposure. They cast no shadows, do not show in ray-traced reflections or global illumination, and are not drawn by the path tracer. The overlapping `alpha` particles of one emitter are not sorted yet: dense smoke may shimmer a little.

A `.wfx` file is a document in the project: it has a `uid`, other files can name it with a path or a `uid://`, and a change to the file (or to a `.wcur` curve it names) reloads it in a running game, under the same id.

## The ParticleEmitter component

Put a `ParticleEmitter` on an entity (**Add component** in the inspector) and set its **Effect** from the asset picker, which offers the `.wfx` files. The entity's position and rotation are the emitter's: a cone points along the entity's up.

| Field | Default | Meaning |
| --- | --- | --- |
| `Effect` | none | The effect to play. |
| `Paused` | `false` | Freezes the effect: nothing spawns and the particles alive stand still. |
| `DestroyWhenDone` | `false` | Destroys the entity when the effect has finished (nothing more spawns and the last particle is dead). |
| `SpawnScale` | 1 | Multiplies every rate and burst count: 0.5 is half as many particles. 0 (what a script that leaves it out gets) or less counts as 1. |
| `Seed` | 0 | A seed for this entity's random choices; the same seed plays the same way. |

In a scene file it is an element of the entity: `<ParticleEmitter Effect="mod://core/fx/fire.wfx"/>`. An effect plays when its entity exists and has an effect; it begins at the entity's first update, and changing `Effect` (or removing the component, or destroying the entity) ends the old effect and starts the new one.

## Scripts

The global `effects` loads effects and controls them.

```lua
-- A torch: an entity that keeps an effect playing.
local ParticleEmitter = world:component("ParticleEmitter")
local torch = world:create_entity("torch")
world:set(torch, ParticleEmitter, { Effect = effects:load("mod://core/fx/fire.wfx") })

-- A one-shot: play an effect where something happened. The entity destroys itself when the effect has finished.
local function on_impact(position: vector)
	local spark = effects:play("mod://core/fx/sparks.wfx", position)
	-- effects:play(effect, position, rotation) takes an effect id or a path, and returns the entity that plays it.
end

effects:stop(torch)          -- stop spawning; the particles alive play out
effects:stop(torch, true)    -- and remove them at once
effects:restart(torch)       -- play from the start again
print(effects:is_playing(torch))
```

| Call | Does |
| --- | --- |
| `effects:load(path)` | Returns the effect's id (the same for a path every time). Errors when the file does not exist. |
| `effects:play(effect, position, rotation?)` | Makes an entity at the position with a `ParticleEmitter` and `DestroyWhenDone`, and returns it. `effect` is an id or a path. |
| `effects:restart(entity)` | Plays from the start, removing the particles alive. |
| `effects:stop(entity, clear?)` | Stops spawning; with `clear` removes the particles alive too. |
| `effects:is_playing(entity)` | `true` until the effect has finished (spawning is over and the last particle has died). A paused effect is playing. |

Particles follow the game clock: `game.set_time_scale(0)` freezes them, a slow time scale slows them.

## Settings

`graphics.particles` (default `true`) turns particle drawing off for the whole game, and a player can set it in the settings. The effects go on playing, so turning it back on shows them where they would be. See [Settings](../settings/index.md).

The renderer keeps all particles in one pool whose size, 524288 by default, is `RenderSettings.ParticleBudget` for a C# host. An effect that does not fit in what is left of the pool is not drawn at all (the log names it once), until others have ended; the developer overlay shows the particles alive and the effects dropped, and `capacity` is the number to keep small: each emitter takes that many places for as long as it plays.

## How bright

A particle's `value` times its `intensity` is how bright it is in cd/m2 (nits), the unit of an emissive material, and the frame's exposure applies to it as it does to every surface. So an effect looks as bright beside the scene's lights as the real thing would: a flame that shows well at night is lost in full sun, as a real one is. Usual intensities, with a `value` near 1:

| What | Intensity |
| --- | --- |
| A faint glow in a dark room, dust lit by nothing | 1 to 20 |
| Embers, magic, screens in an interior | 50 to 500 |
| Flames, torches, a campfire (the New effect's puff is 1000) | 1000 to 10000 |
| Sparks, muzzle flashes, a fire seen in daylight | 10000 and up |

With auto-exposure (the default) the camera adapts to bright particles that fill the view, as it does to any light.

