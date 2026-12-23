# Manual

For making a game with Weft. You work in the [editor](editor/index.md), write scripts and mods in Luau and data files (XML), and [export](export/index.md) the game as a folder that runs on its own. The engine itself is C#: how it is built, and how to use its libraries from C#, is in [Engine development](../engine/index.md).

New here? Start with [Getting started](../getting-started/index.md).

## The editor

- [The editor](editor/index.md): overview, [viewport](editor/viewport.md), [hierarchy and inspector](editor/hierarchy-and-inspector.md), [assets](editor/assets-panel.md), [materials and graphs](editor/graphs.md), [play and project settings](editor/play-and-project.md).

## Scenes and prefabs

- [Scenes](scenes/scenes.md): the scene file, prefab instances and patching a scene.
- [Prefabs](scenes/prefabs.md): reusable entity trees, overrides, nested prefabs.

## Assets and import

- [Paths and file names](assets/paths-and-files.md): `res://`, `user://`, `mod://` and what the extensions mean.
- [Asset import](assets/import.md): models, textures, sounds and shaders, and when something is imported again.
- [Asset identity](assets/assets.md): paths and UIDs, and moving files without breaking references.
- [File formats](assets/formats.md): the reference for each format.
- [Definitions and schemas](assets/defs.md), [Localization](assets/localization.md) and [Save games](assets/saves.md).

## Scripting (Luau)

- [Scripting](scripting/scripting.md): the VM, the sandbox, `require`, engine objects, the ECS from scripts.
- [Vectors, rotations and positions](scripting/math.md), [Tasks and game time](scripting/tasks.md) and [Tweens](scripting/tweens.md).
- The [Luau API reference](../api/luau/index.md) lists every class and library.

## Running and debugging

- [Running a game and testing scripts](running/runtime.md), [Hot reload](running/hot-reload.md), [Dev tools](running/devtools.md) and [Logs and crash reports](running/crashes.md).

## Graphics

- [Graphics](graphics/index.md): models, lights and cameras, materials, custom and visual shaders, animation, shadows, sky and image-based lighting, exposure and tone mapping, post-processing, debug drawing.

## Physics, audio, UI and input

- [Physics](physics/physics.md) and [Vehicles and hitches](physics/vehicles.md).
- [Navigation](navigation/navigation.md): navigation meshes baked from the physics world, and path queries.
- [Audio](audio/index.md) and [Sound events](audio/sound-events.md).
- [User interface](ui/index.md): RmlUi documents with Luau.
- [Input actions](input/index.md) and [Settings](settings/index.md).

## Networking and Steam

- [Network](network/network.md), [Replication](network/replication.md) and [Steam](network/steam.md).

## Packages and mods

- [Packages and mods](packages/packages.md), [The game manifest](packages/game-manifest.md) and [Packs](packages/packs.md).

## Exporting a game

- [Exporting a game](export/index.md): Windows, Linux and macOS, the pack key, testing an export.
