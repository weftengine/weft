# Weft for VS Code

Debugs the Luau scripts of a Weft game in VS Code: breakpoints (with conditions, hit counts and log points), stepping, the stack, variables, watches and the debug console. It adds the debug type `weft`, the language `luau` for
`.luau` files (so that breakpoints can be set in them, with a little syntax coloring) and nothing else. The game has the debugger inside it ([Debugging scripts](../../Docs/manual/scripting/debugging.md)); the extension
starts the game when you ask it to, waits until the game says its debugger is listening and connects.

## Install it from this folder

VS Code needs no build for it: the extension is `package.json` and `extension.js`, and uses no npm packages.

- To try it without installing, run `code --extensionDevelopmentPath=<path to Tools/vscode-weft> <the game's folder>`, or open this folder in VS Code and press F5.
- To install it, make a package (needs Node.js) and install that: `npx @vscode/vsce package` in this folder writes `weft-luau-0.1.0.vsix`, and `code --install-extension weft-luau-0.1.0.vsix` installs it
  (or Extensions > ... > Install from VSIX). Copying or linking the folder into the extensions folder does not work: VS Code only loads extensions it has installed itself.

## Use it

Open the game's folder (the one with `game.wgam`) in VS Code and add `.vscode/launch.json`:

```json
{
    "version": "0.2.0",
    "configurations": [
        { "type": "weft", "request": "launch", "name": "Run the game and debug it", "game": "${workspaceFolder}" },
        { "type": "weft", "request": "attach", "name": "Attach to a running game", "host": "127.0.0.1", "port": 4711 }
    ]
}
```

Set a breakpoint in a script, choose a configuration in Run and Debug, and press F5.

| Setting of `launch` | What it is |
| --- | --- |
| `game` | The game's folder (`${workspaceFolder}` by default). |
| `port` | The port of the debugger, 4711 by default. |
| `runtime` | The `Weft.Runtime` program. Empty: the `weft.runtimePath` setting, which is `Weft.Runtime` (found on the PATH) unless you change it. |
| `wait` | Start the scripts only once VS Code has set its breakpoints (`--debug-wait`, on by default), so that code that runs at startup stops at its breakpoints. |
| `user` | The folder of the player's files (`--user`). |
| `args` | More arguments for `Weft.Runtime`. |
| `cwd` | The folder the runtime starts in (the game's folder by default). |

`attach` connects to a game that is already running with its debugger on: `Weft.Runtime --game <folder> --debug`, or the editor with Debug > Luau debugger > Listen for a debugger turned on and the game playing. The debugger only
listens on 127.0.0.1; to debug a game on another computer forward the port over SSH (`ssh -L 4711:127.0.0.1:4711 <computer>`).

## Licence

Apache-2.0, like the engine.
