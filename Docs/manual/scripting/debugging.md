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
responding and its close button still works), but it shows the last frame the game drew.

## VS Code

Install the Weft extension (`weft-luau`) and add a configuration to `.vscode/launch.json` in the game's folder:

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

`launch` starts `Weft.Runtime --game <folder> --debug-wait` for you and attaches to it. `attach` connects to a game that was started with `--debug`. Without the extension (it comes with the next
release) VS Code has no way to speak to the game: it only attaches to debuggers it has a debug type for. Use one of the editors below, or start the game with `--debug` and wait for the extension.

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

The C# side (how the server and the stopped loop work) is described in [the Luau debugger](../../engine/scripting/debugger.md).
