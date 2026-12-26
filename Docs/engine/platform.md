# Platform

`Weft.Platform` wraps SDL3 windowing, event pumping, native file dialogs, and drag-and-drop. All calls run on the main thread, as SDL3 requires.

## Lifetime, windows and graphics

```csharp
PlatformHost.SetAppMetadata("My game", "1.0", "org.weft.mygame"); // before Initialize
PlatformHost.Initialize();                                        // pass "dummy" for headless tests
using var window = new Window("My game", 1280, 720,
    WindowOptions.Resizable | WindowOptions.HighPixelDensity | GraphicsDevice.RequiredWindowOptions());

while (!PlatformHost.QuitRequested && !window.CloseRequested) {
    PlatformHost.PumpEvents();
    // update & render...
}
PlatformHost.Shutdown();
```

| API | Behavior |
|---|---|
| `PlatformHost.PumpEvents()` | Drains SDL's queue once per frame, invoking `RawEvent` first (used by `ImGuiHost` and `InputDevices`) and dispatching completed file dialogs and drops. |
| `QuitRequested` / `CloseRequested` | Platform quit vs. per-window close; `CloseRequested` persists until `ClearCloseRequest()`. |
| `PixelSize` / `LogicalSize` / `PixelDensity` | Drawable swapchain pixels vs. window/mouse points (differ under `HighPixelDensity`). `PixelSize` is empty while the window is minimized. `ConsumeResize()` returns `true` once after a pixel-size change. |
| `GraphicsDevice.RequiredWindowOptions()` | Supplies `WindowOptions.Vulkan` or `Metal`; graphics backends consume `window.NativeHandle` (`SDL_Window*`) and `PixelSize` ([Graphics](graphics/graphics.md)). |
| `SetAppMetadata` | Must precede `Initialize`; sets display name, version, and reverse-DNS ID (Wayland app-id and audio stream ID, populated from `game.wgam`). |
| `window.SetIcon(...)` | Accepts single RGBA8 buffer or `WindowIconImage[]` (largest base + `SDL_AddSurfaceAlternateImage` alternates). Used on Linux for `<Icon>` and in editor/dev runs for `EngineIcon` (not shipped games; see [game manifest](../manual/packages/game-manifest.md)); Windows/macOS use executable/bundle icons. |

## File dialogs

`FileDialog` exposes asynchronous native dialogs (`OpenFile`, `SaveFile`, `OpenFolder`), returning a request ID immediately and invoking `done(FileDialogResult)` later with `Paths`, `Cancelled`, or `Error` (e.g., Linux without `xdg-desktop-portal` or `zenity`). Filters are `(name, pattern)` pairs such as `("Models", "glb;gltf")`.

- **Threading invariant:** Call only on the main thread (macOS requirement). SDL may fire its callback on a worker thread or synchronously; the callback never invokes `done`, instead copying SDL's temporary strings into a thread-safe queue drained on the main thread by `FileDialog.Dispatch()` inside `PumpEvents()`.
- **Memory & shutdown:** Request IDs pass as userdata (no managed pointers across native boundaries). Filter tables and strings occupy one unmanaged block per request, freed on dispatch; dialogs still open at `PlatformHost.Shutdown()` intentionally retain their block and drop late callbacks. Exceptions in `done` are logged without blocking other continuations.

## Drag and drop

`PlatformHost.FilesDropped` fires on the main thread inside `PumpEvents()` with a `FileDrop` (`WindowId`, copied OS `Paths`, `X`/`Y` in window points, `HasPosition`). `PlatformHost.DragHover` exposes the live hover position or `null`.

- Batches SDL's `DropBegin`, `DropPosition`, `DropFile`, and `DropComplete` sequence into one `FileDrop` at `DropComplete`, copying paths before SDL frees them.
- Missing `DropComplete` events flush on the next `DropBegin` or 5 seconds after the first `DropFile` (hover time excluded). `DropText` and empty drags deliver nothing; handler exceptions are logged per subscriber.

## Tests

`Tests/Weft.Platform.Tests` runs against SDL's `dummy` video driver with synthetic queued events, off-thread `FileDialog` callback simulations, and `FileDropTests` (batching, timeouts, and freed-string lifetime).
