# The editor

!!! warning "Very bare-bones for now"
    The editor is bare-bones for now: files are brought in by [dragging them from the system](#bringing-files-in) and their [import settings](#import-settings) are a small form in the inspector (there is no import dialog); materials and animation graphs are edited as node graphs, but there is no logic graph and no timeline (a game is [exported](#exporting-a-game) from its Export dialog or from the command line). See [What is not here](#what-is-not-here).

`Source/Weft.Editor` is an ImGui editor for a game folder. It is a CoreCLR program (a tool, never published with NativeAOT) built on [Dear ImGui with docking](../../engine/devtools.md), [ImGuizmo, ImPlot and imnodes](../../engine/devtools.md#implot-imguizmo-and-imnodes),
[`Weft.Host`](../../engine/hosting/runtime.md#wefthost-what-runs-a-game) and the [scene format](../../engine/core/ecs.md#editing-hierarchy-copies-snapshots-and-scenes).

```sh
dotnet run --project Source/Weft.Editor -- [game folder] [--user <folder>]
```

With no game folder the editor shows its [start screen](#the-start-screen-and-opening-a-project).

![The editor with a scene open: menu bar, play controls, Hierarchy, Viewport and its toolbar, Inspector and the bottom dock, each marked with a number](../../assets/screenshots/editor/overview.png){ width="1000" }
*The editor on a game with a few models. The numbers are explained below.*

1. **Menu bar.** *File* (scenes, projects), *Edit* (undo, clipboard, Preferences), *Entity* (make entities), *Project* (Settings and Export) and *Debug* (engine objects). Its right end shows the open scene, with a `*` when it has unsaved changes.
2. **Play controls.** Play, Pause, Step and Stop: the scene runs in the Viewport. See [Play](#play).
3. **Hierarchy.** The scene as a tree of entities. *Create* makes one; drag a row to reparent or reorder.
4. **Viewport.** The world as the editor's camera sees it, with the gizmo on the selection, the view cube in the corner and a ground grid.
5. **Viewport toolbar.** The tool, axes, pivot, snapping, helpers, projection and camera speed (see [The viewport](#the-viewport)).
6. **Inspector.** The components of the selected entity, or the import settings and preview of the selected file.
7. **The bottom dock.** Tabs for the **Assets** panel, the **Console**, the **Profiler** and the **Render graph**. Graph editors open as tabs next to the Viewport.

The layout (a dock space: hierarchy on the left, inspector on the right, the viewport in the middle, tabs of assets, console, profiler and render graph below) is saved to `imgui.ini` in
`~/.local/share/Weft/Editor` (the platform's local application data folder); the first run, with no file, builds the default one, with the Assets tab selected in the bottom dock. Quitting with unsaved changes asks first.

The editor's window has the Weft mark as its icon (the compact mark of [the brand page](../../contributing/brand.md), embedded in `Weft.Host` and set through `Window.SetIcon`). What the title bar or the task bar shows of it is up to the
platform; a driver that has no window icons shows none.

**The font.** The editor writes with Inter, the same file the engine's game UI uses (it is read out of `Weft.UI.dll`, there is one copy), 15 points high, through `ImGuiHost.UseFont`. Dear ImGui draws each glyph at
the size it has on the screen (the window's pixel density and the *interface scale* of the [preferences](#preferences) included), so text stays sharp on a high-density display and at any scale. Only the editor does
this: the [dev tools](../../engine/devtools.md) inside a running game keep Dear ImGui's built-in font.

**The theme.** The editor has three looks, **Dark** (the one it started with), **Slate** (a cooler, bluer dark) and **Light**, and an accent colour you choose: see [Appearance: themes and the accent](appearance.md). `EditorTheme.Apply()` (called once when the editor starts) gives Dear ImGui the editor's geometry and the colours of the theme in the [preferences](#preferences); a change in Preferences applies at once. This page describes the Dark look: a charcoal palette (`#1E2025` windows, `#15171B` for fields and child areas, `#2E313A` borders), compact
spacing, lightly rounded corners (3 pixels for fields and buttons, 4 for popups, none for windows), and **one** accent colour, a blue (`EditorTheme.Accent`, `#4C8BF5` by default, with a hovered and an active shade). The accent marks
what is on or chosen: check marks and slider grabs, the overline of the focused tab, a docking target, a toggle button that is on, a selected row, the keyboard navigation cursor. Everything else is a grey of the same family, so a panel never has a second
colour competing with it. **Rows** (a node of the hierarchy, a folder of the tree, an entry of a list) have three states in that one family (`EditorTheme.PushRow`): under the pointer, a light wash; selected, the accent at 42 percent, so the text on it stays readable;
selected and under the pointer, a brighter accent, so the hover never hides the selection. The framed headers of the inspector's components stay neutral grey (`PushPanelHeader`). The visual shader editor draws its canvas, nodes and links in the same greys (`GraphStyle`), with a colour for each category of node and each pin type that is its own (below).

**Forms** (the inspector, project settings, import settings, preferences, export) have the **labels in a column on the left** and the fields on the right, stretched to the edge of the window. The label column is 40 percent of the
width of the window (not less than seven and not more than thirteen lines of text) and ends at the same place in every row of a window, so the fields line up, whatever the indent of the row; a label that does not fit is cut with an ellipsis and
its tooltip has the whole text. Where the window is too narrow for two columns, the label goes on the line above its field instead. Checkboxes are in the field column too, and a vector field keeps its red, green and blue axis bars.
Every form goes through `Gui.Field` (or `Gui.FieldCheckbox`), which draws the label and sizes the next widget; `FormLayout.Columns` is the arithmetic, tested without a window.

**The keyboard cursor.** The rectangle ImGui draws on the widget the keyboard would act on is hidden whenever the mouse is in use (a click, a drag, a move of the pointer, the wheel) and stays hidden until a key that moves through the widgets goes down (Tab, the arrows,
Enter, Space): a mouse user never sees it, a keyboard user does (`Gui.HideNavCursorWhileMouseIsUsed`, once a frame).

## A tour of the panels

This tour goes through the editor panel by panel, with pictures. The sections after it ([The panels](#the-panels) and the ones that follow) are the reference: every behaviour, in detail.

### The Hierarchy

![The Hierarchy: a Props entity with a child, under four entities of the scene](../../assets/screenshots/editor/hierarchy-tree.png){ width="312" }

The scene as a tree. Each row has the icon of what the entity is (a sun, a camera, a model, an empty entity), and a triangle opens a parent. **Create** (the button above the tree) makes an *Empty* entity, a *Point light*, a *Sun* or a *Camera*, or an entity with [physics](../physics/rigidbody-and-colliders.md#in-the-editor) under **Physics** (*Static box*, *Box body*, *Sphere body*, *Capsule body*, *Trigger zone*); the same entries are in the *Entity* menu and in a right click on the empty space.

![The Entity menu: Empty, Point light, Sun and Camera](../../assets/screenshots/editor/entity-menu.png){ width="330" }

**Dragging a row** reorders and reparents. While you drag, the Hierarchy shows where the row will land: a thin blue line between two rows puts it there (in the upper or lower quarter of a row), a blue outline round a whole row makes it that row's child.

![A row being dragged: a blue line between ToyCar and Props shows where it will go](../../assets/screenshots/editor/hierarchy-drag.png){ width="320" }
*Dragging Lantern onto the upper edge of Props: the line says "before Props, as a sibling"; the middle of the row would make it a child.*

**Alt+Up** and **Alt+Down** move the selection one place up or down among its siblings, and every move is one undo step. A right click on a row opens the menu:

![The right click menu of a row: Rename, Cut, Copy, Paste, Paste as child, Duplicate, Delete, Create prefab and Create child](../../assets/screenshots/editor/hierarchy-context-menu.png){ width="310" }

**Try it: a parent that holds two models**

1. *Create > Empty*, press **F2** and name it `Props`.
2. Drag **WaterBottle** onto the middle of the `Props` row: it becomes a child (the row gets a triangle).
3. Drag **Lantern** onto the same row too. Ctrl+Z undoes a move, one step at a time.
4. Select `Props` and move it: its children follow, because a child's position is relative to its parent.

### The viewport

The world drawn by the editor's own camera. **Right mouse button** looks around and, with **W A S D Q E**, flies (Shift is faster); the **middle button** pans and the **wheel** zooms. A click selects the entity under the pointer, a drag on empty space draws a selection box, and **F** frames the selection.

![The toolbar of the Viewport, with nine numbers](../../assets/screenshots/editor/viewport-toolbar.png){ width="760" }

1. **Tool**: Move, Rotate or Scale (the keys **W**, **E**, **R** with the pointer over the Viewport).
2. **Axes**: the gizmo works in the world's axes or in the entity's own.
3. **Pivot**: what a group of several selected entities turns around (*Center*, *Active* or *Individual*, see [Group transforms](#group-transforms)).
4. **Snap**: on or off.
5. **The snap step** (0.5 m here; each tool has its own: drag the field, or double click it to type).
6. **Helpers**: icons for lights and cameras, and the outlines of the selected entities.
7. **Colliders**: which [collider outlines](../physics/rigidbody-and-colliders.md#in-the-editor) to draw: *Off*, *Selected* (the default) or *All*.
8. **Perspective or orthographic**: the same as the **5** key.
9. **Camera speed**, in metres per second.

The **gizmo** appears on the selection: drag an arrow to move along an axis, a square to move in a plane, a ring to rotate. A drag is one undo step.

The **view cube** in the corner shows the camera's orientation; click a face to look along that axis, or drag it to turn the camera.

![The view cube](../../assets/screenshots/editor/view-cube.png){ width="120" }

**Dropping a material on a mesh.** Drag a `.wmat` from the Assets panel over a model in the Viewport: the mesh under the pointer gets a blue outline, and a tooltip says which entity and which material slot the material would replace (`Floor > Wood`).

![A material dragged over the toy car's cloth: its box is outlined in light blue and a box under the pointer reads ToyCar > Fabric, with Shift: all materials under it](../../assets/screenshots/editor/viewport-material-drop.png){ width="640" }

*The cloth is the mesh under the pointer, so the drop would replace the slot `Fabric` of `ToyCar`.*

Let go and that slot of the entity's [Material slots](../graphics/materials.md#one-material-for-each-part-of-a-model) takes the material (the component is added when the entity has none), as one step of **Edit > Undo**, and the entity is selected. **Hold Shift** while you drag and let go (the tooltip reads `Floor > all materials`) to replace every material of the model instead: that sets the *Material* of its *Model renderer*. On an instance of a [prefab](../scenes/prefabs.md) it is an override of the instance, like any change in the Inspector. A drop on an entity that has no model (a light, a camera), on empty space, or on a slot beyond the first sixteen, changes nothing and the tooltip says why.

**Try it: look from the top**

1. Click the car in the Viewport to select it, then press **F**: the camera flies to it.
2. Click the *top* face of the view cube (or press **7**): the view is from above. Press **5** for an orthographic view, **1** for the front.
3. Click the **Snap** button, set the step to 1 m, and move the car with the gizmo: it jumps from metre to metre.

### The Inspector

![The Inspector for the ToyCar: Transform, Model renderer and a behaviour](../../assets/screenshots/getting-started/first-game-behaviour.png){ width="345" }

The selected entity's name and number, then its components under headers you can open and close. A field is a number (drag it to change it, or **double click**, or Ctrl+click, to type), a checkbox, a colour, a list, or a file: the model of a *Model renderer* is a button that takes a file dragged from the Assets panel. **Add component** at the bottom lists the components and, under *Behaviour*, the scripts of your packages; **Physics** has *Rigidbody*, *Collider* and both at once, and the forms of the two are described in [Rigidbodies and colliders](../physics/rigidbody-and-colliders.md#in-the-editor).

![The Add component menu, with a search field and Behaviour at the bottom](../../assets/screenshots/editor/add-component-menu.png){ width="260" }

A component's header has a right click menu (*Reset to default*, *Remove component*), and a field has *Reset to default* too. See [The inspector](#the-inspector) and [Behaviours](../scripting/behaviours.md).

### The Assets panel

![The Assets panel as cards: folders, a project file and a material](../../assets/screenshots/getting-started/first-game-assets.png){ width="760" }

Files as **cards** or as a **list** (the button at the right of the search field), a folder tree on the left, **Back** and **Forward** like a browser, a path you can click, and **+** to make things.

![The Assets panel as a list, with date, import status and size](../../assets/screenshots/editor/assets-list.png){ width="760" }

![The view options: sort by, reverse order, grid or list, and the size of a card](../../assets/screenshots/editor/assets-view-options.png){ width="275" }

The **+** menu makes a folder and every kind of file the engine can start from nothing:

![The + menu of the Assets panel: Folder, Package, Scene, Prefab, Script, Shader, Visual shader, Material, Data record, Curve, String table, Font family, Physics material, Animation graph, Sound event](../../assets/screenshots/editor/assets-new-menu.png){ width="560" }

**File > New package...** (and **Package...** in this menu) makes a [package](#packages) of the game. A script asked for in a folder that is not in a package asks *Which package?* first.

The file appears at once, with its name open for editing:

![A new animation graph in the Assets panel, its name being edited](../../assets/screenshots/assets/new-asset-rename.png){ width="300" }

**Try it: find and import a file**

1. Open `models` (double click). The cards of the models have a green dot: imported, up to date.
2. Type `Toy` in the search field: only files of the folder shown whose name matches stay. Press the cross to clear it.
3. Click **List** in the view options to see the *Status* column, then click the **Back** arrow to return to the folder you came from.
4. Click `ToyCar.glb`: the Inspector shows its preview and [import settings](#import-settings).

### The Console

![The Console: log lines with the time, the source in brackets and a level filter](../../assets/screenshots/editor/console.png){ width="760" }

The log, filtered by level (the list at the left; *Clear* empties it). A line has its time, its source in brackets (`[Editor]`, `[Import]`, `[Prefab]`) and the message; a warning is yellow with a triangle. While an import runs, its header shows the progress and a *Cancel import* button.

### The Profiler

![The Profiler: the graphics adapter, the frame rate and the frame time plotted](../../assets/screenshots/editor/profiler.png){ width="760" }
*Taken on a software renderer (llvmpipe), which is why the frame time is long.*

The adapter, the frame rate and a plot of the frame times, then the GPU time of every render pass stacked over the last 240 frames, with a table (scroll down).

### The Render graph

![The Render graph: a node for every pass of the last frame, with links for the resources they pass on](../../assets/screenshots/editor/render-graph.png){ width="760" }

A node for every pass of the last frame of the viewport, and a link from the pass that last wrote a resource to the passes that read it. It is read-only, and is what to look at when a shadow or an effect is missing: a pass that did not run has no node. A sun with shadows adds its cascade passes:

![The Render graph with the shadow cascade passes of a sun](../../assets/screenshots/editor/render-graph-sun.png){ width="760" }

### Play

![The four buttons at the top: Play, Pause, Step and Stop](../../assets/screenshots/editor/play-controls.png){ width="200" }

**Play** (F5) runs the scene in the Viewport, through its main camera; **Pause** holds it, **Step** runs one frame and stops again, and **Stop** brings the scene back as it was: nothing a game does while it plays is kept. See [Play](#play) below for what the editor changes while a game runs.

### Engine objects

![The Engine objects window: an object chosen in a list, its undo and redo, and its properties](../../assets/screenshots/editor/engine-objects.png){ width="482" }

![The Debug menu: Physics shapes and RmlUi debugger (greyed) and Engine objects](../../assets/screenshots/editor/debug-menu.png){ width="330" }

*Debug > Engine objects* opens a window on the session's objects (the world, the UI, physics, audio, assets, input, network and the settings). *Physics shapes* and *RmlUi debugger* in the same menu are greyed until a game plays. See [Engine objects](#engine-objects).

## The panels

- **Viewport.** The world drawn into an image that ImGui shows as a texture (`RenderTarget.Texture`; one image per frame in flight, so the GPU never samples what the frame is writing). The editor's camera is not an
  entity: right mouse button looks around and, with W A S D Q E (Shift is faster), flies; middle button pans; the wheel zooms; F frames the whole selection (every selected entity's bounds, or the origins of those with no model). A click that does not drag picks the entity under the pointer:
  a ray against the models' bounds (measured from the file, so no GPU is needed), and a small sphere for entities that have no model (lights, cameras, empty entities). Ctrl-click toggles the entity in the
  [selection](#selection), Shift-click adds it, and a click on nothing clears the selection (unless Ctrl or Shift is held). **Dragging from empty space** (not on an entity, not on the gizmo) draws a selection box;
  letting go selects every entity whose bounds touch it (its model's bounds, projected; an entity without a model counts by its origin) and that is in front of the camera: with Ctrl the box toggles them, with Shift
  it adds them, otherwise it replaces the selection. Escape clears the selection (while a box is being dragged it cancels the box instead). **ImGuizmo** moves, rotates and scales the whole selection
  (W, E and R choose; local or world axes; optional snapping; the *Pivot* box chooses where a group turns, see [Group transforms](#group-transforms)); a drag is one undo step. The view cube in the corner turns the camera, and clicking one of its faces looks along that axis. The helpers drawn as debug lines (a ground grid, the bounds of every selected entity,
  the active one brighter) and the [icons](#viewport-views-snapping-and-icons) over lights, the sun, cameras and sound can be turned off with *Helpers* (they are not drawn while the game plays). Dropping a `.glb` or `.gltf` from the assets panel makes an entity at the point of the ground under the pointer; dropping a `.wmat` on a model puts the material on the mesh under the pointer (a ray against the boxes of the model's mesh instances, `Picking.PickPart`; Shift: on the whole model; see `MaterialDrop`); dropping model files **from the system** copies them into the game, imports them and does the same (see [Bringing files in](#bringing-files-in)).
- **Project settings** (*Project > Settings...*). A floating window that edits the game's `game.wgam`: see [Project settings](#project-settings).
- **Hierarchy.** The scene as a tree: click to select, **Ctrl-click to toggle, Shift-click to select a range** (in the order the tree shows, so entities inside a collapsed branch are skipped), **drag on the empty space to
  select with a box**, Ctrl+A for all and Escape for none. Double click or F2 renames the active entity, Ctrl+X, Ctrl+C, Ctrl+V and Ctrl+D cut, copy, paste and duplicate the selection (see [Copy and paste](#copy-and-paste)), **Delete removes every selected entity as one undo step** ("Delete 3 entities"), right click
  opens the menu, each row has the [icon](#icons) of what the entity is, and **dragging a node drags the whole selection** (or only that node when it is not selected, and **without selecting it first**: a row is selected when the button is let go, so a press that turns into a drag leaves the selection alone) **onto another to make them children** (onto the empty space below to make them roots), as one step.
  **Order of siblings.** Dragging also puts an entity **between** two rows: a thin blue line shows where it will go (in the upper or lower quarter of a row), a blue outline on the whole row means it will become a child of it. It works across parents too: the entity becomes a child of the row's parent at that place, and an entity dropped on the lower edge of an expanded row becomes that row's first child. Several selected entities keep the order the tree shows them in. **Alt+Up** and **Alt+Down** (Option on macOS) move the selection one place up or down among its siblings. Every move is one undo step (undo puts the entity back in the parent and the place it had), the order is what the scene file holds, and a script that goes through `world:children` sees it. See [the order of entities](../scenes/scenes.md#the-order-of-entities).
  *Prefab instances.* The parts an instance gets from its prefab keep the order the prefab gives them, and stay before whatever was added to the instance: the hierarchy refuses (a tooltip says why) a drop that would move a part, or put an added entity ahead of one. What was added to an instance can be put in any order among itself, and the instance itself can go anywhere among its siblings.
  A right click on a row has *Rename*, *Cut*, *Copy*, *Paste*, *Paste as child*, *Duplicate*, *Delete*, *Create prefab...* and *Create child* (with their shortcuts); a right click on the empty space has *Paste* and the entities that can be made, the same as the *Create* button.
  An entity keeps its place in the world when it changes parent, and a name a sibling already has is made unique, also between the entities that move together.
- **Inspector.** The components of the selected entities, drawn from the registry's descriptions: see [The inspector](#the-inspector). With several entities selected it shows the active entity's components
  that all of them have, and an edit changes every one. It follows the selection that changed last: click a file in the Assets panel and it shows that file's [import settings](#import-settings) and a preview instead; click an entity and the components are back.
- **Assets.** The files of the game: a folder tree on the left and the folder shown as a grid or a list on the right, where files and folders are made and deleted. See [The Assets panel](#the-assets-panel). Double click a `.wscn` to open it; drag a model into the viewport, or any file onto an asset field of the inspector (see [Asset fields](#asset-fields)); drop files from the system on the panel to add them to the folder it shows (see [Bringing files in](#bringing-files-in)).
- **Console.** The log, filtered by level; while files are being imported its header shows the progress and a *Cancel import* button.
- **Profiler.** The dev overlay's ImPlot plots: frame times, and the GPU time of every pass stacked over the last 240 frames, with the table. A line at its top says whether the Tracy profiler is connected; **Debug > Profiling with Tracy...** explains how to connect its viewer ([Profiling with Tracy](../../engine/core/tracy.md)).
- **Engine objects** (*Debug > Engine objects*). A floating window that inspects the session's engine objects (the world, the UI, physics, audio, assets, models, input actions, network, Steam and the settings) through their registered properties: see [Engine objects](#engine-objects).
- **Render graph.** The last viewport frame's render graph as a read-only imnodes view: a node for each pass that ran, its inputs and outputs, and a link from the pass that last wrote a resource to the passes that read it.

## The Assets panel

The panel shows the game's virtual file system: `res://` (the game folder) and each mounted package as `mod://id`. The top row has **Back** and **Forward** (the folders shown before, as in a browser; the
mouse's side buttons over the panel, and Alt+Left and Alt+Right with the panel focused, do the same), **Up**, the **path** as links (`Game / models`: click a folder to go there, or drop files on it to move them
there; a path too long for the room starts with `...`), **+** (the New menu), a **search** field with a cross that clears it, and the **view options** button. The left side is the folder tree (it opens the way to the folder shown, the folder
shown is highlighted and a row is highlighted over its whole width under the pointer; drag its right edge to make the column wider or narrower, and the editor remembers the width with the layout). The right side is
the folder shown, as **cards** or as a **list**. The view options choose what the files are sorted by (name, type, date modified, size), whether the order is reversed (folders always come first, by name), grid or
list, and the size of a card (Ctrl and the mouse wheel over the files change it too). A line at the bottom counts the rows and the selected ones (`12 items, 2 selected`), and says what the last operation did. Everything the panel decides is in
`AssetBrowserModel`, which the tests drive with a project and no window.

**A card** is a dark rounded tile with the picture of the file (or its [icon](#icons)) in the middle, a thin bar under it in the colour of the kind of file (read from the kind's own icon, so a new kind of file gets its
colour with its icon), the name centred on up to two lines (a name that does not fit ends with `...`, and breaks after a space, a dot, an underscore or a hyphen where there is one). The
extension and the picture already say what a file is, so the card writes no kind under the name. The card under the pointer is lighter, and a selected one has the accent colour for its border and a wash of it. Hover a card for its name, kind, size, date and path. The list has the name (with its icon), the date modified, the import status and the size: no type column, because the icon and the extension say it (the tooltip has the type, and the view options can still sort by it).

**What is listed.** The folders and files under the folder shown, as the game sees them. Left out: names that start with a dot, the `.wimp` import settings (they follow their asset), and the **import cache**: the
`imported/` folder of the game and of each package. The cache belongs to the importer: nothing in it is shown, opened, moved or deleted from here (a folder that merely happens to be called `imported` deeper in the
game is an ordinary folder). Which file is which kind comes from the one table of formats (`AssetFormats`, described in [File formats](../assets/formats.md)): the tooltip's *Type* line says *Scene*, *Material*,
*PNG image*, *Luau script*…; a file no format knows is listed by its extension (`TXT file`). Each kind has an [icon](#icons) in the tree, the list, the tiles and the menus.

**Import status.** A file an importer takes (a model, an image, a sound, a shader) has a dot on its card (hover the dot for what it says and what to do) and a word in the list: *imported*, *changed* (the file or its `.wimp` is newer than the artifact: *Re-import*
in the context menu imports it again, [on a worker thread](#import-settings)) or *not imported*. The status is looked at when the files change (the hot reloader reported changes, an import ended, the editor wrote a file) and a few files per frame, never by
a timer, because it reads and hashes the file. While a drop's import runs nothing is read.

**Imported by itself.** A file made or changed in the editor does not wait for *Re-import*. What the editor writes (a document from the **New** menu, a graph that was saved) is imported at once, and what appears or changes on disk
while the editor runs is imported when the file watcher sees it. Only the assets an importer takes and whose artifact is missing or not current are imported (the others, and the rest of the project, are left alone; so is a file you never
imported in a project that was never imported), plus what was imported before and depends on them. The work is one job on a worker thread, so a model or a texture never stops the window: the console header shows its progress, the card's status says
*not imported* until it ends and *imported* after, and what follows (a model read again, a material following its shader) waits for it. Several changes meanwhile are gathered into the next job, and files wait while a drop, a *Re-import* or an export has the
importer, or while the game is playing (a running game imports in place, as before). A file the importer refuses stays *not imported* with the reason in the console, and *Re-import* in the context menu tries again.

**Sub-assets.** What an import makes from one asset and keeps beside its artifact, a model's textures (`imported/models/car.glb/0.wtex`), can be shown under the asset: *Show sub-assets* in its context menu (a `+` on
the tile says there are some). They are read-only rows named as the sidecar names them (`texture/albedo`), can be dragged where a texture is taken, and go with their asset when it is deleted; they cannot be deleted
or renamed alone.

**Selecting.** A click selects one row; Ctrl-click toggles one; Shift-click selects from the row clicked before to this one in the order shown (Ctrl+Shift adds the range); a click on empty space clears. Dragging a
selected row carries the whole selection (an `ASSETS` payload, one path a line); dragging an unselected row selects it and carries only it (`ASSET`, one path). A drag can be dropped on a folder card, a folder of the tree, or a
link of the path.

**Right click.** On a file or folder: open, *Show sub-assets*, *Re-import*, **New** (the same submenu as on empty space), *Rename*, *Change extension...*, *Delete...*, *Copy path* and *Show in file manager* (the folder, through the system's
URL opener; greyed with the reason for what is inside a pack). On empty space: **New**, *Refresh*, *Copy path* and *Show in file manager* for the folder shown. An entry that is greyed says why when you hover it.

**Package files.** The game's own packages (`res://packages/id`, `res://dev_mods/id`) are also mounted read-only at `mod://id`. Seen that way, a file is the same file as the one under `res://`, which is writable, so
renaming, moving, deleting and making files work on `mod://base_game/main.luau` as on `res://packages/base_game/main.luau` (the browser writes through the `res://` path: `AssetBrowserModel.WritableAlias`).
What stays read-only is what has no writable path: a pack, and the mods the player installs (a zip, or a folder under `user://`), which are not edited from the project; the menu entries are greyed and their tooltip says which it is.

### New

*+ New* in the bar, and a right click on empty space, offer a folder and the documents the engine can start from nothing. Each is written through the writer of its own document class (never from a string typed in
the editor), has its UID in its root, and is checked by the reader of its format in the tests:

| New | Makes | It needs |
| --- | --- | --- |
| Scene | an empty `.wscn` | |
| Prefab | a `.wprf` with one entity at the origin, named after the file | |
| Script | a `.luau` that is a [behaviour](../scripting/behaviours.md): every callback written out as a comment and a working `on_update` that turns the entity by a `speed` property. Drop it on an entity to try it; to write a package's entry script instead (it runs once, and sets up systems), delete the behaviour and write plain statements | a package: in a folder that is not in one it asks which ([Packages](#packages)) |
| Shader | a `.slang` custom material shader that defines `evaluateMaterialGraph` (see [Custom material shaders](../graphics/custom-material-shaders.md)) | |
| Visual shader | a `.vshd` that starts with a colour, a texture sample and the surface output | |
| Material | a `.wmat` with no shader (it uses the built-in PBR one; pick a custom shader in its inspector) | |
| Data record | a `.wdat` of the type you pick | the types the packages' schemas declare that can start empty (a type with a required field is not offered) |
| Curve | a `.wcur`, a line from 0 to 1 | |
| String table | a `.wloc` with no entries, in the language you pick | |
| Font family | a `.wfnt` with one regular face, the font you pick | a `.ttf` or `.otf` font in the project or a package |
| Physics material | a `.wphy` with the default friction, restitution and density | |
| Animation graph | a `.wagh` that starts with a clip sample and the pose output | |
| Sound event | a `.wsfx` with no clip yet and the format's defaults written out (bus `sfx`, 3D, no loop, no cooldown); add `<Clip path="res://..."/>` lines, see [Sound events](../audio/sound-events.md) | |

The file is made **at once**, in the folder shown, with a default name nothing there has (`New Material.wmat`, `New Material 2.wmat`...), and is selected, scrolled to, and its name is open for editing on its card: type
a name and press Enter (or click elsewhere) to rename it, or press Escape to keep the default one. A name that is empty, has a slash, starts with a dot, has a character that is not allowed on every system or is already there is
refused with the reason (the field turns red and says why while you type). Nothing is made while the game plays, or in a read-only part of the game (a pack, an installed mod). A template that fails leaves nothing behind.

### Packages

![The question New package: an id, where the package is made and a line that says the script is made in it next](../../assets/screenshots/editor/new-package-dialog.png){ width="560" }

A game's scripts and content live in [packages](../packages/packages.md): a folder under `packages/` with a `mod.wmod`. **File > New package...** (also *+ > Package...* in the Assets panel) asks for the package's **id** (lowercase letters, digits and underscores, up to 64: the name of its folder and of its `mod://id/` address; the field is red and says why for an id with other characters, one the engine keeps for itself such as `engine` or `res`, or one a package already has). *Create* makes `packages/<id>/mod.wmod` with only what a manifest needs:

```xml
<Mod id="garden" name="Garden" version="0.1.0"/>
```

The game's own `game.wgam` does not list packages (every folder under `packages/` is found), so nothing is registered there. **The package loads at once, with no restart**: the editor makes its editing session again, as Stop does (the packages are found when a session starts), so the scene you are editing is put back as it was, entity by entity with the same ids, the selection and the undo history stay, and the new package shows in the tree of the Assets panel as `garden (package)` with its folder open. It is refused (with the reason in the footer of the Assets panel) while the game plays, while files are being imported, when an open prefab has unsaved changes (an open prefab that is saved is closed: the editor is back on the scene), and when the game's own files are read-only (a pack).

**+ > Script** in the game's root, or any folder that is not in a package, asks which package first, because a behaviour is a module of one:

![The question Which package?, with the package mygame in the list and the buttons New package and Cancel](../../assets/screenshots/editor/script-which-package.png){ width="466" }

Choosing a package makes the script in it (the package's folder opens and the name of the new file is open for editing). *New package...* asks for the id and then makes the script in the new package:

![After New package from the question: the package garden is in the tree, its folder shows mod.wmod and the new script, whose name is open for editing](../../assets/screenshots/editor/new-package-result.png){ width="760" }

A game with no package yet lists none and says so; the script is then made in the package you create. Packages the player installs (mods in `user://`, a zip) are not offered: they are not the project's to edit.

### Opening a file

Double click opens the row: a folder is entered, a `.wscn` or `.wprf` opens in the editor, a `.vshd` in the *Visual shader* window and a `.wagh` in the *Animation graph* window. A plain-text source (`.luau`, `.slang`, `.xml`, `.rml`, `.rcss`) opens in the **application the system has for it** (the editor makes the request with SDL_OpenURL and a file URL of the real path); a file that is not on the disk (inside a pack) is refused with a notice. The three choices go through the actions of `OpenHandlers`, which a test replaces.

### Delete

*Delete* (the key, or the context menu) never deletes at once. It opens a list of what would go: the files and folders (a folder is every file in it), their import settings, how many imported files the importer
made from them, and **every place that names them**: attributes in scenes, prefabs, materials and the other documents (with the line and the element), scripts that spell their path or UID (listed apart: scripts are never
rewritten), paths in `game.wgam` and `mod.wmod`, and the documents that could not be searched. The search reads every document of the game, so for a folder of more than 100 files only the first hundred are searched
and the dialog says so. *Delete* removes the files (and their sidecars), then the folders, deepest first, and then asks the importer to clean up what it made from them (`AssetImporter.Run`: the artifacts, the sub-asset
files and the entries of the index and of the list of UIDs). **This cannot be undone.** A file that cannot be deleted stays and the dialog's message says which.

Refused, with the reason, and the whole delete is then refused: the import cache and anything in it; a sub-asset; a manifest (`game.wgam`, `mod.wmod`); the **open scene**, or a folder that holds it (open another
scene or start a new one first); anything read-only; a root; and a folder of more than 50 000 files. Nothing is deleted while the game plays or while an import runs.

### Renaming and moving

*Rename* (F2 with the Assets panel focused, the context menu, or a second slow click on the one selected row) edits the name on the card or in the row: Enter or a click elsewhere keeps it, Escape does not change it. The extension is kept
as it is; *Change extension...* asks in a dialog that warns what it means. **Dragging** one or several rows onto a folder (a tile, or the folder tree) moves
them there. Both go through `AssetDatabase.MoveMany`, the one operation that moves files with their `.wimp` settings and their imported files and rewrites the documents that name them (a document that cannot be rewritten is left as it is and reported; [Asset identity](../assets/assets.md#renaming-and-moving-assets-for-tools)),
and both show a **preview** first: `MoveDialogModel.Prepare` runs the move with a dry run (a folder is each of its files) and reads every document of the game **once** for all of them, changing nothing. The dialog says it is
working while it does (the editor does not respond meanwhile: each document is read once and each reference looked up in a table, not compared with every file, and a folder of more than 500 files is refused).

**When there is no dialog.** Only a single file that no document, script or manifest names, with nothing to warn about, and while the open scene has nothing to save, is renamed or moved at once. A folder, several items,
a file that something names (the open scene included), a rename that changes the extension, and anything while the open scene has unsaved changes always show the dialog: a move cannot be undone.

The dialog lists, in sections with their counts:

- **Changes**: every attribute that will be rewritten, with its document, line, element and attribute, the path it says now and the path it will say. Only the path part changes: the UID in the reference stays, and
  so do the comments, indentation and line endings of the document. A document that names a file an import made from a moved model (its texture) by path is rewritten too.
- **Named by UID alone**: documents that name a moved file only by its UID. Nothing is rewritten, they follow the file; they are listed because they are why the open scene is read again.
- **Scripts to check**: `.luau` strings that spell a moved path. Scripts are never rewritten (a string in code may be built or compared); look at these by hand.
- **Cannot be rewritten**: the paths in `mod.wmod` and text inside an element, which name a moved file and will be wrong afterwards.
- **Offered in the project settings**: the `EntryScene` and `Icon` paths of `game.wgam`. They are listed, but they are not a reason to tick the consent below: once the files have moved, the
  [project settings](#project-settings) window opens with the new path in the field, for you to apply.
- **Skipped**: documents that could not be searched or rewritten, with the reason: not well-formed, too big, cooked, or read-only (a package's files are read-only: that is only said). One that *could* have been written and
  was skipped will break its references to the moved file.
- **Warnings**: another asset that reads a moved one by a relative path (a model's buffers and images), a file that changes extension and so format, a file that moves from one package into another or into the game
  folder, hidden files that stay in an old folder, what the real run found that the preview could not know (the import data could not be updated).

**Consent.** When a document that could have been rewritten was skipped, or something is listed under Scripts to check or *Cannot be rewritten*, *Move* stays disabled until *I understand these references will break* is ticked.
Without the tick nothing moves. (A move that only has *Offered in the project settings* in it needs no tick: the settings window fixes it, and if you do not apply the fix the manifest keeps the old path, which the form's own checks report.) The tick is for the preview it was given on: if anything changes, it is taken back. If the files or documents change while the dialog is open (or saving the open scene adds
references), *Move* does nothing but show the new preview, and the move has to be confirmed again.

**Refused, with the reason (the whole move then does not happen):** a name already in the folder, or *too close* to one in it (it differs only in case or in the Unicode form of an accent: Linux would hold both, Windows and macOS
cannot, so the project could not be checked out there; the file's own case-only rename is fine), two files that would get the same name, a folder into itself, a sub-asset (a model's texture: it moves with its model
and cannot be moved alone), the import cache (`imported/`) as a source or a target, a manifest (`game.wgam`, `mod.wmod`), a root, a name the file systems of other platforms refuse, a name over 255 bytes with its `.wimp`
(or a path over Windows' 260 characters), a read-only place, a folder that is or holds a **link** or junction (moving it would move the files of what it points to: do it in the file manager), a folder of more than 500
files, a path that is not there any more. Nothing moves while the game plays, while an import runs, or while the import gate is held. Hidden files, the settings of a file that is gone, and import data in a folder
stay where they are with the old folder, and the dialog names them.

**A rename that only changes case** (`box.glb` to `Box.glb`) works on file systems that ignore case: the file goes through a temporary name (`Box.moving-1a2b3c4d.glb`, the marker before the extension so that a file left
there is still a file of its kind) and on to the name you asked for, as two moves, and the dialog shows only the final name. A **folder** whose case alone changes is refused when it holds hidden files (a `.DS_Store`), which
would keep the old folder: delete them first, or rename it through another name in two steps. If the second step fails, the files stay under the temporary name and the message gives it: rename it again.

**The rename prompt** (*Rename file* or *Rename folder*, with the name it has and the folder it is in) edits the name without its extension (the text is selected up to the dot). *Change the extension too* makes the whole name editable and warns that the game takes a file for what its extension
says, so the importer will treat it differently.

**The open scene.** The scene in memory, and the commands of its undo history, name assets through paths that a move makes stale, and saving them would write a path without its UID. So:

- if the open scene has a file and unsaved changes, a move needs it **saved first**: the dialog says so and asks (*Save the open scene first*); without the tick nothing happens and nothing is written. The editor has no
  way to discard a scene's edits, so the choices are to save, or to cancel and keep editing. The preview is made again after the save, and if saving added references the dialog shows the new preview and asks again;
- after **every** move that moved a file, the open scene's **undo history is cleared**;
- the scene is **read again from its file** when the move rewrote it, when it names a moved file by UID alone, or when its file is not what it was before the run for any reason (even after a move that failed). Its
  selection is mapped back by entity names where the names are unique; an entity whose name path is ambiguous is not selected again;
- if only the scene file itself moved, it stays as it is and its path follows it;
- a scene that was **never saved** and holds a moved file blocks the move until you save it (*Save as*): it is checked by reading the scene as the engine would write it, by path and by UID. An untitled scene is
  otherwise left alone, and its undo history too, which can still hold a handle of a moved path: save such a scene before moving what it uses;
- a scene that cannot be read again after the move is closed with a message, with its content in its file (it was saved first when it had changes), and its selection and history are gone.

**When it fails.** `MoveMany` is all or nothing: if a file cannot be moved, the files already moved go back and the documents are written as they were, and the dialog says that nothing moved. Every undo is tried. Only when something
cannot be put back does the message say which files are at their new paths and which could not be put back; the documents are then corrected to name the files where they are, and moving the same files again finishes it (or restore from version control). A failed move can still have saved the open scene first, and says so. The one two-step operation, a rename that changes case, can end
with the first step done: the message then names the temporary names. If the editor is closed or crashes in the middle of a file, moving the same file to the same name again finishes it (the references already say the new
path, and the editor lets a file that is already at its new path go on with the `.wimp` and the import data it left behind). A folder that was half moved is finished by moving what is left in it, file by file.

### Thumbnails

A tile shows a picture of the asset when it can: an **image** (`.png`, `.jpg`, `.ktx2`, an imported `.wtex`, so a model's textures under *Show sub-assets* too) as its pixels made smaller to fit the tile, a **model**
(`.glb`, `.gltf`) drawn by the engine's renderer from a three-quarter view, and a **material** (`.wmat`) as a sphere drawn with its values. Everything else (scenes, prefabs, fonts, sounds, scripts, data, folders) has the
[icon of its kind](#icons), drawn as it is in the middle of the tile (`AssetThumbnails.IconFor(kind, icons, points, density)` gives its texture; with no GPU, or when a picture did not load, the tile is a grey page
with the extension on it). The grid shows thumbnails; the list shows the icons.

### Icons

The editor's icons come from open projects and are embedded in the editor as PNG files (the editor has no SVG rasteriser): **file-type icons** from
[Material Icon Theme](https://github.com/material-extensions/vscode-material-icon-theme) (MIT) for the kinds of file, the two **folders** (closed, and open in the tree) from
[Material Design Icons](https://github.com/Templarian/MaterialDesign) (Apache-2.0), in a muted blue-grey, and **interface icons** from [Lucide](https://github.com/lucide-icons/lucide) (ISC, and MIT for the few that
come from Feather) for everything else. Which icon is which, where each comes from and how the PNGs are rendered is on [the icons page](../../contributing/icons.md), the notices are in
`Legal/THIRD_PARTY_NOTICES.md`.

The icon of a file is chosen from the one table of formats: the format gives the kind the browser draws (`BrowserEntry.IconOf`), and a single table in `IconCatalog` says which icon each kind has (`EditorIcons.ForFormat`,
`ForKind`, `ForEntry`). A Luau script has the Luau icon; a file no format knows has the generic page.

**Where they are.**

- **Menus** (*File*, *Edit*, *Entity*, *Project*, *Debug*, the context menus and the *New* menu) have an icon before the text of their items.
- **Icon-only buttons**: *Play*, *Pause*, *Step* and *Stop* in the middle of the menu bar, and in the viewport's toolbar the tools (*Move*, *Rotate*, *Scale*), the world or local axes, *Snap*, the helpers, *Ortho* and the camera. Hover one for its name and its shortcut (when it has one).
- **Hierarchy**: the *Create* button and its menu, and a picture on each entity for what it is, by its components (`IconCatalog.ForEntity`): a camera, then a light (a directional light is a sun), a model, a prefab
  instance, else an empty entity.
- **Inspector**: the entity's heading, each component's heading and each line of *Add component* (`IconCatalog.ForComponent`; a game's own component has the general one).
- **Assets**: the tree, the list, the cards and the *Back*, *Forward*, *Up*, *New*, search and view-options buttons, and the menus.
- **Console**, **export window**, **project settings**, **preferences** and the import settings: their buttons and tabs, and the warnings and errors of the console and the export checks.

ImGui has no icons in widgets, so the widget keeps its own highlight and hit area, with spaces at the start of its text to leave room, and the picture drawn over them (`IconUi`). A widget's ImGui ID does not depend
on whether its picture is there.

The pictures are rendered at a few sizes (16 to 48 pixels for the interface icons, 16 to 256 for the file types) and the editor takes the smallest one that is not smaller than the size on the screen, in pixels: the
size in points times the window's pixel density, so on a high-density display the 2x picture is used and the icons stay sharp. A picture is decoded and put on the GPU the first time something draws it (a texture of the
bindless heap, through the thumbnail renderer's upload, like a thumbnail) and kept until the editor ends; they are freed before the device. An icon that cannot be drawn (no GPU, a failed upload, logged once) leaves the
widget with its text alone (an icon-only button shows its name instead). Interface icons are white and the editor tints them with the colour of the text, so a disabled item dims its icon too; file-type icons keep their colours.

**How they are made.** Only the tiles on the screen ask for a thumbnail, and they are made in the order they are drawn; a tile that scrolls away before its turn is not made. A tile shows its icon until its thumbnail is
ready, and a thumbnail never makes the editor wait for long: the file is loaded on a worker thread (two at a time), and on the main thread at most two models and eight images are put on the GPU in a frame, stopping early when
a frame's share of time (8 ms) is used. A model is loaded with its textures (made smaller where they are bigger than 512 pixels) and drawn into a 128 by 128 image by a **second renderer of the same device** (`ThumbnailGpu`),
with its own frames, a fixed exposure, one key light and a soft sky, so that it never disturbs the viewport's renderer or its frames. The models it drew are freed in batches of at least four, after one wait for the
device: that wait is a real stall of the whole queue (the editor's own frames wait with it), paid once for a batch and not once for each model. A material is a sphere with the values of the document's *well-known names*, the same ones a
model's material has (`baseColor`, `metallic`, `roughness`, `normalScale`, `occlusionStrength`, `emissive`, `unlit`, and the textures `baseColor`, `metallicRoughness`, `normal`, `occlusion`, `emissive`: see [`.wmat`](../assets/formats.md#wmat-material)),
with its parents laid under it. What the document does not say is neutral (not metallic, rather smooth), and what only the shader template knows is not shown, because the renderer does not draw `.wmat` documents yet.
Nothing is made while the game plays or while an import runs; what is already there stays on the tiles.

**When a thumbnail is made again.** Each thumbnail has a key: the size and last write time of the file and of the imported artifact that replaces it (and, for a material, of its parents and of the textures it names). The key does not hash the bytes of an
image or a model, which would mean reading every file on the screen: a big file that is rewritten to the same size within the file system's timestamp granularity (two seconds on FAT, a second or less elsewhere) looks
unchanged until its size or time moves, and one that failed is tried again after its delay anyway. A material is a small document, and its key does include a hash of its bytes and of its parents' bytes, so an edit that
keeps the length is seen, and so is a broken document fixed within the same tick. The keys are looked at again when the files change (the hot reloader saw changes, an import ended, the editor wrote a file), and a thumbnail whose key changed is made again; the old picture stays on the tile until the new one is
ready, so a re-import does not flash. Thumbnails are not stored on disk: they are made again when the editor starts, a few at a time, for the tiles you look at.

**The cache.** Thumbnails are kept in GPU memory up to 48 MB (about 700 of them); when it is over, the ones asked for longest ago are freed, and never one that a tile of the current frame draws. A thumbnail is freed when the
GPU has finished the frame that may still draw it, so what was replaced or evicted stays on the GPU until then, and **counts against the 48 MB** while it waits (`ThumbnailService.RetiredBytes`): the thumbnails in use get what
it leaves. The count is of the thumbnails' own images (128 by 128 at most, one mip level); the staging buffer of an upload lives to the end of its frame, and a drawn model until its batch is freed, both short and bounded by
the per-frame limits, and are not counted. All of the thumbnails are freed at once when the project is closed.

**Closing a project and the workers.** The workers read the project's files, so they never outlive them: closing the project, or replacing its session (Play and Stop), tells every worker to stop and **waits for all of
them** before the files are disposed. A load looks for the stop between its steps (the file, its header, the decode, each texture of a material, each file a glTF model reads), so the wait is short; one decode of one image that
has begun is not interrupted, and is waited for however long it takes (it is bounded by the size limits below). What a worker found after the stop is dropped, and the tile is made again when it is asked for.

**When one cannot be made** (the file is damaged, a model has more than four million vertices, an image is bigger than 256 MB, or its header says more than 8192 by 8192 pixels, the GPU says no) the tile keeps its icon, the reason is written to the
console **once**, and the thumbnail is tried again after 2, 4, 8 seconds and so on up to five minutes, or at once when the file changes. If the GPU fails five thumbnails in a row, or the thumbnail renderer says it is
broken, no more are made until the editor is restarted. The size limits are checked before anything is decoded or allocated, from the file's size and its header (a PNG, a JPEG, a `.wtex` or a KTX 2 file
says its size up front), so a small file that claims a picture of gigabytes is refused without being decoded. With no GPU (a headless run) every tile has its icon.

## Import settings

Select a file in the Assets panel and the inspector shows, instead of components, what the editor knows about that file: its **preview**, the **import settings** of the importer that takes it, and read-only **information**.
The inspector follows the selection that changed last (`InspectorFocus`): selecting an entity, or clearing the selection of files, brings the components back. A file no importer takes (a scene, a script, a text file) has the preview or the icon of its
kind and its information, and says that it has no import settings; a folder says that it is a folder; a file that an import made beside another (a model's texture) says which asset it belongs to and shows its preview.

![The Inspector for Lantern.glb: a preview, Import settings (Max size, Optimize meshes) and the information of the import](../../assets/screenshots/assets/import-model.png){ width="345" }
*A model: its preview drawn from the three-quarter view, two settings, and what the importer made (the UID, the settings file, the artifact and the sub-assets).*

A setting that is changed but not applied shows *Reset* beside it, and the buttons become *Apply and re-import* and *Revert*:

![Max size set to 256: Reset, Apply and re-import, and Revert have appeared](../../assets/screenshots/assets/import-pending.png){ width="345" }

*Max size* is a list of the sizes a texture can be capped at:

![The Max size list: none, 32, 64, 128, 256, 512, 1024, 2048](../../assets/screenshots/assets/import-maxsize.png){ width="345" }

An image has more settings. A file that was never imported has no `.wimp` yet: the form says so, shows the defaults and writes the file when you apply a change.

![The Inspector for weft-mark.png: a preview with its channels and mip level, then the settings sRGB colour, Normal map, Compression, Max size, Mip chain, Group, Mip bias, Channels, Keep alpha coverage and Alpha cutoff](../../assets/screenshots/assets/import-texture.png){ width="345" }

**Try it: cap the size of a texture**

1. Select `Lantern.glb` in the Assets panel: the Inspector shows its import settings.
2. Set *Max size* to 256. *Apply and re-import* appears.
3. Press it. The card's dot is grey while the model is imported again, then green. The Console says `Importing res://models/Lantern.glb`, and the textures of the model are now at most 256 pixels on a side (the *Information* lists their sizes).
4. Press *Revert* instead of applying to throw a change away; *Reset* puts one setting back to its default.

**The form.** Each setting of the importer is a widget of its kind (a checkbox, a list of words, a number with its limits, a frame count), with its help as the tooltip, a *Reset* beside a setting that is not at its
default, and the problem under one that is wrong. The settings are the attributes of the file's `<Import>` element ([Asset import](../assets/import.md#settings)):

| Importer | Settings |
| --- | --- |
| image (`.png`, `.jpg`, `.ktx2`…) | `srgb`, `normalMap`, `compression` (`uastc` or `none`), `maxSize` (`none`, or the longest side to keep: 32 to 16384, a power of two; not for a `.ktx2`), `rdo` (off by default), `mips`, `group`, `lodBias` (-8 to 8), `channels`, `alphaCoverage`, `alphaCutoff` (0 to 1) |
| model (`.glb`, `.gltf`) | `optimize`, `maxSize` and `rdo` (for each of its textures), and the `<Collision/>` element: `kind` (`none`, `box`, `convex_hull`, `decomposed`, `mesh`), `maxHulls`, `resolution`, `maxVerticesPerHull` ([Choosing a shape in the editor](../assets/import.md#choosing-a-shape-in-the-editor)) |
| sound (`.wav`, `.ogg`, `.flac`, `.mp3`) | `preload` (`source` or `pcm`), `stream`, `loopStart`, `loopEnd` (frames; empty is not set) |
| shader (`.slang`) | none: the `<Variant>` list is shown and is changed in the file's text |

What a model's file also holds that the form does not edit (`<MaterialRemap>`, `<Socket>`, `<Clip>`, `<Lod>`, a shader's `<Variant>`s, the importer's own `<SubAsset>` list) is counted under the form ("Also in the file, not edited here")
and the whole file is shown below it as read-only text; it is changed in a text editor and stays exactly as it is when the form writes.

**One description of the settings.** The form is drawn and checked from one table, `ImportSettingTable` (the name of each setting, its kind, its limits, its default, its label and its help). `Tests/Weft.Editor.Tests` read `import.xsd`
and check that every attribute and every element of the schema is in the table with the same default, words and limits, that each is described for the importer the schema's own text names, that what the table takes is
what the importer's reader (`ImportSettings.Parse`) takes for the words, the ends of every range, one step outside each and a few malformed values of each kind; and, for the spellings next to them (white space, a sign, leading zeros, an exponent, other digits and separators), that the table never refuses what the reader takes and that what it writes is what the reader reads back. Two differences are known and deliberate: the form trims what is typed (the file only ever gets the canonical text), and it refuses a frame count over 2147483647, which the reader clamps. Every setting is read back by the importer, and a setting added to the schema and not to the table fails a test, so the form cannot drift from the schema. Where the table and the reader could still differ is a spelling no test tries; then the importer's reader, which the form runs on the text it would write, has the last word and the form shows its message.

**Validation.** A value is checked as it is typed, by its description, with a message that names the setting and says what is allowed (`lodBias is 12: it has to be a whole number from -8 to 8.`); a rule between settings is checked
(`preload="pcm"` cannot stream; a loop ends after it starts; a mask is not a normal map); and then the text that would be written is read by the importer's own reader, so the form can never write a settings file the importer refuses. While anything is wrong
*Apply* is disabled and says why.

**Writing.** Only the settings you changed are written, as **text edits** to the file (`ImportSidecar.SetAttributes`): a setting put back to its default is taken out, one that was already in the file and was not touched is left as it is, and
everything else (comments, indentation, quotes, line endings, the UID, the sub-asset list, elements the form does not edit) stays **byte for byte**. A file with no `.wimp` gets one. The write goes through the file system's atomic write
(the file is whole or as it was), under the importer's gate, and it is **refused when the file is not what was read**, which is checked when *Apply* starts and again just before the file is replaced (another program changed it meanwhile: the form says so and *Revert* reads it again), except for what the importer itself writes
(its UID, the hash of the source, the sub-assets), which is taken in without a word. No importer, deletion or move of the editor can write the file between that check and the replace, because they all hold the gate; a program outside the editor still could in the instant between the last check and the replace, which no file system allows to close, so the check is that close to the write and not closer. A file the importer's reader refuses (written by hand, or by a newer engine, or with an attribute twice in its root) is shown as text with the reason and cannot be edited by the form.

**Apply and re-import** is two steps, *save the settings, then import*. The button takes the importer's gate first (when another import, the hot reloader or a deletion has it, nothing is written and it says so), writes the changes under it and imports **only that asset** again, on a worker thread that keeps the gate (the hot reloader and a dropped file's import wait, Play is refused, the form is held, and
the editor stays responsive). It says what is happening and, when it ends, how long it took, or the importer's own message (`shade.png could not be imported: …`). A failed import leaves the artifact the asset had, **and the settings that were written stay saved in the file**; the form says so. *Restore previous settings*, next to *Revert*, writes the file as it was before that *Apply* (byte for byte when it still is what *Apply* wrote; when the importer has added its UID, hashes or sub-assets since, only the attributes *Apply* changed are put back and those additions stay). A file that *Apply* made is deleted only when it still holds nothing but what *Apply* wrote; when the importer has put its own data into it, the file stays with that data and only *Apply*'s attributes are taken out. It does nothing when the file was changed by anyone since. It is offered after a failed import and not after one that worked. With nothing changed the button is *Re-import*. The asset browser's *Re-import* is the same worker, and says in its footer how it ended.
*Revert* throws away what was changed in the form and reads the file again.

**Closing the project** while an import runs asks it to stop (it stops between files) and waits a few seconds; an import that cannot be interrupted (a texture compression) is then left to finish with the project's files open: they are closed when it ends, and its gate is held until then.

**Limits of what the editor reads for a picture.** The thumbnails and the preview refuse before they allocate: a model thumbnail reads at most 256 MB of one file and 512 MB of all the files of a model, adds up the vertices the glTF's accessors declare while it is read (over 4 million is refused before one is made), and refuses an image whose header claims more than the pixel limit; a sound preview reads at most 128 MB, also from a stream that does not say how long it is.

**Information.** The source and its size, where the import stands (*imported, up to date*, *changed since it was imported*, *not imported*), the importer and its version (the fingerprint is part of the import key), the asset's UID,
the settings file, the imported file and its size, a model's **sub-assets** with their names and UIDs (a texture's file, a material that lives inside the model file), what the import read (a glTF's buffers and images), the
import key, and how the last import of the asset in this session went.

**The preview** is a block of its own above the settings, so that it can be improved without touching them (`AssetPreview`, `PreviewKinds`):

- *Image:* the texture as the import made it (so a change of `compression`, `srgb` or `mips` can be seen after *Apply and re-import*; a file that was never imported shows the source), over a chess board so that transparency can be
  seen, with a **channel** list (RGBA, RGB without alpha, and red, green, blue or alpha as grey) and a **mip level** slider. The pixels are decoded on a worker (a level is made to fit 1024 pixels), the picture for the
  chosen level and channel is uploaded through the thumbnail renderer's upload, and a picture that is replaced goes to the frame's deferred disposal like a thumbnail. There is no zoom and no pan yet.
- *Model:* the model drawn by the thumbnail renderer, at 384 by 384 pixels instead of 128, by a second `ThumbnailGpu` and a second `ThumbnailService` of their own (small: eight entries, 24 MB, one model a frame), so that a large preview
  never waits behind the tiles of the asset browser. It is the same three-quarter view; it cannot be turned yet.
- *Sound:* what the imported file says (`WsndInfo`: length, sample rate, channels, loudness, peak, the loop with its start and end, whether it streams) and a bar showing the loop. A **waveform** is drawn when the file
  holds the samples (`preload="pcm"`); a file that keeps the source sound is not decoded for a preview, so it has the bar and no waveform. There is no playback.
- Anything else: its icon.

Nothing is loaded while the game plays or an import runs (what is there stays), the loads are told to stop and are waited for before the project's files go (closing the project, Play and Stop), and with no GPU the preview shows its text only. The drawing
(`AssetInspectorPanel`) can only be seen in a window: the tests cover the model, the form through a fake UI, and the preview's loading and uploads against a fake renderer.

## Selection

The selection is a list of entities in the order they were picked, and one of them is the **active** entity: the last one picked, the one the inspector shows and the gizmo sits on (when the active one is deleted,
the last of the others takes over). Several entities can be selected in the hierarchy and in the viewport (see the panels above). What a delete, a drag in the hierarchy, a group transform (and, later, a copy) acts
on (and a copy, a cut and a duplicate) is the selection's **top level**: the selected entities that have no selected ancestor, because a branch is carried by its top and its selected descendants would be handled twice.

The selection is not an undo step. It is kept as entity ids: an entity that was destroyed drops out of it, and comes back into it when an undo brings the entity back under the same id; creating an entity selects it,
deleting entities takes them out of the selection (undoing the delete does not select them again), and the selection survives Play and Stop like the history does. While the game plays, selecting works and every edit
stays disabled. The code is `Source/Weft.Editor/Editing/Selection.cs` (plain classes over a world, with no ImGui, so it is tested without a window); the hierarchy panel only translates the requests of ImGui's
multi-select (a click, a range, the box, Escape) into `SelectionRequest`s, which `SelectionRequests.Apply` applies against the list of visible nodes.

## The inspector

The top of the inspector is the entity: its picture and its name in one field (Enter renames it; there is no *Name* label), and its number after it in grey (hover it for the full text). Under it come the components, each under a header that opens and closes.
**WorldTransform**, the position the entity has once its parents are applied, is computed and read-only, and says the same as *Transform*: its header starts closed (a click opens it, and it stays open), so the inspector is not doubled.

The inspector shows the names of components, fields and enum values as words: `max_speed` shows as *Max speed*, `CastsShadows` as *Casts shadows*, `BaseGameNewScript` as *Base game new script*. Only the display changes: a component header's tooltip has its real name, and scenes, scripts and the *Add component* filter (which matches either spelling) keep using the real one.

A field is drawn by a **drawer**, picked from a table in this order: a drawer registered for the whole component, one for the field, one for the field's asset type, then the defaults, which look at what the registry says about the field
(an enum, a colour) and then at its kind (an asset field with a type gets the picker whatever its type). The defaults are:

- **Numbers.** A checkbox, a drag field (a slider when `[Property]` gives a `Min` and a `Max`), three drag fields for a vector or a double position, three angles for a rotation. An asset handle with no asset type has no picker to name a file, so it is a plain number too.
- **Asset reference.** Every field that holds an asset (`[Property(Asset = "model")]`, as `ModelRenderer.Model` does) is edited by the file it names: see [Asset fields](#asset-fields).
- **Entity reference.** The entity's name on a button that takes a dropped entity, and a small *x* that clears it (shown only when an entity is set).
- **Enum.** A field the registry says holds an enum (`[Property(Enum = typeof(LightKind))]`, or a field of an enum type) is a combo of the enum's members; a flags enum is a node with a checkbox for each member that has a bit.
  A value that is no member shows as its number and stays until another is picked, and the bits of a flags value that no member names are kept when a checkbox changes.
- **Colour.** A `Vector3` marked `Color = true` is a colour picker (`ColorEdit3`, HDR and float): a light can be brighter than white, so values outside 0 to 1 are shown and kept.

Fields are grouped under their `Category`, `Hidden` ones are left out, `ReadOnly` ones greyed, and a field's `///` summary is its tooltip.

A field can also be shown or hidden **for each entity**: `DrawerTable.RegisterVisibility(component, field, (project, entity) => …)` leaves a field out (no row, no tooltip) where the rule says false. *Material slots* uses it with a drawer for each of its fields,
to show one picker for each material of the entity's model, named after the material (`ModelLibrary.MaterialNamesOf`), with the model's own material as the grey text of an empty row (`FieldEdit.Placeholder`): see [one material for each part of a model](../graphics/materials.md#one-material-for-each-part-of-a-model).

**Defaults.** *Add component* starts a component from `ComponentDefaults` (in `Weft.Host.Editing`): a table from the component's name to its bytes, seeded by `RegisterEngine()` with the identity `Transform`, `CameraComponent.Default` and a white
point `Light`. A component nobody registered, such as one a script defines, starts as zeros. Right click a component's heading and choose *Reset to default* to put the whole value back, or right click a field for *Reset to default* on that field alone.
Each is one undo step. A game or an editor extension adds its own with `ComponentDefaults.Register(name, bytes)`.

**Several entities.** With several selected, the inspector shows the active entity's components that **all** of them have, with the active entity's values. A field whose bytes differ among them shows ImGui's mixed value (`---`, a dash
in a checkbox, "---" in a combo). An edit writes the bytes of **that field only** on every selected entity, so each keeps its own values for the others, and one drag, pick or click is **one undo step** (a composite of one change for each
entity, which merges with the next change to the same entities until the widget is let go of). *Add component* adds a component to every selected entity that lacks it, *Remove component* removes it from all, and *Reset to default* resets all.
Changing the name still renames the active entity only.

### Physics components

`Collider` and `Rigidbody` have drawers of their own (`PhysicsRows`, registered by the default `DrawerTable`) on top of the defaults above: the fields of a shape that the chosen shape does not use are left out with `RegisterVisibility`, the layer is a list, the mask a list of check
boxes (all checked is stored as 0), the model line comes from `ModelCollisionCache` (a summary of the baked shape, cached until the assets change), the lock flags are rows of check boxes and the warnings are `ErrorText` rows. **Fit to model bounds** is `ColliderFit.Fit`, one `CompositeCommand` for all the
selected entities. The user-facing description is in [Rigidbodies and colliders](../physics/rigidbody-and-colliders.md#in-the-editor).

### Behaviours

A [behaviour](../scripting/behaviours.md) is a component named after its script, and the inspector draws it like any other: its heading is the script's name as words (hover it for the real name and the file), and its fields are the module's `properties`, each with the control for its type
(a number, a checkbox, a vector, a colour, an entity button, an asset picker), under the `category` headings the module gave; a hidden one is left out and a `read_only` one is greyed. The first field, *Enabled*, switches the behaviour off without removing it.
A property type the inspector does not know is drawn read-only.

Add one with *Add component > Behaviour*, which lists the scripts of the game's packages (a filter box above it narrows the list), or drag a `.luau` file from the Assets panel onto an entity in the Hierarchy or anywhere in the Inspector; with several entities selected
(or the dropped-on entity part of the selection) all get it. A file that is not a behaviour (it does not return a table, or it fails) is refused with the reason in a message, and a package's entry script is refused too. Adding is one undo step.
The Inspector reads a script's properties by loading it, and reads it again when the file changes or a scene is opened: a property added in the script appears in the Inspector without restarting. Nothing of a behaviour runs while editing; press Play.

### Asset fields

An asset field is a number in memory (a handle that only means something in this run) and a path with a UID in the scene (`res://models/car.glb|uid://…`, see [Asset identity](../assets/assets.md)). The inspector shows the second:

- **The button** shows the picture of the kind of file and its name, cut with an ellipsis when it is long; hover it for the full path and the `uid://` (a file that has not been imported yet has none, and the tooltip says so: it gets one at its first import). An empty field says *None*, and several selected
  entities that differ say `---`. Click it to open the picker.
- **The picker** is a popup with a filter box (focused when it opens) and the game's files of that kind: a model field lists `.glb` and `.gltf`, a texture field images, a scene field `.wscn`, a prefab field `.wprf`, a sound event field `.wsfx`. The filter matches the file name first and then the rest of the path, whatever the case.
  The list is drawn a screen at a time, so a project with fifty thousand files opens as fast as one with fifty. Files of `res://` come first, then those of each package (`mod://id/…`), each in path order. The list leaves out the import cache (`imported/`), names
  that start with a dot and `.wimp` files; a package that sits under `res://packages/` and is also mounted as `mod://id/` is listed once, as `mod://`. The listing is made on another thread (the popup says so for the very first one), is repeated at most every two
  seconds while a picker is in use and at once when the hot reloader reports changed files, and stops at 200,000 files, 100,000 folders or 24 levels (the popup says the list is cut short).
- **Drop a file** from the Assets panel on the button. A file of another kind (a texture on a model field) is refused with a message under the field.
- **Clear** (the small *x* after the field, shown only when the field holds something) empties the field. **Show in assets** (right click the button) switches to the Assets panel, opens the file's folder and marks the file.

A choice is turned into a handle through the world's converter (`World.AssetHandleOf`), which loads the file when the type needs it, so the field holds what a scene would load; it is written like any edit, as **one undo step** for all the selected entities, and undo puts the old
handle back. A file that is picked and gives **no handle** (it vanished from the disk since the list was made, or does not load) is **not written** (0 would pass for *Clear*): the field stays as it was, and a red message under it says which file and why to look at the console.
A file that is **not imported yet** can be picked: models, images and sounds load from their sources until they are imported.

A **broken reference** is drawn in red. That is a field whose file is gone (the scene or a script named it, and nothing has that path or uid any more), a handle that names no file at all (made in code: a scene cannot save it), and a field that is 0 because the scene named a file that
did not load: the button then shows the text the scene held, which a save writes back as it was, so that the reference works again when the file is back. Choosing a file or *Clear* replaces that text (in the same undo step: undo brings it back), so clearing a broken field survives a save. A file that moved
is found through its UID and drawn normally; its tooltip says where it was and that saving writes the new path.

### Custom inspectors

Custom inspector drawers are written in C#, as an editor extension: see [Editor extensions](../../engine/hosting/editor-extensions.md).

## Engine objects

*Debug > Engine objects* opens a window with a combo of the session's objects and, under it, the properties of the one that is chosen. It is built on the same registry as scripts: every `[Property]` of a `[WeftClass]` (the
base classes' first) is read and written through the property's own getter and setter, so nothing reflects, and what the class says about it is respected (`Min`, `Max`, `Step`, `Category`, `Hidden`, `ReadOnly`, `Color`).

- **What is drawn.** A bool is a check box; an integer or a number a drag field (a range gives it its limits); a string a text field (one line, or a box when the property was registered with `RegisterMultiline`, or the text already has
  several lines or is long; text beyond 16384 characters is shown cut and not edited here); a `Vector3` three numbers, or a colour picker with `Color`; a rotation three angles in degrees; an enum a combo of the registered members, or for a
  `[Flags]` enum a node of check boxes; an entity its name, a button that takes an entity dragged from the hierarchy, and *Clear*; an asset reference (`AssetRef`) is text in the form scripts use, `res://models/car.glb|uid://…`; a function or a table is only named.
- **Objects** are a node that opens to the properties of the object inside. It goes four levels down; below that the object is named and not opened. An object that is already open above it (a cycle) is named and
  not opened again, and one that has been destroyed says so.
- **Lists** show their count in the node and the items a page at a time (200 on a page, with *Previous page* and *Next page*). When the property can be set, each item has *Up*, *Down* and *Remove*, and *Add* appends the zero of
  the item type (an empty text, 0, the first member of an enum). A list of objects has no *Add*: objects are not made here. A list of more than 5000 items is shown and not edited.
- **Properties that cannot be edited** (no setter, or `ReadOnly`) are greyed out. A property the getter of which throws shows the message in its place and the rest is drawn. A **setter that refuses a value** (it throws, as a script would see)
  leaves the property as it was and the message appears under it, until the property is written successfully; nothing is added to the history. A value that is `nil` is said (`none`); a nullable number or text gets a *Set* button.
- **Live objects.** What the window shows is read every frame, so a value that the engine changes by itself keeps changing on screen without the window writing it back.

The edits are **live**: they go straight to the object, they are **not part of the scene** (nothing is saved, the scene is not marked modified, Ctrl+Z does not undo them), and they work while the game plays. The window has its own
*Undo* and *Redo* buttons for them: one step for each property (the frames of one drag are one step; so is one click on *Add*, *Remove* or *Up*). The window says all of this at its top. When the shown object is another one,
which is what Play and Stop do (they replace the session), its history is dropped: the objects it changed are gone. Which object is shown is remembered by name.

## Viewport views, snapping and icons

- **The toolbar.** Icon buttons in groups, with a thin line between them: the transform tools (*Move*, *Rotate*, *Scale*, W, E and R); the gizmo's space (the globe: world axes when lit, the object's own when not) and the *Pivot* box; *Snap* (the magnet, lit when on)
  and its step; the view (the eye shows or hides the helpers, the grid is *Ortho*, and while the game plays the video camera chooses the game's camera); and the camera's speed. A button that is on is filled with the accent colour; hover one for what it does and its shortcut.
- **Orthographic and axis views.** *Ortho* in the viewport's toolbar (Numpad5, or 5) switches between a perspective and an orthographic view of the same spot: the size of what is seen at the camera's target is kept, so
  the picture does not jump. Numpad1, Numpad3 and Numpad7 look along the axes (front, right and top; with Ctrl, back, left and bottom), and the digits 1, 3 and 7 do the same on a keyboard with no numpad. All of them are rows of the
  [keymap](#shortcuts), so they can be rebound. Clicking a face of the view cube does the same, and dragging the cube turns the camera freely (a direction within a quarter of a degree of an axis snaps to it).
  A view along an axis, and an orthographic one, names itself in the corner. In an orthographic view the wheel changes how much is seen, W and S fly in and out of the picture, and F frames the selection.
  Picking, the selection box, framing, the gizmo and the icons all use the camera that drew the picture, so they agree in every view. The orthographic picture is made by the same renderer as the perspective one, from far away with a
  very narrow lens (the distance is a few hundred times the height of the view), so its error is below a two-hundredth of the height of the view; a renderer with a true parallel projection would remove it.
- **Snap steps and camera speed.** The box beside *Snap* holds the step of the tool that is chosen: metres for *Move*, degrees for *Rotate*, a factor for *Scale*. Drag it, or Ctrl+click to type. Each tool keeps its own
  step, and so does *Speed*, the fly speed of the camera. They are saved in the [preferences](#preferences) (`editor.gizmo.snap_*`, `editor.camera.speed`).
- **Placing the selection on a surface.** Hold Ctrl and Shift and drag with the left button: the selection moves, as one group, to the surface under the pointer and rests on it (the lowest point of its bounds, along the
  surface's normal, touches it). A surface is a face of a model's bounds, as picking sees them, or the ground when nothing is under the pointer; the selection itself is never a surface. Nothing turns, every member keeps its
  offset from the others, and the point under the pointer is the group's pivot (see *Pivot* below). The whole drag is one undo step ("Place Cube on a surface"), and positions far from the origin keep their precision: the
  maths is done in double precision. A Ctrl+Shift click without a drag toggles the entity under it as before.
- **Collider outlines.** The *Colliders* list of the toolbar draws the shapes of `Collider` components over the picture: nothing, those of the selection, or all of them (selected ones bright green, the others dim; a trigger is yellow). It does not need the
  game to play and does not depend on *Helpers*. The lines are made by `ColliderGizmos` from `ColliderGeometry`, the same code that sizes the shapes of the physics world, so the outline is the shape the body will have (a model shape shows
  the edges of its hulls, found again from the baked points by `ConvexHullEdges`, or the box of a triangle mesh). See [Rigidbodies and colliders](../physics/rigidbody-and-colliders.md#in-the-editor).
- **Icons.** Lights, the sun (a directional light), cameras (the main camera has its own icon), audio listeners and reverb zones show a picture over their origin, on a dark disc (a light's picture is tinted with its colour).
  Clicking one selects it (with Ctrl and Shift as for any pick); a selected one is ringed in orange. They come from the editor's [icon set](#icons).

## Group transforms

The gizmo acts on the selection's top level (the selected entities that have a `Transform` and no selected ancestor: a selected child rides on its selected parent and is never moved twice). A drag is one undo step
("Move 3 entities", "Rotate Cube"), however many frames it takes. **Pivot** in the viewport's toolbar chooses what a rotation or a scale turns around:

- **Center**: the centre of the selection. It is the middle of the box that contains every member's model bounds when all of them have a model; when one does not (a light, a camera, an empty entity) it is the mean of
  the origins. Only a member's own model counts, not those of its descendants, so a group of empty parents is centred on the mean of their origins. One selected entity always uses its own origin.
- **Active**: the origin of the active entity (the last one picked); when the active entity is a child of a selected entity, the origin of that selected parent, which is the one that moves.
- **Individual**: the gizmo sits at the centre, but every entity turns and scales about its own origin, so a group of crates each spin in place (about the gizmo's axes: with *World* off those are the active entity's, not each crate's own). A move carries every entity by the same amount in all three modes.

The gizmo's axes are the world's, or, with *World* off (and always when scaling), those of the active entity. Snapping applies to the gizmo, that is to the pivot, so the group moves by whole steps and the
members keep their offsets from each other.

What happens to a member, in world space: its offset from the pivot is stretched by the scale ratio (along the gizmo's axes) and then swung by the rotation of the drag, the pivot's translation is added, and its
own rotation is turned by the same rotation. The result is taken into its parent's space, so a member under a rotated or scaled parent still moves the way the gizmo does. Positions are `double` and only
differences (a delta, an offset) are ever floats. A move adds the gizmo's float difference to the double position, so it is exact in double for entities at the root of the scene, however far out (ten million metres
from the origin still moves to the millimetre), and a move never turns or scales anything; a rotation or a scale reads only the rotation or the scale back from the gizmo. Offsets between members are floats, so a rotation
or scale about a pivot a kilometre away is good to about a tenth of a millimetre. An entity under a parent has a *local* position that the engine stores relative to the parent and handles as a float: far from its
parent's origin (everything under a root at the origin while the group is ten million metres out) it is only as exact as that float, which is how every transform in the engine works. A scale ratio below 0.001 is
raised to 0.001 (the gizmo never goes lower), so a group is flattened but never mirrored or collapsed to zero. A drag that is cut short (Play, a failed Play, Escape or a click that changes the selection) ends where it
is as its own undo step, and a new drag cannot begin until the mouse button has been let go.

**Scaling a group is exact only in some cases.** A transform here has a per-axis scale and no shear. Stretching a member along axes that are not its own would shear it, which cannot be stored. Each of a member's axes
takes the length ratio that the stretch gives its direction, so a member whose axes line up with the gizmo's (or are turned a quarter turn) gets exactly the ratio you dragged, but a member turned 45 degrees under a
non-uniform stretch is only approximated (its axes stay perpendicular and only their lengths follow the stretch). A uniform scale is always exact. Scaling about *Individual* or *Active* has the same rule. The maths is in
`Source/Weft.Editor/Editing/GroupTransform.cs`, `TransformGesture.cs` and `GizmoDrag.cs` (plain functions over placements, with no ImGui, tested without a window); the undo step is `SetTransformsCommand` in `Weft.Host`.

## Copy and paste

**Ctrl+C** copies the selection (its top level, each entity with everything below it) to the system clipboard as **scene text**: the same XML a scene file holds ([scenes](../scenes/scenes.md)), written by
`World.SaveSceneDocument`, with no `uid`, because a copy is not a file. Several selected entities are one document. **Ctrl+V** reads the text back with `World.LoadScene`, so it works between scenes, between projects
and between editor instances, and the text can be edited or written by hand. **Ctrl+X** is a copy followed by a delete (one step). **Ctrl+D** duplicates without touching the clipboard. The same commands are in
the *Edit* menu and the hierarchy's context menu, which also has *Paste as child* (Ctrl+Shift+V).

- **Where it goes.** A paste lands next to the active entity (under the same parent; at the root when nothing is selected); *Paste as child* puts it under the active entity. The new entities are selected, and the paste
  is one undo step ("Paste Cube", "Paste 3 entities"); undoing removes them, redoing brings them back under the same ids. A pasted entity keeps its local transform, so under another parent it moves with that parent.
- **Names.** The pasted top-level entities get names no sibling has ("Cube", then "Cube 2"), also among themselves when they come from different parents; the loader decides, among the real siblings, so a pasted "Empty" stays "Empty" when no sibling has that name. Names below them are kept.
- **References.** An `Entity` field that points to an entity inside the copied set is written as that entity's number in the document, and a paste points it at the new copy, so a copied branch stays wired to itself
  (and several selected entities to each other). A field that points outside the copied set is left empty: the scene format cannot name an entity that is not in the document. Asset fields travel as
  `path|uid` (the model's path, and its UID once it is imported) and are found again by the pasting project; one that cannot be found is left empty and logged. Components that a script defined travel in the
  document's `<Components>` header. A prefab instance is copied as one element that names its prefab and what it changes, and pasted as an instance (a [selected member](../scenes/prefabs.md#how-overrides-are-stored) of one, without its root, as plain entities).
- **Duplicate** is not a paste: it clones each top-level entity with `World.Clone` under the same parent ("Cube (copy)") as one step, and a clone keeps the references of its components as they are, so one that
  pointed at another entity still points at the original (including inside the duplicated branch).
- **Playing.** Copy works while the game plays (it copies the running state); Cut, Paste and Duplicate are off, like every edit.
- **Bad text.** Whatever is on the clipboard is untrusted. Text that is not a scene (not XML, another root element, a DTD, nesting that is too deep, more than 16 MB), a scene of a newer version, or one with no
  entities changes nothing: the console says why. *Paste* is greyed in the menus when the text cannot be a scene.

The code is `Source/Weft.Editor/Editing/ClipboardScene.cs` (the `IClipboard` interface, `SdlClipboard` over SDL's clipboard, `MemoryClipboard` for tests, and the checks of the text), the project's `Copy`, `Cut`,
`Paste` and `Duplicate`, and `CreateEntitiesCommand` in `Weft.Host` (the undo step that makes several branches).

## Shortcuts

Every shortcut is a row of one table, the keymap (`Source/Weft.Editor/Input/Keymap.cs`): an action id (`edit.undo`), the chord or chords that fire it, and the **context** it applies in. The menus show the
shortcut text from the same table, so a label never disagrees with the key. On macOS the primary modifier is Cmd, shown as `Cmd+Z`; everywhere else it is Ctrl.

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
| Delete the selected nodes and links | Delete or Backspace | Graph editor focused |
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

- **Contexts.** *Anywhere* shortcuts work whichever panel has the keyboard; the others only while that panel is focused. While the right mouse button is held in the viewport the camera flies: the
  fly keys are held rather than pressed (extra modifiers, such as Shift to go faster, do not stop them), and the viewport's own keys (W, E, R, F, Escape) are off so that W flies instead of choosing the Move tool.
- **The graph editor takes the keyboard.** While the visual shader or animation graph window is focused, its own chords (the *graph editor* rows above) win over the *Anywhere* ones they share a chord with: Ctrl+Z undoes the graph and not the scene,
  Ctrl+S saves the graph and not the scene. The graph's rows are rebindable like any other, and `Keymap.Conflicts()` does not report them against *Anywhere* rows.
- **Exact modifiers.** A chord fires only with exactly its modifiers: Ctrl+Shift+V pastes as a child and does not also paste, Shift+Z is not Z.
- **Typing.** While a text field (or any widget that uses the keyboard) is active, no shortcut fires, so typing a name never deletes entities or switches the tool.
- **Conflicts.** `Keymap.Conflicts()` reports two actions that share a chord where both could be active: in the same context, or when one of them is *Anywhere*. The defaults have none (a test checks it); a
  rebinding that collides is reported, not refused. [Preferences](#preferences) rebinds, saves and resets the table.
- **ImGui's own keys.** Ctrl+A (select all), Shift-click ranges, Ctrl-click and Escape in the hierarchy are ImGui's multi-select, not keymap rows.

The matching is `Keymap.Pressed` and `Keymap.IsHeld` over `IKeyState` (ImGui's keyboard in the editor, a fake in the tests), so it is tested without a window. The manual's table above is checked against the real one by a test.

## Preferences

The editor remembers its preferences, the recent projects and the key bindings in **`preferences.xml` in the editor's own folder** (the platform's local application data folder: `~/.local/share/Weft/Editor` on Linux and macOS, `%LOCALAPPDATA%\Weft\Editor` on Windows; next to `imgui.ini` and the logs). It is never written into a game folder, and it is not the game's `user://settings.xml`: that file belongs to one game and its
mods, is replaced when Play starts, and every mod can read it. The file is the engine's [settings store](../settings/index.md) over a file system of the editor's folder alone, so it has the same shape (`<settings version="1">` with
`<value key="...">` lines), only what differs from the default is written, writes are atomic (a temporary file moved over the old one), and a key this editor does not know is kept. The dock layout stays in `imgui.ini`.

![The Edit menu: Undo, Redo, Cut, Copy, Paste, Paste as child, Duplicate, Delete and Preferences...](../../assets/screenshots/editor/edit-menu.png){ width="330" }

![The Preferences window, General: the camera's fly speed, the gizmo's space, pivot and snapping steps, the viewport's helpers and game camera, and the interface scale](../../assets/screenshots/editor/preferences-general.png){ width="650" }

![The Preferences window, Keys: every action with its shortcut](../../assets/screenshots/editor/preferences-keys.png){ width="650" }
*Open them with Edit > Preferences. The window says where `preferences.xml` was saved. The Keys page lists every shortcut: see [Shortcuts](#shortcuts).*

```xml
<settings version="1">
  <value key="editor.camera.speed">12</value>
  <value key="keys.edit.undo">Ctrl+Alt+U</value>
  <value key="recent.0">/home/me/games/farm</value>
  <value key="project.5b0c7e1d2a9f4c38.wscn">res://scenes/barn.wscn</value>
</settings>
```

| Keys | Holds |
| --- | --- |
| `editor.camera.speed` | the fly speed of the camera in metres per second (6; 0.5 to 200; Shift is three times as fast) |
| `editor.gizmo.mode`, `.world`, `.pivot`, `.snap` | the tool (`move`, `rotate`, `scale`), world or local space, the pivot of a group (`center`, `active`, `individual`) and whether it snaps |
| `editor.gizmo.snap_move`, `.snap_rotate`, `.snap_scale` | the snap steps (0.5 m, 15 degrees, 0.1) |
| `editor.helpers`, `editor.game_camera` | the viewport's helpers, and the game camera while playing |
| `editor.colliders` | which collider outlines the viewport draws: `off`, `selected` (the default) or `all` |
| `editor.ui.scale` | the interface scale (1; 0.5 to 3) |
| `editor.theme`, `editor.accent` | the theme (`Dark`, `Slate` or `Light`; any other name is `Dark`) and the accent colour as `#RRGGBB` (`#4C8BF5`; text that is not a colour is the default): see [Appearance](appearance.md) |
| `recent.0` to `recent.9` | the recent projects as full paths, the latest first |
| `project.<16 hex digits>.wscn` | the scene that was open last in a project (the first 16 hex digits of the SHA-256 of the project's full path), reopened the next time the project opens if it is still there |
| `keys.<action id>` | a key binding that differs from the default |

The gizmo's state is kept as you work (the toolbar and the window edit the same values), the scene is noted when it changes, and the file is written within a second of a change and when the editor quits (a slider that is
dragged writes once a second, not once a frame).

**Edit > Preferences...** (also on the start screen) opens a window with two tabs. *General* edits the values above, the theme and the accent included (*Reset to defaults* puts them back; it does not touch the recent projects or the keys). *Keys* lists every
action with its shortcut and where it applies. *Rebind* waits for the next key you press and binds the action to it with the modifiers held (Ctrl+Shift+K); Escape alone gives up (to bind Escape itself, hold a modifier,
or use *Reset* on an action whose default it is); a modifier alone is not a chord. *Clear* unbinds the action, *Reset* puts its defaults back (it is greyed when it is on them), *Reset all* does it for every action. While a key is
awaited no shortcut fires, so the key you choose does not also do what it is bound to. A chord that another action already has (where both could be active) is **accepted and shown in red** with the name of the other
action: both fire, and the window says so. The menus and the toolbar show the new chords at once.

**Key bindings are a difference from the defaults.** An action on its default chords has no key in the file, so a later editor with another default reaches everyone who never changed it. `keys.edit.redo` holds the chords
joined with ` | ` (`Ctrl+Y | Ctrl+Shift+Z`), `none` for an unbound action. The primary modifier is always written `Ctrl` and shown as `Cmd` on macOS, so a file reads the same on every platform. Bindings for actions this editor does not have
stay in the file untouched. When the file is read, a chord that does not parse is reported and the action keeps its default, and collisions the saved bindings cause are reported (nothing is refused).

**Recent projects.** *File > Open recent* and the start screen list the last ten game folders, the latest first, without duplicates (the same folder spelled differently counts once). A folder that is gone from the disk is dropped
when the file is read, and when you choose one that turned out to be gone (or is no game folder any more) the editor says so and removes it; *Clear recent* empties the list. Opening a project adds it, the same way as the dialog.

**A file that does not read never crashes the editor and is never lost.** A file that is not XML (or has another root element) is kept as `preferences.bad.xml` next to it; one written by a newer editor (a `version` above 1) is
kept as `preferences.v<N>.xml`; in both cases the defaults are used, a message at the start says so, and the next change writes a new `preferences.xml`. A file that cannot be read at all (locked, no permission) is left
exactly as it is and nothing is saved in that run. A value of the wrong type or outside its range falls back to its default (numbers are clamped). The window shows where the file is and whether it is being saved.

The code is `Source/Weft.Editor/EditorPreferences.cs` (the typed keys, the recent list, the keymap diff), `Source/Weft.Editor/Input/KeyBindingEditor.cs` (the rows and the capture of a chord over `IKeyState`, with no ImGui) and
`Source/Weft.Editor/Panels/PreferencesWindow.cs` (only draws them). The folder is a parameter of `EditorPreferences.Open`, so tests use a temporary one.

## Materials, physics materials and graphs

Selecting a `.wmat`, a `.wphy`, a `.vshd` or a `.wagh` in the Assets panel shows its inspector instead of import settings. The first two edit **files of the game folder only**: a material from a package or mod (`mod://id/…`) is shown with a note that it is read-only, and its fields are greyed.

**When an edit is written.** A field changes the document in memory at once, so the inspector (and the material's preview) show it. The file is written when the edit is **committed**: when a toggle or a list choice is made, a file is picked or cleared,
or a number or colour you are dragging is let go of (and when Enter ends a typed number or text). A drag across a second therefore writes the file once, not sixty times a second, and the hot reload of the materials that use the file (the viewport, the thumbnails) happens at that point.
`MaterialInspectorModel` and `PhysicsMaterialInspectorModel` share this in `AssetFileModel`: a setter called on its own writes, `Preview` holds the write back for the setters it runs, and `Commit` writes what is pending. Reloading the file gives up a pending edit.

**Asset fields** (shader, parent, textures) get one ImGui id scope, made by the field itself from its label; the inspectors do not add a second.

### The material inspector

![The material inspector: a preview sphere, then Shader, Parent, Alpha mode, Double sided, the Surface values and the texture slots](../../assets/screenshots/graphics/material-inspector-full.png){ width="345" }
*A material with its base colour, metallic and roughness changed: the sphere follows every edit.*

A `.wmat` shows a preview sphere and, below it, the material's shader, parent, alpha mode (and cutoff), double-sidedness, the surface values (base colour, alpha, metallic, roughness, normal scale, occlusion strength, emissive, unlit), the five texture slots and the
advanced layers (clearcoat, sheen, specular and IOR, anisotropy). On a material with a **parent**, a value this material sets itself is drawn highlighted and has *Reset to inherited* in its right-click menu; the rest shows the parent's value. A new material has no shader: it
uses its parent's or the built-in PBR one. The **Shader** field lists the `.slang` files of the game and its `.vshd` visual shaders; an animation graph is not offered, because it is no shader (the extension says which is which: no file is opened to find out). When the shader is a visual shader the inspector has an *Edit Visual Shader* button that opens it in the visual shader editor.

### The physics material inspector

A `.wphy` (see [Physics](../physics/physics.md)) shows its **Parent** (another physics material, picked like any asset), **Friction** (0 to 10), **Restitution** (0 to 1), **Density** in kg/m³ (above 0, at most 100,000) and a **Surface** name that gameplay
looks up (footsteps, impacts). A child lists only what it overrides: an overridden value is highlighted and *Reset to inherited* clears it, so the parent's (or the default) shows again. Values outside the format's range are clamped, a parent that would make a cycle is
refused with a message and the file is left as it was, and an empty surface name clears the override. The model is `PhysicsMaterialInspectorModel`, the document a `record` (`PhysicsMaterialAsset`), so each edit is `document with { Friction = … }`.

### The visual shader editor

The **Visual shader** window edits a `.vshd`: double click it in the Assets panel, or select it and press *Open in Visual Shader Editor*, or press *Edit Visual Shader* in the inspector of a material that uses it. It opens **as a tab next to the Viewport**, in the middle of the layout, and takes the focus; its tab says *Visual shader - Rock.vshd* (with a `*` while there are unsaved changes), and a graph you open next replaces the one in the tab. Graphs of packages and mods open read-only.
The **Animation graph** window (a `.wagh`) works the same way and shares everything below that is not about shaders.

![The visual shader editor, a tab next to the Viewport: a canvas with Color, Sample Texture and Surface Output nodes, a preview sphere and the status "Compiles"](../../assets/screenshots/graphics/vshd-new.png){ width="900" }
*A new visual shader: a colour, a texture sample and the surface output.*


- **The toolbar** has icon buttons, each with a tooltip that names its shortcut: *Save*, *Undo*, *Redo*, *Add node* (Space), *Frame the selected nodes* (a frame drawn around them, as large as the nodes were drawn, a Sample Texture with its preview included), *Duplicate*, the *Minimap* checkbox and, in the visual shader, *View the generated code*.
- **The status strip** under the canvas says whether the graph compiles (a check and *Compiles*, or an error icon and the first error, with *(+N more)* when there are others; hover for the full list), and how many nodes and links it has. When an error names a node, **click it to select that node**.
- **The canvas** is an ImNodes editor: drag the background to pan, there is no zoom. A **minimap** is off by default, because it is drawn over the nodes under it: the *Minimap* checkbox in the toolbar shows a small one (12% of the canvas) in the bottom-left corner, away from the side panel, and the editor remembers the choice (`editor.graph.minimap` in the preferences) for every graph editor and the render graph view. Clicking it moves the view, as it does in any ImNodes editor. The background is a two-level dotted grid. Each node is a rounded box with a header band coloured by its category (output red, constants teal, inputs green, textures orange, math blue, clips violet) with the category's icon and the title in white; the selected nodes have an accent outline.
- **Pins** are in two columns, inputs on the left and outputs on the right, sharing the rows. A pin is a circle coloured by the type it carries (float grey-blue, vec2 green, vec3 yellow, vec4 violet, pose cyan): **filled when it has a link, hollow when it has none**. A link takes the colour of its source pin. Drag from an output pin to an input pin to link them (a pin that takes one link has it replaced; a link that would make a cycle is refused); drag a link off its pin, or select it and press Delete, to remove it.
- **Values of unconnected inputs** are edited right next to the pin, and disappear when a link is connected: a number is a small drag field, a vec2 two, a vec3 or vec4 a colour swatch that opens a colour picker. The value is stored as the node's `default.<pin>` property (see [formats](../assets/formats.md)); the compiler uses it instead of the pin's default. A node's own constants (the colour of a *Color* node, the slot of a *Sample Texture*) are under its pins, in compact widgets.
- **Adding nodes.** *Add node*, a **right click on an empty part of the canvas**, or **Space** or **Tab** with the pointer over the canvas opens the node search: the node types in categories with their icons and colours. **Type to filter** (the label, the category and the type name are matched, whatever the case), **Up and Down** choose and **Enter** adds. A node added from the menu appears under the pointer. A graph has exactly one *Surface Output*, so the menu stops offering it once the graph has one.
- **Dropping a link.** Drag a link off a pin and **let go on an empty part of the canvas**: the search opens with only the nodes that have a pin the link fits, and the node you choose is added under the pointer and linked to the first fitting pin (a free pin of the same type before one that only converts). Let go **on a node** instead and the link goes to that node's first fitting pin. Either is one undo step.
- **Frames.** *Comment frame here* in the node search, or *Frame the selected nodes* in the toolbar, adds a titled frame (a `<Group>` of the graph file). Drag its title to move it with the nodes that are inside it, drag its corner to resize it, right click it to rename or delete it. A frame is one undo step per drag.
- **The node menu.** A right click on a node offers *Duplicate* (a copy 40 units down and to the right, with its property values; not offered for the surface output) and *Delete* (with the links of the node).
- **The side panel** (drag the splitter between it and the canvas to resize it) has, in the visual shader, a **live preview** of the material on a sphere, a cube or a plane (the buttons above it): it is drawn by the same renderer as the editor's thumbnails, redrawn about half a second after the graph last changed and compiled, and **dragging on it turns the object**. Below it are the **properties of the selected node** (every value, with the full-size widgets; the unconnected inputs under *Input values*), or the properties of the graph when nothing is selected. The animation graph's side panel has the properties of the selected node and no preview.
- **Properties** are drawn by their kind, which the node registry (`MaterialGraphRegistry`) states for each node type: a number is a drag field, a vec2 or vec3 is a row of drag fields, a colour opens a colour picker (with alpha), a choice is a list, and an asset is a button. There is no special case for a node type in the panel: a
  new node type that declares a `Float`, `Vec2`, `Vec3`, `Color`, `Choice` or `Asset` property gets the widget with no panel code. A drag in a field is **one undo step**, not one per frame.
- **Texture nodes.** A *Sample Texture* node reads one of the material's texture slots (`baseColor`, `metallicRoughness`, `normal`, `occlusion`, `emissive`: the *slot* list), so the same graph works for every material that sets that slot. It can also carry a **default texture** of its own: the button
  under the slot list says *None (uses slot)* until you choose one; click it to pick a texture from a popup with a filter box, or **drop a texture from the Assets panel** on it; the small *x* removes the texture again and the node goes back to its slot. A texture a node names wins over the
  material's slot.
- **The generated code.** *Save* writes the `.vshd` only (no `.slang` appears next to it) and reloads the materials that use the graph; the importer compiles the graph itself. *View the generated code* opens a read-only window with the Slang the graph compiles to, which you can scroll and copy (*Copy*).
- **Shortcuts.** They are rows of the editor's [keymap](#shortcuts), rebindable in [Preferences](#preferences) like every other: **Ctrl+Z** undo, **Ctrl+Y** or **Ctrl+Shift+Z** redo, **Ctrl+S** save, **Ctrl+D** duplicate the selected nodes, **Delete** or **Backspace** delete the selected nodes and links.
  They work while the graph window is focused and no text field or popup is using the keyboard. **While the window is focused they replace the editor's own Ctrl+Z and Ctrl+S**: a key that the graph handles does not also undo the scene or save it (the keymap's `Graph` context shadows the *Anywhere* rows, see
  [Shortcuts](#shortcuts)). Select several nodes with a box or Ctrl-click, and **Duplicate or Delete is one undo step for all of them** (Delete also takes the selected links, in the same step).

The editing model, `GraphEditorModel`, has no ImGui: its `DuplicateNodes`, `Remove`, `AddNodeLinked`, `LinkToNode` and the frame edits (`AddGroup`, `FrameNodes`, `MoveGroup`, `SetGroup`, `RemoveGroup`) are the batch edits behind those gestures, and `GraphKind` says which nodes a graph format offers. `GraphPanelBase` is the window both editors share (docking, toolbar, status strip, side panel), `GraphCanvas` draws the canvas and its popups, `MaterialGraphPanel` and `AnimationGraphPanel` add what is their own, `MaterialGraphProperties` draws the widgets of the properties, and `GraphStyle` has the colours.

## Scenes and undo

*File* creates, opens and saves scenes (`.wscn` XML, see [scenes](../scenes/scenes.md)); *Open scene...* and *Save as...* use the system's [file dialogs](#file-dialogs). Every edit is a command on an `EditHistory`
(Ctrl+Z, Ctrl+Y or Ctrl+Shift+Z): component values (a drag is one step), adding and removing components, creating, duplicating and deleting entities (a deleted branch comes back under the same ids; deleting or
moving several at once is one step), renaming and reparenting. Opening or creating a scene clears the history.

**Which scene a project opens with.** The scene that was open when the project was last closed, when it is still there; otherwise the game's **entry scene** (the one `game.wgam` names, see
[the game manifest](../packages/game-manifest.md)); otherwise an empty scene, and the Viewport says so (*No scene is open*, with how to open one). The menu bar's right end shows the open scene, and while a
file dialog is waiting for an answer or an import runs it says so there too (*Waiting for the file dialog...*, *Importing 2/5: ...*).

The history remembers the state the scene was saved in (its **save point**): the scene is *modified* (the `*` after its name, and the question when quitting) only when it differs from the file. Undo back to the saved
state and the mark goes away; undo past it, or make a new edit after undoing from it, and it comes back. A drag that is still going (its steps merge) is not the saved state either. With more than 500 steps (the
history's `Limit`) the oldest are forgotten, and if the saved state was among them the scene stays modified until it is saved again.

## Prefabs and prefab mode

![An instance of the Props prefab selected: its name in blue, Open, Overrides (0) and Unpack](../../assets/screenshots/scenes/prefab-inspector-banner.png){ width="340" }

![The Hierarchy with Props and its child in blue: the entities of a prefab instance](../../assets/screenshots/scenes/prefab-hierarchy.png){ width="312" }

![Prefab mode: the breadcrumb Scene > Props.wprf with a Save button, over the Hierarchy and the Viewport](../../assets/screenshots/scenes/prefab-mode.png){ width="620" }
*In prefab mode the Hierarchy and the Viewport show only the prefab, and the breadcrumb leads back to the scene.* See [Prefabs](../scenes/prefabs.md) for a worked example with overrides.

Prefabs (`.wprf`, see [prefabs](../scenes/prefabs.md)) are edited directly inside the scene as instances and in isolation in **prefab mode**.

- **Instantiating.** Drag a `.wprf` file from the Assets panel onto the viewport (placed on the ground under the pointer) or onto the hierarchy (as a child or at the top level).
- **Hierarchy markers.** Instance roots and prefab member entities are tinted blue in the hierarchy so they stand apart from plain scene entities. Right-clicking a plain entity offers *Create prefab...* (`PrefabCommands.CreatePrefab`, undoable); right-clicking an instance offers *Open prefab*, and on outermost instances *Unpack prefab* (*Unpack completely* when the instance contains nested prefabs).
- **Overrides in the inspector.** Selecting an instance entity shows a prefab header bar with the prefab name, *Open*, *Overrides (N)* and *Unpack*. Overridden fields are marked with a blue bar and blue text, and overridden component headings are tinted blue; right-clicking a field, name or component offers *Revert to prefab* (undoable) and *Apply to prefab* (writes the `.wprf` file and updates every instance in place). *Overrides (N)* lists every change on the outermost instance—including added or removed entities and unapplied entries—with individual or *Revert all* / *Apply all* / *Drop unapplied* actions (for nested instances, choose whether to apply to the inner source prefab or the outer containing prefab). Raw `PrefabInstance` and `PrefabMember` link components are hidden from the component list.
- **Prefab mode.** Double-clicking a `.wprf` in the Assets panel, clicking *Open* in the inspector banner or choosing *Open prefab* from the hierarchy opens an isolated **prefab stage** (`PrefabStage`, a separate editing world sharing the session's assets and prefab library) with its own selection, undo history, viewport lighting and a breadcrumb bar (`Scene > outer.wprf > inner.wprf *`) at the top of the hierarchy and viewport. Opening a nested prefab pushes another stage onto the stack; *Save* (Ctrl+S) writes the active stage's file (prompting if it changed on disk) and immediately refreshes the scene and any outer stages. The prefab's root entity cannot be deleted, duplicated or reparented, and new entities created without a parent go under it. Clicking a breadcrumb, playing or closing the scene asks to save or discard any modified prefab stages first; renaming, moving or deleting an open prefab file is refused until prefab mode is closed.

## File dialogs

*Open scene...*, *Save as...* (Ctrl+Shift+S, and *Save* on a scene that has no file yet) and *Open project...* show the operating system's own dialog: the open dialog starts in the game's `scenes` folder (or the game folder) and filters
on `.wscn`; the save dialog adds `.wscn` when the name has none. The dialogs come from SDL ([`FileDialog`](../../engine/platform.md#file-dialogs)); they are asynchronous, so the editor goes on running while one is open, and the
*New scene*, *Open scene*, *Save as* and *Open project* entries are greyed until it closes (a second dialog is never opened; a shortcut pressed meanwhile opens the editor's own entry instead). A dialog that is cancelled changes
nothing. A dialog that never answers (a desktop portal that crashed) is given up on after ten minutes: the editor is free again, and an answer that arrives later is ignored.

A scene belongs to the game, so only a file **inside the game folder** can be opened or saved: the dialog gives an operating system path, and the editor turns it into the game's virtual path (`<game folder>/scenes/level.wscn`
becomes `res://scenes/level.wscn`). A path outside the folder (a game folder that is a symbolic link, or sits at the root of a drive, is understood), a file that is not a `.wscn`, a name the game cannot use, a place in a read-only part of the game, or a file that
a pack of the game already answers for is refused with a message that says why, and nothing is written. If the project was switched while a dialog was open, its late result is dropped; a result that arrives while the game is running
is applied like the menu entry would: Open scene and Save as end the run first (the scene saved is the edited one, not the run's).

A scene that cannot be opened (it does not parse, it is from a newer engine) or saved (a read-only file, a full disk) is reported in a message and changes nothing: the open scene stays as it was, with its path, its undo history,
its selection and its modified mark, so the next *Save* cannot write an empty scene over it. *Save and quit* and *Save and open* do not go on when the save failed. Known limits: Windows 8.3 short names and macOS file names
written in another Unicode form than the folder's are reported as outside the game folder.

On Linux SDL asks the desktop's file chooser through `xdg-desktop-portal`, or runs `zenity`. A machine with neither has no system dialog: the editor then falls back to its own entries (a list of the game's scenes for *Open
scene*, a path field for *Save as* and for *Open project*), so everything stays reachable.

![The editor's own Save scene as dialog: a path field with res://scenes/main and Save and Cancel](../../assets/screenshots/getting-started/first-game-save-scene.png){ width="300" }
![The editor's own Open scene dialog: the game's scenes as a list, and Cancel](../../assets/screenshots/scenes/open-scene-fallback.png){ width="200" }
*The editor's own dialogs, which stand in for the system's where there is none. The path field of Save as takes a path of the game (`res://scenes/main`); the `.wscn` is added.*

## The start screen and opening a project

Started without a game folder, the editor opens its window on a start screen with an *Open project...* button (and *File > Open project...*) and the list of [recent projects](#preferences): choose a game folder in the system's folder
dialog, or click a recent one. Only a folder that has a `game.wgam` or a `packages` folder is taken for a game (a mistaken pick, such as the home folder, is refused with a message and nothing closes); choosing the folder that is already open does nothing. The same entry in the *File* menu of an open project **switches projects inside the same process**: if the scene has unsaved changes the editor asks first (*Save and open*, *Open without saving*, *Cancel*); then the
old project is closed (the GPU is waited for, the viewport and the session are disposed, since one session exists at a time) and the new folder is opened at the start of the next frame, with a fresh camera, panels and undo history. The window title
and the crash reports' *Edited game* line follow the project. `--user <folder>` belongs to the game folder given on the command line: a project opened later from the dialog gets its own user folder (what its `game.wgam` says), so two games never share `user://`. If the folder cannot be opened (a `game.wgam` that is wrong, say) the editor says why and opens the previous project again. A folder that does not exist is refused
without closing anything.

## Bringing files in

Drag files or folders from the system's file manager onto the editor's window. The editor accepts the drop only when it can do something sensible with it, and says why when it cannot (a message, and the console lists every file it left out):
no project is open, the game is playing, a dialog is open, an import is already running, a question about names is waiting, or the files landed on a panel that takes none (the hierarchy, the inspector).

**Where they go.** The panel under the pointer decides, using what it showed when you let go:

- **On the Assets panel**: into the folder it shows (a dropped folder is recreated under it). The files are copied and imported; nothing is added to the scene.
- **On the Viewport**: model files (`.glb`, `.gltf`) go to the asset browser's folder when it is inside `res://` below the top, otherwise to `res://models`; once they are imported, one entity per model is made, as **one undo step**, at the point of the ground under the pointer where you let go
  (five metres along the view when the pointer was above the horizon; several models are put side by side, two metres apart). The files are not undone by the undo, only the entities. Other files in the drop are added too. A model that fails to import makes no entity.
- **No position**: some systems (Wayland compositors without the protocol) do not say where the drop happened. The editor never guesses a point: such a drop goes to the Assets panel's folder.

Only folders of the game itself take files: `res://`, which must be writable. A folder of a package (`mod://`) or of a pack is read-only, and the drop is refused.

**What is taken.** Files the game can use: what an importer takes (`.glb` and `.gltf`, `.png`, `.jpg`, `.jpeg` and `.ktx2` images, `.slang` shaders), scenes and prefabs (`.wscn`, `.wprf`), and scripts, definitions, sounds, fonts and UI documents
(`.luau`, `.xml`, `.wav`, `.ogg`, `.flac`, `.mp3`, `.ttf`, `.otf`, `.rml`, `.rcss`). Anything else is refused by name with the list of what is taken. Also refused, each with its reason:
a name the game cannot use on every system (a colon, a trailing dot or space, a Windows device name such as `con`), a hidden file or folder (a name that starts with a dot; hidden entries inside a dropped folder are skipped without a word), the **game folder itself or a folder that holds it** (it would copy the game into itself), anything into **`res://imported`** (the importer's own folder: its index and UID list; a dropped folder of that name too), an empty file, a file over 512 MB or a drop over 2 GB in all, and
**links**: a symbolic link or a junction (dropped or inside a dropped folder) is never followed, because its target can be anywhere. A dropped folder is read to at most 10,000 files, 10,000 folders and 64 levels (this walk, and the reading of a `.gltf`, run on the main thread when the files are dropped: they are capped for that reason). The paths the files get are built only from names that passed these checks, so a name cannot climb out of the folder.

**Models with files of their own.** A `.gltf` brings the buffers and images its `uri`s name (beside it or below it, `%20` and other escapes read as the glTF standard has them, so `a.bin` and `a%2Ebin` are one file; a file or a folder on the way that is a link is refused; data URIs need nothing). A model that names a file that is missing, an absolute path, a drive, or a path that climbs
(`..`) is refused whole, with the reason. The companions are copied with it and imported *as part of the model*, not as assets of their own. A file's `.wimp` beside it comes along; a dropped `.wimp` without its asset is refused.
A sidecar that arrives with a UID that another asset of the project has (you copied an asset together with its settings) gets a new UID, so two assets never share one; the console says which.

**Names the project has.** A dropped file is never written over a file the project has unless you choose it. When some names clash, a question lists them: *Keep both* (the default: the new file gets a free name, `car 2.glb`; a model with files of its own goes into a new folder, since the names inside it cannot change),
*Skip them*, *Replace* (overwrites; **this cannot be undone**; the asset keeps its own `.wimp`, so its UID and settings stay; a link in the project is never written through, that file is kept and the new one gets a free name instead) or *Cancel*. A name that appears between the plan and the copy (another program wrote it) is left alone and reported.
Two dropped files with the same name both arrive (the second is numbered).

**The copy and the import run on a worker thread**, so a large model or a texture compression does not stop the editor. The menu bar and the console header show the progress (*Importing 2/5: res://models/car.glb*), and the console lists each step. *Cancel import* stops at the next file;
what was copied stays (nothing is rolled back), and the files not yet imported can be imported with *Re-import* in the Assets panel. A file that fails to import (a damaged model) stays copied, and the console says why. Files are written through the game's file system, whole or not at all (a crash leaves the old file).
A file is read whole before it is written, which is why a single file is limited to 512 MB, and a file that is being read cannot be cancelled until it has been read.
Files are read again just before they are copied and must be exactly what the plan saw (the same size, not a link, not swapped for a pipe), so a file that changed meanwhile fails on its own and cannot hold the worker. Play is disabled while a job runs (and until its report has been taken), and a drop or a *Re-import* is refused. Closing the project, or the editor, during a job stops it at the next file (or the next megabyte of a big one) and waits up to 20 seconds for the worker; a texture compression cannot be interrupted, so a longer one ends by itself in the background, while the **gate of that game folder stays held** (there is one gate per game folder for the whole process, not one per open project), so opening the same folder again does not start a second importer.

**The hot reloader and the importer.** The editor's session notices changed files itself, every frame (`HotReloader`), and hands them to the editor's own import (`AutoImporter`, a job of the same kind on a worker; `HotReloader.DeferImport`); a running game, and a session with no editor, import in the reloader's poll on the main thread. Two importers must never write `imported/index.xml` at the same time, so the editor holds one **import gate**:
a job takes it for its whole run, the reloader's poll and the *Re-import* menu entry take it for theirs, and whoever finds it taken does nothing that frame (the main thread never waits). While a job runs the reloader is therefore not polled; what it
missed is kept, and when the job ends it notices the new files, finds their artifacts current (the job imported them), and reloads the models that changed without importing anything a second time.
**A project that was never imported** has no `imported/index.xml`, and its models and textures are loaded from their sources. Importing one dropped file would make an index, and from the next frame the reloader would import the whole project on the main thread (every model, every texture compression). So the drop job itself **only copies** into such a project: the console says "the project has not been imported", models dropped on the viewport still become entities (they load from their source). The editor's own import (above) then imports the dropped files a moment later, and only them (no whole-project import: the rest of the project stays as it was until `Weft.Runtime --import`, or *Re-import* on a file in the Assets panel).

Dropped files arrive as one event for the whole drag-and-drop (see [Platform](../../engine/platform.md#files-dropped-on-a-window)). On **X11 and Windows** the position is reliable; on **macOS** it is in points like the rest of the window; on **Wayland** it depends on the compositor and SDL's version.
Dropping from a file manager into a sandboxed editor (Flatpak or Snap) may give the editor a path that is not the real one: add files by copying them into the game folder instead.

## Project settings

**Project > Settings...** opens a window that edits the game's [`game.wgam`](../packages/game-manifest.md) with a form: one field for every attribute and element the manifest has, so nothing in it needs a text editor.

| Section | Fields |
| --- | --- |
| Game | name, organization, version (`major.minor.patch`), description, copyright |
| Engine | the `engine` range, with a line that says whether the engine that is running satisfies it |
| Names of an export | executable, identifier, user folder (each greyed with what it will be when left empty, and under the user folder the folder the player's files will go in) |
| Steam | the Steam app id |
| Start and icon | the entry scene and the icon: asset fields (a picker, a drop from the Assets panel, *Clear*, *Show in assets*) |
| Window | width, height, fullscreen, resizable |
| Import defaults | texture max size (`none`, or the longest side textures keep when they are imported), texture RDO (off by default) |

![The Project settings window: Game (name, organization, version, description), Engine, Names of an export, Steam, and Start and icon with the entry scene](../../assets/screenshots/packages/project-settings.png){ width="635" }

![The lower part of the window: the entry scene, the icon, the window's size and flags, the texture max size, and Apply, Revert and Reload](../../assets/screenshots/packages/project-settings-bottom.png){ width="635" }
*The two pictures are the same window scrolled to its top and to its end. A game with no `game.wgam` shows *Create* where this one has *Apply*.*

**The window's size and layout.** It opens 640 by 640 points, or less when the editor's window is small: never more than 80% of its height and 90% of its width, and it opens in the middle of it. A larger size kept from an earlier session is brought down to that. What does not fit **scrolls inside the window**, while *Apply*, *Revert*, *Reload* and what the last *Apply* said stay at the bottom. The window keeps its size as you edit: every field takes the same room whether or not it has something to say under it (a problem, a warning, what an empty field defaults to; free text such as the description and the copyright has the line only when it is wrong), so a message that appears or goes does not move the fields below it. The editor's own window opens at 1600 by 900, or 95% of the screen's usable area when the screen is smaller.

**Paths of this machine.** The editor writes the project's folder as `<project>` and your home folder as `~` in what it draws (the player's folder under the user folder, the runtime and the folders in the [Export](#exporting-a-game) window's checks and log, the preferences file in [Preferences](#preferences)): `~/.local/share/Lanternworks/mygame` on Linux. What you type in a field, and what the editor works with and writes into files, is never changed; only what is shown is, so that a picture of the editor does not carry the name of the person who took it.

**Values the engine refuses are never written.** Each field is checked by putting its value in a small, valid manifest and reading that with the engine's own manifest reader (`GameManifest.TryParse`: the schema `game.xsd` and the checks
that the runtime and the exporter make), and its message is the field's problem, in the reader's words, under the field. The whole file as it would be written is read the same way before anything is written, and the values it
gives back are compared with the form's. *Apply* is disabled while any field has a problem, and says which. The editor adds its own checks for the files the manifest names: the entry scene and the icon must be there
(a problem when you chose them, a warning when the manifest already named a file that is not there, so the rest can still be edited), the entry scene must be a `.wscn`, and the icon must be what the exporter takes.

**The icon.** The manifest takes a `.png` file inside the game folder (the picker lists only those; a JPEG or a KTX 2 file is refused with a message). The exporter then decodes it and refuses an image that is not square; one under 256 x 256 is
accepted with a warning (the platforms' sizes above it are made by repeating pixels), and 1024 x 1024 is what macOS wants. The icon is looked at again when the game's files change. The size is read from the file's header first: an image that says it is more than 8192 pixels on a side is refused (`IconImages.MaxSize`) before anything is decoded,
by the form and by an export alike, so that a small file that claims a picture of gigabytes cannot stall or exhaust the editor.

**The engine range** uses the syntax of a package's `gameVersion` (`>=0.2`, `^0.2.1`, `~0.2.0 <0.4`, `*` or empty for any). A range that is not valid is a problem; a valid one that the running engine does not satisfy is
*not* refused (the game may be made for another engine) but is said in red with the engine that runs: that is the message `--game`, a launch and an export would stop with.

**What is written, and how.** An existing file is changed *as text*: only the attributes you changed are touched, so the comments, the order of the attributes, the quotes, the indentation, the line endings and a byte order mark stay as
they were written. An attribute that is not in the file is added after the last one, an element that is not there (`<Window>`, `<Icon>`) is added as the last child on a line of its own with the layout of the file, and emptying an
optional value takes its attribute out (clearing the entry scene or the icon takes the element out). A default is never written: executable, identifier and user folder left empty keep following the name and the organization. The
file is written to a temporary file in the same folder (hidden, ending in `.tmp`) and put in place in one step, so a failed write leaves the manifest as it was and no temporary file; the form keeps your edits. Only when
there is *no* `game.wgam` is a file written from scratch. If `game.wgam` is a **symbolic link**, the file it points to (at the end of the chain) is the one replaced, with the temporary file next to it, and the link stays a link.

**A file that changed meanwhile is not overwritten.** The form remembers the bytes it read. While the window is open it looks at the file once a second, and *Apply* compares it again before writing; if the file differs (another
program, a version control update, a deleted file) nothing is written, and the window offers *Reload and keep my edits* (the file as it is now, with the fields you changed keeping your values) or *Reload and drop my edits*. A
read-only file is shown and refused: the editor never clears the mark.

*There is a window that cannot be closed.* The file is compared once more after the new text is complete and just before it is moved into place, but a portable program cannot make "compare, then replace" one step: a program that writes the file in the few
milliseconds between the last comparison and the move has its change replaced by the form's text, with no message. The two comparisons make that rare and not impossible. (Version control and editors that write the file when you save
it are the programs to keep in mind: do not save the manifest elsewhere while pressing *Apply*.)

**No `game.wgam`.** The window says so and starts a new one: the name is the folder's, the version `0.1.0`, the organization empty (who made the game is yours to say, and *Create* stays disabled until it is filled in). *Create* writes
only the attributes that have a value (`<Game name="..." organization="..." version="0.1.0"/>`, with a `<Window>` child if you changed the window), and refuses if another file appeared there meanwhile.

**A `game.wgam` the engine refuses** is not edited (the form could not tell a field from the damage around it): the window lists the problems with their lines, as the runtime would, and *Reload* reads the file again after you fixed it in a text editor.

**After a move.** Renaming or moving the entry scene or the icon does not rewrite `game.wgam` (a manifest path is not a reference, see [Renaming and moving](#renaming-and-moving)), so when the move has been done the window opens with the new
path already in the field and a line that says so; *Apply* writes it (with the comments of the file intact), *Revert* keeps the old path. A move of a folder that holds them offers each. A new name the manifest cannot use (an icon
renamed to `.jpg`) is offered too, with the engine's problem under it.

Not on the scene's undo history: the file is written when *Apply* is pressed. An editing session does not read `game.wgam` again: the player's folder and the window defaults apply the next time the game starts (Play, `--game`).
`GameSettingsForm` (in `Source/Weft.Editor/Settings`) is the model and has no ImGui; `GameSettingsView` draws it through the inspector's widget interface, so the tests drive both without a window.

## Exporting a game

**Project > Export...** makes a game that runs on its own (see [Exporting a game](../export/index.md), which describes what an export is). The window has the platform (`linux-x64`, `win-x64`, `osx-arm64`, `osx-x64`), the output folder (typed, or chosen with the
system's folder dialog; remembered for each project), *Cooked* (on by default), the runtime folder (found, or chosen), the state of the pack key, and the list of checks.

![The Export dialog: Platform, output folder, Cooked, the runtime folder, the state of the pack key and Export](../../assets/screenshots/export/export-dialog.png){ width="520" }

![The Export dialog once the export is done: Exported mygame for linux-x64, 41 files, 74.0 MiB, in 1.4 s, with Open folder, Copy log, Export again and Close, and the log](../../assets/screenshots/export/export-dialog-done.png){ width="520" }
*An export of the first game: the summary, the warning that no pack key is set, and the exporter's log.*

**The runtime.** An export is made from the NativeAOT runtime published for the target. The window looks for the one `./build.sh aot` makes (`Bin/publish/runtime`) and checks, from its header, that it is for the platform chosen. When there is none it says
exactly what to do (build it with `./build.sh aot` on the operating system of the target, or choose the folder of a published runtime, such as the CI artifact `weft-<rid>`) and the export is refused: the editor never exports the CoreCLR development build.

**The pack key.** Packs are encrypted when a key is available: `WEFT_PACK_KEY` in the environment the editor was started from (the `.env` file belongs to the `./build.sh` wrappers; the editor does not read it), or a key typed into the masked field of the window
for this run of the editor, which replaces the variable. The window only ever says `key set (from WEFT_PACK_KEY)`, `key set (entered for this session)` or `no key: packs will not be encrypted`; a variable that is not 64 hexadecimal digits refuses the
export (it never prints the value). The key is not shown, logged, saved in the preferences or written to a file by the editor; everything an export tells (log lines, warnings, errors) has the key taken out of it before it is kept or shown, as a last defence against a message that
quotes it (also when it is cut over two or three lines: a line that ends like the start of the key waits for the next one). The exporter writes it, masked, into the executable of the game (see [the pack key](../export/index.md#the-pack-key)), and the log never says it.

**What the typed key leaves behind.** The field is a Dear ImGui password field over a buffer of the window that is zeroed as soon as *Use key* is pressed or the window closes. ImGui also keeps copies of the text of a field it edits (the text, the text to revert to, the text it keeps for a frame after the field is left, the undo records) and does not clear them when the field is left: the window zeroes the ones that belong to its field (and drops the field's active state) when the key is taken, when the window is closed and when the project is closed. It does not reach what ImGui freed before (a text vector that grew was reallocated, and a freed block is not zeroed), the managed string the text became for the parse (it cannot be zeroed), or what the system's input method holds; the key is in the memory of the editor for the whole run anyway (it is how an export uses it). This part is compiled and not run in CI, like the rest of `ExportWindow`: it needs a window.

**Checks.** Before an export the window lists what it found, red for what refuses the export and yellow for what you should know: `game.wgam` missing or invalid (the parser is the exporter's), the engine range, the entry scene, the icon (it must decode; under
256 pixels warns), an output folder that is the game folder, inside it, holding it, inside the engine's own folder or `Bin`, a file, or not empty and not an earlier export (the exporter's own rule, [described here](../export/index.md#the-output-folder): the folder has a record `.weft-export` that parses and lists everything in the folder, and the export deletes only the entries it lists;
a folder with a file of yours next to the export, or with a marker somebody else made, is refused and nothing is touched); an earlier export in the folder is replaced
only after you tick *Replace the earlier export*. Playing, or an import that is running, refuse it too. Unsaved changes of the scene warn, with a *Save the scene* button, because an export reads the files on disk; so does a Project settings form with changes that are
not applied. *Check again* looks at the disk again, and a cooked export looks (on a worker, without changing anything) at which assets are not imported or are out of date: the export imports in a copy of the game either way, so the result is right, but it takes longer.

**The run.** *Export* starts the export on a worker thread (`ExportJob`): the editor stays responsive, and the window shows the phase, the exporter's log and its warnings. The worker holds the importer gate like an import does, so the hot reloader and the asset
browser's imports wait, and Play, switching project and quitting wait too (quitting asks whether to cancel the export). Closing the project while an export runs (the editor itself closing it) cancels the export and waits a few seconds for it to stop; an export that is in a
step it cannot be stopped in (an import, a texture compression) is not dropped: it goes on with the project's files until it ends, which are closed after it (as for an import), and the importer gate stays held until then. The game folder is not changed, except for the cache of cooked textures in `imported/.cooked`. *Cancel* stops it between steps, as
[described](../export/index.md#from-the-editor). At the end the window says what was made (the files and the size), lists the warnings, and has *Open folder* and *Copy log*; a failure shows the exporter's message and leaves nothing in the game.

`ExportDialogModel` (in `Source/Weft.Editor/Exporting`) decides everything above with no ImGui, `ExportJob` is the worker, `ExportKey` holds the key, and `ExportWindow` only draws them. `ExportWindow` is compiled and not run in CI (it needs a window); the
model, the job and the key are tested with a fake project, a fake exporter and fake dialogs, and the real exporter over the fixture game.

## Play

**Play** (F5, or the button in the middle of the menu bar) runs the game inside the editor. The editor keeps a snapshot of the world, replaces its session with the game's (the same `ScriptSession` the runtime makes: packages, mods and scripts, physics, audio,
the UI) over a copy of the scene, loaded before the scripts run, and shows the game in the viewport through the world's main camera (or the editor's camera when it has none, or when *Game camera* is off). The game gets
the pointer and the input actions while the viewport is hovered or focused; keys and typed text also go to the game's own UI (its text fields) while the viewport has the keyboard; the pointer reaches it through the panel, in the panel's coordinates. *Pause* and *Step* freeze and advance the world (the four buttons of the menu bar are *Play*, *Pause*, *Step* and *Stop*: *Play* is lit green while the game runs and resumes a paused one, *Pause* is lit amber while paused, *Step* works while paused, *Stop* while playing; the scene's name is at the right edge of the bar). **Stop** makes an editing
session again and puts the world back as it was *under the same entity ids*, so the selection and the undo history still point at the same entities. A game whose scripts fail does not start: the editor says why and
stays in editing. Only one session exists at a time (the UI library and others hold process-wide state), which is why Play and Stop replace it. *Debug* toggles the physics shapes and RmlUi's debugger while playing, and opens the [Engine objects](#engine-objects) window, which works in both modes.

Editing is off while playing: the panels show the game's world, read-only.

![The editor while a game plays: the Viewport shows the game through its camera and the Inspector shows live values that cannot be edited](../../assets/screenshots/getting-started/first-game-play.png){ width="900" }
*While the game plays: the car turns, and the Inspector shows its live rotation.*

## What is not here

An import dialog (files are [dropped in](#bringing-files-in); their settings are the `.wimp` next to them, edited in the [form](#import-settings) for what has a setting and in a text editor for the lists inside it: variants, remaps, sockets, clips, levels of detail, collision; see [Asset import](../assets/import.md)), a preview you can turn, zoom or play, a logic graph editor (the material graph has [its own](#the-visual-shader-editor); an animation graph has a panel too), multi-viewport windows, and a physics ray cast for picking (an editing session has no physics bodies).
Sound plays in play mode through OpenAL Soft ([Audio](../audio/index.md)), which ships beside the editor like any other library.

## Tests

`Tests/Weft.Editor.Tests`: new packages and the question *Which package?* (`PackageCreationTests`: the folder and manifest, the id checked like the manifest reader checks it, the packages read again with the scene, its ids, the selection and the history kept, a script in a new package becoming a behaviour, nothing made while playing), the paths shown as `<project>` and `~` and the settings window's size limits and fixed layout (`PathDisplayTests`), the field codec for every `FieldKind` (a rotation as angles, integers clamped), the editor camera, picking (rays, boxes, spheres, the ground, and the selection box with what is behind the
camera left out), the selection model (toggle, ranges in the visible order, top level, dead entities, the active entity, the multi-select requests), copy, cut, paste and duplicate through a memory clipboard (the same tree under new ids as one step, next to the active entity or under it, unique names, references inside the copy followed and outside ones dropped, models by path, undo of a cut, text that is not a scene, duplicating several, playing), the group transforms (the pivots, moving at ten million metres, rotating and scaling about the centre or in place, local axes, a member under a turned, non-uniformly scaled or mirrored parent, a selected child not moved twice, exactness of a move with a turned pivot, ten million metres out, the scale caveat and its 45 degree value, and the life of a drag: dropped when cut short, sealed, blocked until the button is let go), the keymap (chords parsed and printed for each platform, the defaults and their menu text, conflicts in a context or against an *Anywhere* shortcut, exact modifiers, contexts, no shortcut while typing, held keys, and this page's table equal to the real one), the preferences in a temporary editor folder (values surviving a reopen and only differences written, the debounce with a fake clock, recent projects most recent first without duplicates and with missing ones dropped and a bound of ten, the last scene per project, key bindings saved as a difference and read back with unknown actions kept, collisions and bad chords reported on load, a corrupt file or a newer one set aside with a copy and never overwritten, in-memory preferences that never write), the rebinding logic with a fake keyboard (capturing the next chord with its modifiers, a modifier alone, Escape giving up, shortcuts off while a key is awaited, a colliding chord accepted and warned about, clear and reset), the file dialogs through a scripted fake (an OS path becoming a game path only inside the game folder; Save as writing the chosen file, adding the extension, refusing a path outside the game; Open scene opening it, refusing other paths, files that are not scenes and missing ones; a cancel doing nothing and an error asking for the built-in entry; a second dialog refused; a result that arrives after the project changed dropped; a scene that fails to load leaving the editor exactly as it was and the next Save writing the old scene; a failing save reported with the scene still modified; a name the game cannot use; a result while playing; a second dialog using the built-in entry; only game folders opened; the dialog gate with a fake clock: refusing a second dialog, free again after an exception or a lost dialog, a late answer dropped; paths of a symlinked and a root-level game folder), switching projects (the old project disposed first, the events in order, a missing folder keeping the open project, a game that fails to start reported and the previous project reopened), the project (creating, naming, reparenting,
duplicating and deleting, one or several, through the history; the modified mark clearing when undo returns to the saved scene; a scene saved to a file and opened again with the model's path; Play running the game's
scripts over the scene and Stop restoring the world under the same ids with the selection and history intact; a failing game), dropping files from the system (the plan: where files land, numbering, `Replace` and `Skip`, a glTF's buffers and images, uris that climb out and absolute ones, folders and their limits, read-only roots, refused kinds, names, links and sizes; the import job: copied and imported on another thread, the reloader catching up without importing again and not polling while the importer is held, cancelling between files, Play and a second import refused, nothing overwritten that appeared after the plan, `Replace` keeping the UID, a copied sidecar's UID made new, a model with its buffer, a failed import leaving the file, closing the project waiting for the worker; the flow: an entity at the dropped point as one undo step, the asset browser only importing, every refusal, the question about names, the routing by panel rectangle; the real SDL drop event needs a display and a person and is tested through its synthetic events in `Tests/Weft.Platform.Tests`), the inspector through a fake UI with no ImGui (the lookup order of the drawer table, numbers drawn as before, enum combos with an unknown value and flags checkboxes with unnamed bits kept, colours outside 0 to 1, entity references, hidden, read-only and playing fields, an edit of several entities changing only that field as one step per drag, mixed values, the shared components, add, remove and reset with defaults), the asset fields (the file name with its path and uid, none, mixed, a pick as one undo step and its undo, a drop of the wrong kind refused, a pick that gives no handle left alone with its message, a file not imported yet, clear, several entities, a reference that did not load shown in red and its text dropped by clear or a pick and brought back by undo, a deleted file, a handle made in code, show in assets, a pick saved with its path and uid), the asset catalog on temporary folders (kinds with their uids, the import cache, hidden names and sidecars left out, package roots after `res://` and listed once, extensions in any case, name matches before path matches, the limits, the listing made on a worker and repeated when invalidated or old with a fake clock, found, moved and missing references, the picker's filter and notices), and, on a GPU (skipped without one), the object inspector over test classes (every kind of property read and written through `Value` and undone, read-only and hidden properties, base classes first and categories grouped, cycles and the depth limit, text of one line or several and text too long to edit, enums and flags, lists added to, removed from, moved and typed in, a list of 1000 items drawn in pages and one too big to edit, lists of objects with one destroyed, a getter that throws, a setter that refuses a value and keeps the property and shows why, an object destroyed while inspected, a value that changes by itself every frame, a drag as one step, missing values, class drawers with their fall back) and the engine objects window's model (the session's objects listed, live edits that leave the scene's history and its modified mark alone, its own undo, an object held by another, edits while playing and the history ending with the session), and, on a GPU (skipped without one), a frame of the viewport with no validation errors whose render graph lays out as nodes. `Tests/Weft.Host.Tests` covers the history and
its commands (setting a registered property with undo, merges and an object that is gone, a drag over several entities is one step, composites of the same targets merging, the component defaults, the asset kinds and the command that forgets a broken reference's text); `Tests/Weft.Ecs.Tests` covers reading and forgetting that text.

Import settings (`ImportSettingTableTests`, `ImportSettingsModelTests`, `ImportSettingsViewTests`, `AssetPreviewTests`; `ImportSidecarTests` in the content tests for the text edit): the description table against `import.xsd` (every attribute and element, defaults, words and limits, the importer each is for, and agreement with the importer's reader at the edges of every range), an edit keeping every other byte of a file with comments, CRLF and mixed quotes (read while the worker is held inside the importer), a default never written and an explicit one left alone, every invalid value refused with its exact message and nothing written, the rules between a sound's settings, a file that changed since it was read refused and the importer's own writes taken in, a missing `.wimp` made, the re-import on another thread with the gate held, a second one refused, only that asset imported and the others' artifacts untouched, a failing import saying the importer's message and keeping the old artifact, revert, the gate taken before the file is written and given back when it is refused, a writer coming between the last check and the replace never overwritten, *Restore previous settings* (exactly, with the importer's additions kept, refused after someone else's change, deleting a file *Apply* made only while it holds nothing else and keeping one the importer stamped, not offered after a working import; the tests say what the importer wrote before failing instead of leaving it to the platform's timing), a project closed under a job that cannot be stopped (the files closed after it), a model thumbnail's file, total and vertex limits and a glTF that declares more than it holds, a sound read from a stream with no length, an attribute twice in the root of a `.wimp`, the spellings next to the plain ones of every setting, a settings file the reader refuses shown as text, a file no importer takes, a shader's variants, the information with a model's sub-asset UIDs, the form through the fake inspector UI (widgets, limits, tooltips, edits, reset, apply, the held form, the problem texts), which selection the inspector follows, and the preview (kinds from the table of formats, each channel, a waveform, one upload for each level and channel with the replaced picture deferred, the old picture kept while a new one loads, a file that cannot be read, a sound file's loop and loudness).

Icons (`EditorIconsTests`, no window): one table row for every icon with no name used twice, a source and a licence on every row, a script having the Luau icon and a folder the plain one, every embedded picture decoding as a square of its size with a transparent background (and nothing embedded that the table does not name), the interface icons being white, the size picked for a size on the screen, every kind of file and every registered format resolving to a file-type icon, unknown extensions getting the generic one, and the GPU side against a fake renderer (one upload per picture and size, no renderer giving no picture, a failed upload not retried, freeing everything after the GPU is idle). How they are drawn can only be seen in a window and is not tested. What the widgets decide without a window is (`EditorPolishTests`): the icon of an entity and of a component, widget IDs that are the same with and without a picture, the tooltip of an icon-only button, the spaces that make room for a picture, where a form puts a label, the first width of the folder tree, the titles of the new and rename prompts, and the Inter font loaded into Dear ImGui.

Thumbnails (`ThumbnailServiceTests`, `ThumbnailPureTests`, `ThumbnailContentTests`, `ThumbnailGpuTests`): the service with a fake GPU and fake content (the placeholder until the texture is there, a changed key making a new thumbnail and handing the old one to the frame, the budget freeing the oldest through the frame and never what the frame draws, rows served in the order asked for and one that scrolled away never started, the per-update limit of models, a failed asset logged once and retried with a backoff and at once when its file changes, a GPU given up on after repeated failures, no GPU, no work while busy or without a frame, an asset that changes while it loads, closing freeing everything after waiting for the GPU, closing waiting for a worker that is told to stop and for one that cannot be interrupted for longer than two seconds, cancelled loads not counted as failures, bytes handed to a frame counting against the budget until it finishes), the box filter, the mip level chosen, the camera, the retry delays and the sphere of a material, the keys and the data of a real project (an image made to fit, a glTF model, a material with its parent and textures, keys that follow a parent and a texture, a material edited to the same length within the same timestamp, documents and textures that do not read, an image whose header claims too many pixels refused before it is decoded, a load told to stop), and, on a GPU (skipped without one), the real renderer: a model and a material drawn and checked for the colours they must show (never against a stored image), an upload read back pixel for pixel, more thumbnails than frames in flight, a viewport renderer beside it in the same frames and disposed before it, a model that cannot be drawn leaving the renderer usable, refusing after it is disposed, and the service on the renderer evicting through real frames and closing in order, with no validation errors.

The Assets panel's model (`AssetBrowserModelTests`, `AssetTemplateTests`, `AssetDeleteTests`, on temporary projects with the real importers): the rows of a folder (folders first, dot-names, sidecars and the import cache left out, a folder called `imported` deeper in the game kept, kinds and icons from the format table, read-only packages), sort by name, kind and size and the filter, navigation and breadcrumbs, a folder that disappears, sub-assets as read-only rows under their asset, click, Ctrl and Shift selection and what a drag carries, a double click on a folder, a scene (one that does not open leaves the open one) and a prefab (opens prefab mode), import status looked at when files change and not by the clock, re-import, new folders and their names, each template's document read back by its own reader with its UID, the templates that need a shader, a font or a type, and a template that fails leaving nothing; and delete: the references listed before anything goes (attributes, scripts, manifests, documents that could not be read), the sidecar and the artifact removed through the importer, a model's sub-assets going with it, a folder and the union of its references, the open scene (also opened by its UID) and any prefab open in prefab mode, the cache, sub-assets, manifests, read-only files and roots refused, nothing deleted while playing or while an import runs, and the limit on searched files. Rename and move (`MoveDialogModelTests`, `MoveManyTests` in the content tests): a preview that changes nothing and lists every site (the scene's attribute with its line and old and new path, a script mention, a read-only package definition, a malformed scene, a document that names the file by UID alone, a model's texture named by a material), a folder moving each file with every reference rewritten and the rest of each document untouched, hidden files and orphan settings staying behind with their folder named, consent for a document that was skipped, a dirty scene saved only with its own consent and a refusal leaving everything as it was, the open scene read again with the selection mapped back and the undo history cleared (also by a move nothing names), its own move followed, a scene whose file changed under a failed move read again, a scene that cannot be read again closed, saving the scene changing the preview, a scene never saved refused by reading what it holds (a name the scene text escapes), a move that fails after the preview moving nothing, the gate held during the run, a rename that only changes case through a temporary name that keeps its extension and a folder of that kind refused with hidden files, a taken name, a name too close to one (case, accents) and a name that is too long refused, the cache, manifests, read-only places and paths that are not paths refused, the limit of files, a link refused, a move across a package boundary warned about, a sub-asset refused and a model taking its files with it, a move cut short finished, nothing moving while playing, while an import runs or while in prefab mode, the rename prompt's extension handling, and the drop edge cases (the same folder, itself, a folder with its child, a file that something names, a preview that changes while the dialog is open). Prefab mode and override editing (`PrefabModeTests`): opening/saving stages, nested stage stacks propagating saves, separate undo history and selection, single-root invariants, Play closing clean stages and refusing dirty ones, double-click open and delete/move refusals, copy/paste of prefab instances, hidden `PrefabInstance`/`PrefabMember` components, `PrefabInspectorModel` override listing, undoable revert and file apply, undoable create/unpack prefab, `InspectorFocus` across stage switches, and switching `ViewportRenderer` between the scene and a prefab stage without GPU validation errors. Export (`ExportDialogModelTests`, `ExportKeyTests`, `ExportRealTests`): the options the window builds, cooked on by default, every check each way (a missing or invalid manifest, the entry scene, the icon, the engine range, an output folder that is the game, inside it, holding it, inside the engine's folder, a file, foreign (a marker that is not a record included) or an earlier export needing confirmation that a changed folder loses, a runtime for another platform or none or the development build, playing and a running import, the unsaved scene with its save), the export on a worker thread that holds the importer gate and gives it back after a failure, a cancel and an exception, a second export refused, the exporter's warnings, log and errors collected, a cancel at a step, closing the project waiting for a running export and, for one that outlives the wait, keeping the project's files open until it ends (`EditorProject.KeepFilesUntil`), the remembered choices per project, the folder dialog through a scripted fake, the key (its source, a variable that is not a key, a key split over two or three lines of the exporter's log taken out of them (a line that ends like the start of the key is kept until the next one shows whether it goes on), the exporter's own raw log and failure message read for the key, a typed key replacing it, no key meaning a warning and a plain pack, nothing of the key in any string the model, the job or the preferences make even when the exporter leaks it), the fixture game exported with the real exporter over a synthesized runtime (encrypted, the key in the executable, never as text, the game folder unchanged except `imported/.cooked`) and the check of which assets are imported. Project settings (`GameSettingsFormTests`, `GameSettingsProjectTests`): a hand-written `game.wgam` changed attribute by attribute with its comments, quotes, attribute order, layout, line endings (CRLF and LF) and byte order mark byte for byte as they were (a new attribute after the last one, a new element on a line of its own, an emptied value taking its attribute or element out, characters XML escapes written as references), every field of the schema present, each value the engine refuses refused with the reader's own message and nothing written, defaults shown and never written, the engine range checked against the running engine, the entry scene and the icon (missing: a problem when chosen and a warning when kept; not square, not an image, small), a file that changed, vanished or appeared meanwhile never overwritten (and reloaded with the edits kept), a failed or interrupted write leaving the original and no temporary file, a read-only file refused and left read-only, a manifest that is a symbolic link (absolute or relative) written through and left a link, an icon whose header claims too many pixels refused before decoding, a file the engine refuses or that is not text left alone, a missing manifest made from the folder's name, the view through the fake widgets (every field, typing, a problem under its field with *Apply* disabled, the pickers listing only scenes and only PNG files, pick, drop, clear, a broken reference, *Create*, a changed file), and a move of the entry scene, the icon, or a folder of them offering the new paths to the form and the form writing them with the file's comments intact, the move dialog asking for no consent for a manifest path alone and still asking when a script names the file (`RootChildrenRemoveTests` in the content tests: a removed element takes only its own line, with blank lines, CRLF, the first and the last child). `MoveManyTests` and `MoveManyEqualityTests` also cover a failed undo (every undo tried, the documents naming the files where they are, the same call finishing it), a batch and a folder of models cut short and finished, the import data failing, the limits for a batch, the lists refused before anything changes (case, a path inside another, a chain, a swap, copies with one UID, one file spelled two ways) and 200 generated games whose documents are compared with the same moves made one after the other.

Material graphs and the inspectors of single files (`GraphEditorModelTests`, `MaterialInspectorTests`, `PhysicsMaterialInspectorTests`, `AssetCatalogTests`, `AssetTemplateTests`, `KeymapTests`, `MaterialGraphPropertiesTests`, `GraphLinkingTests`, `GraphStyleTests`; `MaterialGraphRegistryTests` in the content tests): duplicating and deleting several nodes and links as one undo step each (with the properties copied, links not, ids unique, a read-only graph and ids that name nothing left alone), the graph editor's shortcuts as keymap rows that shadow the *Anywhere* ones (a key the graph handles does not also fire the scene's undo, redo, save or duplicate; the other global keys still fire; a rebound chord frees the old one), the registry's property kinds (every choice has its options, every asset its type, the defaults of a new node, the texture slots once, the surface output's name, both graph registries starting a graph from a UID), the visual shader and animation graph templates reading back in their own format, the script template running in a world and the shader template compiling through the importer, the shader picker listing `.slang` files and visual shaders only (each graph format its own asset type by extension), a double click routed to the right editor or to the system (`AssetBrowserModelTests`, with the actions injected), pickers of several types sorted as one list and named after their types, a drag in the material or physics inspector writing the file once when it is let go (also for a colour and a typed text), a rejected edit neither kept nor written, a pending edit given up by a reload, an asset field with no id scope of the view's own, and the read-only rule both inspectors share.
