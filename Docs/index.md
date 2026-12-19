# Weft Engine

A free, open-source C# 3D engine made for crunching numbers: big worlds in double precision, a data-oriented ECS, SIMD, and the best libraries that exist for everything else.

Weft is a set of small `Weft.*` libraries, each with its own interop, on top of SDL3, Vulkan, Flecs, Luau, Jolt, OpenAL Soft, GameNetworkingSockets, Steamworks, Dear ImGui and RmlUi. The editor and dev builds run on CoreCLR;
shipped games are NativeAOT, so engine code never uses runtime reflection. The engine is C#; games and mods are written in Luau and data. It is licensed under the [Apache License 2.0](about/license.md).

!!! warning "Pre-alpha"
    APIs change without notice. The engine is developed on Linux with Vulkan; Windows is built and tested by CI, and the Metal backend for macOS has never run on a GPU. See [Help wanted](contributing/help-wanted.md).

    The editor is very bare-bones for now: it cannot import 3D models or other assets (it only places and re-imports files already in the game folder), and it has no materials and no animations (a game is [exported](manual/export/index.md) from the editor's Export dialog or the command line).

## Where to go

**Making a game with Weft**

- **New here?** Read the [Introduction](about/introduction.md), then [Getting started](getting-started/index.md): [build](getting-started/building.md) the engine and run a [sample](getting-started/samples/viewer.md).
- **Looking for a feature?** The [Manual](manual/index.md) is organised by what you do: the editor, scenes and prefabs, assets and import, scripting, graphics, physics, audio, UI, input, settings, networking and Steam, packages and mods, exporting.
- **Writing scripts or mods?** [Scripting](manual/scripting/scripting.md), [Packages and mods](manual/packages/packages.md) and the [Luau API](api/luau/index.md).

**Working on the engine**

- **Understanding it?** [Engine development](engine/index.md) starts with the [Architecture](engine/architecture.md): the libraries, the native code and how a game is hosted.
- **Using the libraries from C#?** [Using the engine from C#](engine/hosting/index.md) and the [C# API](api/csharp/index.md).
- **Want to help?** [Contributing](contributing/index.md) and [Help wanted](contributing/help-wanted.md).

The source is at [github.com/weftengine/weft](https://github.com/weftengine/weft).
