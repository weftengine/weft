# Debugging

A game of a few lines of script to practise the Luau debugger on (the manual's [Debugging scripts](../../Docs/manual/scripting/debugging.md)). A bakery fills an order every half second; `game/packages/bakery/main.luau`
has a line to stop at, where `order`, `total` and the table of prices can be looked at.

```sh
dotnet build Source/Weft.Runtime
dotnet Bin/Weft.Runtime/Debug/net10.0/Weft.Runtime.dll --game Samples/Debugging/game --debug-wait     # waits for the debugger, then runs
```

In VS Code with the extension of [Tools/vscode-weft](../../Tools/vscode-weft/README.md): open `Samples/Debugging/game` as the folder, add this to `.vscode/launch.json` (that folder is ignored by git),
set a breakpoint in `main.luau` and press F5. `weft.runtimePath` has to name the runtime you built (or have `Weft.Runtime` on the PATH).

```json
{ "version": "0.2.0", "configurations": [ { "type": "weft", "request": "launch", "name": "Run the game and debug it", "game": "${workspaceFolder}" } ] }
```

In the editor: `dotnet run --project Source/Weft.Editor -- Samples/Debugging/game`, turn on Debug > Luau debugger > Listen for a debugger, press Play, and attach (`"request": "attach"`).

A sample: run it by hand; CI does not run it.
