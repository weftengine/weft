# Debugging scripts

Weft includes a [Debug Adapter Protocol (DAP)](https://microsoft.github.io/debug-adapter-protocol/) server for debugging Luau scripts with breakpoints, stepping, variable inspection, and expression evaluation in VS Code, Neovim, Zed, or JetBrains IDEs. The server is disabled unless explicitly enabled.

## Starting with the debugger (CLI)

```sh
Weft.Runtime --game MyGame --debug             # listen on 127.0.0.1:4711
Weft.Runtime --game MyGame --debug-port 5000   # custom port (0 picks a free port, printed to log)
Weft.Runtime --game MyGame --debug-wait        # pause before startup scripts until attached
```

| Flag | Purpose |
| --- | --- |
| `--debug` | Starts the DAP server on `127.0.0.1:4711` (localhost only, one client at a time). |
| `--debug-port <n>` | Starts on port `n` (`0`–`65535`; `0` auto-selects). |
| `--debug-wait` | Blocks script startup until a debugger attaches and configures breakpoints. |

While paused at a breakpoint, the simulation and renderer freeze (showing the last frame) while OS window events stay responsive. Do not enable debugger flags in shipped builds.

## In the editor

Enable debugging under **Debug > Luau debugger** before pressing Play:

![The Luau debugger submenu of the Debug menu: Listen for a debugger and Wait for the debugger on play (both checked), the port 4711 and the line "Will listen on port 4711 when the game plays"](../../assets/screenshots/scripting/debugger-editor-menu.png){ width="420" }

*Enable **Listen for a debugger** (and optionally **Wait for the debugger on play**) before pressing Play.*

| Setting | Purpose |
| --- | --- |
| **Listen for a debugger** | Starts Play with the DAP server active (resets to off on editor restart; turning off while playing closes the port immediately). |
| **Wait for the debugger on play** | Holds startup scripts until your code editor attaches (shows **Start without waiting** and **Cancel**). |
| **Port** | Local port (`4711` default, saved in editor preferences). |

![The window shown while Play waits for a debugger: the port and the buttons Start without waiting and Cancel](../../assets/screenshots/scripting/debugger-editor-waiting.png){ width="500" }

*Waiting dialog while Play pauses for your editor to attach.*

When paused at a breakpoint, Play turns into an amber **Continue** button, the status bar says why the game stopped, and the panels stay readable (dimmed, nothing can be edited) so you can inspect the Hierarchy, Inspector, and Console. Click **Continue** or **Stop** (or step from your IDE) to resume.

![The editor stopped in the debugger: an amber Continue button in the toolbar, "Stopped in the Luau debugger (breakpoint)" in the status bar, the panels dimmed, and the Inspector with the behaviour of the selected entity](../../assets/screenshots/scripting/debugger-editor-paused.png){ width="760" }

*Paused in a behaviour's `on_update`: panels stay readable while simulation is halted.*

## Code editor setup

### VS Code

Package and install the bundled extension from `Tools/vscode-weft` (requires Node.js to build):

```sh
cd Tools/vscode-weft
npx @vscode/vsce package
code --install-extension weft-luau-0.1.0.vsix
```

Add `.vscode/launch.json` to your game folder (`launch` runs `Weft.Runtime --game <folder> --debug-wait` using the `weft.runtimePath` setting; `attach` connects to a running game or editor Play session):

```json
{
  "version": "0.2.0",
  "configurations": [
    { "type": "weft", "request": "launch", "name": "Launch game", "game": "${workspaceFolder}" },
    { "type": "weft", "request": "attach", "name": "Attach", "host": "127.0.0.1", "port": 4711 }
  ]
}
```

![VS Code stopped at a breakpoint in a Luau script: the line is highlighted, Variables shows the locals including the expanded table order, and the Debug Console shows what the game printed](../../assets/screenshots/scripting/debugger-vscode.png){ width="800" }

*VS Code halted at a breakpoint with locals, call stack, and game output.*

### Neovim, Zed, and JetBrains

- **Neovim (`nvim-dap`):** Configure a TCP server adapter and attach with `:lua require("dap").continue()`:

```lua
local dap = require("dap")
dap.adapters.weft = { type = "server", host = "127.0.0.1", port = 4711 }
dap.configurations.luau = { { type = "weft", request = "attach", name = "Attach to Weft" } }
dap.configurations.lua = dap.configurations.luau
```

- **Zed / JetBrains:** Use a generic TCP DAP `attach` configuration pointing to `127.0.0.1:4711`.

## Capabilities

- **Breakpoints:** Line breakpoints, Luau **conditions**, **hit counts** (`5`, `== 5`, `> 5`, `>= 5`, `< 5`, `<= 5`, `% 5`), and **logpoints** (`x is {x}`). Breakpoints resolve once scripts load and survive [hot reload](../running/hot-reload.md).
- **Stepping & pausing:** Step over, step into, step out, and pause (halts on the next executed Luau line). Script time budgets pause while stopped.
- **Stack & variables:** Inspect locals, upvalues, globals, paged tables, `Vector3`/`Quat` values, and registered engine object properties. Edit variables and writable properties live.
- **Evaluate:** Run expressions or statements in the Debug Console, watches, and hover tooltips in the selected frame (3-second evaluation timeout).
- **Exception breaks:** **Uncaught errors** stops before unwinding on any unhandled script error; **All errors** also breaks inside `pcall` (for tasks/coroutines).

## Limits

- The port only takes connections from the same machine, but any program there can attach and run code in the game. It is closed unless you ask for it.
- A debugger that stops reading what the game sends is disconnected after 2 seconds, so that the game does not wait for it.
- Only the paused thread's stack is shown (coroutines and [tasks](tasks.md) have separate stacks).
- **All errors** only catches `pcall`-wrapped errors inside tasks/coroutines, not `on_update` or top-level startup scripts (**Uncaught errors** always works).
- `--!native` functions drop back to interpreted mode while holding a breakpoint; stepping adds minor overhead until continuing.
- Use `--debug-wait` to hit breakpoints in startup code. Enabling **Listen for a debugger** mid-Play takes effect on the next Play.
- Scripts loaded solely from a [pack](../packages/packs.md) appear read-only in the debugger.
- Pausing inside a script triggered directly by an editor UI click prevents redrawing editor panels until you continue.

**From C#:** [The Luau debugger](../../engine/scripting/debugger.md).
