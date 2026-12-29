# Packages and mods

All game content and player mods share one **package** format: a folder (or `.zip` for user mods) containing `mod.wmod` at its root. Base game packages and user mods use the exact same structure, manifests, schemas, and Luau scripting—mods never contain native code.

```text
my_mod/
  mod.wmod        manifest: identity, dependencies, scripts, content/schema paths
  main.luau       entry scripts listed in mod.wmod
  data/*.xml      definitions (merged/patched in load order)
  schemas/*.xsd   schemas for custom definition types
```

In the editor, use **File > New package...** to scaffold a package and load it live without restarting.

## `mod.wmod` manifest

```xml
<Mod id="bigger_crates" name="Bigger Crates" version="1.2.0" author="Ada" description="Crates, but bigger."
     apiVersion="2" gameVersion="&gt;=1.0 &lt;3">
  <Dependency id="base_game" version="^1.0"/>
  <Script path="main.luau"/>
  <Content path="data"/>
  <Schema path="schemas"/>
</Mod>
```

| Attribute / Child | Description |
| --- | --- |
| `id` | Lowercase `[a-z0-9_]`, max 64 chars; **must match folder or `.zip` name**. Reserved: `engine`, `self`, `res`, `user`, `mod`. |
| `version` | `major.minor.patch` (missing parts default to `0`; leading `v` and `-suffix` ignored). |
| `apiVersion` | Required engine package API version (default `1`). Higher than the engine's refuses to load. Level 2 (engine 0.6) is the first with UI pages in HTML and CSS: a package that has any needs it. |
| `gameVersion` | Allowed game version range (default `*`), checked against `game.wgam` `version`. |
| `<Dependency id version/>` | Required package ID and version range (default `*`). |
| `<Script path/>` | Relative `.luau` file executed on load, in listed order. |
| `<Content path/>`, `<Schema path/>` | Relative folders of XML [definitions](../assets/defs.md) and `.xsd` schemas. |

The file is at most 256 KB. All paths must be relative inside the package (no `..`, drive letters, or schemes).

**Version range syntax:** Space- or comma-separated comparators (all must hold): `>=1.2`, `<=`, `>`, `<`, `=1.2` (`1.2`), `^1.2.3` (`>=1.2.3 <2.0.0`; `^0.2.3` is `<0.3.0`), `~1.2.3` (`<1.3.0`), `*`.

## Discovery, load order, and mounting

Packages are discovered in this priority order (first ID wins; duplicate IDs are ignored with a diagnostic):

| Location | Kind | Player can disable? |
| --- | --- | --- |
| `res://packages/<id>/` | Base package | No |
| `res://dev_mods/<id>/` | Dev mod | Yes |
| `user://mods/<id>/` or `<id>.zip` | User mod | Yes |
| `workshop://<id>/` | Steam Workshop mod ([Steam](../network/steam.md)) | Yes |

- **Disabling mods:** Stored in `user://mods.xml` (`<Mods><Disabled id="cool"/></Mods>`), writable only by the base game.
- **Validation & ordering:** Packages fail cleanly (with a player-facing reason, never crashing the game) if disabled, incompatible with `apiVersion`/`gameVersion`, missing/disabled/incompatible dependencies (cascading), cyclic, or if a base package depends on a mod. Enabled packages load **dependencies first, base packages before mods, then alphabetically by `id`**, and mount at **`mod://<id>/`**.
- **Overrides:** Later packages patch or replace definitions (`data/`) and string tables from earlier packages.

## Luau execution and mod sandbox

- **Isolation & limits:** Base packages run with full permissions. Each mod runs under its own owner with a soft memory limit (`256` MiB default), a CPU budget (`2` s for a call, and for all it runs in a frame), and blocked access to base-game-only globals (`net`, `replication`, `steam`). Permissions follow the code, not the caller: a module or a callback always has those of the package whose file it is in, so a mod's function that the base game calls is still limited to what the mod may do, and a base function that a mod calls keeps its own.
- **Module aliases & `require`:** Every loaded package registers `@<id>/…` (e.g., `require("@base_game/lib/util")`; `.luaurc` aliases take precedence). Mods may only `require` (and name as a behaviour) modules of `res://`, themselves, and their transitive dependencies.
- **Error isolation:** An error or timeout in a mod script stops that package and its dependents while the rest of the game continues. A base package error aborts startup (exit code `2`).

### Virtual filesystem (`fs`)

Scripts access files only via virtual paths (`res://`, `user://`, `mod://<id>/`), returning `nil, err` on failure instead of throwing (`..`, backslashes, and drive paths are rejected):

```lua
local text, err = fs.read_text("mod://my_mod/config.xml")
local ok, err = fs.write_text("user://moddata/my_mod/save.xml", xml.encode(node))
-- Also: fs.exists, fs.read_bytes, fs.write_bytes, fs.list(dir, pattern?, recursive?), fs.list_dirs, fs.make_dir, fs.remove
```

- **Links:** A symbolic link inside a mod of the player or of the Workshop is ignored, so that a mod is what is in its folder and nothing else on the disk. Links work in `dev_mods` and for a whole mod folder (`user://mods/my_mod` may be a link).
- **Mod confinement:** Mods can read `res://`, their own package, their dependencies, and `user://moddata/<id>/`, and can write **only** inside `user://moddata/<id>/` (`fs.exists` returns `false` outside allowed paths). Base packages can write anywhere under `user://`.

## Shaders in mods

Shipped NativeAOT builds have no shader compiler. Modders shipping `.slang` or `.vshd` shaders must precompile their mod folder using the dev runtime and distribute the resulting `imported/` directory (`imported/shaders/*.wshd` + `index.xml`):

```sh
Weft.Runtime --import path/to/my_mod
```

If an engine update bumps the shader ABI, the game prompts the modder to re-import. In development builds with the compiler, `.slang` sources compile on the fly.

## Running a game folder

```sh
Weft.Runtime --game Samples/Mods [--user <dir>] [--headless --frames 60 | --headless --screenshot out.png]
```

Mounts the folder as `res://`, resolves `user://` from `--user` or `game.wgam`, loads packages and definitions, runs scripts, and starts the frame loop.
