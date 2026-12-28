# Dev tools

`Weft.DevTools` integrates Dear ImGui (docking branch via `cimgui`) with C\# SDL3 input and Vulkan render backends, `DevOverlay`, and C\# wrappers. For the player/Luau side, see [Dev tools](../manual/running/devtools.md).

## Setup and docking

```csharp
using var imgui = new ImGuiHost();
imgui.Attach(window);                                // SDL3 input + cursors + clipboard
using var imguiRenderer = new ImGuiRenderer(device); // IRenderOverlay Vulkan backend
var overlay = new DevOverlay();

imgui.BeginFrame(deltaSeconds);
overlay.Draw(new DevOverlayData { GpuName = gpu, CpuFrameMilliseconds = cpuMs,
    GpuTimings = loop.Timings, Plan = renderer.LastPlan, Stats = renderer.LastStats, Settings = settings, Camera = camera });
Ui.Begin("My window"); Ui.Text("anything"); Ui.End();
imgui.EndFrame();

renderer.Render(frame, scene, camera, target, settings, overlay: imguiRenderer);
```

- Check `imgui.WantsMouse` / `imgui.WantsKeyboard` before forwarding input to gameplay.
- **Docking:** Uses Dear ImGui `v1.93.0-docking` (`ThirdParty/README.md`), disabled by default so the dev overlay floats. Call `imgui.EnableDocking()` once and `ImGui.DockSpaceOverViewport(0, ImGui.GetMainViewport(), ImGuiDockNodeFlags.PassthruCentralNode, null)` per frame. ImGui's own multi-viewport stays off: it places OS windows itself, which Wayland allows no program.
- **More OS windows:** Each has a host of its own that shares the fonts of the first (`new ImGuiHost(first)`), a swapchain (`device.CreateSwapchain(window, vsync: false)`), a frame loop, and an `ImGuiGeometry` for `ImGuiRenderer.AddPasses(graph, output, frame, geometry)`. One renderer draws them all. `BeginFrame` makes a host current; `MakeCurrent()` does it between frames. The editor works this way (`Source/Weft.Editor/Windows`): it draws every interface first, then the scene in a headless frame loop, then presents each window.

## Backends and text

| Layer | Type | Architecture & invariants |
|---|---|---|
| **SDL3 input** | `ImGuiHost` | Hooks `PlatformHost.RawEvent` (pointer/button reordering, wheel, scancode -> `ImGuiKey`, UTF-8 text, focus, pointer leave). Updates OS cursor, SDL text input state, and clipboard each frame. Filters by attached window (`AttachToAllWindows()` for headless). |
| **FreeType text** | `cimgui` + `ImGuiHost` | Rasterizes via `imgui_freetype.cpp` ([FreeType](native/native-libraries.md#freetype-weftnativefreetype); `stb_truetype` stays linked but inactive). Color glyphs are off (`LoadColor`), keeping a single-channel atlas expanded to RGBA8. `UseFont(bytes, size)` copies TTF/OTF data (the editor passes `UiSystem.DefaultFontData()`, Inter); glyphs rasterize lazily at display DPI and style scale. |
| **Vulkan renderer** | `ImGuiRenderer` | `IRenderOverlay` appending a post-tonemap pass onto the UNORM swapchain (straight alpha, exact colors). Follows ImGui 1.92's texture protocol: creates bindless RGBA8 atlas images and defers freeing replaced textures until GPU completion. Copies draw lists into growing per-frame-in-flight buffers; `imgui.slang` reads 20-byte vertices with push-constant projection/texture and scissor clipping. |

## Add-on libraries

ImPlot, ImGuizmo, and imnodes compile into `cimgui` behind internal C shims ([Native libraries](native/native-libraries.md#imguizmo-implot-and-imnodes)). `ImGuiHost` creates, binds per frame, and destroys the ImPlot and imnodes contexts alongside ImGui's.

| Library | Binding / Wrapper | C\# usage |
|---|---|---|
| **ImPlot** | `Weft.Native.ImPlot` (`Plot`) / `Weft.DevTools.Plots` | `Plots.Begin` -> `Axes`/`Limits`/`Line`/`Shaded`/`Band`/`Bars` -> `End` (string/span wrapper used by `DevOverlay`). |
| **ImGuizmo** | `Weft.Native.ImGuizmo` (`Gizmo`) | `Gizmo.BeginFrame()`, `SetRect(...)`, `Manipulate(view, proj, op, mode, matrix, ...)` with column-major 16-float matrices. |
| **imnodes** | `Weft.Native.ImNodes` (`Nodes`) | Node editors with pins, links, minimap, and selection using caller-assigned integer IDs. |

## Tests

`Tests/Weft.DevTools.Tests` covers headless Luau/ImGui frames, `ImGuiExtensionTests` (ImPlot, ImGuizmo, imnodes), GPU history plotting, SDL `dummy`-driver input translation, and offscreen Vulkan rendering/clipping/buffer growth (serialized due to ImGui's process-wide context).
