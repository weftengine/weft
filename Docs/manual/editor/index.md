# The editor

`Weft.Editor` is the visual editor for a game folder: scene hierarchy, 3D viewport, inspector, asset browser, node graph editors, play-in-editor, and game export.

```sh
editor/Weft.Editor [game folder] [--user <folder>]                              # a downloaded engine
dotnet run --project Source/Weft.Editor -- [game folder] [--user <folder>]     # a checkout of it
```

With no game folder, the editor opens the **Start screen** listing recent projects, **Open project...**, and **New project...**.

![The editor with a scene open: menu bar, play controls, Hierarchy, Viewport and its toolbar, Inspector and the bottom dock, each marked with a number](../../assets/screenshots/editor/overview.png){ width="1000" }
*1. Menu bar · 2. Play controls · 3. Hierarchy · 4. Viewport · 5. Viewport toolbar · 6. Inspector · 7. Bottom dock (Assets, Console, Profiler, Render graph).*

## Layout

The default dock layout places the **Hierarchy** on the left, **Viewport** in the center, **Inspector** on the right, and **Assets / Console / Profiler / Render graph** at the bottom. Docked tabs can be dragged and rearranged; the layout saves automatically to `imgui.ini` in the user's local application data folder (`~/.local/share/Weft/Editor` on Linux).

## Menu bar

| Menu | Actions |
| --- | --- |
| **File** | New scene, Open scene, Save, Save as, New package, Open project, Quit |
| **Edit** | Undo, Redo, Cut, Copy, Paste, Paste as child, Duplicate, Delete, Preferences |
| **Entity** | Create Empty, Point light, Sun, Camera, Physics bodies/triggers, Navigation volume/area/obstacle, Effects > Particle emitter |
| **Navigation** | Bake all volumes, Cancel baking, and which navigation meshes the Viewport shows (none, the selected volumes', every volume's): see [Navigation](../navigation/navigation.md#in-the-editor) |
| **Effects** | Restart every effect, Pause or resume the preview, and which particle effects play in the Viewport while you edit (none, the selected emitters', every emitter's): see [Particle effects](../graphics/particle-effects.md#in-the-editor) |
| **Project** | Settings, Export |
| **Debug** | Physics shapes, RmlUi debugger, Engine objects, Luau debugger (see [Debugging scripts](../scripting/debugging.md#in-the-editor)) |

New scene, Open scene (also a double click in the Assets panel), Open project, opening another graph, Quit and the window's close button first ask about what is not saved (the scene, open prefabs, graphs, the project settings), and can save it.

![The Edit menu: Undo, Redo, Cut, Copy, Paste, Paste as child, Duplicate, Delete and Preferences...](../../assets/screenshots/editor/edit-menu.png){ width="330" }

![The Debug menu: Physics shapes and RmlUi debugger (greyed) and Engine objects](../../assets/screenshots/editor/debug-menu.png){ width="330" }

## Shortcuts

Every shortcut is a row of one table, the keymap, and can be changed in **Edit > Preferences > Keys**. The menus show the shortcut from the same table, so a label never disagrees with the key. On macOS the primary modifier is Cmd (`Cmd+Z`); everywhere else it is Ctrl.

<!-- keymap:begin (checked against Keymap.Defaults by KeymapTests) -->
| Action | Shortcut | Where |
| --- | --- | --- |
| Undo | Ctrl+Z | Anywhere |
| Redo | Ctrl+Y or Ctrl+Shift+Z | Anywhere |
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

## Preferences

Open **Edit > Preferences** to configure:
- **General**: camera fly speed, gizmo space/pivot/snap steps, viewport helpers, interface scale, [theme and accent colour](appearance.md).
- **Keys**: rebind any editor action.

![The Preferences window, General: the camera's fly speed, the gizmo's space, pivot and snapping steps, the viewport's helpers and game camera, and the interface scale](../../assets/screenshots/editor/preferences-general.png){ width="650" }

![The Preferences window, Keys: every action with its shortcut](../../assets/screenshots/editor/preferences-keys.png){ width="650" }

## In this section

- [Viewport](viewport.md): camera, selection, gizmos, snapping, view cube, material drag-and-drop.
- [Hierarchy and Inspector](hierarchy-and-inspector.md): entity tree, components, prefabs, undo.
- [Assets panel](assets-panel.md): packages, importing files, import settings.
- [Materials and graphs](graphs.md): material inspector, visual shader editor, animation graph editor.
- [Play, diagnostics, and project](play-and-project.md): Play mode, Console, Profiler, Render graph, Project settings, Export.
- [Appearance](appearance.md): themes and accent colours.
