# Engine development

For engine maintainers and C# users. For game makers using the editor, Luau, and XML data, see the [Manual](../manual/index.md).

Start with [Architecture](architecture.md) for library layout, dependencies, and native code.

## Foundations and native code

- **Core:** [Core](core/core.md), [Interop](core/interop.md), [Math](core/math.md), [Reflection](core/reflection.md), [ECS](core/ecs.md), [Profiling and SIMD](core/profiling.md), [Tracy](core/tracy.md), [Versions](core/versions.md).
- **Native:** [Native bindings](native/bindings.md) and [Native libraries](native/native-libraries.md).

## Subsystems

- **Platform, audio, navigation, terrain, network, UI:** [Platform](platform.md), [Audio](audio.md), [Navigation](navigation.md), [Terrain](terrain.md), [Replication on the wire](network-replication.md), [Dev tools](devtools.md), [Luau debugger](scripting/debugger.md), [JavaScript in UI pages](ui-javascript.md).
- **Content:** [Content loading](content/loading.md), [Import pipeline](content/import-pipeline.md), [Binary formats](content/binary-formats.md).
- **Graphics:** [Graphics API](graphics/graphics.md), [Rendering](graphics/rendering.md), [BSDF](graphics/bsdf.md), [Texture streaming](graphics/texture-streaming.md), [Model streaming](graphics/model-streaming.md), [Cluster LOD](graphics/cluster-lod.md), [Ray tracing](graphics/ray-tracing.md), [Global illumination](graphics/gi.md), [Particles](graphics/particles.md), [Path tracer](graphics/path-tracer.md), [Metal](graphics/metal.md).

## Using the engine from C\#

[Hosting](hosting/index.md) covers driving Weft from C# (`Weft.Host`, scenes/prefabs, physics components, asset database, scheduler, behaviours, input, settings, diagnostics, content/export, and editor extensions).

## Contributing

See [Contributing](../contributing/index.md), [Help wanted](../contributing/help-wanted.md), [CI](../contributing/continuous-integration.md), [Releases](../contributing/releases.md), [Writing docs](../contributing/writing-docs.md), and [Editor icons](../contributing/icons.md).
