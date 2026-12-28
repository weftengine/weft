# Hierarchy and Inspector

## Hierarchy

The Hierarchy displays the scene as a tree of entities.

![The Hierarchy: a Props entity with a child, under four entities of the scene](../../assets/screenshots/editor/hierarchy-tree.png){ width="312" }

- **Create**: click **Create** (or use the **Entity** menu / right-click empty space) to add an *Empty* entity, *Point light*, *Sun*, *Camera*, a [physics entity](../physics/rigidbody-and-colliders.md#in-the-editor), or a [particle emitter](../graphics/particle-effects.md#in-the-editor) (under *Effects*).

![The Entity menu: Empty, Point light, Sun and Camera](../../assets/screenshots/editor/entity-menu.png){ width="330" }

- **Reparent and reorder**: drag a row onto the middle of another row (blue outline) to make it a child, or onto the upper/lower edge (blue line) to reorder as a sibling. Use **Alt+Up** / **Alt+Down** to move among siblings.

![A row being dragged: a blue line between ToyCar and Props shows where it will go](../../assets/screenshots/editor/hierarchy-drag.png){ width="320" }
*Blue line: insert before as sibling. Blue outline: reparent as child.*

- **Context menu**: right-click a row for Rename (`F2`), Cut, Copy, Paste, Paste as child, Duplicate, Delete, Create prefab, and Create child.

![The right click menu of a row: Rename, Cut, Copy, Paste, Paste as child, Duplicate, Delete, Create prefab and Create child](../../assets/screenshots/editor/hierarchy-context-menu.png){ width="310" }

## Prefabs

Prefab instances appear in **blue** in the Hierarchy. Selecting one shows a prefab banner in the Inspector with **Open** (opens [Prefab mode](../scenes/prefabs.md#in-the-editor)), **Overrides**, and **Unpack**.

![The Hierarchy with Props and its child in blue: the entities of a prefab instance](../../assets/screenshots/scenes/prefab-hierarchy.png){ width="312" }

![An instance of the Props prefab selected: its name in blue, Open, Overrides (0) and Unpack](../../assets/screenshots/scenes/prefab-inspector-banner.png){ width="340" }

![Prefab mode: the breadcrumb Scene > Props.wprf with a Save button, over the Hierarchy and the Viewport](../../assets/screenshots/scenes/prefab-mode.png){ width="620" }

## Inspector

The Inspector shows the selected entity's name, ID, and components.

![The Inspector for the ToyCar: Transform, Model renderer and a behaviour](../../assets/screenshots/getting-started/first-game-behaviour.png){ width="345" }

- **Editing fields**: drag a number to scrub, or **double-click** (or **Ctrl+click**) to type a value. Every edit is an undo step, in a material file too: its edits are written to the file at once, and **Undo** writes back what it held.
- **Asset fields**: drag an asset from the [Assets panel](assets-panel.md) onto a field, click the field to pick from a list, or click **×** to clear. Images, materials and models show what they look like, in the list and in the field; hold the pointer over a field to see it larger.
- **Add component**: click **Add component** at the bottom to attach built-in components, **Physics** (`Rigidbody`, `Collider`), or **Behaviour** scripts from your packages.

![The list Pick a texture: a search box, then bricks.png, checker.png, concrete.png and wood.png with their pictures](../../assets/screenshots/editor/asset-picker.png){ width="434" }

![The Add component menu, with a search field and Behaviour at the bottom](../../assets/screenshots/editor/add-component-menu.png){ width="260" }

## Scenes and file dialogs

**File > Save** (`Ctrl+S`) and **File > Open scene** use the OS file dialog when available, or the editor's built-in path/scene picker on headless or minimal desktops.

![The editor's own Save scene as dialog: a path field with res://scenes/main and Save and Cancel](../../assets/screenshots/getting-started/first-game-save-scene.png){ width="300" }

![The editor's own Open scene dialog: the game's scenes as a list, and Cancel](../../assets/screenshots/scenes/open-scene-fallback.png){ width="200" }
