# Viewport

The Viewport renders the active scene through the editor camera.

## Camera navigation

| Input | Action |
| --- | --- |
| **Right-click + drag** | Look around |
| **Right-click + W A S D Q E** | Fly (hold **Shift** for faster movement) |
| **Middle-click + drag** | Pan |
| **Scroll wheel** | Zoom |
| **F** | Show the selected entity (also while the Hierarchy has the keyboard) |
| **1 / 3 / 7** | Front / Right / Top orthographic-style snap |
| **5** | Toggle perspective / orthographic |

## Selection and gizmos

- **Click** an entity to select it; **drag** on empty space to box-select multiple entities.
- Press **W**, **E**, or **R** (with pointer over the Viewport) to switch between **Move**, **Rotate**, and **Scale** gizmos.
- Dragging a gizmo axis, plane, or ring records a single undo step.
- Hold **Ctrl+Shift** and drag with the left button to put the selection on what is under the pointer: a face of a model's bounding box (not its exact shape), or the ground (height 0) where there is no model. Several entities move as one group, nothing turns, and the whole drag is one undo step.

Right-click an entity for a menu with **Show the selection**, Copy, Cut, Duplicate, Delete and **Create prefab**; on empty ground the menu has Paste and **Create**.

## Tools

The tools are in the toolbar at the top of the window:

- **Move**, **Rotate** and **Scale** (`W`, `E`, `R`).
- **World** or **Local**: the tools go along the axes of the world, or along the entity's own.
- **Center**, **Active** or **Individual**: several entities turn and grow around the middle of them all, around the one selected last, or each around itself.
- **Snap** (the magnet): the tools go in steps, of the size in the field beside it. Each tool has its own.

## The bar of the Viewport

![The bar over the picture, its parts marked with numbers](../../assets/screenshots/editor/viewport-toolbar.png){ width="910" }

1. **Camera**: perspective or orthographic, the six views along an axis, **Show the selection**, and back to where the camera started.
2. **View**: the final picture, or one part of how it is made: unlit, wireframe, the light alone, normals, overdraw, levels of detail and more. See [View modes](../graphics/view-modes.md).
3. **Show**: what is drawn over the scene: the grid, the icons of lights and cameras with the outlines of what is selected, the [bounds of the meshes](../graphics/view-modes.md#bounds-and-frozen-culling), [colliders](../physics/rigidbody-and-colliders.md#in-the-editor), [navigation meshes](../navigation/navigation.md#in-the-editor), and the [particle effects](../graphics/particle-effects.md#in-the-editor) that play while you edit.
4. **Speed**: how fast the camera flies, in metres per second.
5. **Viewport alone** (`F11`): hides the other panels, or shows them again.

While the game plays, a button after **Show** chooses between the game's camera and the editor's.

![The Show list: Grid, Icons and outlines, Bounds of meshes, Freeze the culling, Colliders, Navigation meshes and Particle effects; the last three each have None, Of what is selected, and All](../../assets/screenshots/editor/viewport-show-list.png){ width="380" }

A selected light shows what it reaches: the sphere of a point light, the cones of a spot light, the direction of a sun. The box of a selected [GiVolume](../graphics/global-illumination.md) is drawn too.

## View cube

Click a face on the corner view cube to align the camera to that axis, or drag the cube to orbit.

![The view cube](../../assets/screenshots/editor/view-cube.png){ width="120" }

## Dropping materials on models

Drag a `.wmat` from the [Assets panel](assets-panel.md) onto a model in the Viewport:
- **Drop** to assign the material to the hovered mesh's slot in `MaterialSlots` (adds `MaterialSlots` if missing).
- **Hold Shift + drop** to replace all materials on the model (`ModelRenderer.Material`).

![A material dragged over the toy car's cloth: its box is outlined in light blue and a box under the pointer reads ToyCar > Fabric, with Shift: all materials under it](../../assets/screenshots/editor/viewport-material-drop.png){ width="640" }
*Dropping onto a mesh updates its material slot; holding Shift replaces all materials.*
