# Play, diagnostics, and project

## Play controls

![The buttons in the middle of the toolbar: Play with its arrow, Pause, Step and Stop](../../assets/screenshots/editor/play-controls.png){ width="200" }

Press **Play** (**F5**) to run the scene in the Viewport using the scene's main **Camera**. **Pause** and **Step** advance one frame at a time; **Stop** restores the scene to its pre-play state (edits made during Play are discarded).

![The editor while a game plays: the Viewport shows the game through its camera and the Inspector shows live values that cannot be edited](../../assets/screenshots/getting-started/first-game-play.png){ width="900" }

The arrow beside Play starts the game as a server with up to three clients, each in a window of its own, with the lag and loss you choose: see [Play in the editor with clients](../network/replication.md#play-in-the-editor-with-clients).

## Unsaved work

While something is not saved, the editor keeps a copy of it every 2 minutes, and always before Play starts. Change the interval, or turn the copies off with `0`, in **Edit > Settings**, page **Interface**, **Keep a copy every**. The preferences file has it as `editor.autosave.minutes` (`0` to `60`).

The copies are in the editor's own folder, never in the game's, and do not count as saving. They cover the scene, the prefabs open with changes and the graphs open with changes. Terrain sculpting and painting, and the project settings, are not covered: save those yourself. A copy is removed when its document is saved or closed with **Do not save**, and for the scene and prefabs also when you undo back to what was saved. Quitting the editor or opening another project leaves no copies of what you were asked about.

When the editor or the computer stops without the project being closed, opening it again lists what was kept, with the time of each copy and a note when the file on disk is newer:

- **Recover** opens the copies as unsaved changes. The files of the game change only when you save.
- **Discard** deletes them.
- **Not now** asks again the next time.

A copy that cannot be opened is reported and kept. So is a second copy of a document, from another run: it is offered the next time.

## Panels at the bottom

- **Console**: the messages of the engine and the game. The buttons with a count show or hide the errors, the warnings and the rest; the message that is selected is written in full under the list. While the game plays, the line at the bottom runs Luau in it.

![The Console: messages with their time and source, the buttons that count them and a filter](../../assets/screenshots/editor/console.png){ width="760" }

- **Profiler**: the graphics adapter, the frame rate, the time of each frame and what each pass costs the GPU.

![The Profiler: the graphics adapter, the frame rate and the frame time plotted](../../assets/screenshots/editor/profiler.png){ width="760" }

- **Render graph**: every pass of the last frame and the images it hands to the next ones. **Arrange** puts the passes back in order, **Map** draws a small map of them all.

![The Render graph: a node for every pass of the last frame, with links for the images they pass on](../../assets/screenshots/editor/render-graph.png){ width="760" }

## Engine objects

Open **Debug > Engine objects** to inspect live engine singletons (`World`, `PhysicsWorld`, `AudioSystem`, etc.) and their properties.

To stop a script at a breakpoint while the scene plays, turn on **Debug > Luau debugger > Listen for a debugger** and attach a code editor: see [Debugging scripts](../scripting/debugging.md#in-the-editor).

![The Engine objects window: an object chosen in a list, its undo and redo, and its properties](../../assets/screenshots/editor/engine-objects.png){ width="482" }

## Project settings

Open **Project > Settings...** (or the gear in the toolbar) to edit `game.wgam` (name, organization, version, entry scene, window size, icon, Steam App ID, texture max size). See [Game manifest](../packages/game-manifest.md).

They are pages of the [Settings window](index.md#settings): **Game**, **Start and window**, **Export** and **Import**. **Apply** writes the file, **Revert** takes back what you changed.

![The Settings window with the page Game: name, organization, version, description, and the engine it needs](../../assets/screenshots/packages/project-settings.png){ width="760" }

![The page Start and window: the entry scene, the icon, and the window's size and flags](../../assets/screenshots/packages/project-settings-bottom.png){ width="760" }

## Exporting a game

Open **Project > Export...**, choose an output folder, target platform (`linux-x64`, `win-x64`, `osx-arm64`, `osx-x64`), and optionally **Cooked**, then click **Export**. A [downloaded](../../getting-started/download.md) editor exports for its own system at once; in a checkout of the engine run `./build.sh aot` first. See [Exporting a game](../export/index.md).

![The Export dialog: Platform, output folder, Cooked, the runtime folder, the state of the pack key and Export](../../assets/screenshots/export/export-dialog.png){ width="520" }

![The Export dialog once the export is done: Exported My Game for linux-x64, 41 files, 74.0 MiB, in 1.4 s, with Open folder, Copy log, Export again and Close, and the log](../../assets/screenshots/export/export-dialog-done.png){ width="520" }

## Current limitations

- No timeline/sequencer or visual logic graph (game logic is written in Luau).
- Particle effects (`.wfx`) are written as text; the Viewport plays them while you edit.
