# Assets panel

The Assets panel browses the game's `res://` files and `packages/`, imports source assets, and creates new files.

![The Assets panel as cards: folders, a project file and a material](../../assets/screenshots/getting-started/first-game-assets.png){ width="760" }

Switch between **Grid** and **List** views, sort, or resize thumbnails from the view options menu.

![The Assets panel as a list, with date, import status and size](../../assets/screenshots/editor/assets-list.png){ width="760" }

![The view options: sort by, reverse order, grid or list, and the size of a card](../../assets/screenshots/editor/assets-view-options.png){ width="275" }

## Creating assets and packages

Click **+** to create a Folder, Package, Scene, Prefab, Script, Shader, Visual shader, Material, Data record, Curve, String table, Font family, Physics material, Animation graph, or Sound event.

![The + menu of the Assets panel: Folder, Package, Scene, Prefab, Script, Shader, Visual shader, Material, Data record, Curve, String table, Font family, Physics material, Animation graph, Sound event](../../assets/screenshots/editor/assets-new-menu.png){ width="560" }

![A new animation graph in the Assets panel, its name being edited](../../assets/screenshots/assets/new-asset-rename.png){ width="300" }

**Scripts must live in a package** (`packages/<id>/` with a `mod.wmod`). Creating a script outside a package prompts you to pick an existing package or create a new one:

![The question Which package?, with the package mygame in the list and the buttons New package and Cancel](../../assets/screenshots/editor/script-which-package.png){ width="466" }

![The question New package: an id, where the package is made and a line that says the script is made in it next](../../assets/screenshots/editor/new-package-dialog.png){ width="560" }

![After New package from the question: the package garden is in the tree, its folder shows mod.wmod and the new script, whose name is open for editing](../../assets/screenshots/editor/new-package-result.png){ width="760" }

## Importing, renaming, and deleting

- **Import**: drag files from your system file manager onto the Assets panel to copy and import them automatically. A green dot on a card means the imported artifact is up to date.
- **Rename / Move**: right-click > Rename (`F2`) or drag onto a folder. References in scenes, prefabs, and materials update automatically via [UIDs](../assets/assets.md).
- **Delete**: right-click > Delete (or `Delete`) removes the file and its `.wimp` sidecar. The dialog first lists every place that names the files, also in the scene, prefabs and graphs you have open and have not saved. A link to a folder is deleted as a link: the files it leads to stay.

## Import settings

Selecting an imported asset (`.glb`, `.gltf`, `.png`, `.jpg`, `.ktx2`, `.wav`, `.ogg`, etc.) shows its preview and `.wimp` import settings in the Inspector. Edit settings and click **Apply and re-import** (or **Revert** / **Reset**). Changes you have not applied are kept while you look at other assets, until you close the project.

![The Inspector for Lantern.glb: a preview, Import settings (Max size, Optimize meshes) and the information of the import](../../assets/screenshots/assets/import-model.png){ width="345" }

![Max size set to 256: Reset, Apply and re-import, and Revert have appeared](../../assets/screenshots/assets/import-pending.png){ width="345" }

![The Max size list: none, 32, 64, 128, 256, 512, 1024, 2048](../../assets/screenshots/assets/import-maxsize.png){ width="345" }

![The Inspector for weft-mark.png: a preview with its channels and mip level, then the settings sRGB color, Normal map, Compression, Max size, Mip chain, Group, Mip bias, Channels, Keep alpha coverage and Alpha cutoff](../../assets/screenshots/assets/import-texture.png){ width="345" }

A model file with animation clips plays them there: see [Looking at clips in the editor](../graphics/animation.md#looking-at-clips-in-the-editor).

See [Asset import](../assets/import.md) for what each setting does.

A scene, prefab, graph, skeleton, curve or script has a button at the top of the Inspector that opens it, as a double click and **Open** in its context menu do.
