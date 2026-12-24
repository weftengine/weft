# Weft.Host and the session

What runs a game under `Weft.Runtime` and the editor, and how a session steps each of its systems. The command line, the loops and the Luau tests, from a game maker's side, are in [Running a game and testing scripts](../../manual/running/runtime.md).

## `Weft.Host`: what runs a game

`Source/Weft.Host` holds what the runtime and the editor share, so that both run a game the same way: `ScriptSession` (the world, the Luau VM, physics, audio, Steam, the UI, the model library and the hot
reloader, made from a script or a game folder), `WorldView` (the world drawn through its main camera), `FrameOverlay` (the game's UI and then the dev tools over the picture), `GameLibrary` (the script table
`game`) and, in `Weft.Host.Editing`, the editor's undo and redo: `EditHistory` and the commands it runs (`SetComponentCommand`, `AddComponentCommand`, `RemoveComponentCommand`, `CreateEntityCommand`,
`DestroyEntityCommand`, `ReparentCommand`, `RenameCommand`, `CompositeCommand`). `Weft.Runtime` is the command line and the three loops over them.

`EditHistory.Execute(command)` runs a command and records it; `Undo` and `Redo` take it back and do it again; the changes of one gesture (a drag of a slider, many small `SetComponentCommand`s on one
component) merge into one step until `Seal()` is called, which the editor does when the mouse is let go. Deleting and creating entities are undone through snapshots, so an entity comes back under the same
id and the selection and the other commands in the history still point at it. `ReparentCommand` keeps the entity where it is in the world (it rewrites its `Transform`) and refuses a parent that is the
entity itself or one of its descendants. A session registers the scene converter for `ModelRenderer.Model` (the model's path) and leaves physics bodies out of scenes.
`RenderTarget.Texture(image, bindlessIndex)` renders the world into an image that is left ready to be sampled, for the editor's viewport.

## Input

A game's scripts see the global `input`, an `InputActionRouter` whose map they fill with their actions (see [Input actions](../../manual/input/index.md)). The windowed loop feeds it from SDL events; `ScriptSession.Progress`
fires what time made due before the systems run, and `EndFrame` resets the mouse's motion. A headless run has no devices, and scripts can press inputs by hand.

## Physics

A game's scripts see the global `physics`, the simulation of the session's world (see [Physics](../../manual/physics/physics.md)). `ScriptSession.Progress` steps it before the world each frame, so that the systems and scripts of the frame
see the poses it wrote. It is disposed before the ECS world, which holds its observer.

## Navigation

The global `navigation` is the session's `NavigationSystem` (see [Navigation](../../manual/navigation/navigation.md) and [how it works](../navigation.md)). `ScriptSession.Progress` updates it after the physics step and before the world progresses, so that
the volumes are where their transforms say, a bake that finished is swapped in, and the agents' new `Transform`s are composed by the transform system in the same frame. A session that only edits (`runScripts` false) does not bake `BakeOnStart` volumes. It is disposed before the physics world and the ECS world.

## Audio

The global `audio` is the session's `AudioSystem` (see [Audio](../../manual/audio/index.md)). It plays on the sound device only in a real run: `--headless` and tests mix into nowhere (OpenAL Soft's loopback device, in the game's time). `ScriptSession.Progress` updates it after the
world has progressed, and it is disposed before the physics world and the ECS world.

## Steam

The global `steam` is the session's `SteamSystem` (see [Steam](../../manual/network/steam.md)), the base game's only. A real (windowed) game connects to Steam; `--headless`, `--run` scripts and tests get an inactive one. `ScriptSession.Progress`
updates it first, so that Steam's callbacks are signals before the systems and scripts of the frame run. `StartGame` also mounts `cloud://` and, with Steam running, `workshop://`.

## Network

The global `net` is the session's `NetSystem` (see [Network](../../manual/network/network.md)), the base game's only. It is made for every session and opens no socket until a script listens or connects. `ScriptSession.Progress` updates it after Steam's callbacks
and before the input, and it is disposed before Steam.

The global `replication` is the session's `ReplicationSystem` (see [Replication](../../manual/network/replication.md), and [how it works](../network-replication.md)), made next to `net` and owning its connections. `ScriptSession.Progress` calls its
`Receive` right after `net`'s update and before the world, and its `Send` at the end of the frame; it is disposed before `net`. The editor's Play as server hosts with `GameStart.HostPort` and starts one `Weft.Runtime` process per client (`NetworkPlay.cs`): a client is a whole program because RmlUi has one state per process. `GameStart.DedicatedServer` (the runtime's `--server`) sets `GameLibrary.DedicatedServer`, which scripts read as `game.is_dedicated_server()`.

## Tests

`Tests/Weft.Runtime.Tests` (the command line and each command, with their exit codes, `--dump`, and the fixture game run from a folder and from a pack) and, in `Tests/Weft.Scripting.Tests`, the runner itself: discovery order,
the report, a file that does not compile, errors outside a case, filters, files that share nothing, and a loop stopped by the time budget.
