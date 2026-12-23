# The Luau debugger

`LuauDebugger` (`Weft.Scripting.Debugging`) stops, steps and inspects the scripts of one `LuauVm`. `DapServer` (`Weft.Scripting.Debugging.Dap`) puts it behind the Debug Adapter Protocol on a TCP port, so editors
can use it. How a game maker uses it is in [Debugging scripts](../../manual/scripting/debugging.md); this page is for the people who host a VM or change the debugger.

```csharp
LuauDebugger debugger = vm.AttachDebugger(pauseHost, new VfsDebugSourceMap(files));
using var server = new DapServer(debugger, new DapServerOptions { Port = 4711, Terminate = GameLibrary.Quit });
debugger.WaitForConfiguration(Timeout.InfiniteTimeSpan);   // --debug-wait: the client's breakpoints are set before the first script runs
```

`Weft.Host`'s `ScriptSession` does this when `GameStart.Debug` is set (the runtime's `--debug`, `--debug-port`, `--debug-wait`), calls `Debugger.Poll()` once per frame and ends the server with the session.
The editor does not start one yet.

## Threads

- **The VM's thread** is the one that runs scripts. Luau is not thread-safe, so every call into it, and every `LuauDebugger` method that touches it, happens there.
- **The socket thread** (`Weft DAP client`) reads requests. It never touches the VM: a request that needs it goes to `LuauDebugger.Post(Action)`, a queue that the VM's thread empties. The response is sent by
  whichever thread finished the work. `pause` only sets an atomic flag, `RequestPause`, and is answered at once. A background thread accepts connections.
- Events (`stopped`, `continued`, `breakpoint`, `output`) are raised on the VM's thread and written to the socket from there.

Work posted while the VM is running is served at the next safepoint: the interrupt callback Luau calls at function calls and loop back edges runs `OnSafepoint`, which empties the queue (this is how
`setBreakpoints` takes effect in a game that is running) and checks the pause flag. `ScriptSession.Progress` also calls `Poll` for a VM that is idle between scripts.

## Stopping

Stopping blocks the VM's thread inside a Luau callback: the debugger runs its **paused loop** there (`RunStopped`), which

- empties the request queue (stack, scopes, variables, evaluate, set variable, and the choice of how to go on),
- calls `IDebugPauseHost.Pump()` about every 16 ms and ends like a continue if it returns `false` (the host says the game is quitting),
- ends when `Continue`, `StepIn`, `StepOver`, `StepOut` or `Detach` is called.

The Luau API has hooks for this: `lua_breakpoint` patches a break instruction into the first instruction of a line (in a function and every function inside it), and `debugbreak` fires when it runs.
Three small native shims in `Native/luau/weft_luau.h` add what Luau does not have: `weft_luau_set_pause_hook` and `weft_luau_request_pause` (a flag the interrupt callback checks, safe to set from any thread),
`weft_luau_set_error_hook` (called when an error is raised in a script and nothing in the script catches it, with the stack still in place) and `weft_luau_suspend` / `weft_luau_restore` (stop and restore the
time-budget watchdog, so time spent stopped does not count and an evaluation cannot kill the game). Scripts are compiled with debug level 2 so that locals and upvalues have names.

**Stepping** cannot use Luau's single-step mode: it has to be on when the interpreter loop starts, and the loop that is running (a behaviour's callback called through a protected call) cannot be re-entered.
The debugger patches a break on *every* line of every loaded script instead, and a hit that does not match the step is ignored: over stops at a line of the same or a shallower stack depth (`Lua.Stackdepth`) in the
same thread, in at the next line anywhere, out when the depth is lower than where the step began. The patches are removed when the game continues, and the user's breakpoints are applied again. A line that is a
breakpoint and a step end reports the breakpoint.

**Errors.** *Uncaught* stops from the error hook (only on the protected-call boundary the engine itself uses, which is what it would log). *All errors* adds Luau's `debugprotectederror` callback, which Luau only calls
in code that can yield, so a `pcall` in a plain callback is not seen. Errors raised for a script that ran out of time are not reported.

## Breakpoints and sources

Breakpoints are kept by *source key*: the file's normalized path (`/` separators, case-insensitive on Windows and macOS). `IDebugSourceMap` turns the chunk names Luau reports (`@res://...`) into file paths
(`VfsDebugSourceMap` through the virtual file system, `PhysicalDebugSourceMap` for plain folders). `LuauVm.Load` tells the debugger about each chunk it compiled; the debugger keeps a few references to the main
closures of a source (needed by `lua_breakpoint`) and sets the breakpoints of that source on them. A breakpoint whose source has not loaded is *pending* and becomes verified with a `BreakpointChanged`
event; a hot reload loads a new chunk and the breakpoints follow it the same way. A requested line with no code moves to the next line that has some (the reply says where it went).

## Variables and evaluate

`GetStack` reads the frames of the thread that stopped (a coroutine's frames, not those of its resumer); `GetScopes` gives *Locals*, *Upvalues* and *Globals* (the function's environment). Containers (tables, engine
objects, vectors) get a variables reference that lives until the game goes on. A table is read once into a sorted snapshot (the array part, other number keys, strings, the rest) and paged by `start` and `count`.
An engine object (a userdata of the object bridge) expands through its `ClassInfo`: each `[Property]` that the registry knows is read with its getter. Vectors and quaternions show as one-line values with `x`, `y`, `z` children.

**Evaluate** runs on a fresh Luau thread of the same owner. The environment is a table that holds a copy of the frame's locals (`Getlocal`) and upvalues (`Getupvalue`), with a metatable whose `__index` is the function's own environment
(`Getfenv`), so a name that is not a local is looked up as the script itself would. The text is compiled as `return (<text>)`; if that does not compile and the request may use statements (the console), as plain statements.
After it ran, the values in the environment table that changed go back: locals with `Setlocal`, upvalues with `Setupvalue`, new names into the function's environment. Time is limited to three seconds
(`weft_luau_arm_budget`). Conditions and log messages of breakpoints use the same path on the frame that hit.

Luau captures a local that is never assigned *by value* in the closures that use it; changing such a local while stopped changes the frame but not the copies that closures already hold. A local that the
script assigns somewhere is shared and changes everywhere.

## The pause pump

`IDebugPauseHost.Pump()` is what the host does while the VM is stopped. The runtime's host handles the window system's events (`PlatformHost.PumpEvents`) and returns false when a quit was requested, and draws
nothing: the window shows the last frame presented. A host that wants a live view must render without running scripts; the editor will do this when it gets a debugger menu.

## Security

The server binds `127.0.0.1` only and is off unless `--debug` / `--debug-port` / `--debug-wait` is given (or a host creates a `DapServer`). It evaluates code the client sends and has no authentication:
anyone who can connect to the port can run Luau in the game, as any local process can. One client at a time: a second connection gets an `output` event that says so and is closed. Do not expose the port
(a forward over SSH is the way to debug a game on another machine).

## Tests

`Tests/Weft.Scripting.Tests/DebuggerTests.cs` drives the debugger directly (breakpoints, conditions, steps, errors, variables, evaluate, set variable, the time budget). `DapServerTests.cs` talks to a `DapServer` over a
real TCP connection with a small client, including malformed messages and a second client. `Tests/Weft.Runtime.Tests` runs a game with `--debug-wait` against a client that sets a breakpoint on its first line.
