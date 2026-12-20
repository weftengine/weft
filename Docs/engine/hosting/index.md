# Using the engine from C\#

The [Manual](../../manual/index.md) shows each feature from Luau and the editor, which is how a game uses the engine. These pages are the C# side of the same features: what a program of your own (or the engine's host) calls.

| Page | What it covers |
| --- | --- |
| [Weft.Host and the session](runtime.md) | what runs a game: `ScriptSession`, `WorldView`, the undo history, and how the session steps each system |
| [Scenes and prefabs](scenes-and-prefabs.md) | `SaveScene`, `LoadScene`, `Instantiate`, `SavePrefabFile` and the prefab library |
| [Physics components](physics-components.md) | `Rigidbody` and `Collider`, `PhysicsSync`, `IPhysicsAssets` and how a body is made from them |
| [The asset database](assets.md) | `AssetDatabase`, `AssetRef` and resolving paths and UIDs |
| [Tasks and tweens](scheduler.md) | driving the Luau scheduler from a host: `AdvanceTime`, `RunDeferred`, curves |
| [Input actions](input.md) | `InputActionMap`, `InputActionRouter` and `InputDevices` |
| [Settings](settings.md) | `SettingsStore` and the engine's own settings |
| [Logs and crash reports](diagnostics.md) | `Log`, `CrashHandler` and `RunDiagnostics` in a program of your own |
| [Manifests, hot reload, packs and export](content.md) | `GameManifest`, `HotReloader`, `GamePacker` and `GameExporter` |
| [Editor extensions](editor-extensions.md) | custom inspector drawers |

Other C# material is in the pages of each library: [ECS](../core/ecs.md), [Reflection](../core/reflection.md), [Platform](../platform.md), [Content loading](../content/loading.md), [Graphics](../graphics/graphics.md) and [Dev tools](../devtools.md). The type-by-type reference is the [C# API](../../api/csharp/index.md).
