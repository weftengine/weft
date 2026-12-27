# Your first game

Create a small 3D scene in the editor, add a material and a spinning behaviour, test it in Play mode, and export a standalone build.

**Prerequisites:** [Build the engine](building.md) and run commands from the Weft repository root. With a [downloaded engine](download.md), start `editor/Weft.Editor` in place of `dotnet run --project Source/Weft.Editor --`, and bring three `.glb` models of your own (the ones below are in the repository).

## 1. Create and open a game folder

Create a game folder with `models/` and a `packages/mygame/` package, copy three CC0 sample models from `Samples/Viewer/Assets`, and launch the editor:

```sh
mkdir -p ~/games/mygame/models ~/games/mygame/packages/mygame
cp Samples/Viewer/Assets/ToyCar/ToyCar.glb Samples/Viewer/Assets/WaterBottle/WaterBottle.glb Samples/Viewer/Assets/Lantern/Lantern.glb ~/games/mygame/models/
echo '<Mod id="mygame" name="My Game" version="0.1.0" author="You"/>' > ~/games/mygame/packages/mygame/mod.wmod
dotnet run --project Source/Weft.Editor -- ~/games/mygame
```

![The editor on an empty game folder: Hierarchy, Viewport, Inspector and the Assets panel](../assets/screenshots/getting-started/first-game-empty-editor.png){ width="900" }
*The editor on a new game folder.*

## 2. Verify imported models

Open `models/` in the Assets panel. A green dot means the model is imported (`.wmdl` and `.wtex` in `imported/`). You can also drag files from your file manager onto the Assets panel to copy and import them.

![The models folder of the Assets panel: three cards with green dots](../assets/screenshots/getting-started/first-game-assets.png){ width="760" }
*Green dots indicate up-to-date imports.*

## 3. Place the models

Drag **ToyCar.glb**, **WaterBottle.glb**, and **Lantern.glb** from the Assets panel into the Viewport, then adjust their transforms in the Inspector (double-click or Ctrl+click a number field to type):

| Entity | Position | Scale |
| --- | --- | --- |
| `ToyCar` | `-0.2, 0, -1` | `15, 15, 15` |
| `WaterBottle` | `1.2, 0, 0.4` | `1, 1, 1` |
| `Lantern` | `2.6, 0, -2.2` | `0.1, 0.1, 0.1` |

![The Viewport with the three models placed and the ToyCar's Transform in the Inspector](../assets/screenshots/getting-started/first-game-models-placed.png){ width="900" }
*Before scaling: Lantern is large and ToyCar is tiny.*

Click a model and press **F** to frame it. Use **W**, **E**, **R** for Move, Rotate, Scale, and hold **Right Mouse + W A S D** to fly the camera.

## 4. Add a sun and a camera

Click **Create** above the Hierarchy and add a **Sun** (directional light) and a **Camera** (main game camera).

![The Create menu: Empty, Point light, Sun, Camera](../assets/screenshots/getting-started/first-game-create-menu.png){ width="420" }

Set the Camera's **Position** to `0, 1.6, 5.5` and **Rotation X** to `-10`. Press **F2** to rename entities.

## 5. Create and assign a material

In the Assets panel, click **+ > Material**, name it `Lacquer`, and select it. In the Inspector, set **Base color** to red, **Metallic** to `0.02`, and **Roughness** to `0.28`.

![The material inspector: the preview sphere, base colour, metallic and roughness](../assets/screenshots/graphics/material-inspector-full.png){ width="345" }

Select **WaterBottle** and drag `Lacquer.wmat` onto its **Model renderer > Material** field.

![The WaterBottle's Model renderer with Lacquer.wmat in the Material field](../assets/screenshots/getting-started/first-game-material-assigned.png){ width="345" }

## 6. Attach a behaviour

In the Assets panel, open `packages/mygame`, click **+ > Script**, and name it `Spin`.

![The packages/mygame folder with mod.wmod and Spin.luau](../assets/screenshots/getting-started/first-game-new-script.png){ width="760" }

Drag `Spin.luau` onto **ToyCar** in the Hierarchy (or use **Add component > Behaviour** in the Inspector). Its **Speed** property defaults to `90` degrees/second.

![The Inspector of ToyCar with the Mygame spin component and its Speed](../assets/screenshots/getting-started/first-game-behaviour.png){ width="345" }

## 7. Save the scene and set the entry scene

Press **Ctrl+S** and save the scene as `res://scenes/main` (`.wscn` is added automatically).

![The editor's own Save scene as dialog, with res://scenes/main in the path field](../assets/screenshots/getting-started/first-game-save-scene.png){ width="300" }

Open **Project > Settings...**, enter a name (`mygame`) and organization, click **Create**, set **Entry scene** to `main.wscn`, and click **Apply**.

![Project settings: the entry scene, the icon and the window size](../assets/screenshots/packages/project-settings-bottom.png){ width="635" }

## 8. Play

Press **Play** (**F5**) to run the scene in the Viewport. **Pause**, **Step**, and **Stop** (**F5**) control playback; changes made during Play are discarded on Stop.

![The editor while the game plays: the car is turning, and the Inspector's values are read-only](../assets/screenshots/getting-started/first-game-play.png){ width="900" }

## 9. Export

Open **Project > Export...**, choose an output folder, target platform (`linux-x64`, `win-x64`, `osx-arm64`, `osx-x64`), and optionally **Cooked**, then click **Export** (in a checkout of the engine, run `./build.sh aot` first).

![The Export dialog: output folder, target and the Cooked box](../assets/screenshots/export/export-dialog.png){ width="520" }

![The Export dialog after exporting: a summary and the log](../assets/screenshots/export/export-dialog-done.png){ width="520" }

Run the exported `mygame` executable (`mygame.exe` on Windows). The dev overlay is not in it: start it with `--overlay` to have it, and **F1** to toggle it.

## Next steps

- [The editor](../manual/editor/index.md)
- [Scenes](../manual/scenes/scenes.md) and [Prefabs](../manual/scenes/prefabs.md)
- [Behaviours](../manual/scripting/behaviours.md)
- [Materials](../manual/graphics/materials.md) and [Custom material shaders](../manual/graphics/custom-material-shaders.md)
- [Game manifest](../manual/packages/game-manifest.md) and [Exporting a game](../manual/export/index.md)
