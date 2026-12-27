# Particles

Particle simulation, sorting, and rendering execute entirely on the GPU. The CPU (`ParticleSystem`) evaluates spawn rates, bursts, loops, and prewarm timing, emitting one `ParticleStep` per active effect instance each frame; the GPU owns particle state, integration, collision, sorting, and indirect drawing.

Primary code: `Particles/ParticleRenderer.cs` (pool, ranges, frame jobs), `Particles/ParticleBake.cs` (emitter baking), `Particles/ParticleSorting.cs` (bitonic dispatch planning), `SceneRendererParticles.cs` (graph passes), and shaders `particles_common.slang`, `particles_noise.slang`, `particles_sim.slang`, `particles_sort.slang`, and `particles_draw.slang`. Authoring docs: [Particle effects](../../manual/graphics/particle-effects.md).

## GPU pool and buffers

A single persistent pool stores all active particles (`RenderSettings.ParticleBudget`, default `524,288`, clamped `1`–`4,000,000`). Each emitter of a live instance allocates a contiguous range of `capacity` slots via `ParticleRangeAllocator` (coalescing first-fit). Instances that exceed remaining slots or table limits are dropped all-or-nothing (logged once per effect, counted in `RenderStats.ParticlesDropped`); changing `ParticleBudget` resets all active instances.

| Buffer | Stride / Capacity | Contents |
| --- | --- | --- |
| Pool (`GpuParticle`) | `64 B × budget` | Position, age, velocity, lifetime, size, rotation, spin, seed, random value, padding |
| Lists | `3 × 4 B × budget` | Ping-pong alive lists (2) + dead slot stack (1), sliced by each range's offset |
| Ranges (`GpuParticleRange`) | `32 B × ≤ 8,192` | Offset, capacity, alive count, dead stack height, next-list count, active list index |
| Sort entries (`SortEntry`) | `8 B × paddedCap` | `(key, slot)` allocated lazily when any emitter enables depth sort (grown via deferred free) |
| Draw args | `20 B × ≤ 8,192` | `DrawIndexedIndirectCommand` (`6 × alive` indices, 1 instance) |
| Emitters (`GpuEmitter`) | `1,728 B × ≤ 1,024` | 12 × 16 B parameter rows + 64-sample LUTs for size curve, speed curve, and color gradient |
| Indices | `65,536 × 6` words | Monotonic `0..N-1` identity buffer (required because Metal only supports indexed indirect draws) |

- **Emitter baking (`ParticleBake.Bake`):** Baked once per unique effect emitter (ref-counted across instances, and kept for 10 s after the last one ends, or until the table is short: an effect played over and over does not read and upload its textures each time) and uploaded via *Particles upload* from per-slot host buffers with barriers protecting in-flight frames. Effect hot-reload creates a new effect object and re-bakes.
- **Textures:** Loaded via `SceneGather.ParticleTextures`. With texture streaming enabled, the streamer patches bindless slots directly into `GpuEmitter` and the renderer requests full resolution each frame (particle quads bypass feedback). Missing textures fall back to a soft dot.

## Frame execution and passes

`ParticleRenderer.Prepare` writes a `160 B` job per active emitter instance to the frame upload arena. World-space emitters store particles relative to a `Double3` **anchor** set on start/restart, and moved to the emitter when that is more than 2 km away (the job carries the shift, which the simulation adds to the particles alive); the job uploads `anchor - camera` (subtracted in `double`), keeping precision at 1,000+ km from origin. Local-space emitters store positions in emitter space and transform both quads and gravity by entity rotation.

If no instance has non-zero `dt` or spawns, simulation passes are skipped and existing particles are drawn in place. Otherwise, simulation passes run between the depth prepass and the forward pass (so collision reads final depth):

| Pass | Dispatch / Scope | Behavior |
| --- | --- | --- |
| 1. *Particles upload* | Transfer (when new effects appear) | Copies newly baked `GpuEmitter` records into the GPU emitter table. |
| 2. *Particles reset* | 1 thread / slot (new ranges) | Pushes all range slots onto the dead stack; zeroes alive/build counters. |
| 3. *Particles simulate* | 1 thread / active-range slot (single dispatch via binary search over job prefix sums) | Ages living particles, tests screen-space depth collision, integrates motion/noise, pushes expired slots to dead stack or appends survivors to next alive list. |
| 4. *Particles emit* | 1 thread / spawned particle | Atomically pops dead stack (drops if empty and restores height), initializes shape/RNG, and advances age via catch-up sub-steps. Runs **after** simulate so new particles are not double-stepped. |
| 5. *Particles draw args* | 1 thread / range | Swaps active alive list, publishes alive count, writes `6 × alive` indirect index count. |
| 6. *Particles sort* | Compute (if any `sort="depth"`) | GPU bitonic sort on alive slot indices (`~asuint(viewDist)`, padding `0xFFFFFFFF`). |
| 7. *Particle counts* | Transfer | Copies range counters to per-slot readback buffer for async `RenderStats.Particles` and `ParticlesAliveOf(entityId)`. |

### Simulation details

- **Exact integration:** Motion under gravity `g` and drag `k` uses the closed-form solution of `v' = g - k·v` (falling back to `v0·t + 0.5·g·t²` for `k < 1e-4`), making trajectories step-size independent. The speed-over-life curve scales step displacement at midpoint.
- **Sub-stepped spawns & trails:** `n` particles spawn evenly over `dt` (aged `dt * (1 - (i + 0.5) / n)` in 1–16 catch-up sub-steps of ~0.1 s) and interpolate along `(previous, position)` for `rateOverDistance`, inheriting `velocity * inheritVelocity` in world space. Prewarm spreads spawns over `PrewarmSeconds`. RNG uses a deterministic PCG hash of `(instanceSeed, emitterSeed, emitterIndex, spawnCounter)`.
- **Curl noise (`particles_noise.slang`):** Divergence-free curl of 3 lattice gradient potentials repeating every 256 cells. World-space cell origin is reduced modulo 256 in `double` on CPU (`NoiseCells`); `noiseScroll` scrolls `-Y` mod 256.
- **Depth collision (`kind="depth"`, world-space only):** Reconstructs surface plane from nearest-side depth neighbors when within `4 × reach` (`reach = clamp(radiusScale * size, 0.05, 1) + stepLen`). Particles behind the plane by `< reach` reflect (`-bounce` normal, `1 - friction` tangent; normal speeds `< 0.2 m/s` slide without jitter), lift `2 mm` above the plane, and add `lifetimeLoss * lifetime` to age.
- **Bitonic sort (`particles_sort.slang`):** Sorts slot indices (not particle structs) across all sorted ranges using the largest padded capacity (`particlesSortLocal` for 1024-entry blocks in shared memory, `particlesSortStep`, `particlesSortMerge` with barriers inside one graph pass: 1 dispatch for `≤ 1024`, 28 dispatches for `65,536`).

## Drawing and TAA interaction

*Particles* is a graphics pass with **no depth attachment**, sorted CPU-side by instance distance (far-to-near, tie-break by entity) and emitter file order:

- **Post-TAA placement:** When TAA is active, TAA writes both its history image and a separate copy; *Particles* renders into the copy with the **unjittered** projection so particles stay sharp, do not smear in TAA history, and still feed exposure, bloom, and tonemapping.
- **Depth & blending:** Fragment shader samples scene depth bindlessly for hard rejection or soft fade (`saturate((sceneDepth - particleDepth) / softness)`). Modes: `additive` (zero alpha output so exposure histogram ignores additive light), `alpha`, `premultiplied`. Uses `DrawIndexedIndirectCount` (count = 1) when supported as a workaround for Mesa lavapipe plain-indirect draw bugs, falling back to `DrawIndexedIndirect`.
- **Billboarding & flipbooks:** Supports `camera`, `horizontal` (XZ), and `velocity` (stretched by `1 + stretch * speed`, fading stretch over `0..0.3 m/s` and falling back to camera facing along view axis). Flipbooks index cells by `fps`, `frameOverLife`, or `randomFrame`.
- **Vertex lighting (`MISC_LIT`):** Evaluated per quad corner (`particleLight`) with squared half-Lambert wrap from GI volume or environment ambient, cascaded sun shadows (`evaluateSunShadow`), and unshadowed clustered local lights (`localLightAttenuation`), multiplied by scene exposure.

## Editor preview

`EditorProject.Update` ticks `EffectPreview.Update` with real frame delta, driving `ParticleSystem` without advancing gameplay:

- Uses `ParticleSystem.Filter` (`Selected`, `All`, `Off`), `DestroysFinished = false` (preventing destruction of `DestroyWhenDone` entities; auto-restarts after `RestartPause = 0.75 s` unless stopped), and `Instance.Entity`.
- Preview playback state (`Playing`, `Paused`, `Stopped`, `Finished`) is transient (unserialized, excluded from undo) and resets on session swap.
- Inspector reads per-entity live counts from `SceneRenderer.ParticlesAliveOf(entityId)`. `EffectGizmos.DrawShape` draws emitter bounds; `.wfx` edits reload via `EffectLibrary.Reload`.

## Costs and limits

- **Zero idle overhead:** No passes or pool exist until an effect plays (`PathTracing` or `Particles = false` releases the pool).
- **Capacity sensitivity:** Simulation dispatches over full range `capacity` (alive or dead), and bitonic sort dispatches scale with `n log² n` of the **largest** sorted range's padded capacity. Keep emitter capacities tight.
- **Per-range sorting:** Sorting only orders particles within a single emitter range; overlapping instances/emitters sort strictly by instance order.
- **Screen-space collision:** Blind to off-screen or occluded geometry; cosmetic only.
- **Per-corner lighting & unshadowed locals:** Large quads blur sharp light/shadow edges; local lights cast no particle shadows.
- **Exclusions:** Particles cast no shadows, are invisible to RT reflections/GI/path tracer, sample textures with linear-clamp only, and allocate slots non-deterministically across threads.
- **Metal:** Shaders compile to MSL (`MetalShaderTests`) but are untested on hardware.

## Tests

- **CPU / GPU (`Weft.Rendering.Tests`):** Range allocator stress tests, closed-form gravity/drag trajectory accuracy, 1,000+ km world-anchor parity, sorted alive-set determinism across renderers, post-TAA ghosting checks, and MSL compilation (`MetalShaderTests`, in `Weft.Rendering.Shaders.Tests`).
