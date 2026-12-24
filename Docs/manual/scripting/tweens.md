# Tweens

The `tween` global animates numbers, vectors, linear-RGB colours, rotations (`Quat`, slerped), engine-object properties, and ECS component fields over time with easing curves. Tweens run automatically on the task clocks without per-frame script boilerplate.

```lua
local Light = world:component("Light")
local Transform = world:component("Transform")

tween.field(world, lamp, Light, "Intensity", 800, 2, { ease = "quad_out" })
tween.field(world, door, Transform, "Rotation", Quat.axisAngle(Vector3(0, 1, 0), math.pi / 2), 0.6, { ease = "back_out" })
tween.value(0, 1500, 1.5, function(v) score_text = tostring(math.floor(v)) end)

-- Wait for a tween inside a task
task.spawn(function()
	local fade = tween.property(audio:get_bus("music"), "volume", 0, 1)
	if fade:wait() then print("silent") end
end)

-- Infinite back-and-forth pulse
tween.field(world, lamp, Light, "Color", Vector3(1, 0.8, 0.2), 0.8, { repeats = -1, reverses = true })
```

![Four frames of an orange cube sliding right over a floor lit by a lamp: dark at 0 s, the cube far right and the floor lit at 0.5 s, the cube turning at 1 s, and still at 1.8 s](../../assets/screenshots/scripting/tween.jpg){ width="720" }

*Three concurrent `tween.field` calls (`back_out` slide, `quad_in_out` turn, `quad_out` lamp warm-up) at 0, 0.5, 1, and 1.8 s.*

## Functions

| Function | Description |
| --- | --- |
| `tween.value(from, to, seconds, set, options?)` | Calls `set(v)` each step for a number, `vector`, or `Quat` (both ends must match). |
| `tween.property(object, name, to, seconds, options?)` | Animates a writable number, vector, or `Quat` property on an engine object. **Zero Luau calls per frame.** |
| `tween.field(world, entity, component, field, to, seconds, options?)` | Animates a component field (`f32`, `f64`, integer, `vec3`, `dvec3`, `quat`) in place. **Zero Luau calls per frame.** |
| `tween.ease(ease, t)` | Evaluates a named easing or `Curve` at `t` clamped to `[0, 1]`. |

Prefer `tween.property` and `tween.field` over `tween.value` whenever possible—they interpolate natively with no per-frame Luau callback.

## Options

| Option | Default | Description |
| --- | --- | --- |
| `ease` | `"linear"` | Named easing or a [`Curve`](#curve-assets-as-easing). |
| `delay` | `0` | Seconds before starting (`property` and `field` capture their start value when the delay ends). |
| `repeats` | `0` | Extra passes (`-1` repeats forever). |
| `reverses` | `false` | Alternate passes play backwards. |
| `unscaled` | `false` | Uses the real clock instead of game time ([Tasks](tasks.md#which-clock)). |

The first write happens on the next frame step (never inside the creation call). `seconds <= 0` finishes on the first step; final values land cleanly on `to` (or `from` after an odd number of reversed repeats).

## Tween handle

| Member | Description |
| --- | --- |
| `playing` / `paused` | Current playback state. |
| `progress` | Linear pass progress in `[0, 1]` (`1` once completed). |
| `duration` / `ease` | Duration of one pass; named easing (`"linear"` when using a `Curve`). |
| `pause()`, `resume()` | Pause or resume playback (including active delays). |
| `cancel()` | Stops in place, keeps current value, emits `cancelled`. |
| `complete()` | Jumps to end value, writes it, emits `completed` (also stops infinite tweens at `to`). |
| `completed`, `cancelled` | Signals; at most one emits per tween. |
| `wait()` | Yields the current [task](tasks.md#why-wait-needs-a-task) until finished; returns `true` if completed, `false` if cancelled. |

## Easing curves

Available names: `linear`, plus `_in`, `_out`, and `_in_out` variants of `quad`, `cubic`, `quart`, `quint`, `sine`, `expo`, `circ`, `back`, `elastic`, and `bounce` (e.g., `quad_in_out`, `bounce_out`).

![Thirty-one small plots of the named easings against time: linear, and the in, out and in_out forms of quad, cubic, quart, quint, sine, expo, circ, back, elastic and bounce](../../assets/diagrams/easings.svg){ width="760" }

*All 31 built-in easing curves; `back`, `elastic`, and `bounce` overshoot `[0, 1]`.*

### Curve assets as easing

Pass a loaded [`.wcur` curve](../assets/formats.md#implemented-formats) to `ease` for custom shapes:

```lua
local punch = assets:load_curve("res://packages/core/curves/punch.wcur")
tween.field(world, door, Transform, "Rotation", Quat.axisAngle(Vector3(0, 1, 0), math.pi / 2), 0.6, { ease = punch })
```

- Sampled over normalized pass time `[0, 1]`; values outside `[0, 1]` extrapolate cleanly (integer overflow cancels the tween).
- The final step always writes `to` regardless of the curve's value at `t = 1`.
- Running tweens keep a snapshot of the curve if the `.wcur` file changes.

## Clocks and execution order

- Tweens follow **game time** (`game.set_time_scale`) unless `unscaled = true` (useful for pause menus). Editor pause halts both clocks.
- Tweens step after world systems and due tasks, and before deferred tasks. Because `WorldTransform` is composed during world systems, a tween on `Transform` renders one frame later.

## Lifetime, owners and reloading

You do not need to retain a tween handle while it plays; the engine keeps active tweens alive until they end.

- **Silent cancellation** (no `cancelled` signal; waiting tasks receive `false`): occurs on module [hot reload](../running/hot-reload.md), failed mod load, or session shutdown.
- **Signalled cancellation** (emits `cancelled`): occurs on `cancel()`, setter error (logged), integer overflow, or when the target object/entity/component is destroyed (not logged as an error).

**From C#:** [Tasks and tweens from C#](../../engine/hosting/scheduler.md#tweens).
