# Weft Engine

A free, open-source C# 3D engine made for crunching numbers: double-precision worlds, a data-oriented ECS, SIMD, and native libraries for everything else.

Weft is a set of small `Weft.*` libraries on top of SDL3, Vulkan, Flecs, Luau, Jolt, OpenAL Soft, GameNetworkingSockets, Steamworks, Dear ImGui, and RmlUi. The editor and dev builds run on CoreCLR; shipped games are NativeAOT with no runtime reflection. Games and mods are written in Luau and XML data. Licensed under [Apache-2.0](about/license.md).

!!! warning "Pre-alpha"
    APIs change without notice. Developed on Linux with Vulkan; Windows is built and tested in CI, and the macOS Metal backend is untested on a GPU. See [Help wanted](contributing/help-wanted.md).

## Where to go

**Making a game**

- **New here?** Read the [Introduction](about/introduction.md), [build](getting-started/building.md) the engine, and follow [Your first game](getting-started/first-game.md).
- **Manual:** [Editor](manual/editor/index.md), [Scenes & prefabs](manual/scenes/scenes.md), [Assets](manual/assets/paths-and-files.md), [Scripting](manual/scripting/scripting.md), [Graphics](manual/graphics/index.md), [Physics](manual/physics/physics.md), [Audio](manual/audio/index.md), [UI](manual/ui/index.md), [Exporting](manual/export/index.md).
- **Luau reference:** [Luau API](api/luau/index.md).

**Working on the engine**

- **Architecture:** [Engine development](engine/index.md) and [Architecture](engine/architecture.md).
- **C\# hosting:** [Using the engine from C\#](engine/hosting/index.md) and [C\# API](api/csharp/index.md).
- **Contributing:** [Contributing](contributing/index.md) and [Help wanted](contributing/help-wanted.md).

Source: [github.com/weftengine/weft](https://github.com/weftengine/weft).
