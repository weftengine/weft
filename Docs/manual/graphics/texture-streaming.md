# Texture streaming

The textures of your models and materials do not all sit in the GPU's memory at full size. When the game loads a model, each of its textures starts as a small version (the mip levels up to 128 pixels), and the engine loads the bigger levels
in the background, as the camera gets close enough to see them. Textures that nothing is using, and the biggest levels of the ones far away, are given up when the memory for textures is full. The frame never waits for any of it:
a texture that has not arrived yet is drawn blurry for a few frames, and gets sharp when it has.

You do nothing to turn it on: it is on in the editor and in a running game.

## What it costs and what it gives

- A game with many large textures fits in less video memory, and a model appears at once: its sharp textures follow.
- A model that is seen for the first time close up can be blurry for a moment: the engine loads at most 8 MiB of texture a frame, so that the frame rate does not drop.
- A texture that is all small (128 pixels or less), a texture of the user interface, and a texture with nearest filtering or no mip maps are not streamed: they are loaded whole.
- [Texture quality](../settings/index.md) (`graphics.texture_quality`) still sets the sharpest level a texture can ever reach: `medium` never loads the biggest level, `low` the two biggest.

## What gets loaded

The engine asks the graphics card which levels of each texture the picture really used: while the game draws, a sample of the pixels notes the sharpest level each texture was read at (a surface seen at a slant is read sharper than a surface facing
the camera, as the card's filtering does), and the engine loads exactly that, one level sharper to be safe. So a wall behind another wall, or a model behind the camera, stops costing memory about half a second (at 60 frames a second) after it stops being seen, and
a texture that fills the screen gets its full size. When the camera turns, the textures that are about to come into view are loaded a little before they show (at a coarser level), so that a turn does not reveal blurry textures for long.

The exception is a material with a custom shader (a `.vshd` or `.slang` file, see [Custom material shaders](custom-material-shaders.md)): its textures are read by your shader code, which the engine does not look inside, so the engine guesses
for them from where the model is and how large it looks (it does not know that something hides it). They are streamed the same way otherwise.

## The memory for textures

`graphics.texture_budget_mb` is how much video memory the world textures may take, in megabytes; `0`, the default, is half of the memory the graphics card has. It takes effect at once: lower it and the textures that nothing needs
(a model that is no longer in front of the camera first) lose their biggest levels, and then the ones that are needed, the biggest first, until it fits. Even then every texture keeps its small version, so a budget that is too small makes everything blurry and never drops a texture.

```lua
settings:set("graphics.texture_budget_mb", 1024)   -- at most 1 GiB of world textures
settings:set("graphics.texture_budget_mb", 0)      -- half of the card's memory, again
```

## Looking at it

The dev overlay (`--overlay` on the runtime, F1 in a game window) has a line with the lighting numbers:

```text
textures: 412 / 8192 MB, 3 of 91 below target, +2048 KB, 4 queued
```

That is: the memory the streamed textures take now and the budget; how many textures are less sharp than the camera wants (they are on their way, or the budget keeps them back, in which case the line says `(over)` when even the small versions
do not fit); what the last frame sent to the card; and how many levels are being read or wait for a frame. The profiler plots the same as `Streamed textures (MB)` and `Texture upload (KB)`.

A picture taken for keeps (`Weft.Runtime --headless --screenshot`) has every texture in full: the streaming is off for it unless `--overlay` is on, which is for looking at the streaming itself.

How it works inside, and what is not done yet, is in [Engine development: Texture streaming](../../engine/graphics/texture-streaming.md).
