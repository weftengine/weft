# The editor's icons

The icons are white drawings that the editor gives a color when it draws them. The color says what kind of thing an icon stands for (`IconColor`), so a light is yellow and everything of animation is orange in the
hierarchy, in the assets and in the menus, and each theme has its own shade of it. What a button does (save, undo, search) has the color of the text.

| Set | Where | License |
| --- | --- | --- |
| [Open 3D Engine](https://github.com/o3de/o3de), commit `cf5e2366e78bcb6bd9ca0a4d6e378c8f6c9738af` | `source/o3de` | Apache-2.0 or MIT, used under MIT: `Legal/icons/o3de-LICENSE.txt` |
| Drawn for Weft, for what that set has no picture of | `source/weft` | Weft's own (Apache-2.0) |

The notices are in `Legal/THIRD_PARTY_NOTICES.md` and `NOTICE`.

## Files

Under `Source/Weft.Editor/Resources/icons/`:

| Path | Contents |
| --- | --- |
| `source/{o3de,weft}/<name>.svg` | The drawings: white shapes on nothing, in a square `viewBox` that ends where the drawing does |
| `png/<name>-<size>.png` | What is embedded in the editor (`EditorIcons/<file name>`) |

Every icon has the sizes 16, 20, 24, 32 and 48. The ones that stand for a file have 64, 128 and 256 too, for the tiles of the Assets panel (`Large` in `IconCatalog`). The editor takes the smallest picture that is not
smaller than what it draws.

## Rendering the PNGs

It takes `rsvg-convert` (`pacman -S librsvg`, `apt install librsvg2-bin`, `brew install librsvg`) and `optipng`:

```sh
cd Source/Weft.Editor/Resources/icons
large=" folder folder-open settings import model audio sound-event prefab particles terrain animation animation-graph bone script visual-shader physics-material shader material texture font strings data curve xml document pack scene weft-mark weft-wordmark "
for svg in source/o3de/*.svg source/weft/*.svg; do
  name=$(basename "$svg" .svg)
  sizes="16 20 24 32 48"
  case "$large" in *" $name "*) sizes="$sizes 64 128 256" ;; esac
  for n in $sizes; do rsvg-convert -w "$n" -h "$n" "$svg" -o "png/$name-$n.png"; done
done
optipng -quiet -strip all png/*.png
```

## Adding or changing an icon

1. Take it from the Open 3D Engine at the commit above, or draw it. A file from the network is not trusted: open it in a text editor first, and keep plain shapes only (`path`, `rect`, `circle`, `ellipse`, `line`,
   `polyline`, `polygon`, `g`); no scripts, styles, links or images.
2. Make it white (`fill="#fff"` on the `svg`), remove its background, and set the `viewBox` to a square around the drawing with a margin of about a twentieth. Lines are as thick as those of the others at 16 pixels,
   which is about one pixel and a half.
3. Put it in `source/o3de` or `source/weft`, render it, and look at the 16 pixel picture: that is the one people see.
4. Add an `IconId` with a comment that says what is drawn, and its row in `IconCatalog`. For a kind of file, an entity or a component there is a table below that one.
5. Add it to the table here, and run `./build.sh test` (`EditorIconsTests` looks for missing pictures, wrong sizes and unreadable colors).

An icon from anywhere else needs a license that allows redistribution, its text in `Legal/icons`, and a notice.

## Where each one comes from

### From the Open 3D Engine

| `IconId` | Name | File there (`.svg`) |
| --- | --- | --- |
| `NewFile` | `new-file` | `Code/Editor/res/db_library_additem` |
| `Delete` | `delete` | `Gems/EMotionFX/Assets/Editor/Images/Icons/Trash` |
| `Rename` | `rename` | `Gems/EMotionFX/Assets/Editor/Images/Icons/Rename` |
| `Refresh` | `refresh` | `Code/Tools/ProjectManager/Resources/Refresh` |
| `Search` | `search` | `Code/Framework/AzToolsFramework/AzToolsFramework/AssetBrowser/Search/search` |
| `Filter` | `filter` | `Code/Framework/AzToolsFramework/AzToolsFramework/AssetBrowser/Search/filter` |
| `Folder` | `folder` | `Code/Framework/AzQtComponents/AzQtComponents/Components/img/UI20/Folder` |
| `FolderOpen` | `folder-open` | `Gems/EMotionFX/Assets/Editor/Images/Icons/Open` |
| `GridView` | `grid-view` | `Code/Framework/AzQtComponents/AzQtComponents/Components/img/UI20/Grid-large` |
| `ListView` | `list-view` | `Gems/EMotionFX/Assets/Editor/Images/Icons/List` |
| `Play` | `play` | `Code/Framework/AzQtComponents/AzQtComponents/Components/img/UI20/toolbar/Play` |
| `Stop` | `stop` | `Gems/EMotionFX/Assets/Editor/Images/Icons/Stop` |
| `Pause` | `pause` | `Gems/EMotionFX/Assets/Editor/Images/Icons/Pause` |
| `Settings` | `settings` | `Gems/EMotionFX/Assets/Editor/Images/Icons/Settings` |
| `Save` | `save` | `Code/Framework/AzQtComponents/AzQtComponents/Components/img/UI20/toolbar/Save` |
| `Undo` | `undo` | `Code/Framework/AzQtComponents/AzQtComponents/Components/img/UI20/toolbar/undo` |
| `Redo` | `redo` | `Code/Framework/AzQtComponents/AzQtComponents/Components/img/UI20/toolbar/Redo` |
| `Cut` | `cut` | `Gems/EMotionFX/Assets/Editor/Images/Icons/Cut` |
| `Close` | `close` | `Code/Framework/AzQtComponents/AzQtComponents/Components/img/UI20/lineedit-close` |
| `Check` | `check` | `Code/Framework/AzQtComponents/AzQtComponents/Components/img/UI20/checkmark` |
| `Collapse` | `collapse` | `Code/Framework/AzToolsFramework/AzToolsFramework/UI/PropertyEditor/Resources/collapse_all` |
| `Visible` | `visible` | `Gems/EMotionFX/Assets/Editor/Images/Icons/Visualization` |
| `Hidden` | `hidden` | `Gems/EMotionFX/Assets/Editor/Images/Icons/VisualizationHidden` |
| `Sort` | `sort` | `Code/Framework/AzQtComponents/AzQtComponents/Images/Outliner/sort_manually` |
| `Info` | `info` | `Code/Framework/AzQtComponents/AzQtComponents/Components/img/UI20/Info` |
| `Warning` | `warning` | `Gems/EMotionFX/Assets/Editor/Images/Icons/Warning` |
| `Locked` | `locked` | `Code/Framework/AzQtComponents/AzQtComponents/Components/img/UI20/toolbar/Locked` |
| `OpenExternal` | `open-external` | `Code/Framework/AzQtComponents/AzQtComponents/Components/img/UI20/open-in-internal-app` |
| `More` | `more` | `Code/Framework/AzQtComponents/AzQtComponents/Components/img/UI20/more` |
| `Move` | `move` | `Code/Framework/AzQtComponents/AzQtComponents/Components/img/UI20/toolbar/Move` |
| `Rotate` | `rotate` | `Code/Framework/AzQtComponents/AzQtComponents/Components/img/UI20/toolbar/Rotate` |
| `Scale` | `scale` | `Code/Framework/AzQtComponents/AzQtComponents/Components/img/UI20/toolbar/Scale` |
| `World` | `world` | `Code/Framework/AzQtComponents/AzQtComponents/Components/img/UI20/toolbar/Material` |
| `Frame` | `frame` | `Gems/EMotionFX/Assets/Editor/Images/Icons/ZoomSelected` |
| `Debugger` | `debugger` | `Code/Framework/AzQtComponents/AzQtComponents/Components/img/UI20/toolbar/Debugging` |
| `Camera` | `camera` | `Gems/Camera/Assets/Editor/Icons/Components/Camera` |
| `Model` | `model` | `Code/Framework/AzQtComponents/AzQtComponents/Images/Entity/entity` |
| `Transform` | `transform` | `Assets/Editor/Icons/Components/Transform` |
| `Shapes` | `shapes` | `Assets/Editor/Icons/AssetBrowser/FBX_80` |
| `Joint` | `joint` | `Assets/Editor/Icons/Components/PhysicsConstraint` |
| `Character` | `character` | `Gems/EMotionFX/Assets/Editor/Images/Icons/Character` |
| `Ragdoll` | `ragdoll` | `Assets/Editor/Icons/Components/PhysXRagdoll` |
| `Listener` | `listener` | `Assets/Editor/Icons/AssetBrowser/BNK_80` |
| `Audio` | `audio` | `Code/Framework/AzQtComponents/AzQtComponents/Components/img/UI20/Audio` |
| `Prefab` | `prefab` | `Code/Framework/AzQtComponents/AzQtComponents/Images/Entity/prefab` |
| `Particles` | `particles` | `Assets/Editor/Icons/Components/Particle` |
| `Terrain` | `terrain` | `Code/Framework/AzQtComponents/AzQtComponents/Components/img/UI20/toolbar/Terrain` |
| `Sky` | `sky` | `Code/Framework/AzQtComponents/AzQtComponents/Components/img/UI20/toolbar/Environment` |
| `Navigation` | `navigation` | `Assets/Editor/Icons/Components/Navigation` |
| `NavArea` | `nav-area` | `Assets/Editor/Icons/Components/NavigationArea` |
| `Animation` | `animation` | `Assets/Editor/Icons/Components/Animation` |
| `AnimationGraph` | `animation-graph` | `Assets/Editor/Icons/AssetBrowser/ScriptCanvas_80` |
| `Bone` | `bone` | `Gems/EMotionFX/Assets/Editor/Images/Icons/Bone` |
| `Footsteps` | `footsteps` | `Assets/Editor/Icons/Components/Footstep1` |
| `RootMotion` | `root-motion` | `Assets/Editor/Icons/Components/SimpleMotion` |
| `LookAt` | `look-at` | `Assets/Editor/Icons/Components/LookAt` |
| `Target` | `target` | `Code/Framework/AzQtComponents/AzQtComponents/Components/img/UI20/picker` |
| `Attachment` | `attachment` | `Assets/Editor/Icons/Components/Attachment` |
| `Link` | `link` | `Code/Framework/AzQtComponents/AzQtComponents/Components/img/UI20/toolbar/add_link` |
| `PostProcess` | `post-process` | `Assets/Editor/Icons/Components/LensFlare` |
| `Probe` | `probe` | `Assets/Editor/Icons/Components/EnvironmentProbe` |
| `Layers` | `layers` | `Assets/Editor/Icons/Components/Layers` |
| `Script` | `script` | `Assets/Editor/Icons/Components/LuaScript` |
| `VisualShader` | `visual-shader` | `Code/Framework/AzQtComponents/AzQtComponents/Images/AssetBrowser/MaterialGraph_80` |
| `PhysicsMaterial` | `physics-material` | `Code/Framework/AzQtComponents/AzQtComponents/Images/AssetBrowser/PhysXMaterial_80` |
| `Material` | `material` | `Assets/Editor/Icons/AssetBrowser/Shader_80` |
| `Texture` | `texture` | `Assets/Editor/Icons/AssetBrowser/PNG_80` |
| `Font` | `font` | `Assets/Editor/Icons/AssetBrowser/Font_80` |
| `Strings` | `strings` | `Assets/Editor/Icons/Components/Comment` |
| `Curve` | `curve` | `Gems/Atom/Tools/MaterialEditor/Code/Source/Window/Icons/toneMapping` |
| `Scene` | `scene` | `Code/Framework/AzQtComponents/AzQtComponents/Images/Level/level` |

### Drawn for Weft

`New` (`new`), `NewFolder` (`new-folder`), `Step` (`step`), `SaveAs` (`save-as`), `Export` (`export`), `Import` (`import`), `Copy` (`copy`), `Duplicate` (`duplicate`), `Paste` (`paste`), `PasteChild` (`paste-child`), `Expand` (`expand`), `Next` (`next`), `ExpandAll` (`expand-all`), `CollapseAll` (`collapse-all`), `Up` (`up`), `Back` (`back`), `Forward` (`forward`), `Error` (`error`), `History` (`history`), `Quit` (`quit`), `Preferences` (`preferences`), `Keys` (`keys`), `Key` (`key`), `Local` (`local`), `Snap` (`snap`), `Speed` (`speed`), `Maximize` (`maximize`), `Console` (`console`), `Hierarchy` (`hierarchy`), `Inspector` (`inspector`), `Layout` (`layout`), `EntityEmpty` (`entity`), `Light` (`light`), `SpotLight` (`spot-light`), `Sun` (`sun`), `MainCamera` (`main-camera`), `Component` (`component`), `Body` (`body`), `Reverb` (`reverb`), `SoundEvent` (`sound-event`), `NavObstacle` (`nav-obstacle`), `NavLink` (`nav-link`), `Network` (`network`), `Shader` (`shader`), `Data` (`data`), `Xml` (`xml`), `Document` (`document`), `Pack` (`pack`).

`WeftMark` (`weft-mark`) and `WeftWordmark` (`weft-wordmark`) are [the Weft mark](brand.md).
