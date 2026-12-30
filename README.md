<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="Docs/assets/brand/weft-mark-dark.svg">
    <img src="Docs/assets/brand/weft-mark-light.svg" alt="The Weft mark" width="160">
  </picture>
</p>

<h1 align="center">Weft Engine</h1>

[![CI](https://github.com/weftengine/weft/actions/workflows/runner.yml/badge.svg)](https://github.com/weftengine/weft/actions/workflows/runner.yml)
[![License: Apache-2.0](https://img.shields.io/badge/license-Apache--2.0-blue.svg)](LICENSE)

**A free, open-source C# 3D engine made for crunching numbers.**

Weft is a set of small `Weft.*` libraries on top of SDL3, Vulkan, Flecs, Luau, Jolt, OpenAL Soft, GameNetworkingSockets, Dear ImGui, and RmlUi. Built for simulations with large worlds and heavy per-frame arithmetic. The editor and dev builds run on CoreCLR; shipped games compile with NativeAOT. Games and mods are written in Luau and XML data; UI pages may also run JavaScript.

> **Pre-alpha.** APIs change without notice. Developed on Linux with Vulkan; Windows is built and tested in CI; Metal (macOS) compiles but is untested on a GPU. [Help wanted](#help-wanted).

## Why

- **Numbers first.** World positions are `double`; GPU data is `float`. Uses Flecs ECS, SIMD, and unmanaged memory with zero-allocation hot paths.
- **Focused native bindings.** Thin, fast interop with bindings generated from C headers and verified against clang struct layouts.
- **Small libraries.** One `Weft.*` project per concern—take only what you need.
- **AOT by default.** No runtime reflection or `Reflection.Emit`; a Roslyn source generator builds the registry for scripting, serialization, and inspectors.
- **Luau for games and mods.** Sandboxed, hot-reloadable scripts with per-owner memory and time limits.
- **Own your stack.** Apache-2.0, no royalties, no logo screen, and every dependency is redistributable.

**Not in scope:** general-purpose Unity/Unreal/Godot replacement, consoles/mobile/web, C# game scripting, visual logic scripting, or feature toggles.

## What's in the box

| Library | Purpose |
| --- | --- |
| `Weft.Core` | Logging, arenas, native collections, job system, `double` math, debug drawing |
| `Weft.Interop` | Native library loading, UTF-8, function pointers |
| `Weft.Native.*` | Generated raw bindings (`Tools/Weft.Build`, never hand-edited) |
| `Weft.Reflection` | Source-generated registry of classes, properties, methods, signals, enums, components |
| `Weft.Ecs` | Flecs world, reflected components, systems, hierarchy, scenes |
| `Weft.Scripting` | Luau VM, sandboxing, limits, `.d.luau` and API doc generation |
| `Weft.Platform`, `Weft.Input` | SDL3 windows/events; input actions, rebinding, gamepads |
| `Weft.Graphics` | Portable GPU API (Vulkan complete, Metal untested), Slang shaders, bindless resources |
| `Weft.Rendering` | Render graph, Forward+ lighting, glTF, FBX, OBJ and COLLADA models, culling |
| `Weft.Content` | VFS, XML definitions/schemas, packages/mods, packs, asset import, hot reload |
| `Weft.Export` | Standalone game export, platform runtimes, encrypted packs |
| `Weft.Physics` | Jolt double-precision physics, vehicles, hitches, character controller |
| `Weft.Audio`, `Weft.Network`, `Weft.Steam` | OpenAL Soft, GameNetworkingSockets, Steamworks |
| `Weft.UI`, `Weft.DevTools` | RmlUi with Luau and page JavaScript; Dear ImGui dev tools |
| `Weft.Host`, `Weft.Runtime`, `Weft.Editor` | Game session/world host, standalone runtime, ImGui editor with play-in-editor |

### Built on

| | | |
| --- | --- | --- |
| [SDL](https://libsdl.org) 3.4 (Zlib) | [Vulkan](https://www.vulkan.org) 1.3, [VMA](https://github.com/GPUOpen-LibrariesAndSDKs/VulkanMemoryAllocator) 3.5 | [Slang](https://shader-slang.org) 2026.19 |
| [Flecs](https://github.com/SanderMertens/flecs) 4.1 | [Luau](https://luau.org) 0.745 | [Jolt Physics](https://github.com/jrouwe/JoltPhysics) 5.6 |
| [OpenAL Soft](https://github.com/kcat/openal-soft) 1.25 (LGPL) | [GameNetworkingSockets](https://github.com/ValveSoftware/GameNetworkingSockets) 1.6 | [Steamworks](https://partner.steamgames.com) 1.65 |
| [Dear ImGui](https://github.com/ocornut/imgui), ImGuizmo, ImPlot, imnodes | [RmlUi](https://github.com/mikke89/RmlUi) 6.3 | [FreeType](https://freetype.org) 2.15 |
| [meshoptimizer](https://github.com/zeux/meshoptimizer) 1.3, [cgltf](https://github.com/jkuhlmann/cgltf) 1.15, [ufbx](https://github.com/ufbx/ufbx) 0.25, [OpenEXR](https://openexr.com) 3.5 | [KTX](https://github.com/KhronosGroup/KTX-Software) 4.4, [zstd](https://github.com/facebook/zstd) 1.5 | stb, dr_libs |

See `ThirdParty/README.md` for build details and [`Legal/THIRD_PARTY_NOTICES.md`](Legal/THIRD_PARTY_NOTICES.md) for attribution requirements.

## Getting started

**Download** the editor and the runtime for Linux, Windows or macOS from the [releases page](https://github.com/weftengine/weft/releases), unpack and start `editor/Weft.Editor` (no .NET needed; [Download](Docs/getting-started/download.md)).

**Or build it from source.** You need: .NET 10 SDK, Git LFS, CMake, Ninja, a Vulkan 1.3 GPU, and `clang` (only for regenerating bindings).

```sh
git lfs install
git clone https://github.com/weftengine/weft
cd weft
./build.sh native              # Flecs, Luau, Jolt, ... into Bin/native
./build.sh test                # build and run tests
dotnet run --project Samples/Viewer
```

- **Editor:** `dotnet run --project Source/Weft.Editor -- Samples/Mods/game`
- **NativeAOT runtime:** `./build.sh aot` then `Bin/publish/runtime/Weft.Runtime --game Samples/Mods/game`
- On Windows, use `build.ps1`. See [Building](Docs/getting-started/building.md).

## Documentation

The Manual, Engine development guides, and generated Luau/C# API references are at **[weftengine.github.io/docs](https://weftengine.github.io/docs/)** (source in [`Docs/`](Docs)).

## Help wanted

See [`Docs/contributing/help-wanted.md`](Docs/contributing/help-wanted.md) or open a [discussion](https://github.com/weftengine/weft/discussions):

- **macOS graphics programmer:** run and fix the Metal backend on real Apple silicon/Intel hardware.
- **Windows testers:** run tests, editor, and samples on AMD/NVIDIA/Intel/Arm hardware.
- **Reviewers:** `unsafe`/interop code, native shims, public APIs, and documentation.
- **Contributors:** rendering, editor panels, tools, samples, Luau API, benchmarks.

## AI-assisted development

Parts of Weft are written with the help of AI, under my review. I direct the project, test the results and take responsibility for every release.

Bug reports and code reviews are always welcome. Contributors can use AI too: see [the guidelines](CONTRIBUTING.md#ai-assisted-contributions).

## Contributing

Read [CONTRIBUTING.md](CONTRIBUTING.md) (scope, conventions, DCO sign-off, AI guidelines), follow the [Code of Conduct](CODE_OF_CONDUCT.md), and report vulnerabilities privately via [SECURITY.md](SECURITY.md).

## License

[Apache License 2.0](LICENSE). Third-party notices are in [`Legal/THIRD_PARTY_NOTICES.md`](Legal/THIRD_PARTY_NOTICES.md).
