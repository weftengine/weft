# Particle effects

A particle effect is a `.wfx` file: one to 16 **emitters** that each spawn small quads (fire, smoke, sparks, dust) and say how they move, change colour and size over their life, and are drawn. An entity plays an effect through a `ParticleEmitter` component, or a script plays one with `effects:play`.

![A fire and drifting sparks in the Sponza atrium](../../assets/screenshots/graphics/particle-fire.jpg){ width="720" }
*One additive flame emitter (2000 particles at most) and fifty small spark emitters in the atrium; the lit scene and the particles go through the same exposure. Sponza by Frank Meinl, Katica Putica and others at Intel, CC BY 4.0.*

The particles are simulated and drawn on the graphics card, so thousands of them cost very little (a flame of 400 particles a second, with 50 small effects beside it, takes about a twentieth of a millisecond on a high-end card). How: [Particles](../../engine/graphics/particles.md) in the engine manual.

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
| `<Spawn>` | `rate` particles per second (10, 0 to 100000); `rateOverDistance` particles per metre the entity moves (0, 0 to 100000); they are spread along the path the entity took in the frame, so a fast entity leaves an even trail, not clumps. Holds up to 16 `<Burst>`. |
| `<Burst>` | `time` seconds into the cycle (0, 0 and up); `count` particles (10, 0 to 65536); `cycles` how many times it repeats, 0 for forever (1, 0 to 65535); `interval` seconds between repeats (0.1, 0.01 and up). A burst whose time is at or after `duration` never fires. |
| `<Shape>` | `kind` (`point`, `sphere`, `hemisphere`, `box`, `cone`, `circle`; `point`); `radius` metres (0.5); `angle` cone half angle (25, 0 to 90); `size` of a box, `x y z` (1 1 1); `surface` spawn on the surface only (`false`); `arc` the part of a circle, sphere, hemisphere or cone that is used (360, 0 to 360). Particles go outward, or up for a box and a cone. |
| `<Lifetime>` | `min`, `max` seconds (1, 0.01 to 600). |
| `<Speed>` | `min`, `max` metres per second (1, -1000 to 1000); `inheritVelocity` the part of the entity's own velocity a particle starts with, for a `world` emitter (0, 0 to 1; a `local` emitter ignores it, its particles already move with the entity). |
| `<Size>` | `min`, `max` metres (0.1, 0 to 1000). |
| `<Rotation>` | `min`, `max` start angle and `spinMin`, `spinMax` turn per second, all in degrees (0). |
| `<Forces>` | `gravity` `x y z` acceleration in the world's axes, `0 -9.8 0` is the Earth's (0 0 0); `drag` (0, 0 to 1000); `noise` strength of a curl noise (0, 0 to 1000); `noiseFrequency` swirls per metre (1, 0.001 to 1000); `noiseScroll` how fast the pattern moves (0). |
| `<Collision>` | `kind` (`none`, `depth`: bounce off what the frame's depth shows; `none`); `bounce` (0.5), `friction` (0), `lifetimeLoss` (0), each 0 to 1; `radiusScale` (1, 0 to 10). See [Collision](#collision). |
| `<Color>` | `value` the start colour (`1 1 1 1`); `intensity` multiplies red, green and blue, for glowing particles (1, 0 and up). The colour times the intensity is a luminance in cd/m2, like an emissive material's, so the camera's exposure applies to it: see [How bright](#how-bright). |
| `<ColorOverLife>` | Up to 16 `<Stop t="0..1" color="r g b [a]"/>`: the particle's colour is multiplied by this gradient as it ages. |
| `<SizeOverLife>`, `<SpeedOverLife>` | A multiplier over the particle's age (0 to 1): up to 4096 `<Key time value in out interpolation/>`, or `curve="res://…/x.wcur"` to share a [curve file](../assets/formats.md#implemented-formats). Constant 1 by default. |
| `<Render>` | `blend` (`additive`, `alpha`, `premultiplied`; `additive`); `texture` an image (the engine's soft dot); `flipbook` columns and rows of the texture (1 1, each 1 to 64); `fps` frames per second (0); `frameOverLife` play the frames over a particle's life; `randomFrame` start each particle on a frame of its own; `facing` (`camera`, `velocity`, `horizontal`; `camera`); `stretch` for `velocity` facing only: the length a particle gains per metre per second of speed, in its own sizes (0, 0 to 100); `softness` fade distance near a surface (0.1, 0 to 100); `lit` lit by the scene's lights (`false`); `sort` (`none`, `depth`: far to near; `none`). See [Facing](#facing-and-stretch), [Lit particles](#lit-particles) and [Sorting](#sorting). |

**How particles are drawn.** Every particle is a quad. `additive` adds its light to the picture (fire, sparks, glows: it never darkens), `alpha` blends it over the picture by its transparency (smoke, dust), `premultiplied` takes a colour that already has its transparency in it. Particles are hidden by the scene in front of them and, with `softness`, fade out near a surface they cross (without it their quads cut hard lines into walls and floors). They are drawn after the scene's blended surfaces and anti-aliasing, so they are sharp and do not smear, and they glow through the bloom and count in the auto-exposure. They cast no shadows, do not show in ray-traced reflections or global illumination, and are not drawn by the path tracer.

### Facing and stretch

`facing` says how the quad is turned. `camera` (the default) faces the camera, and `rotation` turns it in its own plane. `velocity` lays the quad's long side along the particle's direction of travel on the screen, and makes it `size` wide and `size * (1 + stretch * speed)` long, with the speed in metres per second: sparks of speed 6 and a `stretch` of 1.5 are ten times as long as wide. A particle that stands still, or flies straight at the camera or away from it, has no direction on the screen and faces the camera instead. `horizontal` lays the quad flat in the world's horizontal plane, for dust, ripples and rings on the floor; `rotation` then turns it about the vertical. `stretch` does nothing for the other two.

![Sparks stretched along their flight in the Sponza atrium](../../assets/screenshots/graphics/particle-sparks-stretch.jpg){ width="720" }
*Two hundred and fifty sparks a second with `facing="velocity"` and `stretch="1.5"`: each is a streak along its own path. Sponza by Frank Meinl, Katica Putica and others at Intel, CC BY 4.0.*

### Sorting

`alpha` and `premultiplied` particles cover each other, so the order they are drawn in matters: with `sort="depth"` the emitter's particles are sorted on the graphics card every frame and drawn from far to near, and dense smoke stops shimmering. `additive` particles add up in any order and do not need it. Without it the particles of an emitter are drawn in an order that changes as they die and are born. An emitter is sorted against itself only: two emitters are drawn one after the other, whatever the distance. It is cheap (a smoke of 1500 particles takes about ten microseconds), and it grows with the `capacity`, so keep that to what the effect needs.

### Noise

`noise` pushes every particle with a swirling force, a field of whirls that does not squeeze or stretch the air: smoke curls and sparks wander instead of going in straight lines. The value is about the metres per second squared the force has, 0.5 for a gentle drift and 5 for a gust. `noiseFrequency` is the whirls per metre (0.5: whirls two metres wide) and `noiseScroll` moves the whole pattern upward at that many metres per second, so the whirls rise with the smoke. The field belongs to the world: two emitters that use the same settings push alike where they meet, and a `local` emitter's field turns with the entity. The same seed gives the same result every time.

### Collision

`<Collision kind="depth">` makes the particles bounce off what the camera sees: floors, walls, props. They read the frame's depth, so nothing else is needed (no colliders, no physics), and a particle reads the depth only a few times, when it is near a surface. `bounce` is how much of the speed a particle keeps (0 stops it, 1 is a perfect bounce), `friction` how much of the sliding speed it loses with each bounce, and `lifetimeLoss` the part of its life each bounce uses up (0.12 and a particle dies after about eight). `radiusScale` times the particle's size is how thick a surface is taken to be (between 5 and 100 cm), so a fast particle does not pass through a thin wall.

![Sparks falling and bouncing on the atrium floor](../../assets/screenshots/graphics/particle-sparks-bounce.jpg){ width="720" }
*Sparks with `<Collision kind="depth" bounce="0.45">` fall on the floor and bounce off it. Sponza by Frank Meinl, Katica Putica and others at Intel, CC BY 4.0.*

What it does not do: a particle behind a surface seen from the camera, or off the screen, has nothing to collide with and falls on through, so give effects near the edge of the view a margin, or none at all. It needs a `world` emitter (a `local` one ignores it), and it is the depth of the camera's own view, not the geometry: a particle slower than 0.2 metres per second lies on a surface instead of bouncing, and a very thin or distant surface is as good as the depth buffer's detail.

### Lit particles

By default a particle shows its colour as it is, and the scene's lights do not change it, which is right for fire. With `lit="true"` its colour is an albedo, and the particle is lit like a surface that faces the camera: by the sun (with its shadows), by the point and spot lights near it (without shadows), and by the sky and the global illumination, whichever the scene has. Smoke in the sun is bright where the light falls on it and grey where a wall or a roof shades it, and a lamp lights the dust round it. The light is spread over the whole particle ("half-Lambert", so a puff has no black side).

![Smoke lit by the sun, bright above and grey where a column shades it](../../assets/screenshots/graphics/particle-lit-smoke.jpg){ width="720" }
*A smoke of `alpha` particles with `lit="true"` and `sort="depth"`: it is grey in the shade of the arcade and bright in the sun beam. Sponza by Frank Meinl, Katica Putica and others at Intel, CC BY 4.0.*

Use it with `alpha` and `premultiplied`: an `additive` lit particle can only add light, and a flame does not need lighting. The `intensity` of a lit particle is best left at 1: the light of the scene is its brightness. The cost is a few lights and one shadow read per corner of each particle, so it is for the smoke and dust, not for ten thousand sparks.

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

## In the editor

Effects play in the Viewport while you edit, so you see what you make without pressing Play.

![A torch and a campfire playing in the Viewport, with the torch's cone drawn as lines](../../assets/screenshots/graphics/particle-emitter-viewport.jpg){ width="720" }
*The torch is selected: its shape is drawn over the flame. The campfire plays because the Effects choice is All.*

**What plays.** The **Show** list of the Viewport's toolbar and the **Effects** menu have the same three choices, saved with the editor's other preferences:

* **Off**: nothing plays while you edit.
* **Selected** (the default): the effects of the selected entities, and of their children, play; the others are not drawn.
* **All**: every emitter in the scene plays.

![The Show list: Navigation meshes and Particle effects (preview), each with Off, Selected and All](../../assets/screenshots/editor/viewport-show-list.png){ width="215" }

Only the particles move: nothing else in the scene does until you press Play. Press Play and the game plays its own effects; press Stop and the previews begin again from the start. An effect that is open in a [prefab](../scenes/prefabs.md) stage is not previewed. An emitter with `DestroyWhenDone` is never destroyed while you edit: when its effect has finished, the preview waits a moment and plays it again.

**The inspector.** The `ParticleEmitter` has three buttons under its `Effect`:

![The Inspector of a ParticleEmitter, with Restart, Pause and Stop under the Effect, a line saying how many particles are alive and one describing the effect](../../assets/screenshots/graphics/particle-emitter-inspector.png){ width="262" }

* **Restart** plays the effect again from its start (and resumes a paused one).
* **Pause** / **Resume** freezes the preview and lets it go on. This is a state of the editor only: it is not the saved `Paused` field, and the scene is not changed.
* **Stop** ends the effect and lets its particles finish; hold **Shift** to clear them at once. A stopped effect stays stopped until you press Restart.

Below them a line says what the preview is doing (for example "Playing in the viewport, 312 particles alive." as counted on the graphics card, or why nothing plays: the emitter is not selected, or the effects are off) and another describes the effect: its emitters, its length and whether it loops.

**The shape.** A selected emitter draws its shape over the scene, in the entity's position, rotation and scale: a point, a sphere, a hemisphere, a box, a cone (with its angle) or a circle (with its arc). It shows where the particles are born and which way they go.

**Editing the file.** Double-click a `.wfx` in the [Assets panel](../editor/assets-panel.md) and it opens in your system's text editor, as the other text sources do. When you save it, the effect is read again, the preview restarts, and you see the change at once; a file that does not load keeps the last good effect and the log says why.

**Making an emitter.** **Entity > Effects > Particle emitter** (or the same under **Create** in the Hierarchy) makes an entity with a `ParticleEmitter`, using the `.wfx` that is selected in the Assets panel if there is one. Dragging a `.wfx` from the Assets panel into the Viewport makes one where you drop it; both are one undo step.

![The Create menu open on Effects, with Particle emitter](../../assets/screenshots/editor/create-effects-menu.png){ width="520" }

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

