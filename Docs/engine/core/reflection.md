# Reflection

`Weft.Reflection` is the compile-time registry of classes, properties, methods, signals, enums, ECS components, and script libraries used by scripts, serialization, and inspectors. A Roslyn source generator (`Weft.Reflection.Generator`) emits all glue with zero runtime reflection for NativeAOT.

## Describing a class

Derive from `EngineObject`, mark the class `partial` and `[WeftClass]`, and opt in exposed members:

```csharp
public enum Mode { Idle, FastMove }

/// <summary>Something that moves.</summary>
[WeftClass(Creatable = true)]
public partial class Actor : EngineObject
{
    [Property] public float Speed { get; set; } = 2;
    [Property] public Mode Mode { get; set; }
    [Property] public int Count { get; private set; } // read-only

    [Method] public bool TryMove(Vector3 to, float speed = 1f) { ... }
    [Method] public (int, string) Pair() => (7, "seven"); // multiple script returns
    [Method] public static int Twice(int x) => x * 2;
    [Signal] public Signal<int, string> Damaged { get; } = new();
}
```

- **Naming & docs:** Members convert to `snake_case` in scripts (`TryMove` -> `try_move`, `FastMove` -> `"fast_move"`; override via `Name = "..."`); classes keep their C# name unless overridden. `<summary>` XML comments feed `.d.luau` and inspectors.
- **Options:** `Scriptable = false` hides from scripts; `ModsBlocked = true` blocks mods; `Creatable = true` exposes `new()` (needs parameterless constructor).
- **Supported types:** `bool`, integers, `float`, `double`, `string`, `Vector3`, `Double3`, `Quaternion`, enums (`[Flags]` -> name list in scripts), `Entity`, `AssetRef` (string in scripts), `Value`, `ScriptFunction`, `EngineObject` subclasses, `T[]`, `List<T>`, `IReadOnlyList<T>`, and `T?`.
- **Default values** of parameters work in scripts: an argument that is left out, or `nil` for a type that has no `nil`, is the default.

| Code | Diagnostic (emits no code for the type) |
| --- | --- |
| `WFT001` | `[WeftClass]` type is not `partial` |
| `WFT002` | Unsupported member or parameter type |
| `WFT003` | Duplicate script member name, or duplicate enum simple name in an assembly |
| `WFT004` | `[Component]` not an unmanaged struct, or has a field of an unsupported type or state that is not a public field |
| `WFT005` | Unsupported member shape (`ref` parameter, invalid signal type, etc.) |
| `WFT006` | Invalid `[Property(Asset = ...)]` target or empty asset type |
| `WFT007` | Invalid `[Property(Enum = ...)]` target, byte-size mismatch, or out-of-range member |
| `WFT008` | `[Property(Color = true)]` on a non-`Vector3` member |

## Components and libraries

```csharp
[Component] public struct Position { public Vector3 Value; }
[Component] public struct Frozen { } // tag
[Component(Local = true)] public struct CachedBounds { public Vector3 Min, Max; }

[ScriptLibrary("imgui")]
public static partial class ImGuiLibrary
{
    [Method] public static bool Button(string label) { ... }
}
```

Component fields allow `bool`, integers, enums, `float`, `double`, `Vector3`, `Double3`, `Quaternion`, and `Entity`. `ComponentInfo` records size, alignment, field offsets, and `IsLocal` (`[Component(Local = true)]` is skipped by [network replication](../network-replication.md#the-registrys-local-flag)). `[ScriptLibrary]` publishes static `[Method]`s as a global script table.

### What an inspector shows

`[Property]` attaches optional `InspectorMeta` (`FieldDef.Meta`, `PropertyDef.Meta`) to class properties and component fields:

```csharp
public enum Gear : byte { Reverse, Neutral, Drive }

[Component]
public struct Engine
{
    [Property(Min = 0, Max = 100, Step = 0.5, Category = "Power")] public float Throttle;
    [Property(Min = 0)] public int Gear;
    [Property(Hidden = true)] public uint Handle;
    [Property(ReadOnly = true)] public double Hours;
    public Gear Current;                                  // FieldDef.Enum = "Gear"
    [Property(Enum = typeof(Gear))] public byte Previous; // integer annotated as Gear
    [Property(Color = true)] public Vector3 Glow;         // linear RGB picker (HDR > 1)
}
```

- **Ranges & visibility:** `Min`, `Max`, `Step`, `Category`, `Hidden`, `ReadOnly` are UI hints only (never clamp scripts/files). `HasRange` enables sliders; `RangeText` feeds `.d.luau`. Script components pass hints via tables: `world:component("Vehicle", { speed = { type = "f32", min = 0, max = 90, step = 0.5, category = "Motion" }, gear = "i32", token = { type = "u32", hidden = true } })`.
- **Enums:** Stored as underlying integer (`FieldDef.Enum` -> `EnumInfo`; `[Flags]` renders checkboxes). Scripts, scenes, and snapshots use integers so renames never break files and unknown values survive. `[Property(Enum = typeof(X))]` annotates same-size integer fields whose range fits all members of `X` (signedness ignored; cross-assembly accessible enums allowed; errors -> `WFT007`/`WFT003`).
- **Colour & compatibility:** `Color = true` on `Vector3` enables a linear RGB picker preserving values `> 1` (other types including `Double3` -> `WFT008`). `InspectorMeta.Color` and `FieldDef.Enum` are trailing constructor parameters.

### Asset fields

On unmanaged `[Component]` structs, `[Property(Asset = "<type>")]` on a `uint` field sets `FieldKind.AssetRef` and `FieldDef.AssetType` (invalid elsewhere or empty -> `WFT006`):

```csharp
[Component]
public struct Furnished
{
    [Property(Category = "Model", Asset = "model")] public uint Model;
}
```

Scripts read/write a `uint`; scenes and editors map handles to path+UID references. On `[WeftClass]` properties, use `Weft.Core.Assets.AssetRef`: scripts see its string form (`res://models/car.glb|uid://4k2m9x7q1w3ze`, path-only, or `uid://...`; `string`/`string?` in `.d.luau`), and invalid strings throw `ValueException` leaving the property unchanged.

### Inspecting engine objects

*Debug > Engine objects* ([Editor](../../manual/editor/play-and-project.md#engine-objects)) renders `[WeftClass]` properties (base classes first) via `PropertyDef.Getter`/`Setter` over `Value`. Missing setters are read-only; throwing setters display the error and must leave the object unchanged. Getters run every frame—keep them cheap and non-throwing (destroyed objects are handled safely). Multiline text uses `InspectorDrawers.RegisterMultiline`; `AssetRef` displays as plain text.

## Using the registry

`TypeRegistry.GetClass("Actor")` returns `ClassInfo`, with `FindProperty`/`FindMethod`/`FindSignal` searching inherited members by script name. All calls marshal through `Value` (32-byte non-boxing struct):

```csharp
var results = new Value[1];
actor.Class.FindMethod("try_move")!.Invoke(actor, [Value.Vector(target), Value.Float(2)], results);
bool moved = results[0].ToBool();
```

`MethodDef.Invoke` checks arity; `Value.To...` checks kind and range (`ValueException`). Module initializers register assemblies automatically before first lookup.

## Objects, handles, and signals

- **Handles:** Every `EngineObject` lives in `SlotTable<T>` (`Weft.Core`); scripts hold generational `Handle`s invalidated by `Destroy()`. Script-created objects destroy on drop unless `Adopt()`ed ([Scripting](../../manual/scripting/scripting.md)).
- **Signals:** `Signal` .. `Signal<T1, T2, T3, T4>`: `Connect` returns `Connection` (`Disconnect()`, `IsConnected`). `Emit` snapshots handlers (safe self-disconnect; exceptions logged and isolated). `SignalDef.Connect` dispatches `Value`s.

## Tests

`Tests/Weft.Reflection.Tests` drives `CSharpGeneratorDriver` on C# snippets to verify generated code, diagnostics (`WFT001`–`WFT008`), invocation, `Value`, handles, signals, and registry lookups.
