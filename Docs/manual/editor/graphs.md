# Materials and graphs

The editor includes built-in inspectors for materials (`.wmat`) and physics materials (`.wphy`), plus node graph editors for visual shaders (`.vshd`) and animation graphs (`.wagh`), and an editor for skeletons (`.wskl`).

## Material inspector

Select a `.wmat` in the [Assets panel](assets-panel.md) to edit its shader, parent material, alpha mode, double-sided flag, PBR surface parameters, and texture slots with a live 256×256 preview sphere.

![The material inspector: a preview sphere, then Shader, Parent, Alpha mode, Double sided, the Surface values and the texture slots](../../assets/screenshots/graphics/material-inspector-full.png){ width="345" }

See [Materials](../graphics/materials.md) for parameter details.

## Physics material inspector

Select a `.wphy` to edit static/dynamic friction, restitution, density, and surface name.

## Visual shader editor (`.vshd`)

Double-click a `.vshd` file (or click **Edit Visual Shader** in a material using it) to open the Visual Shader Editor tab next to the Viewport.

![The visual shader editor, a tab next to the Viewport: a canvas with Color, Sample Texture and Surface Output nodes, a preview sphere and the status "Compiles"](../../assets/screenshots/graphics/vshd-new.png){ width="900" }

- Add nodes (`const.*`, `input.*`, `texture.sample`, `math.*` → `output.surface`) and connect pins.
- Saving writes the `.vshd` and hot-reloads any materials using it. See [Custom material shaders](../graphics/custom-material-shaders.md).

## Animation graph editor (`.wagh`)

Double-click a `.wagh` file to open the Animation Graph Editor tab to choose clips (of the model or of any other file), blend them and build state machines. See [Animation](../graphics/animation.md).

## Skeleton editor (`.wskl`)

Double-click a `.wskl` file to open the Skeleton Editor tab: the joints on a model that has them, at rest or while a clip plays, with the sockets, the masks and what each joint is in a person. See [The Skeleton Editor](../graphics/animation.md#the-skeleton-editor).

## When the file changes outside the editor

Both graph editors follow the file: a graph without unsaved changes is read again. If you have unsaved changes, the toolbar says **The file changed on disk** and Save does nothing until you choose **Reload** (your changes are lost) or **Overwrite** (the file's are). Renaming or moving the file in the [Assets panel](assets-panel.md) keeps the graph open at its new path; deleting it closes the graph.
