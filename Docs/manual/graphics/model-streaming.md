# Model streaming

A model is not read while a frame is drawn. The first time an entity with a `ModelRenderer` is drawn, the engine reads the model's file on a background thread, and the frame goes on without it: **an entity whose model is
still loading is not drawn** until the model is ready, so a big model (a whole level) pops in a moment after the scene starts, and the frame rate does not drop while it loads. The entity's box is known from the file
as soon as it is asked for, so selecting and framing it in the editor work meanwhile.

You do nothing to turn it on: it is on in the editor and in a running game. `models:load(path)` still gives the id at once.

## What you see

- **Pop-in.** A model appears a few frames after it is first drawn (more for a model with many large textures: the model comes first, its textures follow, see [Texture streaming](texture-streaming.md)). The engine puts one model on the
  card per frame, the one asked for most recently first, so that a scene with many new models fills in over a few frames and not in one stalled frame.
- **Changing a file.** When a model's file changes while the game runs (`--watch`, or the editor), the model is read again in the background and the old one stays on screen until the new one is ready: nothing blinks. A file that
  does not load is logged once, the old model stays, and the entity of a model that never loaded draws nothing.
- **Models given back.** A model that nobody has drawn for a while (five seconds at 60 frames a second) is taken off the card when the memory for models is full, the one undrawn longest first. Drawing it again reads it
  again, and it pops in as a new one. A model is never given back while it is drawn, and a model you made in code is never given back.

## The memory for models

`graphics.model_budget_mb` is how much video memory the models' meshes (their vertices and indices; the textures have [their own budget](texture-streaming.md)) may take, in megabytes; `0`, the default, is a quarter of the memory the
graphics card has. It takes effect at once. Models that are being drawn are never given back, so a scene that needs more than the budget keeps all of it.

```lua
settings:set("graphics.model_budget_mb", 512)   -- at most 512 MB of meshes
settings:set("graphics.model_budget_mb", 0)     -- a quarter of the card's memory, again
```

## Looking at it

The dev overlay (`--overlay` on the runtime, F1 in a game window) has a line under the textures one:

```text
models: 12 ready (38 / 2048 MB), 2 loading, 2 evicted, 0 failed
```

That is: the models on the card and the memory they take of the budget (`over` when what is drawn alone does not fit); the models being read or waiting for the card; the models given back; and the files that did not load. The profiler plots
`Model GPU memory (MB)`, `Model loads in flight` and `Model evictions`.

A picture taken for keeps (`Weft.Runtime --headless --screenshot`) waits for every model: the frame is not drawn until they are on the card, unless `--overlay` is on, which is for looking at the streaming itself (the last frame then waits
for the reads that are in flight).

How it works inside, and what is not done yet, is in [Engine development: Model streaming](../../engine/graphics/model-streaming.md).
