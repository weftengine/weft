# Tasks and game time

The `task` global schedules Luau coroutines across frames for timers, spawn waves, cutscenes, and delayed sequences. A task can pause mid-function with `task.wait` and resume later with its local variables intact.

```lua
task.spawn(function()
	print("ready")
	task.wait(3)                -- 3 seconds of game time
	local dt = task.wait()      -- next frame; returns elapsed seconds
	print("go after", dt)
end)

local ticker = task.every(0.5, function() spawn_spark() end)
task.delay(10, function() task.cancel(ticker) end)
```

![Two balls in a row on a gray floor after 0.7 seconds, and six after 3.3 seconds](../../assets/screenshots/scripting/task-wave.jpg){ width="720" }

*A `task.spawn` loop spawning one sphere every `task.wait(0.5)`: 2 spheres at 0.7 s, all 6 at 3.3 s.*

## Functions

| Function | Description |
| --- | --- |
| `task.spawn(f, ...)` | Runs `f(...)` immediately (or adopts a suspended coroutine) until its first wait or return; returns the thread. |
| `task.defer(f, ...)` | Starts `f(...)` at the next deferred drain of the current frame. |
| `task.delay(seconds, f, ...)` | Starts `f(...)` after `seconds` of game time. |
| `task.every(seconds, f, ...)` | Calls `f(...)` every `seconds` of game time (at most once per frame) until `task.cancel` or an error. |
| `task.wait(seconds?)` | Yields the running task for `seconds` of game time (`nil`/`0` = next frame); returns actual elapsed seconds. |
| `task.wait_real(seconds?)` | Same as `task.wait`, using the unscaled real clock. |
| `task.cancel(thread)` | Cancels a waiting or deferred task (no-op if finished or not a task). |
| `task.time()` / `task.real_time()` | Elapsed game seconds / real seconds since session start. |

Return values from tasks are discarded. Unhandled task errors are logged under the owner (`Script:<owner>`) and terminate only that task.

## Which clock

Weft tracks two clocks:

| Clock | Controlled by | Functions |
| --- | --- | --- |
| **Game time** | `game.set_time_scale(scale)` (stops at `0`) | `task.wait`, `task.delay`, `task.every`, `task.time` |
| **Real time** | Unscaled wall time (runs even when time scale is `0`) | `task.wait_real`, `task.real_time` |

```lua
game.set_time_scale(0)
task.spawn(function()
	task.wait_real(2)          -- still runs while game time is paused
	game.set_time_scale(1)
end)
```

![A timeline of frames 0 to 13: task.spawn runs the function at frame 0 until its first task.wait(0.5), a bar marks the waiting, and the task resumes on the first frame at or after 0.5 s of game time](../../assets/diagrams/task-wait.svg){ width="720" }

*Tasks resume on the first frame at or after their target time—never early, and at most one frame late.*

## Time scale

`game.set_time_scale(scale)` sets the game clock multiplier in `[0, 100]` (`1` = normal, `0.5` = slow motion, `0` = frozen; values outside the range are clamped, `NaN` errors). `game.time_scale()` reads it.

- **Scaled:** Physics, world systems (`world.delta_time`), behaviours, game-clock tasks, and game-clock [tweens](tweens.md).
- **Unscaled:** Audio, UI, input, `task.wait_real`, and `unscaled = true` tweens.
- Editor Pause stops both clocks; stepping advances one frame.

## Frame order and determinism

Tasks run each frame **after** physics, world systems, and behaviours, and **before** audio, UI, and rendering (see [One frame](scripting.md#one-frame)).

1. Both clocks advance and due tasks are collected upfront (so a task calling `task.wait(0)` never runs twice in one frame).
2. Due tasks resume deterministically by wake time (game clock, then real clock), breaking ties by schedule order.
3. Deferred tasks queued before the drain execute (plus a final end-of-frame drain for UI/signal callbacks).
4. `task.every` skips missed periods on long frames and fires at most once per frame; if its callback yields, the next period counts from when it returns.

Each task resume runs under its owner's memory category and time budget, so mods can use `task` safely. When the tasks of a mod took as long as its time budget in one frame, the others that are due go on in the next frame.

## Why `wait` needs a task

`task.wait` and `task.wait_real` only work inside a scheduler-owned thread (`spawn`, `defer`, `delay`, `every`, or `task.spawn(co)`). Calling them at a module's top level, in a system/signal callback, in a plain `coroutine.create`/`wrap`, or inside metamethods/engine comparators raises an error.

- `task.wait` works inside `pcall`.
- Do not call `coroutine.yield` inside a task (it logs a warning and terminates the task).
- `coroutine.close(thread)` on a sleeping task ends it, as `task.cancel` does. A task that you resume by hand goes on from its wait at once; when it has ended, the scheduler forgets it.
- A task cannot `task.cancel` itself—simply `return`.

## Hot reload

Tasks started while a module loads (and child tasks they spawn) belong to that module. On [hot reload](../running/hot-reload.md), old tasks are cancelled and the reloaded module starts fresh ones; if the reload fails, the old tasks remain intact. Tasks spawned later from external event handlers must be managed by your script.

**From C#:** [Tasks and tweens from C#](../../engine/hosting/scheduler.md).
