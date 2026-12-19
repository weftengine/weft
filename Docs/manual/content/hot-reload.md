# Hot reload

While a game runs in development (and in the editor, which uses the same pieces), changing a file takes effect without a restart: a script you saved, a definition, an image.

```sh
Weft.Runtime --game Samples/Mods --watch
```

`--watch` goes with `--game`. It makes `res://` writable (so that a changed asset can be imported again into `res://imported`) and reloads, every frame it has something to do:

| What changed | What happens |
| --- | --- |
| a `.luau` file that a script has `require`d | the module is run again and **updated in place** (below) |
| a definition or a schema in a package's `Content` or `Schema` folder | the definitions are read again, `LuauVm.Defs` is replaced, the `defs.on_change` listeners are called |
| a `.glb`, `.gltf`, `.bin`, image or `.wimp` (a sidecar the importer wrote itself, whose asset is still up to date, is not a change) | imported again when the project has been imported (`imported/index.xml`), then `HotReloader.AssetsChanged` says which, for the host to load them again |
| a `.slang` file | imported again when the project has been imported (so its `.wshd` stays current), then `HotReloader.ShadersChanged` says which. The runtime and the editor's viewport hand them to their `ShaderLibrary` (`ScriptSession.WatchShaders`), and the renderers rebuild the pipelines that use them, off the render thread and swapped in at a frame boundary ([Rendering](../graphics/rendering.md#rebuilding-pipelines-when-a-shader-changes)); a shader that does not compile keeps the old pipelines and shows its error in the dev overlay |
| a `.wprf` file | read again; if it is a prefab that loads (and does not contain itself), the instances of it in the world follow it **in place**: the entities keep their ids and what the instances changed stays ([Prefabs](prefabs.md#when-the-prefab-changes)). A file that is cut off or broken keeps the old version, and the error is in the log. `HotReloader.DocumentsChanged` says which scene and prefab files changed |
| a `.vshd` file (a visual shader) | imported again first when the project has been imported (so its `.wshd` stays current: [custom material shaders](../graphics/custom-material-shaders.md#visual-shaders-stay-imported)), then listed in `HotReloader.DocumentsChanged`, and the materials that use it are reloaded |
| a `.wmat` file | listed in `HotReloader.DocumentsChanged` with the other authored documents; nothing in the engine draws from a material document yet, so nothing else reacts ([Material documents](formats.md#wmat-material)) |
| a `.wdat` file | listed in `HotReloader.DocumentsChanged`; a script that wants the new record calls `assets:load_data` again ([Data records](formats.md#wdat-data-record)) |
| a `.wcur` file | listed in `HotReloader.DocumentsChanged`; a script that wants the new curve calls `assets:load_curve` again ([Curves](formats.md#wcur-curve)); a tween that is running keeps the curve it started with |
| a `.wloc` file | listed in `HotReloader.DocumentsChanged`; a script that wants the new strings calls `assets:load_strings` again, and a game that merged the tables with `StringTables` builds them again ([String tables](formats.md#wloc-string-table)) |
| a `.wfnt` file | listed in `HotReloader.DocumentsChanged`; a script that wants the new family calls `ui:load_font_family` again, which adds the faces that are new (a face that is loaded cannot be replaced while the game runs: [Fonts](../ui/index.md#fonts)) |
| a `.wphy` file | listed in `HotReloader.DocumentsChanged`; a script that wants the new values calls `assets:load_physics_material` again, and bodies that exist keep what they were made with ([Physics materials](formats.md#wphy-physics-material)) |
| a `.wagh` file (an animation graph) | listed in `HotReloader.DocumentsChanged`; an editor that has the graph open reads it again, and the animation system reads a graph when it is assigned ([Node graphs](formats.md#vshd-and-wagh-node-graphs)) |
| a package's `mod.wmod`, or an entry script (a package's `<Script>`, which runs once) | listed as *needs a restart*, with a warning in the log |

Files and folders that start with a dot, editors' temporary files (`~`, `.tmp`, `.swp`), and `imported/` itself are ignored. Zips and packs are not watched (they do not change under a running game).

## Modules are updated where they are

`LuauVm.ReloadModule` runs the changed file again and then makes the table that every script got from `require` *be* the new module: it gets the new fields and loses the ones the new code does not have (and the new metatable).
So every script that required the module sees the new functions, without being reloaded itself.

- **If the new code fails** (syntax error, runtime error, timeout) **nothing changes**: the old module stays, and so does everything it registered. Fixing the file reloads it. The error and its line are in the log and in `ReloadReport.Failures`.
- **What a module registers while it loads is taken back and registered again** by the new run: functions given to `devtools.on_gui`, signal connections, `world:system`s, `defs.on_change` listeners. (What a script registers *later*, from an event handler, is the script's to manage.)
  If the new run fails halfway, what it had registered is removed again and the old registrations stay.
- **Tasks are taken back too**: what the module started with `task.spawn`, `task.delay` or `task.every` while it loaded (and what those tasks started) is cancelled, and the new run starts its own ([Tasks](../scripting/tasks.md#hot-reload)). The same goes for the tweens it started with `tween.value`, `tween.property` and `tween.field` ([Tweens](../scripting/tweens.md#lifetime-owners-and-reloading)).
- **A function copied into a local stays the old one**: `local f = module.f` keeps the old function after a reload. Read `module.f` when you call it (or call `module.f()` directly).
- **State**: the functions of the new module work on the *new* module table, while holders keep the *old* one, so a counter kept as a plain field (`M.count`) would split in two. Keep state in a table of its own and
  hand it over in `on_reload(new, old)`, which the module may define and which is called before the update:

```lua
local M = { state = { count = 0 } }
function M.on_reload(new, old) new.state = old.state end   -- the new code carries on with the old state
function M.inc() M.state.count += 1 end
return M
```

- A module that returns a frozen table (`table.freeze`) or something that is not a table is replaced in the cache only: scripts that already hold the old one keep it, new `require`s get the new one.
- A module that nothing has required yet is not loaded by a change (it would run code nobody asked for).

## From code

```csharp
using var reloader = new HotReloader(files, vm, packages);        // watches every folder behind the mounts
reloader.AssetsChanged += paths => { /* load the assets again */ };
reloader.DocumentsChanged += paths => { /* scenes and prefabs: world.Prefabs.Reload(path) for each .wprf, then world.ApplyPrefabUpdates() */ };

// each frame, on the thread that owns the VM:
ReloadReport report = reloader.Poll();        // modules, DefsReloaded, assets, shaders, documents, NeedsRestart, Failures
```

`VfsWatcher` is the part that notices changes: it reports **virtual paths** (a file in `res://packages/core` is also `mod://core/…`, and both are reported), waits until a path has been quiet
for 150 ms (saving a file is usually several events) and gives each path once. A new folder is scanned, because the operating system starts watching it a moment after it exists.

## Limits

- Only what `require` loaded is reloaded; an entry script needs a restart. Entities and components a script created stay as they are.
- Pipelines are rebuilt from shaders, not state: a pipeline that a shader edit made differently (a different push constant layout, say) still has to agree with the code that draws with it. Texture and model reloading is the host's, from `AssetsChanged`.
- While watching, base-game scripts can write `res://` (mods still cannot: their `fs` rules do not change).

## Tests

`Tests/Weft.Scripting.Tests`: module updates (identity, removed fields, the old module kept when the new one fails to compile or run, `on_reload`, a failing `on_reload`, frozen and non-table modules, listeners and signal
connections moved to the new code, a module that failed its first load leaving nothing registered) and `HotReloader` over real files (a module edit, a broken edit then a fix, definitions and schemas, changes that need a restart,
modules nothing required, an image imported again, sources and shaders without an import). `Tests/Weft.Content.Tests`: the watcher (debounce, once, new and deleted files, ignored names, package views, zips). `Tests/Weft.Runtime.Tests`: `--watch`, and a game's shader edits reaching its `ShaderLibrary`. `Tests/Weft.Host.Tests`: a watched session whose prefab file is edited changes its instances in place, and a broken file keeps the old version. `Tests/Weft.Rendering.Tests`: a shader edit changing the rendered image (with its before and after), only the pipelines that use the file rebuilt, a broken edit then a fix, rebuilds while frames are in flight, changes during a build. `Tests/Weft.DevTools.Tests`: the same for the overlay's shader, and the error section.
