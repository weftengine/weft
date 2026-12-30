# Hot reload

Run a project with `--watch` (or play inside the editor) to reload modified scripts, shaders, prefabs, definitions, and assets live without restarting:

```sh
Weft.Runtime --game Samples/Mods --watch
```

`--watch` also makes `res://` writable for base-game scripts and re-importing changed source assets into `res://imported`. Dot-prefixed files/folders, editor temp files (`~`, `.tmp`, `.swp`), `imported/`, zips, and packs are ignored.

## What reloads automatically

| File type | Reload behavior |
| --- | --- |
| **`.luau`** (`require`d modules & [behaviours](../scripting/behaviours.md#hot-reload)) | Re-executed and updated **in place** (see below). Unrequired modules are not loaded. |
| **UI pages** (`.html`, `.css`, `.js`) | Open screen documents reload in place (keeping their visibility/modal state and document-level `listen`/`on_post` handlers); [panels in the world](../ui/in-the-world.md) reload when updated or drawn. |
| **Definitions & schemas** (`Content/`, `Schema/`) | Reloaded; `defs.on_change` listeners are invoked. |
| **Models & images** (`.glb`, `.gltf`, `.fbx`, `.obj`, `.dae`, `.bin`, `.mtl`, images, `.wimp`) | Re-imported automatically (if `imported/index.xml` exists) and loaded again, by whichever address the game uses for them (`res://packages/core/car.glb` or `mod://core/car.glb`). |
| **Animation clips** (in model files) | Every character that plays a clip of the file, also from another model or in a graph, goes on with the new one. |
| **Shaders (`.slang`, `.vshd`)** | Re-imported and recompiled off-thread; pipelines swap at a frame boundary. Broken shaders keep the old pipeline and display errors in the [dev overlay](devtools.md). |
| **Prefabs (`.wprf`)** | Live instances update **in place**, preserving entity IDs and overrides ([Prefabs](../scenes/prefabs.md#when-the-prefab-changes)). Broken/cyclic files keep the previous version. |
| **Animation graphs** (`.wagh`) | The entities that have the graph go on with the new one, from the states they are in and with their parameters. A graph with an error is logged and the old one stays. |
| **Materials** (`.wmat`) | Read again together with every material that has them as a parent. A material with an error is logged and keeps its last good version; one that failed because its parent, shader or texture was missing or broken comes back when that file is fixed or added. |
| **Data/asset docs** (`.wdat`, `.wcur`, `.wloc`, `.wphy`, `.wfnt`) | Marked changed; scripts reload via `assets:load_*` / `ui:load_font_family` as needed (running tweens keep their original curve; loaded font faces cannot be replaced until restart; existing physics bodies keep their material). |
| **`mod.wmod` & package entry `<Script>`** | Logged as **requires restart**. |

## In-place Luau module updates

When a `require`d `.luau` file changes, the engine re-runs it and swaps the fields and metatable of the existing module table in place so all callers immediately see the new functions:

- **Failure safety:** Syntax errors, runtime errors, or timeouts leave the previous module and all its registrations untouched.
- **Automatic cleanup:** Registrations created while the module loaded—`world:system`, `devtools.on_gui`, signal connections, `defs.on_change`, UI documents/models, [tasks](../scripting/tasks.md#hot-reload), and [tweens](../scripting/tweens.md#lifetime-owners-and-reloading)—are automatically revoked and recreated on reload. Registrations created later inside event handlers remain your script's responsibility.
- **Avoid local function caches:** `local f = mod.f` holds onto the old closure; call `mod.f()` through the module table instead.
- **Preserving state:** Keep mutable state in a subtable and copy it via an optional `on_reload(new, old)` hook:

```lua
local M = { state = { count = 0 } }
function M.on_reload(new, old) new.state = old.state end
function M.inc() M.state.count += 1 end
return M
```

- Frozen (`table.freeze`) or non-table module returns update the `require` cache only (existing holders keep the old value).

## Limits

- **Entry scripts** (declared in `mod.wmod`) require a restart; move iterative logic into `require`d modules or behaviours.
- **Entities and components** already created in the world persist across reloads.
- **Shader layout changes** (e.g., changed push-constant layouts) must still match the rendering code using them.
- **Mod sandboxing:** Base-game scripts gain write access to `res://` under `--watch`, but mod `fs` restrictions remain unchanged.

**From C#:** [Hot reload from C#](../../engine/hosting/content.md#hot-reload).
