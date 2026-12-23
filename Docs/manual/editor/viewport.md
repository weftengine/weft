# Viewport

The Viewport renders the active scene through the editor camera.

## Camera navigation

| Input | Action |
| --- | --- |
| **Right-click + drag** | Look around |
| **Right-click + W A S D Q E** | Fly (hold **Shift** for faster movement) |
| **Middle-click + drag** | Pan |
| **Scroll wheel** | Zoom |
| **F** | Frame selected entity |
| **1 / 3 / 7** | Front / Right / Top orthographic-style snap |
| **5** | Toggle perspective / orthographic |

## Selection and gizmos

- **Click** an entity to select it; **drag** on empty space to box-select multiple entities.
- Press **W**, **E**, or **R** (with pointer over the Viewport) to switch between **Move**, **Rotate**, and **Scale** gizmos.
- Dragging a gizmo axis, plane, or ring records a single undo step.

## Toolbar

![The toolbar of the Viewport, with ten numbers](../../assets/screenshots/editor/viewport-toolbar.png){ width="910" }

1. **Tool**: Move (`W`), Rotate (`E`), or Scale (`R`).
2. **Axes**: World or Local gizmo orientation.
3. **Pivot**: Group transform pivot: **Center** (bounding center), **Active** (last selected), or **Individual** (each entity's own origin).
4. **Snap**: Toggle grid/angle/scale snapping.
5. **Snap step**: Step size for the active tool (drag or double-click to type).
6. **Helpers**: Toggle light/camera icons and selection outlines (and the box of a selected [GiVolume](../graphics/global-illumination.md)).
7. **Colliders**: Draw [collider outlines](../physics/rigidbody-and-colliders.md#in-the-editor) for **Off**, **Selected**, or **All**.
8. **Show**: A list of what the Viewport draws on top of the scene: the [navigation mesh](../navigation/navigation.md#in-the-editor) and the [particle effects](../graphics/particle-effects.md#in-the-editor) that play while you edit, each as **Off**, **Selected** or **All** (the same choices as the *Navigation* and *Effects* menus).
9. **Projection**: Perspective or Orthographic (`5`).
10. **Camera speed**: Fly speed in metres per second.

When the Viewport is too narrow for the whole toolbar, it goes on in a second row instead of being cut off.

![The Show list: Navigation meshes and Particle effects (preview), each with Off, Selected and All](../../assets/screenshots/editor/viewport-show-list.png){ width="215" }
*The Show list of the toolbar.*

## View cube

Click a face on the corner view cube to align the camera to that axis, or drag the cube to orbit.

![The view cube](../../assets/screenshots/editor/view-cube.png){ width="120" }

## Dropping materials on models

Drag a `.wmat` from the [Assets panel](assets-panel.md) onto a model in the Viewport:
- **Drop** to assign the material to the hovered mesh's slot in `MaterialSlots` (adds `MaterialSlots` if missing).
- **Hold Shift + drop** to replace all materials on the model (`ModelRenderer.Material`).

![A material dragged over the toy car's cloth: its box is outlined in light blue and a box under the pointer reads ToyCar > Fabric, with Shift: all materials under it](../../assets/screenshots/editor/viewport-material-drop.png){ width="640" }
*Dropping onto a mesh updates its material slot; holding Shift replaces all materials.*
