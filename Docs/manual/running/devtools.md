# Dev tools

The tools a game has while it is being made: the dev overlay (frame time, GPU time of each pass, the render graph and the lighting settings, shown with F1 in a window) and Dear ImGui panels that a game's scripts draw with the `imgui` library. A shipped game has no overlay, and every `imgui` call then does nothing. The C# side (the input and renderer backends, docking, ImPlot, ImGuizmo and imnodes) is in [Dev tools](../../engine/devtools.md).

## The overlay window

`DevOverlay.Draw` shows one window with four sections, and above them, in red, the **shader errors** (`DevOverlayData.ShaderErrors`, fill it with `ShaderLibrary.Errors`) while a shader that was edited does not
compile: the renderers keep using the shader as it was, and the message, with the file and line, stays until an edit that compiles:

- **Frame**: frames per second, average, minimum and maximum frame time, and an ImPlot plot of the last 240 frames, newest on the right (the history keeps filling while the
  window is hidden, `Visible = false`).
- **GPU passes**: a stacked ImPlot plot of the GPU milliseconds of each top-level render graph pass over the last 240 frames (`DevOverlay.GpuHistory`; a pass that did not run in a frame has 0 there,
  and a section inside a pass, `Forward/lights`, is part of it), and under it the table of every section of the last finished frame, with bars.
- **Render graph**: the passes that ran and the ones culled, their type, barriers and what they write, and how many images the graph shares.
- **Lighting**: draws, lights, whether the clusters were rebuilt; exposure, the view (final image or the cluster-light heatmap), the camera's field of
  view and the cluster range, all edited live.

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

With **no frame open** (a headless run, a shipped game that has no overlay) every `imgui` call does nothing and returns what it was given, so tool code can stay in the game.
`devtools.frame_open()` says which it is. `devtools.on_gui(fn)` registers a drawing function and returns an id for `devtools.remove_gui(id)`; the host calls `ScriptGui.RunGui()` once a
frame between `ImGuiHost.BeginFrame` and `EndFrame`, and a function that raises is logged and removed. `devtools.watch(name, value)` adds a row to the debug window.
The runtime's `--run` does this every frame, headless. The surface is: windows, text, widgets, layout, ids, trees, tables, menus, tabs, popups, tooltips, style,
`show_demo_window`); ImPlot, ImGuizmo and imnodes are not in the Luau library yet: they are for the dev overlay and the editor, in C#.
