# The editor

`Weft.Editor` is the visual editor for a game folder: scene hierarchy, 3D viewport, inspector, asset browser, node graph editors, play-in-editor, and game export.

```sh
editor/Weft.Editor [game folder] [--user <folder>]                              # a downloaded engine
dotnet run --project Source/Weft.Editor -- [game folder] [--user <folder>]     # a checkout of it
```

With no game folder, the editor opens the **Start screen** listing recent projects, **Open project...**, and **New project...**.

![The editor with a scene open, each part of its window marked with a number](../../assets/screenshots/editor/overview.png){ width="1000" }

1. **Menu bar**.
2. **Toolbar**: Save, Undo and Redo; the Move, Rotate and Scale tools with their axes, pivot and snapping; Play, Pause, Step and Stop in the middle; Search, Settings and Export at the right.
3. **[Hierarchy](hierarchy-and-inspector.md#hierarchy)**: the entities of the scene as a tree.
4. **[Viewport](viewport.md)**: the scene, with a bar of its own.
5. **[Inspector](hierarchy-and-inspector.md#inspector)**: the selected entity or asset.
6. **[Assets](assets-panel.md)**, and behind it the [Console, the Profiler and the Render graph](play-and-project.md#panels-at-the-bottom).
7. **Status bar**: what the editor is doing, the errors and warnings in the console (click a number to go there), what is selected, where the camera is, and the frame rate.

## Panels and layouts

Drag the tab of a panel to put it elsewhere, beside or behind another; the editor remembers where everything is. The **Window** menu brings back a panel that is hidden, and **Window > Layout** puts all of them in one of four orders: *Default*, *Wide assets*, *Tall viewport* and *Lists on the right*. `F11` gives the whole window to the Viewport, and gives it back.

A panel can have a window of its own, on a second screen for example:

- **To move it out,** drag its tab out of the window and let go, or right-click the tab and choose **Open in a window of its own**. **Window > In a window of its own** does the same.
- **To put several panels in one window,** let go of a tab over a window that is open, or choose **Move to the window of** in the menu of the tab. Inside a window, panels are arranged like in the main one.
- **To bring it back,** close its window: the panel goes back to its place in the main window. **Window > Bring every panel back** does it for all of them, and so does choosing a layout.

Everything works from any of the windows: the shortcuts, the dialogs, and dragging an asset or an entity from one window to another. What you drag lands where you let go; the target is not marked on the way when it is in another window. The windows are there again the next time you open the editor. Where they were on the desktop is remembered on Windows, macOS and X11; Wayland places windows itself.

## Search

`Ctrl+K`, or the field at the right of the toolbar, finds anything by a part of its name: an entity to select, an asset to open, or a command of the menus to run. The arrows move through the results and Enter takes one.

![The search window with the word light: All, Entities, Assets and Commands under the field, and the commands that create a spot light, a point light, a sun and a sky](../../assets/screenshots/editor/quick-search.png){ width="620" }

## Menu bar

| Menu | Actions |
| --- | --- |
| **File** | New scene, Open scene, Save, Save as, New package, New project, Open project, Open recent, Quit |
| **Edit** | Undo, Redo, Cut, Copy, Paste, Paste as child, Duplicate, Delete, Search, Settings |
| **Entity** | What can be added to the scene, plus Hide in the Viewport, Lock against clicks and Show everything: see [the Hierarchy](hierarchy-and-inspector.md#hierarchy) |
| **Navigation** | Bake all volumes, Cancel baking, and which navigation meshes the Viewport shows (none, the selected volumes', every volume's): see [Navigation](../navigation/navigation.md#in-the-editor) |
| **Effects** | Restart every effect, Pause or resume the preview, and which particle effects play in the Viewport while you edit (none, the selected emitters', every emitter's): see [Particle effects](../graphics/particle-effects.md#in-the-editor) |
| **Project** | Settings of the game, Export |
| **Window** | The panels, Viewport alone, windows of their own, Layout |
| **Debug** | Physics shapes, RmlUi debugger, Engine objects, Profiling with Tracy, Luau debugger (see [Debugging scripts](../scripting/debugging.md#in-the-editor)) |

New scene, Open scene (also a double click in the Assets panel), Open project, opening another graph, Quit and the window's close button first ask about what is not saved (the scene, open prefabs, graphs, the project settings), and can save it.

## Shortcuts

Every shortcut is a row of one table, the keymap, and can be changed in **Edit > Settings > Shortcuts**. The menus show the shortcut from the same table, so a label never disagrees with the key. On macOS the primary modifier is Cmd (`Cmd+Z`); everywhere else it is Ctrl.

<!-- keymap:begin (checked against Keymap.Defaults by KeymapTests) -->
| Action | Shortcut | Where |
| --- | --- | --- |
| Undo | Ctrl+Z | Anywhere |
| Redo | Ctrl+Y or Ctrl+Shift+Z | Anywhere |
| New scene | Ctrl+N | Anywhere |
| Open scene | Ctrl+O | Anywhere |
| Save | Ctrl+S | Anywhere |
| Save as | Ctrl+Shift+S | Anywhere |
| Play or stop | F5 | Anywhere |
| Cut | Ctrl+X | Anywhere |
| Copy | Ctrl+C | Anywhere |
| Paste | Ctrl+V | Anywhere |
| Paste as child | Ctrl+Shift+V | Anywhere |
| Duplicate | Ctrl+D | Anywhere |
| Search entities, assets and commands | Ctrl+K | Anywhere |
| The viewport alone, or all the panels | F11 | Anywhere |
| Hide or show the selection in the Viewport | H | Anywhere |
| Show and unlock everything in the Viewport | Alt+H | Anywhere |
| Lock or unlock the selection against clicks in the Viewport | (unbound) | Anywhere |
| Delete | Delete | Hierarchy focused |
| Rename | F2 | Hierarchy focused |
| Move the selection up among its siblings | Alt+Up | Hierarchy focused |
| Move the selection down among its siblings | Alt+Down | Hierarchy focused |
| Rename the selected asset | F2 | Assets focused |
| Delete the selected assets | Delete | Assets focused |
| Back to the previous folder | Alt+Left | Assets focused |
| Forward to the next folder | Alt+Right | Assets focused |
| Undo in the graph editor | Ctrl+Z | Graph editor focused |
| Redo in the graph editor | Ctrl+Y or Ctrl+Shift+Z | Graph editor focused |
| Save the graph | Ctrl+S | Graph editor focused |
| Duplicate the selected nodes | Ctrl+D | Graph editor focused |
| Delete the selected nodes and links, or the keys of a curve | Delete or Backspace | Graph editor focused |
| Clear the selection | Escape | Viewport focused |
| Frame the selection | F | Viewport focused |
| Orthographic or perspective view | Numpad5 or 5 | Viewport focused |
| Front view | Numpad1 or 1 | Viewport focused |
| Back view | Ctrl+Numpad1 or Ctrl+1 | Viewport focused |
| Right view | Numpad3 or 3 | Viewport focused |
| Left view | Ctrl+Numpad3 or Ctrl+3 | Viewport focused |
| Top view | Numpad7 or 7 | Viewport focused |
| Bottom view | Ctrl+Numpad7 or Ctrl+7 | Viewport focused |
| The final picture | Alt+1 | Viewport focused |
| The scene without light | Alt+2 | Viewport focused |
| Wireframe | Alt+3 | Viewport focused |
| Shaded wireframe | Alt+4 | Viewport focused |
| The light alone | Alt+5 | Viewport focused |
| Move tool | W | Viewport focused |
| Rotate tool | E | Viewport focused |
| Scale tool | R | Viewport focused |
| Fly forward | W | Viewport, right mouse button held |
| Fly back | S | Viewport, right mouse button held |
| Fly left | A | Viewport, right mouse button held |
| Fly right | D | Viewport, right mouse button held |
| Fly up | E | Viewport, right mouse button held |
| Fly down | Q | Viewport, right mouse button held |
<!-- keymap:end -->

- **Contexts.** *Anywhere* shortcuts work whichever panel has the keyboard; the others only while that panel is focused. While the right mouse button is held in the viewport the camera flies and the viewport's own keys (W, E, R, F, Escape) are off, so W flies instead of choosing the Move tool.
- **The graph editor takes the keyboard.** While a visual shader or animation graph window is focused, its own shortcuts win over the *Anywhere* ones they share a chord with: Ctrl+Z undoes the graph and not the scene.
- **The game takes the keyboard.** While the game plays and the viewport is focused, the keys are the game's: only Play or stop (F5) works. Click another panel for the other shortcuts; **Save** there ends the game first, and saves the scene that was being edited.
- **Exact modifiers.** A shortcut fires only with exactly its modifiers: Ctrl+Shift+V pastes as a child and does not also paste.
- **Typing.** While a text field is active, no shortcut fires.
- **ImGui's own keys.** Ctrl+A (select all), Shift-click ranges, Ctrl-click and Escape in the hierarchy are multi-select, not keymap rows.

## Settings

**Edit > Settings**, or the gear in the toolbar, opens one window for the settings of the editor and those of the project, by pages. The field over the pages finds a setting by its name. An arrow beside a setting that was changed puts it back.

- **Interface**: the [theme, the accent color](appearance.md) and the scale of the interface.
- **Viewport**: the camera's speed, the tools' axes, pivot and snap steps, and what is drawn over the scene.
- **Shortcuts**: the keys of every action.
- The pages of the project (**Game**, **Start and window**, **Export**, **Import**) are the game's own file: see [Project settings](play-and-project.md#project-settings).

The editor's settings apply at once and are yours, for every project. Those of the project are written with **Apply**.

![The Settings window: the pages at the left, and the Interface page with the theme, the accent color and the scale](../../assets/screenshots/editor/settings-interface.png){ width="760" }

To change a shortcut, click its key on the **Shortcuts** page and press the new one. A key that another action has too is written in red, and its tooltip names that action.

![The Settings window: its pages at the left, and on the Shortcuts page every action with its keys, by where they work](../../assets/screenshots/editor/settings-shortcuts.png){ width="760" }

## In this section

- [Viewport](viewport.md): camera, selection, tools, snapping, view cube, dropping materials on models.
- [Hierarchy and Inspector](hierarchy-and-inspector.md): entity tree, components, prefabs, undo.
- [Assets panel](assets-panel.md): packages, importing files, import settings.
- [Materials and graphs](graphs.md): material inspector, visual shader editor, animation graph editor.
- [Curves](curves.md): the Curve Editor.
- [Play, diagnostics, and project](play-and-project.md): Play mode, Console, Profiler, Render graph, Project settings, Export.
- [Appearance](appearance.md): themes and accent colors.
