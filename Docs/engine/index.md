# Engine development

For people who work on Weft itself, or use its C# libraries directly. Games and mods are made with the [Manual](../manual/index.md): Luau, data and the editor. Here is how the engine is built, how it talks to native code, and how a program of your own drives it from C#.

Start with the [Architecture](architecture.md): the libraries, how they depend on each other, and where the native code lives.

## Foundations

- [Core](core/core.md): logging, arenas, native collections and the job system.
- [Interop](core/interop.md): loading native libraries, UTF-8 and `CBool`.
- [Math and the double-precision world](core/math.md): why positions are `double`, `Double3`, `Trs`, transforms in the ECS.
- [Reflection](core/reflection.md): the registry of classes, properties, methods, signals and components that a source generator writes.
- [ECS](core/ecs.md): the Flecs world, components, queries, systems, snapshots and scenes.
- [Profiling, SIMD and the shipped instruction set](core/profiling.md).
- [Versions](core/versions.md): where the engine's version is written and what is derived from it.

## Native code

- [Native bindings](native/bindings.md): the generator, and how the raw bindings are checked.
- [Native libraries](native/native-libraries.md): each library the engine links, how it is bound and what we added.

## Platform, content and graphics

- [Platform](platform.md): windows and events over SDL3, file dialogs, dropped files.
- [Content loading](content/loading.md): the virtual file system, the glTF and texture readers.
- [Graphics](graphics/graphics.md): the portable GPU API, the Vulkan backend, the bindless heap, shaders and the frame loop; [Rendering](graphics/rendering.md): the render graph and Forward+; [Metal](graphics/metal.md).
- [Audio](audio.md): the auxiliary sends and effect slots, and how a voice's gain is computed.
- [Dev tools](devtools.md): Dear ImGui on SDL3 and Vulkan, docking, ImPlot, ImGuizmo and imnodes.

## Using the engine from C\#

[Hosting](hosting/index.md) is what each Manual page leaves out: running a session with `Weft.Host`, scenes and prefabs, the asset database, input, settings, tasks and tweens, diagnostics, packing and exporting, and editor extensions, all from C#.

## Contributing

[Contributing](../contributing/index.md) has the rules, [Help wanted](../contributing/help-wanted.md), [Continuous integration](../contributing/continuous-integration.md), [Releases](../contributing/releases.md) and [Writing docs](../contributing/writing-docs.md).
