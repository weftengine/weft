# Debugging scripts

A game started with the debugger on lets an editor stop its Luau scripts at a breakpoint, step through them, look at the variables and run expressions in the stopped code. The editor talks to the
game over the [Debug Adapter Protocol](https://microsoft.github.io/debug-adapter-protocol/), so VS Code, Neovim, Zed, JetBrains IDEs and anything else with a DAP client work. The debugger is off
unless you ask for it.

## Starting a game with the debugger

```sh
Weft.Runtime --game MyGame --debug                  # listens on 127.0.0.1:4711
Weft.Runtime --game MyGame --debug-port 5000        # the same, on another port (0 takes any free one: see the log)
Weft.Runtime --game MyGame --debug-wait             # also waits, before the first script runs, until a debugger is attached
```

| Flag | What it does |
| --- | --- |
| `--debug` | Starts the debugger's server on port 4711. |
| `--debug-port <n>` | The same on port `n` (0 to 65535; 0 lets the system choose, and the log says which). |
| `--debug-wait` | The same, and the game's scripts do not start until a debugger has attached and finished setting its breakpoints. Use it to stop in code that runs at startup. |

The flags go with `--game` (or with no command, which runs the game next to the program). The server accepts connections from this computer only, and one debugger at a time: a second one is told
so and disconnected. Do not use it for a game you ship; there is nothing to gain from it for players, and it runs code on request.

While the game is stopped at a breakpoint everything in it is stopped: no frame is drawn, no script runs, no physics step. The window keeps handling the system's events (so it is not reported as not
responding and its close button still works), but it shows the last frame the game drew. (The editor does more: see below.)

## In the editor

The editor starts the debugger for the game it plays, so a game does not have to be run from a terminal. Open **Debug > Luau debugger**:

![The Luau debugger submenu of the Debug menu: Listen for a debugger and Wait for the debugger on play (both checked), the port 4711 and the line "Will listen on port 4711 when the game plays"](../../assets/screenshots/scripting/debugger-editor-menu.png){ width="400" }
*The menu: both choices are on, so the next Play listens on port 4711 and waits for a debugger.*

| Item | What it does |
| --- | --- |
| **Listen for a debugger** | The next Play starts the game with the debugger on (like `--debug`). Turning it off while the game plays closes the port at once. It is off each time the editor starts: the port is only open when you asked for it. |
| **Wait for the debugger on play** | Play does not run the game's scripts until a debugger has attached and set its breakpoints (like `--debug-wait`). |
| **Port** | The port to listen on, 4711 by default (1 to 65535). The port and the wait choice are kept in the editor's settings. |
| The last line | What the debugger is doing: off, the port it will listen on, listening, a debugger attached, or paused. |

Then attach from your code editor to that port (a VS Code `attach` configuration, below). If the port is taken, Play says so and does not start. While Play waits for a debugger the editor shows a small window
with the port and two buttons: **Start without waiting** (the port stays open, so you can still attach later) and **Cancel**.

![The window shown while Play waits for a debugger: the port and the buttons Start without waiting and Cancel](../../assets/screenshots/scripting/debugger-editor-waiting.png){ width="420" }
*Play waits until the code editor has set its breakpoints.*

### While the game is stopped

When a script stops at a breakpoint, a step, a pause or an error, the whole game stops, and the editor stays open:

![The editor stopped in the debugger: an amber Continue button, "Paused in the Luau debugger (breakpoint)" in the menu bar, the panels dimmed, and the Inspector showing the selected entity](../../assets/screenshots/scripting/debugger-editor-paused.png){ width="760" }
*Stopped at a breakpoint in a behaviour's `on_update`: the Inspector shows the values the game has at that moment.*

- The Play button becomes an amber **Continue**, and the menu bar says why the game is stopped. **Stop** works: it resumes the game and ends the play session, and the debugger's client is told the game ended.
- The panels are drawn, so you can look at the hierarchy, the inspector, the console and the other panels, but nothing can be changed: a layer over them takes the mouse and the keyboard, and the menus other than
  Debug are disabled. Continue and Stop are the way on.
- The Viewport shows the last frame the game drew (a game that stops before it drew any shows nothing yet), and does not react to the mouse.
- Window resizing and closing work. Closing the window while stopped stops the game and quits.

A game that is stopped while it starts (a breakpoint in its first script, with **Wait for the debugger on play**) shows a small window instead of the panels, with **Continue** and **Cancel**, because the editor has no session to show yet.

## VS Code

VS Code needs the Weft extension, which is in the engine's repository in `Tools/vscode-weft` (it is not on the marketplace). It adds the debug type `weft` and lets you set breakpoints in `.luau` files. It
needs Node.js only to make the package:

```sh
cd Tools/vscode-weft
npx @vscode/vsce package                        # writes weft-luau-0.1.0.vsix
code --install-extension weft-luau-0.1.0.vsix
```

Add a configuration to `.vscode/launch.json` in the game's folder:

```json
{
    "version": "0.2.0",
    "configurations": [
        {
            "type": "weft",
            "request": "launch",
            "name": "Run the game and debug it",
            "game": "${workspaceFolder}"
        },
        {
            "type": "weft",
            "request": "attach",
            "name": "Attach to a running game",
            "host": "127.0.0.1",
            "port": 4711
        }
    ]
}
```

`launch` starts `Weft.Runtime --game <folder> --debug-wait` for you (the program is the `weft.runtimePath` setting, `Weft.Runtime` on the PATH by default), attaches to it and stops it when the session ends.
`attach` connects to a game that listens already: one started with `--debug`, or the editor with **Listen for a debugger** on and the game playing. Set a breakpoint, pick the configuration and press F5.

![VS Code stopped at a breakpoint in a Luau script: the line is highlighted, Variables shows the locals including the expanded table order, and the Debug Console shows what the game printed](../../assets/screenshots/scripting/debugger-vscode.png){ width="800" }
*Stopped at the breakpoint on line 21 of the `Samples/Debugging` game: the locals, the stack and the game's output are in VS Code.*

`Samples/Debugging` is a small game to practise on. The extension's own page, `Tools/vscode-weft/README.md`, lists every setting of `launch`.

## Neovim

With [nvim-dap](https://github.com/mfussenegger/nvim-dap), a server adapter and a configuration for Luau files:

```lua
local dap = require("dap")
dap.adapters.weft = { type = "server", host = "127.0.0.1", port = 4711 }
dap.configurations.luau = {
    { type = "weft", request = "attach", name = "Attach to a Weft game" },
}
dap.configurations.lua = dap.configurations.luau
```

Start the game with `--debug` (or `--debug-wait`), open a script and run `:lua require("dap").continue()`.

## Zed and JetBrains

Both can attach to a debug adapter by TCP. Choose a generic "DAP" or "attach to a debug adapter by TCP" configuration with host `127.0.0.1`, the port you started the game with (4711 by default),
and the request `attach`. The names of the settings differ between versions of the editors; the protocol side is the standard one, nothing Weft-specific has to be sent.

## What you can do

- **Breakpoints** on a line of a script, with a **condition** (a Luau expression: it stops when it is true), a **hit condition** (`5` stops on the fifth hit and later ones, `== 5`, `> 5`, `>= 5`, `< 5`, `<= 5`, `% 5` for every fifth) or a **log message** that prints
  instead of stopping (`x is {x}`: what is in braces is evaluated). A line with no code moves its breakpoint to the next line that has some. A breakpoint in a script that is not loaded yet
  waits (the editor shows it as not verified) and is set when the script loads. Breakpoints survive [hot reload](../running/hot-reload.md).
- **Stepping**: step over, step into, step out, and pause (stops the game the next time a script runs code).
- **Stack and variables**: the stack (an engine function, such as `pcall`, shows as `[C] name` and cannot be stepped into), and for each frame its locals, its upvalues and the script's globals. Tables expand
  (arrays first, then the other keys) and long ones are paged. Engine objects (entities, components, anything the engine registered) expand to their properties. Vectors and rotations show as one line:
  `Vector3(1, 2, 3)`.
- **Evaluate**: the debug console, watches and hover run a Luau expression in the selected frame. The locals, upvalues and globals of the frame are visible, and an assignment to one changes it in the
  stopped game. A statement works in the console too (`counter = 0`). An evaluation that runs for more than three seconds is stopped.
- **Set a variable**: edit a local, an upvalue, a table field or a settable property of an engine object in the variables panel.
- **Errors**: *Uncaught errors* stops when a script fails in a place nothing catches (the error the engine would log), in the frame that failed and with the message, before the stack is unwound. *All errors*
  also stops on errors inside `pcall`, in the cases listed in the limits below.

The time limit that stops a script that runs too long does not count the time the game spends stopped.

## Limits

- A coroutine or a [task](tasks.md) has a stack of its own: the editor shows the frames of the one that stopped, not those of the code that started it. One thread, called "Luau", is reported.
- *All errors* only sees errors that happen in a task or a coroutine. A `pcall` in a behaviour's `on_update` or in a script's first run catches errors that this setting does not stop at. *Uncaught errors*
  always works.
- Stepping works by watching the lines of the loaded scripts while you step, so it is a little slower than running; the game goes back to full speed when you continue.
- A function marked `--!native` runs as ordinary Luau code while it holds a breakpoint.
- Code that already ran cannot stop: with `--debug` a script's startup code has run before an editor connects, so a breakpoint in it only stops the next time that code runs (after a hot reload, say). Use `--debug-wait` for startup code.
- The sources the editor shows are the files on disk. A script that only exists inside a [pack](../packages/packs.md) is sent to the editor as text (read-only).
- Evaluating an expression runs code: an expression with a side effect changes the game.
- In the editor, turning **Listen for a debugger** on while a game plays takes effect at the next Play (the scripts that already ran could not tell a debugger that attached later about themselves).
- In the editor, a stop that happens while the editor itself is running a script from a click (for example from the Viewport) cannot draw the editor again: the window only handles its events until you continue.

The C# side (how the server and the stopped loop work) is described in [the Luau debugger](../../engine/scripting/debugger.md).
