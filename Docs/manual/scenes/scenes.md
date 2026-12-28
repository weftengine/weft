# Scenes

A **scene** (`.wscn`) is an XML document storing a world's entities, hierarchy, and components. Because scenes are plain XML, they diff cleanly, carry persistent [UIDs](../assets/assets.md#where-uids-live), and can be patched by mods.

```xml
<?xml version="1.0" encoding="utf-8"?>
<Scene version="1" uid="uid://cfbxkyd6trf1j">
  <Components>
    <Component name="Ticker">
      <Field name="count" kind="Int32"/>
      <Field name="target" kind="Entity"/>
      <Field name="look" kind="AssetRef" assetType="model"/>
    </Component>
  </Components>
  <Entity id="1" name="ground">
    <Transform Position="0 -0.5 0" Rotation="0 0 0 1" Scale="1 1 1"/>
    <ModelRenderer Model="res://models/ground.glb|uid://8c1q0w3e5r7ty"/>
    <Entity id="2" name="crate">
      <Transform Position="1.25 0 0" Rotation="0 0 0 1" Scale="1 1 1"/>
      <Ticker count="3" target="1"/>
    </Entity>
  </Entity>
  <Entity id="3" name="camera">
    <Transform Position="0 2 -6" Rotation="0 0 0 1" Scale="1 1 1"/>
    <MainCamera/>
  </Entity>
</Scene>
```

## In the editor

Use the [editor](../editor/index.md) to author scenes:

- **Create entities:** the **Entity** menu or the **+** button of the Hierarchy (Empty, Camera, Light, Physics, Navigation, Terrain, Effects), or drag a model from the Assets panel into the Viewport.
- **Save / Open:** **File > Save** (`Ctrl+S`), **File > New scene**, **File > Open scene...**, or double-click a `.wscn` in the Assets panel. Scenes must live inside the game folder (`res://...`).
- **Inspector vs. XML:** Rotations are edited as Euler degrees in the Inspector and saved as quaternions (`x y z w`) in XML.

![The Hierarchy of a scene: a Sun, a Camera and three models, one of them under a parent](../../assets/screenshots/editor/hierarchy-tree.png){ width="312" }

![The menu of the + button with the Light list open: Point light, Spot light, Sun and Sky](../../assets/screenshots/editor/entity-menu.png){ width="330" }

![The editor's Save scene as dialog, with res://scenes/main.wscn in its path field](../../assets/screenshots/getting-started/first-game-save-scene.png){ width="300" }

![The editor's Open scene dialog: the scenes of the game in a list, and Cancel](../../assets/screenshots/scenes/open-scene-fallback.png){ width="436" }

## The format

| Element / Attribute | Description |
| --- | --- |
| `<Scene version="1\|2" uid="...">` | Root element. `version="1"` for plain scenes; `version="2"` when the scene contains [prefab instances](#prefab-instances). Newer versions are refused. `uid` is preserved across saves and file moves. |
| `<Components>` | Schema definitions for script-defined components and [behaviours](../scripting/behaviours.md) (`module="mod://..."`). Engine components are omitted. |
| `<Entity id="n" name="...">` | Entity node. `id` is a positive integer (`1..n`), renumbered sequentially on each save. `name` is optional. Children nest directly as `<Entity>` elements. |
| Component elements | Named after the component; fields are attributes. Tags / empty components are empty elements (`<MainCamera/>`). Omitted fields default to zero. |

- **Reserved component names:** `Entity` and `Override` cannot be used as component names.
- **Deterministic output:** Components are sorted alphabetically and entities are written in hierarchy order, so re-saving produces identical diffs.
- **Omitted at save:** Derived components (`WorldTransform`), transient runtime components (such as physics `Body`), and references to entities that are not in the scene. A reference to an asset that could not be loaded is kept as it was written.
- **Forgiving loader:** Components and attributes this game does not know (a package that is missing, a scene of a newer version) log a warning and have no effect; saving writes them back as they were, with one exception: a property that a behaviour's script no longer has is dropped. A malformed field value logs a warning and the field stays zero. Duplicate sibling names automatically receive suffixes (`crate 2`, `crate 3`). Only malformed XML, wrong root tags, or unsupported versions fail loading.

### Field text

Values use invariant culture formatting:

| Type | Format |
| --- | --- |
| `Bool` | `true` / `false` |
| `Int8`..`UInt64` | Decimal integer |
| `Float32` / `Float64` | Shortest round-trip decimal (`NaN`, `Infinity`, `-Infinity`) |
| `Vector3` / `Double3` / `Quaternion` | Space-separated numbers (`1 2 3`, `0 0 0 1`) |
| `Entity` | Local `id` (`1`) or prefab address (`2/3`); omitted if pointing outside the scene |
| `AssetRef` | `path\|uid://...`, path alone, or `uid://...` alone; falls back to UID if moved, loads as `0` with a warning if missing |

### The order of entities

Entity order in the XML **is** the sibling order in the world—there is no explicit order attribute.

- **Editor:** Drag rows or press `Alt+Up` / `Alt+Down` in the [Hierarchy](../editor/hierarchy-and-inspector.md#hierarchy).
- **Luau:** Use `world:children(e)`, `world:get_sibling_index(e)`, `world:set_sibling_index(e, idx)` (0-based), `world:get_parent(e)`, and `world:set_parent(e, parent)` ([Building a hierarchy](../scripting/scripting.md#building-a-hierarchy)).
- **New / reparented entities:** Appended as the last child.
- **Prefab instances:** Prefab members keep the prefab file's order; added entities follow them.

## Prefab instances

An `<Entity>` with a `prefab` attribute instances a [`.wprf` prefab](prefabs.md) and stores only differences from it:

```xml
<Scene version="2">
  <Entity id="1" name="Player"/>
  <Entity id="2" name="Corner" prefab="res://prefabs/corner.wprf|uid://9w1e3r5t7y9ua">
    <Transform Position="10 0 4"/>
    <Override entity="4" name="Old bench"><Transform remove="true"/></Override>
    <Override entity="3" remove="true"/>
    <Entity id="4" name="Trash can"/>
  </Entity>
  <Entity id="5" name="Switch"><Door target="2/2"/></Entity>
</Scene>
```

- Direct component children patch the instance root; `<Override entity="addr">` patches descendants; `<Entity>` children add new entities.
- Entity references into an instance use `/`-separated addresses (`2/2`, `2/2/1`).
- If a referenced prefab is missing, the instance loads as an empty entity with a warning and preserves its overrides on re-save. See [Prefabs](prefabs.md#overrides) for full rules.

## From Luau

```lua
local made = world:load_scene_file("res://scenes/level.wscn", parent) -- path or "uid://..."; parent optional
local xml_text = world:save_scene()
local spawned = world:load_scene(xml_text, parent)
```

| Method | Description |
| --- | --- |
| `world:load_scene_file(ref, parent?)` | Loads a `.wscn` (plain or cooked) by path or `uid://...` from any package or the base game; returns created entities. |
| `world:load_scene(text, parent?)` | Parses scene XML text and spawns its entities; returns created entities. |
| `world:save_scene()` | Serializes the world to XML text (no `uid` attribute). |

Scripts cannot write `.wscn` files directly through `world`; use `fs.write_text` within a mod's writable paths (or [`xml.load`](../assets/defs.md#from-luau) to inspect a cooked scene's XML tree).

## Cooked scenes and patching

- **Cooked scenes:** `--pack --cooked` compiles `.wscn` files into binary [cooked XML](../assets/import.md#cooking) at the same virtual path while preserving the root `uid`. The game's [entry scene](../packages/game-manifest.md) and `world:load_scene_file` load plain and cooked scenes identically. Mod scenes stay plain XML.
- **Patching a scene:** Because scenes are standard XML, mods can merge patches using the same `id`-matching rules as [definitions](../assets/defs.md) (reserving `patch`, `remove`, and `append` attributes):

```xml
<Scene version="1">
  <Entity id="2">
    <Transform Position="5 0 0"/>
  </Entity>
</Scene>
```

**From C#:** [Scenes and prefabs from C#](../../engine/hosting/scenes-and-prefabs.md#scenes).
