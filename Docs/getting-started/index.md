# Getting started

Weft does not ship installers yet: you build it from source, then make a game folder and open it in the editor.

1. **Build it.** [Building](building.md) lists the requirements (the .NET SDK, CMake, Git LFS) and the commands.
2. **Run a sample.** The [Viewer](samples/viewer.md) shows the renderer, [Scripting](samples/scripting.md) and [UI](samples/ui.md) show a game written in Luau, and [Mods](samples/mods.md) shows packages.
3. **Make your first game.** [Your first game](first-game.md) is a tutorial with a picture for each step: a folder, three models, a light, a camera, a material, a script, Play and an export.
4. **Open a game folder in the editor.** `dotnet run --project Source/Weft.Editor -- <game folder>`; [The editor](../manual/editor/editor.md) describes the panels, and [Scenes](../manual/scenes/scenes.md) and [Prefabs](../manual/scenes/prefabs.md) the files it makes.
5. **Write scripts.** [Scripting](../manual/scripting/scripting.md) is the Luau side; the [Luau API](../api/luau/index.md) lists every class and library.
6. **Run it.** `Weft.Runtime --game <folder>` (see [Running a game](../manual/running/runtime.md)) runs a game folder, and `--watch` reloads what changes.
7. **Ship it.** [Exporting a game](../manual/export/index.md) makes a folder that runs on its own for Windows, Linux or macOS.

The [Manual](../manual/index.md) has a page for each feature. If you want to work on the engine itself, read [Engine development](../engine/index.md).
