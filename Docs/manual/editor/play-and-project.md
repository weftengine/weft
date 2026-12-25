# Play, diagnostics, and project

## Play controls

![The buttons at the top: Play, the ... menu for playing with clients, Pause, Step and Stop](../../assets/screenshots/editor/play-controls.png){ width="200" }

Press **Play** (**F5**) to run the scene in the Viewport using the scene's main **Camera**. **Pause** and **Step** advance one frame at a time; **Stop** restores the scene to its pre-play state (edits made during Play are discarded).

![The editor while a game plays: the Viewport shows the game through its camera and the Inspector shows live values that cannot be edited](../../assets/screenshots/getting-started/first-game-play.png){ width="900" }

The **...** button beside Play starts the game as a server with up to three clients, each in a window of its own, with the lag and loss you choose: see [Play in the editor with clients](../network/replication.md#play-in-the-editor-with-clients).

## Bottom dock panels

- **Console**: timestamped engine and script logs, filtered by severity.

![The Console: log lines with the time, the source in brackets and a level filter](../../assets/screenshots/editor/console.png){ width="760" }

- **Profiler**: active GPU adapter, FPS, and frame-time plot.

![The Profiler: the graphics adapter, the frame rate and the frame time plotted](../../assets/screenshots/editor/profiler.png){ width="760" }

- **Render graph**: visual node graph of every render pass and resource dependency from the last frame.

![The Render graph: a node for every pass of the last frame, with links for the resources they pass on](../../assets/screenshots/editor/render-graph.png){ width="760" }

![The Render graph with the shadow cascade passes of a sun](../../assets/screenshots/editor/render-graph-sun.png){ width="760" }

## Engine objects

Open **Debug > Engine objects** to inspect live engine singletons (`World`, `PhysicsWorld`, `AudioSystem`, etc.) and their properties.

To stop a script at a breakpoint while the scene plays, turn on **Debug > Luau debugger > Listen for a debugger** and attach a code editor: see [Debugging scripts](../scripting/debugging.md#in-the-editor).

![The Engine objects window: an object chosen in a list, its undo and redo, and its properties](../../assets/screenshots/editor/engine-objects.png){ width="482" }

## Project settings

Open **Project > Settings...** to edit `game.wgam` (name, organization, version, entry scene, window size, icon, Steam App ID, texture max size). See [Game manifest](../packages/game-manifest.md).

![The Project settings window: Game (name, organization, version, description), Engine, Names of an export, Steam, and Start and icon with the entry scene](../../assets/screenshots/packages/project-settings.png){ width="635" }

![The lower part of the window: the entry scene, the icon, the window's size and flags, the texture max size, and Apply, Revert and Reload](../../assets/screenshots/packages/project-settings-bottom.png){ width="635" }

## Exporting a game

Open **Project > Export...**, choose an output folder, target platform (`linux-x64`, `win-x64`, `osx-arm64`, `osx-x64`), and optionally **Cooked**, then click **Export**. A [downloaded](../../getting-started/download.md) editor exports for its own system at once; in a checkout of the engine run `./build.sh aot` first. See [Exporting a game](../export/index.md).

![The Export dialog: Platform, output folder, Cooked, the runtime folder, the state of the pack key and Export](../../assets/screenshots/export/export-dialog.png){ width="520" }

![The Export dialog once the export is done: Exported mygame for linux-x64, 41 files, 74.0 MiB, in 1.4 s, with Open folder, Copy log, Export again and Close, and the log](../../assets/screenshots/export/export-dialog-done.png){ width="520" }

## Current limitations

- No timeline/sequencer or visual logic graph (game logic is written in Luau).
- No built-in terrain or particle editors.
