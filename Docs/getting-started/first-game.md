# Your first game

Create a small 3D scene in the editor, add a material and a spinning behaviour, test it in Play mode, and export a standalone build.

**Prerequisites:** a [downloaded engine](download.md), or [one built from source](building.md). With a download, start `editor/Weft.Editor`; in a checkout, `dotnet run --project Source/Weft.Editor`.

## 1. Create the project

Start the editor and click **New project...**. Give it a **Name** (`My Game`), say who it is **Made by**, choose the **Place** its folder goes into, and click **Create**.

![The Start screen with the New project dialog: name, who makes it, and the place of its folder](../assets/screenshots/getting-started/first-game-new-project.png){ width="760" }

The project opens with a scene to start from: a **Sun**, a **Sky** and a **Camera**. It is saved as `scenes/main.wscn` and is the scene the game starts with. The package `packages/my_game` is for your scripts.

![The editor on the new project: Hierarchy, Viewport, Inspector and the Assets panel](../assets/screenshots/getting-started/first-game-empty-editor.png){ width="900" }

## 2. Add some models

In the Assets panel, click **+ New > Folder**, name it `models`, and open it with a double click. Drag `.glb` files from your file manager onto the panel: they are copied into the folder and imported. This page uses three CC0 models of the repository, in `Samples/Viewer/Assets`: `ToyCar.glb`, `WaterBottle.glb` and `Lantern.glb`.

![The models folder of the Assets panel: three cards with green dots](../assets/screenshots/getting-started/first-game-assets.png){ width="760" }
*A green dot means that the model is imported and up to date.*

## 3. Place the models

Drag the three models from the Assets panel into the Viewport. Then select each and set its **Transform** in the Inspector (double-click a number to type):

| Entity | Position | Scale |
| --- | --- | --- |
| `ToyCar` | `-0.2, 0, -1` | `15, 15, 15` |
| `WaterBottle` | `1.2, 0, 0.4` | `1, 1, 1` |
| `Lantern` | `2.6, 0, -2.2` | `0.1, 0.1, 0.1` |

Select the **Camera** and set its **Position** to `1.1, 1.3, 3`: its outline in the Viewport shows what the game will see.

![The Viewport with the three models placed, and the ToyCar's Transform in the Inspector](../assets/screenshots/getting-started/first-game-models-placed.png){ width="900" }

Press **F** to frame what is selected. **W**, **E** and **R** are the Move, Rotate and Scale tools, and holding the **right mouse button** with **W A S D** flies the view.

Other things to put in a scene (lights, physics bodies, a terrain, particle effects) are in the **+** menu above the Hierarchy, and in the **Entity** menu.

![The + menu above the Hierarchy: Empty, Camera, Light, Physics, Navigation, Terrain, Effects](../assets/screenshots/getting-started/first-game-create-menu.png){ width="290" }

## 4. Create and assign a material

In the Assets panel, click **Game** in the tree, then **+ New > Material**, name it `Lacquer`, and select it. In the Inspector, set **Base color** to red, **Metallic** to `0.02`, and **Roughness** to `0.28`.

![The material inspector: the preview, base colour, metallic and roughness](../assets/screenshots/graphics/material-inspector-full.png){ width="345" }

Select **WaterBottle** and drag `Lacquer.wmat` onto its **Model renderer > Material** field.

![The WaterBottle's Model renderer with Lacquer.wmat in the Material field](../assets/screenshots/getting-started/first-game-material-assigned.png){ width="345" }

## 5. Attach a behaviour

In the Assets panel, open `packages/my_game`, click **+ New > Script**, and name it `Spin`.

![The packages/my_game folder with mod.wmod and Spin.luau](../assets/screenshots/getting-started/first-game-new-script.png){ width="760" }

Drag `Spin.luau` onto **ToyCar** in the Hierarchy (or use **+ Add** in the Inspector). A new script is a behaviour that turns its entity: its **Speed** is `90` degrees per second.

![The Inspector of ToyCar with the My game spin component and its Speed](../assets/screenshots/getting-started/first-game-behaviour.png){ width="345" }

## 6. Save and play

Press **Ctrl+S** to save the scene, then **Play** (**F5**). The game runs in the Viewport, and the car turns. **Pause** and **Step** hold it still; **Stop** (**F5** again) brings the scene back as it was, without the changes that were made while it played.

![The editor while the game plays: the car is turning, and the Inspector shows its values as they change](../assets/screenshots/getting-started/first-game-play.png){ width="900" }

## 7. Export

Open **Project > Export...**, choose the **Platform**, and click **Export**. (In a checkout of the engine, run `./build.sh aot` once before.)

![The Export dialog: platform, output folder and the Cooked box](../assets/screenshots/export/export-dialog.png){ width="572" }

![The Export dialog after exporting: a summary and the log](../assets/screenshots/export/export-dialog-done.png){ width="532" }

The game is in a folder of its own beside the project's. Run its `MyGame` (`MyGame.exe` on Windows). The dev overlay is not in it: start it with `--overlay` to have it, and **F1** to toggle it.

Its name, icon, window and the scene it starts with are in **Project > Settings...**: see [Game manifest](../manual/packages/game-manifest.md).

## Next steps

- [The editor](../manual/editor/index.md)
- [Scenes](../manual/scenes/scenes.md) and [Prefabs](../manual/scenes/prefabs.md)
- [Behaviours](../manual/scripting/behaviours.md)
- [Materials](../manual/graphics/materials.md) and [Custom material shaders](../manual/graphics/custom-material-shaders.md)
- [Game manifest](../manual/packages/game-manifest.md) and [Exporting a game](../manual/export/index.md)
