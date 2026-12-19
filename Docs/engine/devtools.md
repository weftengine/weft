# Dev tools

`Weft.DevTools` is Dear ImGui (the docking branch, through cimgui) wired into the engine: an SDL3 input backend and a Vulkan renderer backend
written in C#, a thin C# layer over ImGui's C API, and the engine's debug window. The editor and the game's own dev windows use the same pieces.

## Using it

```csharp
using var imgui = new ImGuiHost();
imgui.Attach(window);                                              // input from this window
using var imguiRenderer = new ImGuiRenderer(device);               // draws ImGui's output
var overlay = new DevOverlay();

// each frame
imgui.BeginFrame(deltaSeconds);                                    // display size and scale come from the window
overlay.Draw(new DevOverlayData { GpuName = gpuName, CpuFrameMilliseconds = cpuMs, GpuTimings = loop.Timings,
                                  Plan = renderer.LastPlan, Stats = renderer.LastStats, Settings = settings, Camera = camera });
Ui.Begin("My window"); Ui.Text("anything"); Ui.End();             // any ImGui widgets
imgui.EndFrame();

renderer.Render(frame, scene, camera, target, settings, overlay: imguiRenderer);   // the overlay is the last pass of the frame's graph
```

`imgui.WantsMouse` / `WantsKeyboard` say when ImGui has the pointer over a widget or a text field active: the game should not also react then.

## Docking

The vendored Dear ImGui is the `docking` branch (the tag `v1.93.0-docking`, see `ThirdParty/README.md`; before 2026-11-05 it was by mistake a `master` commit without the docking API).
Docking is off until a host asks for it, because the dev overlay's windows are meant to float:

```csharp
imgui.EnableDocking();
// each frame, before the windows that should dock:
uint dockspace = ImGui.DockSpaceOverViewport(0, ImGui.GetMainViewport(), ImGuiDockNodeFlags.PassthruCentralNode, null);
```

Windows dock inside the one SDL window. ImGui's multi-viewport (windows that leave the main window as OS windows) is not enabled, so there is one swapchain. The editor
builds its layout on this.

## The SDL input backend

`ImGuiHost.Attach(window)` listens to `PlatformHost.RawEvent`, so ImGui gets its input as the platform pumps events: the pointer and buttons (SDL's
left, middle, right are reordered to ImGui's), the wheel, every key (an SDL scancode to an `ImGuiKey` table: letters, digits, function keys,
arrows, the keypad, modifiers), typed text (UTF-8), window focus, and the pointer leaving the window. Each frame it also sets the OS mouse cursor to
the one ImGui asks for (arrow, text beam, resize arrows) and starts or stops SDL text input as text fields appear. The clipboard goes through
SDL. Events of other windows are ignored; `AttachToAllWindows()` is for headless use.

## Text

Dear ImGui rasterizes its fonts with FreeType (`imgui_freetype.cpp` is part of the `cimgui` library, see [Native libraries](native/native-libraries.md#freetype-weftnativefreetype)): text is
hinted and anti-aliased by FreeType instead of ImGui's built-in stb_truetype (which is still compiled in, because cimgui calls it, but is not the default). The loader's name
(`FreeType (2.15.0; 2.15.0)`, compiled against and linked) is `atlas->FontLoader->Name`, which `TheGlyphsAreRasterizedByFreeType` checks. Colour glyphs are off
(`ImGuiFreeTypeLoaderFlags.LoadColor`), so the atlas stays a single-channel coverage image that `ImGuiRenderer` expands to RGBA8; the flags can be set per font through
`ImFontConfig.FontLoaderFlags`.

A context starts with Dear ImGui's built-in font, which is what the dev overlay of a running game uses. `ImGuiHost.UseFont(bytes, size)` gives a context another TrueType or OpenType font (the bytes are copied):
[the editor](../manual/editor/editor.md) passes the engine's Inter (`UiSystem.DefaultFontData()`). Glyphs are rasterized as they are drawn, at the window's pixel density and the style's scale.

## The Vulkan renderer backend

`ImGuiRenderer` is an `IRenderOverlay`: it adds one pass to the frame's render graph that draws on the output after tone mapping. It follows
Dear ImGui 1.92's texture protocol: ImGui says which textures to create, update and destroy, and the backend answers with an id per texture. The font atlas
becomes an RGBA8 image with a bindless slot; an update creates a new image and defers freeing the old one until the GPU has finished the frame that
may still sample it. Vertices and indices of every draw list are copied into per-frame-in-flight buffers that grow when needed, and the shader
pulls the vertices (`imgui.slang`, ImGui's 20-byte vertex) with push constants for the projection and the texture. Clip rectangles become scissors,
alpha blending is straight alpha, and the output image is the (UNORM) swapchain so the colours ImGui chose reach the screen unchanged.

What a game's scripts and a player see (the overlay window and Dear ImGui panels from Luau) is in [Dev tools](../manual/running/devtools.md); this page is the C# side.

## ImPlot, ImGuizmo and imnodes

Three more libraries sit in the same shared library as Dear ImGui (they use its C++ API and its context, and ImGui's symbols are hidden), each with a small C API of ours over it (see `ThirdParty/README.md`, and
[the native libraries](native/native-libraries.md#imguizmo-implot-and-imnodes)):

- **ImPlot** (`Weft.Native.ImPlot`, class `Plot`) draws plots. `Plots` in `Weft.DevTools` is the surface the overlay uses, with strings and spans: `if (Plots.Begin("id", size)) { Plots.Axes(...); Plots.Limits(...);
  Plots.Line("label", values, spec); Plots.Shaded(...); Plots.Band(...); Plots.Bars(...); Plots.End(); }`.
- **ImGuizmo** (`Weft.Native.ImGuizmo`, class `Gizmo`) draws move, rotate and scale gizmos and a view cube over a viewport: `Gizmo.BeginFrame()`, `Gizmo.SetRect(...)`, then `Gizmo.Manipulate(view, projection, operation, mode,
  matrix, ...)` changes the matrix in place while the player drags (the matrices are 16 floats, column-major).
- **imnodes** (`Weft.Native.ImNodes`, class `Nodes`) draws node editors: nodes with title bars and pins, links, a minimap, selection and positions.

`ImGuiHost` makes an ImPlot context and an imnodes context with the ImGui one and makes them current at the start of every frame; they are destroyed with it.

## Tests

The Luau library runs against real ImGui frames with no window and no GPU: widgets return what they were given, draw data is produced, a mouse click on a button reaches the script, a
script that forgets an end or fails in the middle does not break later frames, gui functions run and are removed when they fail, and the idle behavior.

`ImGuiExtensionTests` calls each of the three libraries in a headless frame (a quiet gizmo changes nothing and draws, a plot draws its four kinds of item in float and double, a node editor keeps the
positions it was given and draws two nodes and a link) and reads how many vertices the frame produced. The overlay's GPU history (a line per top-level pass, zero where it did not run, the last 240 frames) is tested
without a window.

The input translation runs on SDL's dummy video driver with synthetic events: the key table, buttons, the wheel, text, window filtering, display
size and who wants the mouse. The renderer tests draw to an offscreen target and check where pixels land (a window and nothing outside it, glyphs
from the atlas, clipping at the corners), that the atlas's bindless slot is released with the renderer, that the buffers grow, and that the
overlay is the last pass of a real `SceneRenderer` frame. ImGui keeps a process-wide current context, so these tests run one at a time.
