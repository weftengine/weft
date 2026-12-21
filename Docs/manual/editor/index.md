# The editor

`Weft.Editor` is the visual editor for a game folder: scene hierarchy, 3D viewport, inspector, asset browser, node graph editors, play-in-editor, and game export.

```sh
dotnet run --project Source/Weft.Editor -- [game folder] [--user <folder>]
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
| **Entity** | Create Empty, Point light, Sun, Camera, Physics bodies/triggers |
| **Project** | Settings, Export |
| **Debug** | Physics shapes, RmlUi debugger, Engine objects |

![The Edit menu: Undo, Redo, Cut, Copy, Paste, Paste as child, Duplicate, Delete and Preferences...](../../assets/screenshots/editor/edit-menu.png){ width="330" }

![The Debug menu: Physics shapes and RmlUi debugger (greyed) and Engine objects](../../assets/screenshots/editor/debug-menu.png){ width="330" }

## Shortcuts

Shortcuts can be customized in **Edit > Preferences > Keys**.

| Action | Default | Scope |
| --- | --- | --- |
| Save scene | `Ctrl+S` | Global |
| Undo / Redo | `Ctrl+Z` / `Ctrl+Shift+Z` (or `Ctrl+Y`) | Global |
| Cut / Copy / Paste | `Ctrl+X` / `Ctrl+C` / `Ctrl+V` | Hierarchy / Viewport |
| Duplicate / Delete | `Ctrl+D` / `Delete` | Hierarchy / Viewport |
| Rename entity | `F2` | Hierarchy |
| Reorder sibling up / down | `Alt+Up` / `Alt+Down` | Hierarchy |
| Play / Stop | `F5` | Global |
| Move / Rotate / Scale | `W` / `E` / `R` | Viewport |
| Frame selection | `F` | Viewport |
| Perspective / Orthographic | `5` | Viewport |
| Front / Right / Top view | `1` / `3` / `7` | Viewport |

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
