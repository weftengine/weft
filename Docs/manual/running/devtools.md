# Dev tools

The tools a game has while it is being made: the dev overlay (frame time, GPU time of each pass, the render graph and the lighting settings, in a window that is open from the start and that **F1** hides and shows) and Dear ImGui panels that a game's scripts draw with the `imgui` library. The window of a game that runs with `Weft.Runtime --game` has the overlay, and so does a game exported from the editor as it is: press F1 to hide it. A run with no window (`--run`, a headless one) has no overlay, and every `imgui` call then does nothing. The C# side (the input and renderer backends, docking, ImPlot, ImGuizmo and imnodes) is in [Dev tools](../../engine/devtools.md).

## The overlay window

![A game window with the Weft overlay open at its left: the graphics adapter, the frame rate and a frame time plot, the GPU passes with a stacked plot and a table of the passes, and the headings Render graph and Lighting](../../assets/screenshots/running/dev-overlay-game-window.png){ width="900" }
*The overlay over a running game (a software renderer, so the frames are slow). Drag its title to move it, click a heading to open or close a section, and press F1 to hide it.*


`DevOverlay.Draw` shows one window with the sections below, and above them, in red, the **shader errors** (`DevOverlayData.ShaderErrors`, fill it with `ShaderLibrary.Errors`) while a shader that was edited does not
compile: the renderers keep using the shader as it was, and the message, with the file and line, stays until an edit that compiles:

- **Frame**: frames per second, average, minimum and maximum frame time, and an ImPlot plot of the last 240 frames, newest on the right (the history keeps filling while the
  window is hidden, `Visible = false`).
- **Network** (only while a [replication](../network/replication.md#seeing-what-it-costs) session runs): each connection's ping, quality, bytes a second in and out, snapshot size, entities, and what waits or how far the
  client's interpolation buffer reaches (`DevOverlayData.Network`).
- **GPU passes**: a stacked ImPlot plot of the GPU milliseconds of each top-level render graph pass over the last 240 frames (`DevOverlay.GpuHistory`; only the passes of the last frame are listed, so the shadow cascades are gone once the shadows are traced, a pass that did not run in one of the frames has 0 there,
  and a section inside a pass, `Forward/lights`, is part of it), and under it the table of every section of the last finished frame, with bars.
- **Render graph**: the passes that ran and the ones culled, their type, barriers and what they write, and how many images the graph shares.
- **Lighting**: draws, lights, what the camera drew of the meshes with levels of detail (clusters and triangles), whether the clusters were rebuilt; exposure, the view (final image, the cluster-light heatmap, or *Mesh clusters*: a colour for each cluster of a mesh drawn by its [levels of detail](../graphics/models-lights-cameras.md#levels-of-detail)), the *LOD error* (how many pixels a level's error may cover; 0 draws every mesh whole), the camera's field of
  view and the cluster range, all edited live. On a card that can trace rays it also has the *Global illumination* checkbox (and, where a scene has a [GiVolume](../graphics/global-illumination.md), a line with the volumes, probes, rays and memory), next to the ray-traced shadows, reflections and AO ones, and the *GI probes* checkboxes that draw the probes of the volumes (grey: switched off, magenta rim: moved).
- **Debug** (in the runtime): *Physics shapes* and *Navigation* draw the bodies and the navigation meshes over the picture, and *Freeze the world* stops the game: no scripts, physics, animation or effects run while it is on (the overlay still works). Freeze it to let the [path tracer](../graphics/path-tracer.md) average a still picture.

`Ui` has the ImGui calls the dev tools need with C# strings and `ref` values (windows, text, sliders, checkboxes, combos, plots, tables, headers); for
anything else call `ImGui` from `Weft.Native.CImGui` directly.

## Dear ImGui for Luau scripts

`ImGuiLibrary` (`[ScriptLibrary("imgui")]`) is the global table `imgui`, written with the same source generator as everything else, so its declarations in the
`.d.luau` definitions cannot drift from the code. Functions are snake_case; a widget returns `changed, value`; a window, tree, table, menu, tab or popup that can be open
returns whether it is, and every `begin_…` has its `end_…` (a script that forgets one, or fails between them, is put right at the end of the frame by ImGui's error
recovery). Colors are tables of 3 or 4 numbers from 0 to 1, a combo's index counts from 1, flags and conditions are the names of ImGui's enums
(`{ "no_title_bar", "no_resize" }`, `"always"`), and ids are the labels, with ImGui's `##` and `###`.

```lua
devtools.on_gui(function()                                 -- called every frame, inside the ImGui frame
    if imgui.begin_window("Spawner", nil, { "always_auto_resize" }) then
        imgui.text("entities: " .. world:count({ Position }))
        local changed, rate = imgui.slider_float("Rate", rate, 0, 10)
        if imgui.button("Spawn") then spawn() end
        devtools.watch("rate", rate)                        -- shown in the engine's debug window
    end
    imgui.end_window()
end)
```

With **no frame open** (a headless run) every `imgui` call does nothing and returns what it was given, so tool code can stay in the game.
`devtools.frame_open()` says which it is. `devtools.on_gui(fn)` registers a drawing function and returns an id for `devtools.remove_gui(id)`; the host calls `ScriptGui.RunGui()` once a
frame between `ImGuiHost.BeginFrame` and `EndFrame`, and a function that raises is logged and removed. `devtools.watch(name, value)` adds a row to the debug window.
The runtime's `--run` does this every frame, headless. The surface is: windows, text, widgets, layout, ids, trees, tables, menus, tabs, popups, tooltips, style,
`show_demo_window`); ImPlot, ImGuizmo and imnodes are not in the Luau library yet: they are for the dev overlay and the editor, in C#.

## Profiling a script

The engine records what each frame does (systems, physics, scripts, every render pass and the GPU time of each) for the **Tracy** profiler; the page [Profiling with Tracy](../../engine/core/tracy.md) says how to connect its viewer
to the editor or to a game run with `Weft.Runtime --game`. A script adds its own spans of time to the same picture with the global table `profiler`:

```lua
profiler.zone("Spawn wave", function()      -- a zone around a function
    spawn_enemies(wave)
end)

profiler.begin("Pathfinding")               -- or begin and end, which nest
find_paths()
profiler.finish()                           -- the end of the zone (profiler["end"]() is the same: end is a Luau keyword)

profiler.plot("Enemies", #enemies)          -- a number a frame, drawn as a line
profiler.message("Wave " .. wave .. " starts")   -- an event on the timeline

if profiler.enabled() then
    -- something that costs more than a call, only for a build that can be profiled
end
```

- `profiler.zone(name, f)` runs `f` inside the zone, and ends it when `f` ends, with or without an error.
- `profiler.begin(name)` and `profiler.finish()` nest like brackets. A zone a script leaves open at the end of the frame is ended by the engine, with a warning in the log (once), so that the next frame does not
  nest inside it; ending when none is open is an error.
- `profiler.plot(name, value)` is one point; call it once a frame at most. `profiler.message(text)` shows up on the timeline.
- `profiler.enabled()` is false in an exported game (which has no profiler) and in a build without the Tracy library; every other call then returns at once, so scripts do not need to check it.

When no viewer is connected every call costs a few nanoseconds and records nothing. Names are for people: keep them the same from frame to frame (`"Spawn wave"`, not `"Spawn wave 12"`), and put the changing number in a plot.
