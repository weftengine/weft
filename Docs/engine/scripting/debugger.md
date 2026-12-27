# The Luau debugger

`LuauDebugger` (`Weft.Scripting.Debugging`) stops, steps, and inspects a `LuauVm`; `DapServer` (`Weft.Scripting.Debugging.Dap`) exposes it over TCP via the Debug Adapter Protocol. For the game-maker workflow, see [Debugging scripts](../../manual/scripting/debugging.md).

```csharp
LuauDebugger debugger = vm.AttachDebugger(pauseHost, new VfsDebugSourceMap(files));
using var server = new DapServer(debugger, new DapServerOptions { Port = 4711, Terminate = GameLibrary.Quit });
debugger.WaitForConfiguration(Timeout.InfiniteTimeSpan); // --debug-wait
```

`ScriptSession` wires this when `GameStart.Debug` is set (`--debug`, `--debug-port`, `--debug-wait`), calls `Debugger.Poll()` each frame, and disposes the server with the session.

## Threading and safepoints

| Thread | Responsibilities |
|---|---|
| **VM thread** | Executes Luau and every `LuauDebugger` call touching the VM; emits `stopped`/`continued`/`breakpoint`/`output` events directly to the socket. |
| **DAP client thread** (`Weft DAP client`) | Reads DAP requests; posts VM work to `LuauDebugger.Post(Action)` (answered by whichever thread finishes). `pause` sets atomic `RequestPause` and replies immediately. |
| **Accept thread** | Background listener accepting one TCP client at a time. |

Posted actions execute at the next **safepoint**—either inside Luau's interrupt callback (`OnSafepoint` at calls and loop back-edges, enabling live `setBreakpoints` and `pause`) or via `Debugger.Poll()` when idle between frames.

## Stopping, stepping and native shims

When stopped, the VM thread blocks inside `RunStopped`, draining the request queue (stack, scopes, variables, evaluate, setVariable), calling `IDebugPauseHost.Pump()` every ~16 ms (exiting if `false`), and resuming on `Continue`, `StepIn`, `StepOver`, `StepOut`, or `Detach`. Scripts compile with debug level 2 for local/upvalue names.

| Native shim (`Native/luau/weft_luau.h`) | Purpose |
|---|---|
| `weft_luau_set_pause_hook` / `request_pause` | Thread-safe pause flag checked in the Luau interrupt callback. |
| `weft_luau_set_error_hook` | Fires on uncaught script errors with the stack still intact. |
| `weft_luau_watch_return` / `weft_luau_has_returned` | Tells a step that the outermost call it began in has returned, so that it stops in the next one. |
| `weft_luau_local_register` | The register of a local: of several with one name, the highest is the one that the code sees. |
| `weft_luau_suspend` / `weft_luau_restore` | Pauses and restores the time-budget watchdog while stopped or evaluating. |

- **Stepping:** Luau's built-in single-step mode cannot be enabled mid-loop, so stepping patches `lua_breakpoint` onto every line of all loaded scripts and filters hits by `Lua.Stackdepth` and thread (`StepOver`: `<=` depth in same thread; `StepIn`: next line anywhere; `StepOut`: `<` depth). Continuing removes step patches and reapplies user breakpoints; coincident lines report the breakpoint.
- **Errors:** *Uncaught* stops via the error hook at the engine's protected-call boundary. *All errors* adds `debugprotectederror` (which Luau invokes only in yieldable code, missing plain `pcall` callbacks). Time-budget errors are ignored.

## Breakpoints, variables and evaluate

- **Breakpoints:** Keyed by normalized file path (`/` separators, case-insensitive on Windows/macOS) resolved via `IDebugSourceMap` (`VfsDebugSourceMap` or `PhysicalDebugSourceMap`). `LuauVm.Load` registers compiled main closures; unloaded files remain pending and emit `BreakpointChanged` when loaded or hot-reloaded. Empty lines snap to the next executable line.
- **Variables:** `GetStack` inspects the stopped coroutine only; `GetScopes` returns *Locals*, *Upvalues*, and *Globals*. Container variable references live until resume. Tables snapshot once in sorted order (array, numbers, strings, other) with `start`/`count` paging; engine userdata expands registry `[Property]` getters via `ClassInfo`; vectors/quaternions expose `x`/`y`/`z` children.
- **Evaluate:** Runs on a fresh thread of the same owner using a table populated from `Getlocal`/`Getupvalue` with `__index` pointing to `Getfenv`. Compiles `return (<text>)` first, falling back to statements for console requests, then writes modified entries back via `Setlocal`/`Setupvalue`/environment under a 3 s budget (`weft_luau_begin_budget`). Breakpoint conditions and logpoints use the same path.
- **Capture caveat:** Luau captures unassigned locals by value in closures; mutating one while stopped updates the frame but not existing closure copies.

## The pause pump and the editor

The runtime's `IDebugPauseHost.Pump()` calls `PlatformHost.PumpEvents()` and renders nothing (displaying the last presented frame).

### The editor

`LuauDebugging` (`EditorProject.Debugging`) implements `IDebugPauseHost` for *Debug > Luau debugger* (`editor.debug.port`/`wait` persist in `EditorPreferences`; `Listen` resets each run).

- **Start:** `EditorProject.Play` passes `DebugStart` (`Terminate` -> `RequestStop`, `Started` callback before wait) into `GameStart`; port conflicts become `PlayError`. `ScriptSession.StopDebugServer` stops an active listener mid-session.
- **Held frames:** While paused or waiting in `EditorProject.Update`, `Pump` runs `DrawHeldFrame` -> `RunFrame(held: true)` (or `RunStartupFrame` pre-session): `ViewportRenderer.Frozen` reuses the last rendered slot, `Session.EndFrame` and viewport input/gizmos are skipped, `DrawHoldBlocker` eats pointer/keyboard input across windows, and shortcuts restrict to `play.toggle`. If paused mid-ImGui frame (`_inFrame`), `DrawHeldFrame` only pumps events; with `Listen` enabled, Play defers via `_playRequested` to the top of the next loop iteration.
- **Safe stop:** Stopping while `Debugging.Holding` calls `RequestStop`, which detaches via `LuauDebugging.Release` so the paused loop unwinds cleanly before `ApplyPendingStop` disposes the session.

## Security

`DapServer` binds `127.0.0.1` only, is disabled unless explicitly requested, accepts one client at a time (second clients receive an `output` rejection and disconnect), and has no authentication—any local client can execute arbitrary Luau. Use SSH port forwarding for remote debugging.

## Tests

`Tests/Weft.Scripting.Tests` (`DebuggerTests`, `DapServerTests`), `Tests/Weft.Runtime.Tests` (`--debug-wait` client test), `Tests/Weft.Editor.Tests/LuauDebuggingTests`, and `Tests/Weft.Build.Tests/VsCodeExtensionTests`. VS Code extension: `Tools/vscode-weft`; sample: `Samples/Debugging`.
