# UI JavaScript

This page covers how JavaScript inside RmlUi pages is implemented, how QuickJS-NG is embedded and patched, and how to update QuickJS-NG. For the page-author guide and exact DOM/limit tables, see [JavaScript in UI pages](../manual/ui/javascript.md).

## How it works

```
HTML + CSS + .js ──▶ lexbor / RmlUi (Native/rmlui)
                           │
                     ArDocument scripts
                           │
         ┌─────────────────┴─────────────────┐
         ▼                                   ▼
   <script type="text/luau">        <script> / <script src>
         │                                   │
   Luau (Weft.Scripting)             QuickJS-NG (weft_js.cpp)
         │                                   │
         └──── document:post / on_post ◀─────┴──── game.post / game.on
                   (JSON over Weft.UI)
```

### Native side (`Native/rmlui`)

- `weft_html.cpp` parses HTML5 with lexbor 3.0.1 and hands elements to RmlUi 6.3. When it sees `<script>`, it records whether the tag is inline or deferred, whether `type` is Luau (`type="text/luau"`), JavaScript (empty or `type="text/javascript"`), or unsupported, and collects `<script>` elements on `ArDocument`.
- `weft_rmlui.cpp` runs document scripts when building a document, dispatches the per-frame `UpdatePages(context)` tick across active documents, and handles `weftpost` native callbacks between RmlUi and C#.
- `weft_js.cpp` embeds QuickJS-NG (`0.19.0`) inside the `rmlui` native library without `quickjs-libc`. Each page that runs JavaScript lazily gets its own `JSRuntime` and custom `JSContext` created via `JS_NewContextRaw` without `WeakRef` or `FinalizationRegistry`, plus a thin DOM wrapper over RmlUi elements (`Node`, `DocumentFragment`, `Element`, `Event`, `CustomEvent`, `AbortController`, timers, `console`, `game`).
- Sandboxing and budgets live in `weft_js.cpp`: a custom `JSMallocFunctions` allocator caps heap memory at 64 MiB and refuses large allocations (>= 64 KiB) after a deadline expires, `JS_SetInterruptHandler` stops long entries past 50 ms (adjusting the deadline across synchronous host calls inside `game.post`), and `UpdatePages` advances owners round-robin within their 8 ms frame share (keeping a net slow-frame counter per owner so misbehaving mod pages are disabled at 600 net slow frames).

### Managed side (`Weft.UI`, `Weft.Scripting`, `Weft.Host`)

- `Source/Weft.UI/UiPageMessenger.cs` exposes `Rml.SetJavascriptLimits` (`ar_set_javascript_limits`), serializes/deserializes `game.post` and `document:post` JSON payloads with `System.Text.Json` (NativeAOT-safe), and dispatches `game.post` to document-level `on_post` listeners (`Source/Weft.UI/UiElement.cs`).
- `Source/Weft.Host/SessionBootstrap.cs` registers the variadic `document:post` and `UiClassList.add`/`remove` bindings via `LuauVm.RegisterVariadicValues`/`RegisterVariadicStrings`, reading Luau tables/values for `UiSystem.PostToPage` (which encodes them as JSON).
- Hot reload (`Source/Weft.Scripting/HotReloader.cs`, `Source/Weft.UI/UiSystem.cs`, `Source/Weft.UI/UiPanels.cs`, wired in `Source/Weft.Host/ScriptSession.cs`) tracks the `.html`, `.css`, and `.js` files read while loading each document or in-world panel, and reloads matching pages in place when those files change on disk.
- TypeScript definitions for `game` (`weft-ui.d.ts`) are emitted alongside `weft.d.luau` by `UiSystem.WritePageJavaScript()` (`Source/Weft.UI/UiPageMessenger.cs`) when running `Weft.Runtime --luau-defs`.

For host embedding notes, see [Native libraries](native/native-libraries.md), [In-world UI panels](graphics/panels.md), and [Architecture](architecture.md).

## Patches in `Native/rmlui/quickjs-patches`

`Native/rmlui/CMakeLists.txt` copies the vendored QuickJS amalgamation from `ThirdParty/quickjs/` into the build directory and applies the patches in `Native/rmlui/quickjs-patches/` at configure/build time via `weft_patched_sources`:

```cmake
weft_patched_sources("${WEFT_THIRDPARTY}/quickjs"
    "${CMAKE_CURRENT_SOURCE_DIR}/quickjs-patches"
    "${QUICKJS}"
    quickjs-amalgam.c quickjs.h)
```

Only `ThirdParty/quickjs/quickjs-amalgam.c` and `ThirdParty/quickjs/quickjs.h` are patched; upstream files under `ThirdParty/` remain untouched. The patches do two things required by `weft_js.cpp`:

1. Add interrupt checks inside long internal loops of QuickJS built-ins so a script that exceeds its 50 ms entry budget stops promptly via `JS_SetInterruptHandler` instead of running an expensive built-in loop to completion first.
2. Compile out `SharedArrayBuffer` and `Atomics`, because pages run single-threaded and do not expose shared-memory concurrency.

## How to update QuickJS

Follow the vendoring and patching workflow documented in `ThirdParty/README.md` and `Native/README.md`:

1. Download the `quickjs-amalgam.zip` archive for the target release from `quickjs-ng/quickjs`, extract `quickjs-amalgam.c` and `quickjs.h` into `ThirdParty/quickjs/`, and update the version note in `ThirdParty/README.md` (and `ThirdParty/quickjs/LICENSE` if changed).
2. Test applying the patches in `Native/rmlui/quickjs-patches/` onto a temporary clean copy of `quickjs-amalgam.c` and `quickjs.h` (as described in `Native/README.md`: `git init`, commit the fresh files, `git apply`, fix any rejects, and regenerate the patch files with `git diff`).
3. Keep `SharedArrayBuffer` and `Atomics` compiled out and verify that long internal QuickJS loops still check for interrupts before running `./build.sh native` and `./build.sh test` (especially `Weft.UI.Tests` and `Weft.Native.Tests`, which exercise deadlines, memory limits, and disabled built-ins).
