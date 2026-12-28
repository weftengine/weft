# Prefabs

A **prefab** (`.wprf`) is a reusable entity hierarchy saved as XML with a persistent [UID](../assets/assets.md#where-uids-live) and stable entity IDs. Scenes and other prefabs store instances as a reference plus only what changed (*overrides*).

```xml
<?xml version="1.0" encoding="utf-8"?>
<Prefab version="1" uid="uid://7h2k4m6p8q0rs" nextId="4">
  <Components>
    <Component name="Flicker"><Field name="speed" kind="Float32"/><Field name="lamp" kind="Entity"/></Component>
  </Components>
  <Entity id="1" name="Lamp">
    <Transform Position="0 0 0" Rotation="0 0 0 1" Scale="1 1 1"/>
    <ModelRenderer Model="res://models/lamp.glb|uid://3c5v7b9n1m2kx"/>
    <Entity id="2" name="Bulb">
      <Transform Position="0 1.8 0" Rotation="0 0 0 1" Scale="1 1 1"/>
      <Light Color="1 0.9 0.7" Intensity="80" Range="12" InnerCone="0" OuterCone="0" Kind="1"/>
      <Flicker speed="2" lamp="1"/>
    </Entity>
  </Entity>
</Prefab>
```

## In the editor

Use the [Hierarchy and Inspector](../editor/hierarchy-and-inspector.md#prefabs) to create, instance, override, and edit prefabs without editing XML.

| Action | How | Result |
| --- | --- | --- |
| **Create prefab** | Right-click an entity in Hierarchy > **Create prefab...** | Saves `.wprf` and turns the entity into an instance (blue rows). |
| **Place instance** | Drag `.wprf` from Assets into Viewport or onto a Hierarchy row | Instantiates on the ground or as a child entity. |
| **Override** | Edit any field, name, component, or add/remove children | Marked in blue; Inspector header increments **Overrides (n)**. |
| **Revert / Apply** | Click **Overrides (n)** or right-click a modified field/component | **Revert** restores the prefab's value; **Apply** writes the change to `.wprf` and updates all instances. |
| **Prefab mode** | Click **Open** in the prefab header or double-click `.wprf` in Assets | Isolates the prefab for direct editing (`Scene > Props.wprf` breadcrumb + **Save**). |
| **Unpack** | Click **Unpack** in the prefab header | Detaches the instance into plain entities (nested instances remain instances unless unpacked too). |

![The right click menu of the Hierarchy, with Create prefab... above Create child](../../assets/screenshots/editor/hierarchy-context-menu.png){ width="310" }

![The Create prefab window: a path field with res://prefabs/Props.wprf, Create and Cancel](../../assets/screenshots/scenes/create-prefab-dialog.png){ width="310" }

![The Hierarchy after Create prefab: Props and what is under it are blue](../../assets/screenshots/scenes/prefab-hierarchy.png){ width="312" }

![The Inspector's prefab header: Props.wprf, Open, Overrides (0) and Unpack](../../assets/screenshots/scenes/prefab-inspector-banner.png){ width="340" }

![The WaterBottle, a part of the instance, with its Position in blue, an arrow beside it, and the header saying Overrides (1)](../../assets/screenshots/scenes/prefab-override.png){ width="345" }

![The overrides list: WaterBottle: Transform.Position with Revert and Apply, and below it Revert all and Apply all](../../assets/screenshots/scenes/prefab-overrides-popup.png){ width="345" }

![Prefab mode: the Hierarchy and the Viewport show only Props, its bottle and its lantern, and the bar says Scene > Props.wprf with Save](../../assets/screenshots/scenes/prefab-mode.png){ width="620" }

*Prefab mode edits the `.wprf` asset directly; click `Scene` in the breadcrumb bar to return to the scene, seen from where you left it.*

A prefab without a light of its own is shown in daylight. That light belongs to the editor: it is not saved, and the game does not have it.

> **Note:** **Revert all** and **Apply all** exclude the root entity's position and rotation so moving or reverting a placed prop does not snap it to the origin or move every other instance. Revert or apply root placement individually when needed.

## From Luau

```lua
local lamp = world:instantiate("res://prefabs/lamp.wprf", parent)  -- or "uid://..."; parent is optional
local ref = world:prefab_of(lamp)   -- "res://prefabs/lamp.wprf|uid://..." or nil if not an instance root
```

- `world:instantiate(path_or_uid, parent?)` loads a prefab from any package or the base game (including cooked packs) and returns the root entity.
- There is no Luau function to write `.wprf` files.

## File format and stable IDs

A `.wprf` uses the same `<Components>` and `<Entity>` syntax as a [scene](scenes.md#the-format), with these rules:

| Element / Attribute | Rule |
| --- | --- |
| `<Prefab version="1" uid="..." nextId="...">` | Root element. Files with a newer `version` are rejected. `uid` identifies the asset across renames/moves. |
| Single root `<Entity>` | Exactly one root entity is required; its `id` need not be `1`. The root itself cannot be a prefab instance. |
| `id` | Positive integer (`1..n`), unique within the file. **Never renumbered on save** so overrides and references stay valid. |
| `nextId` | Strictly greater than every `id` in the file and never lowered; deleted IDs are never reused. |
| Reserved names | `Entity`, `Override`, `PrefabInstance`, and `PrefabMember` cannot be used as custom component names. |

Entity-typed fields inside a prefab use local file IDs (`lamp="1"`), automatically scoped to each instance so multiple instances never cross-reference each other.

## Nested prefabs

A prefab can contain instances of other prefabs via an `<Entity>` with a `prefab` attribute (path, `uid://...`, or `path|uid://...`):

```xml
<Prefab version="1" uid="uid://9w1e3r5t7y9ua" nextId="4">
  <Entity id="1" name="Corner">
    <Transform Position="0 0 0" Rotation="0 0 0 1" Scale="1 1 1"/>
    <Entity id="2" name="Lamp" prefab="res://prefabs/lamp.wprf|uid://7h2k4m6p8q0rs">
      <Transform Position="2 0 0"/>
      <Override entity="2"><Light Intensity="120"/></Override>
    </Entity>
    <Entity id="3" name="Lamp 2" prefab="res://prefabs/lamp.wprf|uid://7h2k4m6p8q0rs">
      <Transform Position="-2 0 0"/>
      <Override entity="3" remove="true"/>
    </Entity>
  </Entity>
</Prefab>
```

- **Addresses:** Entities inside nested instances are addressed by `/`-separated ID paths (`2` is entity 2 of the outer prefab; `2/2` is entity 2 of the prefab instanced as 2). Addresses track IDs, not hierarchy position, so reparenting inside a prefab does not break overrides.
- **Inner before outer:** Nested instances expand first, then outer overrides apply on top.
- **Scopes:** Entity-typed fields always resolve in the document where they are written (inside `corner.wprf`, an ID refers to `corner.wprf`; inside a scene override, an address refers to the scene).

## Overrides

An instance element modifies its prefab using direct component elements (root patches), `<Override>` elements (descendant patches), and added `<Entity>` children:

```xml
<Entity id="2" name="Corner" prefab="res://prefabs/corner.wprf|uid://9w1e3r5t7y9ua">
  <Transform Position="10 0 4"/>                                              <!-- patch root field -->
  <Health max="200" current="200" append="true"/>                             <!-- add component to root -->
  <Override entity="4" name="Old bench"><Transform remove="true"/></Override> <!-- rename & remove component -->
  <Override entity="2/2"><Light Intensity="40"/><Flicker lamp="1"/></Override><!-- nested entity; lamp="1" is scene entity 1 -->
  <Override entity="3" remove="true"/>                                        <!-- remove entity & subtree -->
  <Override entity="2/3">
    <Entity id="3" name="Sign"/>                                              <!-- add child under a member -->
  </Override>
  <Entity id="4" name="Trash can"/>                                           <!-- add child under root -->
</Entity>
```

| Mechanism | Behavior |
| --- | --- |
| `<Override entity="addr">` | Targets a descendant by relative address. Supports `name="..."`, `remove="true"` (cannot remove instance root), component patches, and added `<Entity>` children. |
| Component patch | Replaces listed attributes only; omitted fields keep the prefab's value. |
| `append="true"` | Adds a component (written whole). Wins if the prefab later adds the same component. |
| `remove="true"` | Removes the component or entity (with its children). |
| Sibling order | Prefab members keep the prefab's file order; added entities come after them in element order. |

**Strict matching:** Unapplicable overrides (e.g., targeting a deleted entity or removed component, or an instance whose prefab file is missing) are logged and **preserved untouched** on save. If the prefab restores that entity or component later, the override automatically reapplies.

## How overrides are stored

Overrides are computed by comparing the live instance against its expanded prefab on save—nothing is tracked separately during edits:

- Comparisons use parsed values (not raw text), so resetting a field to the prefab's value clears the override.
- `WorldTransform`, ignored runtime components (like physics bodies), sibling order of prefab members, and `PrefabInstance`/`PrefabMember` are never written as overrides.
- Unapplied overrides are written first on save so newer live edits always take precedence if an old override becomes valid again.
- Scenes containing any prefab instance are written as [version 2](scenes.md#the-format).

## When the prefab changes

When a `.wprf` is saved in the editor or modified on disk with [`--watch`](../running/hot-reload.md), every live instance updates **in place**:

- Existing entities keep their IDs, selections, and external references.
- Instance overrides are preserved where their targets still exist; newly added prefab entities appear and removed ones are destroyed.
- Invalid, cyclic, or mid-write broken files are rejected, keeping the previous valid prefab intact.
- Scripts can listen to the `PrefabChanged` signal (receives the prefab path).
- **Applying overrides** requires that entity-typed fields point inside the same instance and never introduce a prefab cycle.

## Renaming and cooked builds

- **Renaming/moving:** Instances store `path|uid://...`. Moving a prefab in the editor rewrites paths across scenes and prefabs; moving it externally still resolves via UID and updates the path on next save.
- **Cooked builds:** `--pack --cooked` (after `--import`) converts `.wprf` files to binary [cooked XML](../assets/import.md#cooking) at the same virtual path. `world:instantiate`, scenes, and nested prefabs load text and cooked prefabs identically.

## Limits

| Limit | Value / Behavior |
| --- | --- |
| Nesting depth | Max **16** nested prefabs (17 address segments); deeper instances load as an empty entity with a warning. Max entity hierarchy depth is **128**. |
| Cycles | Direct or indirect prefab cycles (`a -> b -> a`) are blocked at load and save. |
| Entity & work budget | Default load budget of **262,144** expanded entities and **64×** work steps (16,777,216) to guard against exponential expansion in untrusted mods. |
| Missing prefab | Loads as a single empty entity while preserving all overrides until the prefab returns. |

**From C#:** [Scenes and prefabs from C#](../../engine/hosting/scenes-and-prefabs.md#prefabs).
