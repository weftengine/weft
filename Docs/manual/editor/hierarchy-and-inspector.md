# Hierarchy and Inspector

## Hierarchy

The Hierarchy displays the scene as a tree of entities.

![The Hierarchy: the add button and the filter over the tree, with what each entity is at the right](../../assets/screenshots/editor/hierarchy-tree.png){ width="290" }

- **Create**: press **+** (or use the **Entity** menu, or right-click empty space) to add an *Empty* entity, a *Camera*, a *Light* (point light, spot light, sun, sky or fog), a [physics entity](../physics/rigidbody-and-colliders.md#in-the-editor), a [navigation](../navigation/navigation.md#in-the-editor) volume, area or obstacle, a [terrain](../terrain/terrain.md), or a [particle emitter](../graphics/particle-effects.md#in-the-editor) (under *Effects*).

![The menu of the + button with the Light list open: Point light, Spot light, Sun, Sky](../../assets/screenshots/editor/entity-menu.png){ width="330" }

- **Filter**: type parts of a name to see only the entities that have them. `t:` before a word looks for a component: `t:light lamp` finds the lights with *lamp* in their names.
- **Reparent and reorder**: drag a row onto the middle of another row (blue outline) to make it a child, or onto the upper/lower edge (blue line) to reorder as a sibling. Use **Alt+Up** / **Alt+Down** to move among siblings.

![A row being dragged: a blue line between ToyCar and Props shows where it will go](../../assets/screenshots/editor/hierarchy-drag.png){ width="320" }
*Blue line: insert before as sibling. Blue outline: reparent as child.*

- **Context menu**: right-click a row for Show in the viewport (`F`), Rename (`F2`), Hide in the Viewport (`H`), Lock against clicks, Show everything (`Alt+H`), Cut, Copy, Paste, Paste as child, Duplicate, Delete, Create prefab, and Create child.

![The menu of a row: Show in the viewport, Rename, Cut, Copy, Paste, Paste as child, Duplicate, Delete, Create prefab and Create child](../../assets/screenshots/editor/hierarchy-context-menu.png){ width="310" }

### Hide and lock

Each row has an eye and a padlock at its right end while hovered, and always when turned on. A child that is hidden or locked only because a parent is shows its icon faint.

- **Hide** (`H`): hides the entity and everything under it in the Viewport (models, terrain, lights, particle effects, icons and helper lines), and prevents picking, box-selection and drops on it. Skies, fog, post process, camera settings and GI volumes keep working.
- **Lock**: keeps the entity visible in the Viewport, but makes it **Not clickable in the Viewport** so clicks, box selection and material drops go past it. You can still select it in the Hierarchy and edit it in the Inspector.
- **Show everything** (`Alt+H`): shows and unlocks every entity.

Clicking the eye or padlock on a selected row applies to the whole selection and does not change the selection, drag it, or open the row. Hiding and locking are editor state only: they are not saved in the scene, do not enter undo history, do not mark the scene unsaved, and are ignored while the game plays. They survive Play and Stop, and reset when you open another scene.

## Prefabs

Prefab instances appear in **blue** in the Hierarchy. Selecting one shows a prefab banner in the Inspector with **Open** (opens [Prefab mode](../scenes/prefabs.md#in-the-editor)), **Overrides**, and **Unpack**.

![The Hierarchy with Props and its child in blue: the entities of a prefab instance](../../assets/screenshots/scenes/prefab-hierarchy.png){ width="312" }

![An instance of the Props prefab selected: its name in blue, Open, Overrides (0) and Unpack](../../assets/screenshots/scenes/prefab-inspector-banner.png){ width="340" }

![Prefab mode: the breadcrumb Scene > Props.wprf with a Save button, over the Hierarchy and the Viewport](../../assets/screenshots/scenes/prefab-mode.png){ width="620" }

## Inspector

The Inspector shows the selected entity's name and its components, each under a bar that folds it away. The field at the top finds a component or a field by its name.

![The Inspector for the ToyCar: Transform, Model renderer and a behaviour](../../assets/screenshots/getting-started/first-game-behaviour.png){ width="345" }

- **Editing fields**: drag a number to scrub, or **double-click** (or **Ctrl+click**) to type a value. Every edit is an undo step, in a material file too: its edits are written to the file at once, and **Undo** writes back what it held.
- **Changed values**: the arrow beside a value that is not the usual one puts it back.
- **The menu of a component** (the dots in its bar) resets or removes it.
- **Asset fields**: drag an asset from the [Assets panel](assets-panel.md) onto a field, click the field to pick from a list, or click **×** to clear. Images, materials and models show what they look like, in the list and in the field; hold the pointer over a field to see it larger.
- **Add component**: click **Add**, beside the filter, to attach built-in components, **Physics** (`Rigidbody`, `Collider`), or **Behaviour** scripts from your packages.

![The list Pick a texture: a search box, then bricks.png, checker.png, concrete.png and wood.png with their pictures](../../assets/screenshots/editor/asset-picker.png){ width="434" }

![The list of the Add button: a search field, and the components by kind](../../assets/screenshots/editor/add-component-menu.png){ width="260" }

### Several entities

With several entities selected, the Inspector lists the components that all of them have, and an edit goes to all of them:

- A value that is not the same on all of them is marked as mixed (`---` in an asset field).
- Only what you edit is written: one axis of a position, one angle, one flag. Each entity keeps its own values for the rest.
- **Add** gives the component to those that lack it, and **Remove component** takes it from all.
- Each edit is one undo step for all of them.

## Scenes and file dialogs

**File > Save** (`Ctrl+S`) and **File > Open scene** use the OS file dialog when available, or the editor's built-in path/scene picker on headless or minimal desktops.

![The editor's own Save scene as dialog: a path field with res://scenes/main.wscn, Save and Cancel](../../assets/screenshots/getting-started/first-game-save-scene.png){ width="300" }

![The editor's own Open scene dialog: the game's scenes as a list, and Cancel](../../assets/screenshots/scenes/open-scene-fallback.png){ width="436" }
