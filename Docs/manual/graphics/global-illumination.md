# Global illumination

Light does not stop at the first surface it hits: the sun that shines on a stone floor lights the wall next to it, a red curtain tints the white ceiling, and a room with one open window is lit all over. **Global illumination** is that bounced light. In Weft it comes from **light probes**: you put a **GiVolume** (a box) around the part of the scene that should have it, and the renderer fills the box with a grid of probes that keep asking the scene, with rays, how much light arrives from every direction. The surfaces inside the box take their ambient light from the probes, so it is **dynamic**: a light that is switched on, a door that opens or a sun that moves changes the bounce light within a second or so.

It needs a graphics card that can trace rays (any NVIDIA RTX, AMD RDNA 2 or later, and Intel Arc; the same as [ray-traced shadows](ray-traced-shadows.md)). On one that cannot, volumes do nothing and the picture is the usual one: the ambient light of [Sky and image-based lighting](sky-and-ibl.md). One line in the log says so.

## Placing a volume

In the editor, add an entity, add the **GiVolume** component, and set its **Size** (metres, along the world's axes) so the box covers the rooms you want lit, so it reaches **past the floors, walls and ceilings** you want lit: the light is whole inside the box and fades out over one spacing outside its faces, and what lies farther out gets the sky's ambient light, which can be much brighter than the room behind a wall. The entity's position is the centre of the box; its rotation and scale are not used. When the entity is selected in the viewport the box is drawn round it (with the *Helpers* on), so you see what it covers.

In a scene file (XML), a volume is a component like the others. A field you leave out has the usual value:

```xml
<Entity id="12" name="GI">
  <GiVolume Size="32 17 16" ProbeSpacing="1.5"/>
  <Transform Position="0 7 0" Rotation="0 0 0 1" Scale="1 1 1"/>
</Entity>
```

From a script:

```lua
local GiVolume, Transform = world:component("GiVolume"), world:component("Transform")
local gi = world:create_entity("GI")
world:set(gi, Transform, { Position = Vector3(0, 7, 0), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
world:set(gi, GiVolume, { Size = Vector3(32, 17, 16), ProbeSpacing = 1.5 })
```

| Field | Default | Meaning |
| --- | --- | --- |
| `Size` | 10 x 5 x 10 m | The box. A side left at 0 gets the default of that side. |
| `ProbeSpacing` | 1.5 m | The distance between two probes. Smaller is sharper and dearer. |
| `RaysPerProbe` | 128 | Rays a probe traces when it is updated (32 to 256). More is smoother. |
| `Hysteresis` | 0.97 | How much of its old value a probe keeps when it updates (0 to 0.999): near 1 the light is smooth and slow, lower it follows changes faster and flickers more. A big change (a light switched on) replaces the old value at once whatever this is. |
| `NormalBias`, `ViewBias` | 0.25 | How far, as a fraction of the spacing, a surface looks for its probes away from itself, to keep it from reading probes behind it. Raise them if you see light leaking, lower them if corners look dark. |
| `Priority` | 0 | Where volumes overlap, the higher one wins. |
| `Disabled` | false | Switches the volume off. |

## Choosing the spacing

A probe is a point: it cannot tell what happens between two probes. So the spacing should be **smaller than the features you want the light to follow**, and the walls **at least as thick as half the spacing**, or light leaks through them. As a start:

* a room of 4 to 6 metres: 0.75 to 1 m;
* a large hall or a street: 1.5 to 2 m (the default, 1.5 m, was chosen for a hall like the one of the demo);
* an open field, where only the sky and a few buildings matter: 3 m or more.

The number of probes is `size / spacing + 1` on each axis and has limits: 64 along an axis, 32768 in all. A volume over them gets a larger spacing (the log says so once). The memory is about 2 KB a probe: the demo's hall (32 x 17 x 16 m at 1.5 m: 23 x 13 x 12 = 3588 probes) takes 7.5 MB.

**Only four volumes are active at a time**, the ones nearest the camera; far ones are freed and start again from nothing when the camera comes back, so a big world is a set of volumes along the paths the player takes rather than one volume for everything.

## The setting

`graphics.gi` (see [Settings](../settings/index.md)) is on by default, and it only does anything in a scene that has a volume. The dev overlay (F1) has a *Global illumination* checkbox where the card supports it, and a line of numbers: the volumes, the probes (and how many the frame updated, and how many are active, inactive or moved), the rays and the memory. *GI probes* draws the probes themselves (see above).

```lua
settings:set("graphics.gi", false)    -- the ambient light without the probes, at once
```

A program that makes its own `RenderSettings` sets `Gi` (`GiMode.Ddgi` or `GiMode.Off`) and `GiProbesPerFrame` (how many probes are updated in a frame over all the volumes, 4096 by default: a volume with fewer probes than that is updated whole every frame, a bigger one a part at a time).

## Probes that are in the way

A probe that falls inside a wall, a column or the floor would see nothing of the room. You do not have to place the volume to avoid them: a probe that is inside geometry (or very near a surface) is **moved** out of it, by up to almost half the spacing, and one that cannot get out (inside a thick block) or that has no surface within two spacings is switched off (**inactive**): it is not traced, which saves work, and is looked at again from time to time, so when the block is moved away its probes come back. All that happens by itself.

To see it, turn on *GI probes* in the dev overlay (F1): every probe is drawn as a small sphere that shows the light it holds, and a magenta rim marks the ones that were moved. *GI probes: inactive ones too* adds the inactive ones as small grey spheres at their places in the grid. Use it to check that a room has probes in it that hold light (a room with only grey ones gets no light from the volume), and to see why a corner is dark. The overlay's line also counts the active, inactive and moved probes.

## What it does to the picture

Surfaces inside a volume are lit by the probes where they used to be lit by the sky and the environment map as if nothing were around them. In a closed room that is the difference between a flat grey and a room with light: the ceiling over the lamp is bright and the corners are dark, the floor beside a coloured wall takes its colour, and the light that comes in through a window lands on the floor and goes on from there. Under the open sky the volume gives what the environment gave, and an arcade or a street canyon gets the dark it should.

Things to know:

* **It is mostly the diffuse light.** The shine of a polished or wet surface is still the reflection of the environment (and of [ray-traced reflections](ray-traced-reflections.md) when you turn them on), but inside a volume that reflection is dimmed by how much of the sky the probes see: a floor deep in a building no longer reflects the bright sky outside. It is the same for every direction at a point, so a surface near one window reflects the sky as dimly toward the window as away from it.
* **Ambient occlusion still applies** ([Post-processing](post-processing.md): GTAO, or ray-traced AO), on top of the probes, which already see the surroundings; creases come out slightly darker than they are in reality. Lower the strength of the AO for a scene that has a volume if it shows.
* **Emissive materials and lights are the sources.** A lamp (a [light](models-lights-cameras.md)) and a glowing material light the probes; so does the sun with its shadows.
* The first second after a volume appears (the scene loads, the camera comes near) the light builds up; the probes are updated at once at first, so it is quick.

## Common problems

* **Light on the wrong side of a wall.** The probes on both sides of a thin wall see each other's light. Make the wall thicker (a probe's spacing or half of it), the spacing smaller, or raise `NormalBias` a little. A dark floor beside a thin lit wall is the same thing the other way round.
* **A surface near or beyond the box's edge looks different, or far too bright.** The volume fades into the environment over a spacing **outside** its faces, and beyond that a surface gets the ambient light of the sky alone. Make the box larger than the room, so that every surface that should be lit by the probes is inside it.
* **Light flickers or is noisy.** Raise `RaysPerProbe` or `Hysteresis`.
* **Light takes long to follow a change.** Lower `Hysteresis` (0.9), at the price of a little noise.
* **A dark or bright spot near a wall or a corner.** Look at the probes (*GI probes*): if the ones near the spot are grey (inactive) or have moved a lot, make the spacing a little smaller so that there are probes in the air near the spot.
* **Nothing changes.** The card cannot trace rays (see the log at the start), `graphics.gi` is off, the volume is `Disabled`, or it is not one of the four nearest the camera.

## Costs

The probes' own work is small and does not depend on the screen: on an RTX 4080 SUPER the demo's hall (3588 probes, 128 rays each, all updated every frame, 1333 of them inactive) takes 0.4 ms for the probes. Reading the probes is in the frame's forward pass, and **that** is the cost to watch: about 0.6 ms more at 1920 x 1080 for the same hall. The acceleration structures are built every frame as for the other ray settings. To spend less: a coarser spacing, a smaller volume, `GiProbesPerFrame` lower (the probes then lag a few frames behind a change), or `graphics.gi` off on a slow card.

How it works, and its limits, are in [Global illumination](../../engine/graphics/gi.md) (the engine's side).
