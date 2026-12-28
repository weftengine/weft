# Materials and graphs

The editor includes built-in inspectors for materials (`.wmat`) and physics materials (`.wphy`), plus node graph editors for visual shaders (`.vshd`) and animation graphs (`.wagh`), and an editor for skeletons (`.wskl`). Curves (`.wcur`) have [a page of their own](curves.md).

## Material inspector

Select a `.wmat` in the [Assets panel](assets-panel.md) to edit it in the Inspector, under a picture that follows every value while you drag it:

- **Look at it**: drag the picture to turn it, and pick a **Sphere**, a **Cube** or a **Plane** in its corner.
- **Edit it**: shader, parent, alpha mode and double-sided flag under **Material**, the values of the surface, its textures, and the extra layers (clearcoat, sheen, specular and IOR, anisotropy). A bar folds its part away.
- **Put a value back**: the arrow beside a value that was changed gives it the usual value again, or the parent's when the material has one. A name in the accent color marks a value that is not the parent's.

A change is written to the file when you let go, and `Ctrl+Z` takes it back.

![The material inspector: a red ball with the list Sphere in the corner of the picture, then the parts Material, Surface and Textures, and an arrow beside each value that was changed](../../assets/screenshots/graphics/material-inspector-full.png){ width="345" }

See [Materials](../graphics/materials.md) for parameter details.

## Physics material inspector

Select a `.wphy` to edit static/dynamic friction, restitution, density, and surface name.

## Visual shader editor (`.vshd`)

Double-click a `.vshd` file (or click **Edit Visual Shader** in a material using it) to open the Visual Shader Editor tab next to the Viewport.

![The visual shader editor, a tab next to the Viewport: a canvas with Color, Sample Texture and Surface Output nodes, a preview sphere and the status "Compiles"](../../assets/screenshots/graphics/vshd-new.png){ width="900" }

- Add nodes (`const.*`, `input.*`, `texture.sample`, `math.*` → `output.surface`) and connect pins.
- A Sample Texture node shows its texture. Drop another one on it from the Assets panel to change it, and rest the pointer on it to see it larger.
- `F` brings the selected nodes into view, or the whole graph when none is selected. It works in both graph editors.
- Saving writes the `.vshd` and hot-reloads any materials using it. See [Custom material shaders](../graphics/custom-material-shaders.md).

## Animation graph editor (`.wagh`)

Double-click a `.wagh` file to open the Animation Graph Editor tab: blends of clips, and state machines with their transitions.

![The animation graph editor: the states Idle, Move and Jump of a machine with the transitions between them, and the parameters and the selected transition in the side panel](../../assets/screenshots/graphics/anim-graph-editor.png){ width="900" }

- Double-click a state machine, a state that plays a graph, or a sub-graph to open it; the names above the canvas lead back up.
- The parameters are at the top of the side panel, whatever is open. What is selected is below them.
- A mistake is named under the canvas: click it to go there.
- **Try it** plays the graph on a model while you edit it.

See [Animation graphs](../graphics/animation-graphs.md).

## Skeleton editor (`.wskl`)

Double-click a `.wskl` file to open the Skeleton Editor tab: the joints on a model that has them, at rest or while a clip plays, with the sockets, the masks, the constraints, what swings and what each joint is in a person. See [The Skeleton Editor](../graphics/animation.md#the-skeleton-editor).

## When the file changes outside the editor

Both graph editors follow the file: a graph without unsaved changes is read again. If you have unsaved changes, the toolbar says **The file changed on disk** and Save does nothing until you choose **Reload** (your changes are lost) or **Overwrite** (the file's are). Renaming or moving the file in the [Assets panel](assets-panel.md) keeps the graph open at its new path; deleting it closes the graph.
