# ECS

`Weft.Ecs` wraps a Flecs world (`Weft.Native.Flecs`). `World` is an `EngineObject` exposed to scripts (`create_entity`, `lookup`, `progress`, etc.); use a world from one thread only.

## Components

A component is an unmanaged struct marked `[Component]` (see [Reflection](reflection.md)); its fields define its memory layout:

```csharp
[Component] public struct Position { public Vector3 Value; }
[Component] public struct Health { public int Current; public int Max; }
[Component] public struct Frozen { } // empty struct: tag

using var world = new World();
Entity e = world.CreateEntity("hero");
world.Set(e, new Health { Current = 5, Max = 10 });
ref readonly Health health = ref world.Get<Health>(e); // valid until next structural change
world.Ensure<Health>(e).Current = 8;                   // adds component if missing
world.Modified<Health>(e);                             // notifies observers
world.Add<Frozen>(e);                                  // tags: Add, Has, Remove
```

- **Auto-registration:** First use registers name, size, alignment, and fields as Flecs reflection data (`world.ToJson(value)` prints `{"Current":5,"Max":10}`).
- **Generational IDs:** `Entity` IDs are never reused directly; deleting an entity makes old handles report `IsAlive == false`.
- **Reserved name:** `RegisterComponent` and `DefineComponent` reject `"Entity"` (`InvalidOperationException`) because scenes use `<Entity>` for child elements.

### Script-defined components

`world.DefineComponent("Spin", [("speed", FieldKind.Float32), ("axis", FieldKind.Vector3)])` lays fields out in name order (aligned to field size, vectors to 4 bytes). Re-registering an identical schema returns the existing component; a conflicting schema throws. Inspect layouts with `GetComponentInfo(id)`, access values with `FieldAccess.Read`/`Write` (`Weft.Reflection`), or use `GetPointer`, `EnsurePointer`, and `SetPointer`.

### Enum fields

Enum-typed fields (`public LightKind Kind;`) and integer fields marked `[Property(Enum = typeof(LightKind))]` store the enum's underlying integer (`FieldKind`). `FieldDef.Enum` links to `EnumInfo` for inspectors, while Flecs, scripts, and scenes (`Kind="1"`) use raw integers so member renames never break saved files and unknown/flags values survive. See [Reflection](reflection.md#what-an-inspector-shows).

### Asset fields

A `uint` field marked `[Property(Asset = "model")]` gets `FieldKind.AssetRef` and `FieldDef.AssetType = "model"` (see [Reflection](reflection.md#asset-fields)), remaining a 4-byte `uint` handle in memory, Flecs, `FieldAccess`, and scripts. `DefineComponent` accepts `FieldKind.AssetRef` plus an `assetTypes` dictionary (`new Dictionary<string, string> { ["model"] = "model" }`), written as `assetType="model"` in scene schemas (Luau `world:component` cannot name an asset type yet).

- **Scene serialization:** Runtime handles are not saved. The host binds each type via `RegisterAssetType(type, toRef, fromRef)` to convert handles to/from `AssetRef` (`Model="res://models/car.glb|uid://4k2m9x7q1w3ze"`). Loading tries the path first, falls back to UID if moved, and accepts legacy path-only refs. Missing assets set the field to `0` with a warning; unregistered types (or untyped script fields) are omitted with one warning per field.
- **Editor helpers:** `world.AssetRefOf(type, handle)` and `world.AssetHandleOf(type, reference)` convert silently (returning `null`/`0` for `0`, empty refs, unregistered types, or missing assets; only converter exceptions log).
- **Unresolved refs:** Failed scene asset loads preserve their reference text across saves. Editors read it via `world.UnresolvedAssetOf(entity, component, field)` and clear/restore it via `world.SetUnresolvedAsset(entity, component, field, textOrNull)`.

## Editing, hierarchy, snapshots, and scenes

Implemented in `World.Editing.cs` and `World.Scene.cs`. **User entities** (`IsUserEntity`) exclude Flecs internals (modules, systems, observers), component/reflection entities, and `EditorOnly` subtrees.

- **Hierarchy:** `Roots()`, `Children(entity)` (ordered via `SetSiblingIndex`, `GetSiblingIndex`, `SetChildOrder`; see [Scenes and prefabs](../hosting/scenes-and-prefabs.md#the-order-of-siblings)), `Subtree(entity)` (parents first), `ComponentsOf(entity)` (registered components/tags only), `Components`, `SetParent`/`GetParent`, and `Trs.InLocalOf`.
- **Names:** Unique per parent and at top level (case-sensitive), and plain text wherever they are given: `create_entity("#5")` or `("a.b")` makes an entity of that name, never entity 5 or a path (only `Lookup` reads paths). Scripts cannot rename the entities of the engine (components, its systems). `SetName` and `SetParent` deduplicate clashes (`Lamp`, `Lamp 2`, `Lamp 3`…; empty clears); `UniqueName(name, parent?)` previews the result. The number is any that is free, not always the first: with many siblings of one name the search doubles its distance and halves back, so naming the *n*-th costs about log *n* lookups. Components live in a separate unnamed scope on the lookup path (systems, tasks and observers in another, so one may be called like a component, or like another system) so user entities can share names with components (`Health`, `Terrain`): `Lookup` prefers top-level user entities, and `CreateEntity` avoids Flecs root clashes (`flecs` -> `flecs 2`). They have a range of ids of their own (up to 65535), so a component or a system made later never takes the number of a destroyed entity that an undo brings back.
- **Copies:** `Clone(entity, parent?)` copies components and descendants as `name (copy)`, `name (copy 2)`. Cloning a [prefab instance](../../manual/scenes/prefabs.md) yields another instance; cloning an interior branch without its root yields plain entities.
- **Snapshots:** `Snapshot()` / `SnapshotTree(entity)` capture user entities (IDs, generations, names, parents, component bytes). `Restore(snapshot)` destroys unlisted user entities and revives listed ones *under their original IDs* (`ecs_make_alive`), preserving selection and undo history across play runs; `RestoreEntities(snapshot)` restores/overwrites without destroying. Asset fields carry `AssetRef` so cross-world restores re-resolve handles (unresolvable -> `0` + warning); non-asset runtime handles (e.g. physics body IDs) stay raw bytes. Unapplied [prefab overrides](../../manual/scenes/prefabs.md#overrides) travel with the instance root. `CaptureValue(component, bytes)` / `SetValue(entity, value)` do the same for one component: undo steps keep a `ComponentValue`, never a component id or an asset handle, because Play, Stop and a reloaded script change both. A component whose fields changed since gets the fields it still has.
- **Scenes (`.wscn`):** `SaveScene()`, `SaveScene(entity)`, `LoadScene(text, parent?)`, `SaveSceneDocument(roots)`, and `LoadScene(node, parent?)` read/write AOT-safe XML (component = element, field = attribute, `<Entity>` = child) without reflection or engine internals. Script component schemas round-trip; unknown components/fields log and skip; name clashes deduplicate; invalid text throws `FormatException`. `WorldTransform` is never saved; `IgnoreInScenes(name)` excludes other derived components (e.g. physics `Body`). See [Scenes](../../manual/scenes/scenes.md).
- **Script API:** `world:save_scene()`, `world:load_scene(text, parent?)`, `world:roots()`, `world:children(entity)`, `get_parent`, `set_parent` (calls C# `Reparent`, checking cycles, which `SetParent` does not), `create_unique_entity`, and `find_child`. Scripts do file I/O via `fs.read_text`/`fs.write_text` to keep mod confinement ([Building a hierarchy](../../manual/scripting/scripting.md#building-a-hierarchy)).

### Transforms

Every world has local `Transform` and derived `WorldTransform` (`Double3` position; see [Math](math.md)), updated top-down once per frame. Queries can cascade parent components with `new QueryTerm(id, QueryOperator.Optional, QuerySource.ParentCascade)` (`view.FieldPointer(index, size)`, parents visited first). Call `World.ComputeWorldTransform(entity)` when immediate placement is needed before `Progress`.

## Queries

```csharp
using Query<Position, Velocity> moving = world.Query<Position, Velocity>();
moving.Each((Entity e, ref Position p, ref Velocity v) => p.Value += v.Value);
int count = moving.Count();
```

Queries match all listed components (up to 4 typed; use `CreateQuery` with `QueryTerm` and `QueryOperator.Not` for arbitrary terms). What matches is looked up at each iteration, not cached, so a query is cheap to make; only the queries of systems are cached by Flecs. Structural changes during iteration are **deferred** until iteration ends. Reads give the state before them, but names and parents asked for earlier in the same callback already count: `CreateEntity` gives back the entity it made a moment ago, names stay unique, and moves that would make a cycle together are refused. `ForEachTable` yields a `TableView` (`Entities`, `Count`, `Field<T>(index)`). Dispose queries when done.

## Systems and observers

```csharp
world.AddSystem<Position, Velocity>("Move", Phase.OnUpdate, (Entity e, ref Position p, ref Velocity v) =>
    p.Value += v.Value * world.DeltaTime);
world.Progress(1f / 60);
```

- **Phases:** `Progress` runs `OnLoad`, `PostLoad`, `PreUpdate`, `OnUpdate`, `OnValidate`, `PostUpdate`, `PreStore`, and `OnStore` in registration order. `AddSystem` also accepts `QueryTerm`s + `TableAction`. Destroy the system's entity to remove it.
- **Observers:** `AddObserver<T>(name, event, callback)` fires immediately on `ObserverEvent.OnAdd`, `OnSet`, or `OnRemove`.
- **Exceptions:** Never unwind through Flecs. Exceptions are recorded while remaining callbacks finish, then rethrown from `Progress` (directly or as `AggregateException`).

## Notes

- Flecs copies entity/member names; system callbacks are pinned via `GCHandle` and freed on system/world destruction (verified under NativeAOT in CI).
- Flecs is built without its own checks, so `World` makes them: an entity that is not alive has nothing (`Has`, `TryGet`, `GetPointer`, `GetParent`), and changing it, or adding an id that is not alive, throws `InvalidOperationException`. Scripts get stricter versions of `Add`, `Remove` and `Destroy` (`World.Scripts.cs`) that refuse the engine's own entities (`ChangeProblem`).
- Create pairs with `World.Pair(first, second)`; built-ins (`Ecs.ChildOf`, etc.) live in `Weft.Native.Flecs`.

## Tests

`Tests/Weft.Ecs.Tests` (needs native `flecs`) covers components, queries, systems, observers, `TransformTests`, `EditingTests`, `SnapshotAssetTests`, and scene round-trips; also exercised by `Weft.Runtime --smoke` (NativeAOT) and `Tests/Luau/ecs.test.luau`.
