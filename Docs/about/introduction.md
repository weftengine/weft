# Introduction

## What Weft is

Weft is an engine for games that crunch numbers: simulations with large worlds, many entities, and heavy per-frame arithmetic.

- **Numbers first.** World positions are `double`; GPU data is `float`. The ECS is [Flecs](https://github.com/SanderMertens/flecs), and hot paths use unmanaged memory, `unsafe` code, and SIMD without allocating.
- **Focused native libraries.** SDL3 (windowing/input), Vulkan 1.3 + VMA + Slang (graphics), Jolt (physics), Luau (scripting), OpenAL Soft (audio), GameNetworkingSockets (networking), Dear ImGui (dev tools/editor), and RmlUi (game UI).
- **Small `Weft.*` libraries.** Each concern is a separate project with its own generated, test-verified bindings (`Weft.Native.*`).
- **AOT by default.** Shipped games compile with NativeAOT—no JIT, no runtime reflection, and a Roslyn source generator for the type registry.
- **Luau for games and mods.** Game logic and mods run in sandboxed, hot-reloadable Luau VMs with per-owner memory and time limits. JavaScript runs only inside UI pages.
- **Redistributable & Apache-2.0.** Every dependency is redistributable, so a clone builds and runs with nothing extra to download. No royalties or splash-screen requirements.

## What Weft is not

- Not a general-purpose replacement for Unity, Unreal, or Godot.
- Desktop only (Windows, Linux, macOS). No console, mobile, or web targets.
- Games and mods use Luau and XML data, not C#. JavaScript runs only inside UI pages.
- No feature toggles: everything is always compiled.

## Status

Pre-alpha: core libraries are tested, but APIs evolve. Maintained on Linux/Vulkan; Windows is tested in CI; Metal 3 (macOS) compiles but is untested on hardware; Direct3D 12 is not planned. The editor supports scene editing, drag-and-drop asset import, materials, visual shaders, animation graphs, play-in-editor, and game export. See [Help wanted](../contributing/help-wanted.md).

## Libraries

| Library | Purpose |
| --- | --- |
| `Weft.Core` | Logging, arenas, native collections, job system, `double` math, debug drawing |
| `Weft.Interop` | Native library loading, UTF-8, function pointers |
| `Weft.Reflection` | Source-generated registry of classes, properties, methods, signals, enums, components |
| `Weft.Ecs` | Flecs world, reflected components, systems, hierarchy, scenes |
| `Weft.Scripting` | Luau VM, sandboxing, limits, `.d.luau` generation |
| `Weft.Platform`, `Weft.Input` | SDL3 windows/events; input actions, rebinding, gamepads |
| `Weft.Graphics` | Portable GPU API (Vulkan complete, Metal untested), Slang shaders, bindless resources |
| `Weft.Rendering` | Render graph, Forward+ lighting, glTF, FBX, OBJ and COLLADA models, culling |
| `Weft.Content` | VFS, XML definitions/schemas, packages/mods, packs, asset import, hot reload |
| `Weft.Export` | Standalone game export, platform runtimes, encrypted packs |
| `Weft.Physics` | Jolt double-precision physics, vehicles, hitches, character controller |
| `Weft.Audio`, `Weft.Network`, `Weft.Steam` | OpenAL Soft, GameNetworkingSockets, Steamworks |
| `Weft.UI`, `Weft.DevTools` | RmlUi with Luau and page JavaScript; Dear ImGui dev tools |
| `Weft.Host`, `Weft.Runtime`, `Weft.Editor` | Game session/world host, standalone runtime, ImGui editor |
