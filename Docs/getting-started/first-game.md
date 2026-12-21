# Your first game

This page builds a small game from nothing, in the editor, and ends with a folder that runs on its own. It takes about half an hour and uses no code beyond a template the editor writes for you. You will:

1. open a game folder in the editor,
2. put three models in it and place them in a scene,
3. add a sun and a camera,
4. make a material and give it to a model,
5. write a [behaviour](../manual/scripting/behaviours.md) that turns an entity and attach it,
6. press Play,
7. save the scene and make it the game's entry scene,
8. export the game.

Every step says what you should see, and has a picture of it. The pictures were taken in the editor as it is, on a machine without a graphics card (software Vulkan), so yours will be drawn faster.

You need the editor built and running: see [Building](building.md). The commands below are run from the folder of the Weft sources.

## 1. A game folder, opened in the editor

A game is a folder. Make one with a `models` folder in it, copy three models in, and add a *package* (a folder under `packages` with a `mod.wmod` file: it is where the scripts of step 6 go). The sources ship a few glTF models (the Khronos sample assets, CC0) in `Samples/Viewer/Assets`:

```sh
mkdir -p ~/games/mygame/models ~/games/mygame/packages/mygame
cp Samples/Viewer/Assets/ToyCar.glb Samples/Viewer/Assets/WaterBottle.glb Samples/Viewer/Assets/Lantern.glb ~/games/mygame/models/
echo '<Mod id="mygame" name="My Game" version="0.1.0" author="You"/>' > ~/games/mygame/packages/mygame/mod.wmod
dotnet run --project Source/Weft.Editor -- ~/games/mygame
```

The editor opens on the folder. The folder has no scene yet, so the editor starts a new one that is not saved: the Hierarchy on the left is empty, the Viewport in the middle shows the ground grid, the Inspector on the right says "Nothing selected", and the Assets panel at the bottom lists the folder.

![The editor on an empty game folder: Hierarchy, Viewport, Inspector and the Assets panel](../assets/screenshots/getting-started/first-game-empty-editor.png){ width="900" }
*The editor on a new game folder.*

!!! note "A game without a game.wgam"
    The editor takes a folder for a game when it has a `game.wgam` or a `packages` folder. This folder has a `packages` folder, so it is one; its `game.wgam` is made in [step 7](#7-save-the-scene-and-make-it-the-start-of-the-game). The [start screen](../manual/editor/editor.md#the-start-screen-and-opening-a-project) is what you get with no folder on the command line.

## 2. The models are imported

Open the `models` folder in the Assets panel. A green dot on a model's card means it has been imported: Weft converts a model to its own format (`.wmdl`, with its textures compressed to `.wtex`) the first time it sees it, and again when the file changes, into the `imported` folder of the game. The first import of these three takes a few seconds; the Console tab says what it did.

![The models folder of the Assets panel: three cards with green dots](../assets/screenshots/getting-started/first-game-assets.png){ width="760" }
*A green dot says the imported copy is up to date. Hover a card for its details.*

You can also drag model files from the file manager onto the Assets panel: they are copied into the folder it shows and imported. See [Bringing files in](../manual/editor/editor.md#bringing-files-in).

## 3. Place the models

Drag **ToyCar.glb** from the Assets panel into the Viewport. An entity named ToyCar appears in the Hierarchy at the point of the ground under the pointer, and the Inspector shows its components: a Transform and a Model renderer. Do the same with **WaterBottle.glb** and **Lantern.glb**.

The three models were made at different scales, so the lantern is a giant and the toy car is a speck. Select the entity in the Hierarchy and set its numbers in the Inspector:

| Entity | Position | Scale |
| --- | --- | --- |
| ToyCar | -0.2, 0, -1 | 15, 15, 15 |
| WaterBottle | 1.2, 0, 0.4 | 1, 1, 1 |
| Lantern | 2.6, 0, -2.2 | 0.1, 0.1, 0.1 |

To type a number, **double click** the field (Ctrl+click does the same), type, and press Tab to go to the next field or Enter to finish. Dragging on a field changes it by the mouse instead. Every edit can be undone with Ctrl+Z.

![The Viewport with the three models placed and the ToyCar's Transform in the Inspector](../assets/screenshots/getting-started/first-game-models-placed.png){ width="900" }
*Before the scales are set: the lantern is huge and the toy car is small.*

Click a model in the Viewport to select it, and press **F** (with the pointer over the Viewport) to frame it. **W**, **E** and **R** choose the move, rotate and scale gizmos. Right mouse button and W A S D fly the camera.

## 4. A sun and a camera

Press the **Create** button above the Hierarchy. The menu makes an *Empty* entity, a *Point light*, a *Sun* and a *Camera*.

![The Create menu: Empty, Point light, Sun, Camera](../assets/screenshots/getting-started/first-game-create-menu.png){ width="420" }

Make a **Sun** (a directional light: without a light a model is drawn dark) and a **Camera**. The camera made here is the game's main camera: it is what Play looks through. Select it and set its Position to 0, 1.6, 5.5 and its Rotation X to -10 degrees, so that it stands back and looks slightly down. The Viewport draws a camera as a frustum when it is selected, so you can see what it will frame.

Rename an entity with **F2** or a double click on its row.

## 5. A material

Models bring their own materials. To make one of your own, press the **+** button of the Assets panel and choose **Material**. A material is a `.wmat` file: name it `Lacquer` (the name is already being edited when the file appears; type and press Enter).

Click it. The Inspector shows the material with a lit sphere that follows every change you make. Set the base colour to a red, the metallic to about 0.02 and the roughness to 0.28.

![The material inspector: the preview sphere, base colour, metallic and roughness](../assets/screenshots/graphics/material-inspector-full.png){ width="345" }
*A material and its preview.*

Now give it to the bottle. Select **WaterBottle** and drag `Lacquer.wmat` from the Assets panel onto its **Material** field in the Inspector (the field says *None* until you do).

![The WaterBottle's Model renderer with Lacquer.wmat in the Material field](../assets/screenshots/getting-started/first-game-material-assigned.png){ width="345" }

## 6. A behaviour

A *behaviour* is a Luau script that one entity runs. The editor writes a working one for you.

**Scripts live in a package**, the `packages/mygame` folder with a `mod.wmod` that you made in step 1 (the game's own scripts go in a package too). It is the `mygame (package)` entry of the folder tree in the Assets panel; `mod://mygame/` is its path. (A package can also be made without leaving the editor: **File > New package...**, see [Packages in the editor](../manual/editor/editor.md#packages).)

Open `packages/mygame` (in the tree under *Game*, then `packages`), press **+** and choose **Script**, and name it `Spin`. The file is a behaviour with a `speed` property and an `on_update` that turns the entity about the vertical axis.

![The packages/mygame folder with mod.wmod and Spin.luau](../assets/screenshots/getting-started/first-game-new-script.png){ width="760" }

Drag `Spin.luau` (from the `mygame (package)` entry in the tree) onto **ToyCar** in the Hierarchy. The Inspector gets a new component, **Mygame spin** (the package and the script, as words), with *Enabled* and a **Speed** of 90 degrees per second: that is the `speed` property of the script, and each entity that uses it has its own value.

![The Inspector of ToyCar with the Mygame spin component and its Speed](../assets/screenshots/getting-started/first-game-behaviour.png){ width="345" }

Another way is **Add component > Behaviour** in the Inspector, which lists the scripts of the packages. To change what the car does, edit `Spin.luau` in any text editor and save: a game that is playing reloads it. The [Behaviours](../manual/scripting/behaviours.md) page lists the callbacks and the property types.

## 7. Save the scene and make it the start of the game

Press **Ctrl+S** (or *File > Save*). A scene with no file yet asks where to put it: the operating system's own dialog, or on a machine that has none (a desktop without a file chooser) the editor's own small one, with a path:

![The editor's own Save scene as dialog, with res://scenes/main in the path field](../assets/screenshots/getting-started/first-game-save-scene.png){ width="300" }

Use `res://scenes/main` (`res://` is the game folder; the `.wscn` is added). The title at the top right shows the scene's name, with a `*` when it has changes that are not saved.

Now say that this scene is where the game starts. Open **Project > Settings...**. The game has no `game.wgam` yet, so the form's button reads **Create** instead of *Apply*: give the game a name (`mygame`) and an organization (`Lanternworks`) and press it. Then set the **Entry scene** to `main.wscn` (click the field for a picker, or drag the scene from the Assets panel onto it) and press **Apply**.

![Project settings: the entry scene, the icon and the window size](../assets/screenshots/packages/project-settings-bottom.png){ width="635" }
*The lower part of the Project settings window. Everything the form writes lands in `game.wgam`: see [the game manifest](../manual/packages/game-manifest.md).*

## 8. Play

Press **Play** (the triangle at the top of the window, or **F5**). The editor runs your scene in the same window: the Viewport shows the game through its camera, and the car turns.

![The editor while the game plays: the car is turning, and the Inspector's values are read-only](../assets/screenshots/getting-started/first-game-play.png){ width="900" }
*While playing, the Inspector shows the live values of the running world, and they cannot be edited (a tooltip says "Playing").*

The buttons next to Play are **Pause** and **Step** (one frame). Stop (or F5 again) brings back the scene as it was: nothing that happened while playing is kept. Select ToyCar while playing and watch its Rotation change.

## 9. Export

**Project > Export...** opens the export dialog. Choose an output folder, the target (`linux-x64`, `win-x64`, `osx-arm64`, `osx-x64`) and, if you want smaller and faster-loading textures, *Cooked*, then press **Export**.

![The Export dialog: output folder, target and the Cooked box](../assets/screenshots/export/export-dialog.png){ width="520" }

The log lists what was done: the runtime's files copied, the models and textures packed into `data/game.wpak`, and the executable named after the game. The export uses the published NativeAOT runtime (`./build.sh aot` makes it, into `Bin/publish/runtime`); the dialog says so, and offers to choose a folder, when it finds none.

![The Export dialog after exporting: a summary and the log](../assets/screenshots/export/export-dialog-done.png){ width="520" }
*Done in a couple of seconds.*

Open the output folder and run `mygame` (`mygame.exe` on Windows): the window opens with your scene, the car turning. The folder has the libraries it needs and nothing else to install. If you set `WEFT_PACK_KEY`, the packs are encrypted (the dialog warns when the key is not set); see [Exporting a game](../manual/export/index.md).

!!! note "The overlay"
    A game started from the exported folder, like one started with `Weft.Runtime --game`, draws the dev overlay (frame time, GPU passes) over the window until you press **F1**. See [Dev tools](../manual/running/devtools.md).

## Where to go next

- [The editor](../manual/editor/editor.md): every panel, with pictures.
- [Scenes](../manual/scenes/scenes.md) and [Prefabs](../manual/scenes/prefabs.md): reuse what you made.
- [Behaviours](../manual/scripting/behaviours.md): properties of every kind, callbacks, reacting to physics.
- [Materials](../manual/graphics/materials.md) and [custom material shaders](../manual/graphics/custom-material-shaders.md): the node editor.
- [The game manifest](../manual/packages/game-manifest.md): names, window, icon.
- [Made with Weft](../manual/export/made-with-weft.md): the badges to put in a splash screen, a website or a README.
