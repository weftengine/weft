# Dev tools

Weft provides a built-in **dev overlay** (toggle with **F1**) for live performance, render graph, lighting, and debug inspection, plus the `imgui` and `profiler` Luau globals for custom debug windows and Tracy instrumentation. In headless runs (`--headless`), `imgui` calls safely no-op.

## The dev overlay

![A game window with the Weft overlay open at its left: the graphics adapter, the frame rate and a frame time plot, the GPU passes with a stacked plot and a table of the passes, and the headings Render graph and Lighting](../../assets/screenshots/running/dev-overlay-game-window.png){ width="900" }

*The **Weft** overlay window (press **F1** to hide or show; click headings to collapse sections).*

An [exported game](../export/index.md) does not have it, and F1 is an ordinary key there: start the game with `--overlay` to look at its numbers.

Shader compilation errors appear in red at the top of the overlay while hot-reloading a broken shader (the last valid pipeline stays active until fixed).

| Section | What it shows / controls |
| --- | --- |
| **Frame** | FPS, avg/min/max frame time, and a 240-frame history graph (continues recording while hidden). |
| **Network** | *(Replication sessions only)* Per-peer ping, connection quality, bandwidth in/out, snapshot size, entity count, and interpolation buffer depth. |
| **GPU passes** | 240-frame stacked GPU-time graph and per-section timing table for every render graph pass. |
| **Render graph** | Active vs. culled passes, pass types, barriers, outputs, and shared transient images. |
| **Lighting** | Draw/light/cluster counts, live exposure, [view mode](../graphics/view-modes.md), *Bounds of meshes*, *Freeze the culling*, *LOD error* pixel threshold, FOV, cluster range, and ray-tracing / [GI probe](../graphics/global-illumination.md) toggles on RT-capable GPUs. |
| **Debug** | *Physics shapes* and *Navigation* debug overlays, plus *Freeze the world* (pauses scripts/physics/animation so the [path tracer](../graphics/path-tracer.md) can converge). |

## Dear ImGui for Luau scripts

Register per-frame debug UI callbacks with `devtools.on_gui(fn)` (returns an ID for `devtools.remove_gui(id)`). Use the `imgui` table inside the callback; errors in a GUI callback are logged and unregister it.

```lua
local rate = 1.0
devtools.on_gui(function()
	if imgui.begin_window("Spawner", nil, { "always_auto_resize" }) then
		imgui.text("entities: " .. world:count({ Position }))
		local changed, next_rate = imgui.slider_float("Rate", rate, 0, 10)
		if changed then rate = next_rate end
		if imgui.button("Spawn") then spawn() end
		devtools.watch("rate", rate) -- adds a row to the engine debug watch window
	end
	imgui.end_window()
end)
```

- **Conventions:** Functions are `snake_case`; widgets return `changed, value`; `begin_*` returns open state and must pair with `end_*`: always for windows and children, and only when `begin_*` returned true for everything else. A missing `end_*` is made up for at the end of the frame, and a call outside its scope (`table_next_row` without a table) does nothing. Colors are `{ r, g, b }` or `{ r, g, b, a }` in `[0, 1]`, combo indices are 1-based, and flags/conditions use enum strings (`{ "no_title_bar", "no_resize" }`, `"always"`).
- **Available surface:** Windows, text, widgets, layout, IDs (`##`/`###`), trees, tables, menus, tabs, popups, tooltips, style, and `imgui.show_demo_window()`. (`devtools.frame_open()` checks whether an ImGui frame is active; ImPlot, ImGuizmo, and imnodes are C#-only.)

## Profiling a script

Weft emits CPU/GPU frame telemetry to **Tracy** ([Profiling with Tracy](../../engine/core/tracy.md)). Instrument Luau code with the `profiler` global:

```lua
profiler.zone("Spawn wave", function()
	spawn_enemies(wave)
end)

profiler.begin("Pathfinding")
find_paths()
profiler.finish() -- alias: profiler["end"]()

profiler.plot("Enemies", #enemies)
profiler.message("Wave " .. wave .. " starts")
```

| Function | Description |
| --- | --- |
| `profiler.zone(name, fn)` | Measures `fn` in a named Tracy zone (auto-closed even on error). |
| `profiler.begin(name)` / `profiler.finish()` | Manual nested zones (unclosed zones auto-close at frame end with a warning). |
| `profiler.plot(name, value)` | Records a numeric series point (at most once per frame). |
| `profiler.message(text)` | Marks an instant event on the Tracy timeline. |
| `profiler.enabled()` | `false` in exported builds or without Tracy (all calls become fast no-ops). |

Keep zone names constant across frames (e.g., `"Spawn wave"`, not `"Spawn wave 12"`) and record varying numbers with `profiler.plot`.

**From C#:** [Dev tools](../../engine/devtools.md).
