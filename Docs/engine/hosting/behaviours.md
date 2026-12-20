# Behaviours from C\#

What a script author sees is in [Behaviours](../../manual/scripting/behaviours.md). This page is how it is built and how a C# host drives it.

## What a behaviour is to the ECS

A behaviour is an ordinary component, one **per module**, named after the file (`BehaviourModules.ComponentNameOf`: `door_opener.luau` is `DoorOpener`, a package's file gets the package id in front, a clash adds the folder and then a number).
Its fields are the module's properties plus the reserved `enabled` flag, and `ComponentInfo.Module` (`IsBehaviour` when it is set) holds the module's reference. Everything that works on components therefore works on behaviours without knowing
about them: scene and prefab files (the `<Component ... module="...">` attribute of the schema section, see `scene.xsd`), prefab overrides, copy, paste, and the undo history.

A module whose properties change is a **new layout**, which Flecs cannot give an existing component: `World.UpdateBehaviourComponent(name, fields, meta, assetTypes, module, defaults)` defines the component, or only takes new hints when the layout is the same, or
makes a new component, moves every entity's common fields to it (new fields start from `defaults`) and deletes the old one, raising `BehaviourComponentReplacing` and `BehaviourComponentReplaced` so that observers let go of the old id.
`World.BehaviourComponentDefined` is raised when a behaviour component is registered (by a scene that uses it, or by a script).

## The runtime: `BehaviourHost`

`Weft.Scripting.BehaviourHost` runs the behaviours of one world. `ScriptSession` makes one when the game runs (`runScripts: true`) and none for an editing session (`session.Behaviours` is null: nothing runs while a scene is edited).

```csharp
var host = new BehaviourHost(vm, world);       // one per world; dispose it before the world
host.Flush();                                  // instances made since the last call get on_awake / on_enable
host.FixedUpdate(1f / 60);                     // on_fixed_update of every enabled instance
host.ContactBegan(a, b, point, normal, speed, "wood", "stone");   // physics signals; ScriptSession connects them (on_contact_began and on_collision_enter)
world.Progress(dt);                            // the frame: Flush, on_update (Phase.OnUpdate), on_late_update (Phase.PostUpdate)
host.Shutdown();                               // on_disable and on_destroy of what is left: the end of the game
```

- **Observers.** One Flecs observer pair per behaviour component: `OnSet` makes the instance (or refreshes `self` from the component's changed fields), `OnRemove` destroys it. Their names have no dots, so no entity named after them appears in a scene.
- **Per-phase lists.** The instances with `on_fixed_update`, `on_update` or `on_late_update` are kept in three lists, sorted by (entity, order added) and rebuilt lazily after a change; a frame walks them and allocates nothing. A module that does not define a callback is not in its list.
- **Phases.** `on_update` is a task in `Phase.OnUpdate` and `on_late_update` one in `Phase.PostUpdate`, declared after the transform system; when any late callback ran the transform system is run once more (`World.PropagateTransforms`) so that what a camera wrote is composed in the same frame. `on_fixed_update` is called from `PhysicsWorld.Stepping`.
  Tasks are `World.AddTask(name, phase, Action<float>)`: a system with no query that runs once a frame; the host runs the script's changes immediately rather than deferred.
- **Collision callbacks.** `ContactBegan`, `ContactEnded`, `SensorEntered` and `SensorExited` call each entity's behaviours with the older callback and the newer one (`on_collision_enter`, `on_collision_exit`, `on_trigger_enter`, `on_trigger_exit`). `WantsContactEvents(entity)` says whether a live behaviour on it listens to collisions, and `ContactInterestChanged` is raised when that may have changed; the session connects both to the physics world (see [Physics components from C\#](physics-components.md#events-from-jolt-to-behaviours)).
- **Owners.** Callbacks run on `vm.CallThread(module.Owner)`, protected, with the owner's time budget and memory category.
- **Errors.** A `ScriptException` in a callback is logged once to `Script:<owner>` with the file, the entity's name and the callback, and the instance is marked failed (skipped). `BehaviourModules.Changed` (a module reloaded: `LuauVm.ModuleReloaded`) clears the mark, redefines the component and rebuilds the lists.

**Reading declarations while editing.** A session with `runScripts: false` has a second, bare `LuauVm` (`ScriptSession.DeclarationVm`: the same file system hooks and package roots through its own `PackageLoader.Prepare`, and no `world`, physics, audio, UI, saves, Steam, network or `fs`), and `ScriptSession.BehaviourModules` is that VM's. A module's top level runs there, so inspecting it cannot act on the edited scene or the game's files; its `BehaviourModules.Bare` makes a failing top level say to move the code into a callback. `HotReloader.ScriptChanged` (raised for every changed `.luau`) reloads the module in that VM.

`BehaviourModules` (`vm.Behaviours`) loads a module and reads what it declares: `Load(path)`, `Find`, `Loaded`, `Changed`, and the static `Define(world, module)` and `Refresh(world)` that make a world's components match their modules. An editor calls
`ScriptSession.RefreshBehaviours()` after a scene is read and when a module's file changed; `ScriptSession.ModulePathOf` turns a path of a package's folder under `res://` into its `mod://id/` address, which is what scripts can load from, and `EntryScripts` lists the scripts a package runs
once (they are not modules). `PackageLoader.Prepare(vm)` makes the packages' roots and owners without running their scripts, so that an editing session can read a module.

## Tests

`Tests/Weft.Scripting.Tests/BehaviourTests.cs` drives a `BehaviourHost` over a folder of modules with `World.Progress`; `BehaviourSessionTests` runs a real session; `BehaviourComponentTests` is the ECS side; `BehaviourEditorTests` is the editor's.
