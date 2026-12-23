# Particles

The renderer plays every particle effect on the GPU. The CPU decides **when** particles are born (`ParticleSystem`: rates, bursts, loops, prewarm; see [Particle effects](../../manual/graphics/particle-effects.md) for the file and the component) and hands the renderer, once a frame, one `ParticleStep` for each live instance of an effect: the time that passed, how many particles each emitter spawns, and where the emitter is. The GPU keeps the particles, moves them, kills them and draws them. Nothing about a particle is read back by the game: the CPU only knows the counts, a few frames late, for the statistics.

The code is `Particles/ParticleRenderer.cs` (the pool, the ranges and the frame's jobs), `Particles/ParticleBake.cs` (an emitter as a record the shaders read), `SceneRendererParticles.cs` (the passes) and the shaders `particles_common.slang`, `particles_sim.slang` and `particles_draw.slang`.

## The pool

One buffer, the **pool**, holds every particle of every effect: `RenderSettings.ParticleBudget` records of 64 bytes (`GpuParticle`: position, age, velocity, lifetime, size, rotation, spin, a seed, a random number and room for later passes), 524288 by default and clamped to 1 to 4 million. An effect instance asks for a **range** of the pool for each of its emitters, as many slots as the emitter's `capacity`, when it first appears in the steps, and gives them back when it ends. The ranges are handed out by `ParticleRangeAllocator`, a first-fit allocator that merges the free runs next to each other when a run comes back, so a pool whose instances all ended is one free run again (a test starts and ends a thousand ranges and checks nothing is lost).

An instance that does not fit, in the slots left or in the tables below, is **dropped, all of it or nothing**: no emitter of it plays, a warning is logged once for its effect, and `RenderStats.ParticlesDropped` counts it every frame it is tried again (a frame later it may fit, as others end). Changing the budget starts every instance again in the new pool, with the particles it had lost: a setting, not something a game changes while playing.

Besides the pool the renderer keeps, all on the GPU:

| Buffer | Holds |
| --- | --- |
| Lists | Three runs of `budget` words: two **alive lists** (slot numbers of the particles that are alive) and the **dead stack** (slot numbers that are free). A range's part of each starts at the range's offset. |
| Ranges | `GpuParticleRange`, 32 bytes for each range: offset, capacity, alive count, dead count (the stack's height), the count of the list being built, and which alive list is the current one. At most 8192 ranges. |
| Draw arguments | Five words for each range: the indexed indirect draw (`6 * alive` indices, one instance). |
| Emitters | `GpuEmitter`, 1728 bytes for each distinct effect emitter in use: see below. At most 1024. |
| Indices | The numbers 0 to `65536 * 6`, the index buffer of every draw. |

The identity index buffer is there because the only indirect draw the engine has is the indexed one (the Metal backend has no other): a draw of `6 * alive` indices with indices that count up gives the vertex shader the vertex number it needs (`SV_VertexID`), and the shader pulls the particle, the corner of the quad and everything else from buffers.

### The emitters' records

`ParticleBake.Bake` turns an `EmitterDesc` into a `GpuEmitter`: twelve rows of 16 bytes (shape, life, speed, size, spin, drag, gravity, colour, blend and texture, flipbook, forces, the bits of what the later steps will read, collision), then the size and speed curves and the colour gradient **sampled 64 times each**, from birth to death, which the shaders read with a linear blend between two neighbouring samples. A record is the emitter as the file says; the instance's scale is the job's (below). The records of an effect are baked once when its first instance appears (instances share them, counted by reference) and copied into the table by a transfer pass, "Particles upload", from a host-visible buffer of the frame slot: the barriers around it make it safe to rewrite a record that earlier frames still read. A change of the effect's file is a new effect object, so it bakes anew.

An emitter's texture is loaded through `SceneGather.ParticleTextures` (the effect library reads it from the game's files, colour, in the form the GPU samples) when its first instance appears, and put in the texture streamer like a material's when the streamer is on: the streamer writes the texture's bindless slot into the emitter's record whenever it changes it, and the renderer asks for the full size each frame (the particle's quad is not measured by the feedback pass). Without a streamer it is uploaded whole. With no texture, or one that does not load, the emitter draws the engine's soft dot.

## The frame

For every frame that has instances, `ParticleRenderer.Prepare` works out the **jobs** on the CPU (one for each emitter of each placed instance, 112 bytes: where the emitter is, the time, the spawn count, the range) and writes them in the frame's upload memory; then the passes are added to the render graph.

**An instance's steps.** An instance that started, restarted, or whose effect changed (`Started`, `Cleared`) begins with empty ranges (the "reset" flag of its jobs) and a new **anchor**: its position then, in double precision. A **world space** emitter's particles are stored relative to the anchor, and the job says where the anchor is relative to the camera (`anchor - camera`, subtracted in double precision and then made a float): that is why an emitter at a million metres from the origin draws the same picture as one at the origin, to the bit (a test compares them). A **local space** emitter's particles are stored relative to the emitter and turned by its rotation when drawn (gravity too is turned into the emitter's axes), so moving the entity moves them. The scale of the step scales the size of the particles and the offsets of the shape. The anchor of a world space instance does not follow the emitter: a particle that lives for a long time while the emitter flies away is far from its anchor and loses precision as a float does (the particle's own position is a float of metres from the anchor); effects are short-lived, and a one that is not should be local.

An instance that is not in the step list of a frame has ended, and so has one the step says `Ended` (an end for an instance the renderer never saw is ignored). A step with no time and no spawns (the instance exists, nothing happened) only **places** it: the passes that move particles are not added for a frame in which no instance has anything to do, and the particles are drawn where they were.

**The passes**, in the frame's order, between the depth prepass and the forward pass (the depth is there for what comes to need it):

1. *Particles upload*, when an effect appeared (above).
2. *Particles reset*: a thread for each slot of each range that starts: the free stack gets all its slots, the counters go to zero.
3. *Particles simulate*: a thread for each slot. Each thread finds its range by a binary search over the jobs' running totals (one dispatch for the whole frame, however many ranges there are), and takes the particle that is alive at its place in the current list, if there is one: when its age plus the step's time reaches its lifetime the slot goes on the dead stack, otherwise the particle moves and its slot is appended to the *other* alive list.
4. *Particles emit*: a thread for each new particle. It takes a slot from the dead stack (an atomic decrement of the stack's height; if there is none the particle is dropped, and the decrement is undone), makes the particle from the emitter's shape, its ranges and random numbers, and brings it to the age it would have if it had been born at its moment in the step (below). It is appended to the list the simulation built.
5. *Particles draw args*: a thread for each range. The list that was built becomes the current one, the count moves to the alive count and the range's draw gets `6 * alive` indices.
6. *Particle counts*: the ranges' counters are copied to a readback buffer of the frame slot, summed when the slot is next used (`RenderStats.Particles`, a few frames late like the draw counts; the dev overlay shows it and Tracy has a plot "Particles").

Simulation runs before emission so that the new particles, which are already aged to the end of the step, are not moved a second time.

**Motion.** A particle's velocity and position under gravity `g` and drag `k` are the exact solution of `v' = g - k v`, for a step of any length: `v(t) = g/k + (v0 - g/k) e^(-k t)` and the distance `g t / k + (v0 - g/k)(1 - e^(-k t)) / k` (the usual `v0 t + g t^2 / 2` when drag is under 0.0001), so the result does not depend on how the time was cut into steps. The speed-over-life curve multiplies the **distance** of a step, sampled at the middle of the step. A test shoots a particle up under gravity and drag and compares it after eleven steps with the formula, within a few millimetres.

**Spawns.** The `n` particles of a step are born evenly over the step's time `dt`: particle `i` is `dt * (1 - (i + 0.5) / n)` old at the end of the step and is brought there in equal sub-steps of the exact integration (about a tenth of a second each, one to 16), so a fast emitter makes a continuous stream and not clumps at the frame boundary. The spawns of a prewarm (`PrewarmSeconds`) are spread over the prewarm span instead. A particle that would already be dead on arrival (older than its lifetime) takes no slot. The random numbers come from a PCG hash of the instance's seed mixed with the emitter's, the emitter's index and the number of the spawn (a counter of the range, so a particle's properties do not depend on the frame it was born in).

## Drawing

*Particles* is a graphics pass **after TAA**: one indirect draw for each range, in the order of the instances (far to near, ties by entity) and the emitters in file order, with the blend mode of the emitter: `additive` adds the colour times the coverage and no alpha (the exposure histogram counts only pixels of alpha above one half, so light that is added does not count as a surface), `alpha` blends with the texel's alpha times the particle's, `premultiplied` takes the colour times the alpha. The pass has no depth attachment: the fragment shader reads the frame's depth through the bindless set, **drops what the scene hides and fades what is just in front of it** (`saturate((sceneDepth - particleDepth) / softness)`; softness 0 is a hard test). Particles are not drawn into the depth buffer, and are drawn over the blended meshes of the forward pass.

The colour is the emitter's times the gradient at the particle's age times the exposure the forward pass uses, so a particle of intensity 1 is as bright as a surface that saturates the sensor. A flipbook picks its frame from the age (`fps`, or the whole life with `frameOverLife`), or from the particle's random number (`randomFrame`), and the quad's corner is put inside the frame's cell.

**Why after TAA, and the copy.** TAA's output is also its history. A particle blended into it would be blended again next frame, and the frame after, smearing it for as long as the history holds. So when a frame has particles and TAA, the TAA pass writes its output twice (the history and a copy, the pass used for the debug draw already) and *Particles* draws into the copy, which the exposure, the bloom and the tone mapper read. The particles are drawn with the projection **without the jitter**, so the picture is as sharp as the particle's texture and does not flicker, and bloom and exposure see them. Without TAA they are drawn into the HDR image after the forward pass. A test checks that a frame after the particles ended has none of them.

**Indirect draws.** The draw is `DrawIndexedIndirectCount` when the device has it (the draw's own instance count, always 1, is the count), else `DrawIndexedIndirect`. A plain indirect draw that follows the forward pass's count draws was seen not to draw on Mesa's lavapipe, and the count variant does.

## Limits, on purpose

* **No sorting.** The instances and the emitters are in a fixed order, the particles of a range are not: the alive list is built with atomics, so its order changes from frame to frame (and from run to run). Additive and premultiplied blending do not care; an `alpha` emitter with overlapping particles may shimmer. Sorting by depth (`sort="depth"`) is the next step, with the facing modes (`velocity`, `horizontal`, stretch), the curl noise, the depth collision, lighting and `inheritVelocity` and `rateOverDistance`: the record and the shaders have their places (the `Misc` and `Forces` rows, the reserved words of a particle), and they are ignored today.
* **Where a slot is.** Which slot a particle takes depends on which thread reaches the free stack first, so the pool is not the same bit for bit from run to run; the set of particles is (the tests compare two renderers' alive particles sorted).
* **What the particles are not in.** They cast no shadows, are not seen by ray-traced reflections or global illumination, and the path tracer draws none (with `PathTracing` on, the pool is let go of; the effects go on playing on the CPU and start from empty when the path tracer is turned off). The `Particles` setting off does the same.
* **Textures.** An emitter's texture is sampled with the renderer's linear clamp sampler.
* **Metal.** The shaders compile for Metal (a test checks it), but the backend has not run them.

## Costs

A frame with no effect adds nothing (no pass, no buffer: the pool is made when the first effect plays). Simulation touches `capacity` slots for every playing range, alive or not (a thread for each: a range with 65536 slots and 3 particles costs 65536 threads that look at the list and stop), so a **capacity close to what the effect needs** is the way to keep it cheap. Drawing costs the quads' fragments: big particles close to the camera, which overlap, fill the screen many times, as they would in any renderer. `RenderStats.Particles` and the overlay's line are for finding out what is alive.
