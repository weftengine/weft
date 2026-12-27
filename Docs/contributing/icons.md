# The editor's icons

Editor icons come from three open icon sets, pre-rendered to PNGs and embedded in `Weft.Editor` (see [Assets panel](../manual/editor/assets-panel.md)).

| Set | Role | Licence | Notice file |
| --- | --- | --- | --- |
| [Material Icon Theme](https://github.com/material-extensions/vscode-material-icon-theme) | File-type icons (from Apache-2.0 Material icons/symbols) | MIT, Copyright (c) 2025 Material Extensions | `Legal/icons/material-icon-theme-LICENSE.txt` |
| [Lucide](https://github.com/lucide-icons/lucide) | Interface icons (buttons, menus) | ISC, Copyright (c) 2026 Lucide Icons and Contributors; MIT, Copyright (c) 2013-present Cole Bemis (Feather) | `Legal/icons/lucide-LICENSE.txt` |
| [Material Design Icons](https://github.com/Templarian/MaterialDesign) | Closed/open folders (`#90A4AE`) | Apache-2.0 (Pictogrammers Free License) | `Legal/icons/material-design-icons-LICENSE.txt` |

All licences are Apache-2.0-compatible; attributions live in `Legal/THIRD_PARTY_NOTICES.md` and `NOTICE`.

## Upstream sources and verification

Icons are fetched from pinned commits into an empty scratch folder and validated as untrusted data before copying:

| Set | Tag | Commit |
| --- | --- | --- |
| Material Icon Theme | `v5.41.0` | `fc676cab6b20f7db908c22bebc518a51349bf8e0` |
| Lucide | — | `2f44fd7ca3943a86f73de4416ab316c8261eb232` (2026-12-06) |
| Material Design Icons | — | `2424e748e0cc63ab7b9c095a099b9fe239b737c0` (2025-01-20) |

```sh
# Material Icon Theme: icons/<name>.svg
curl -sSfL -o tree.svg https://raw.githubusercontent.com/material-extensions/vscode-material-icon-theme/fc676cab6b20f7db908c22bebc518a51349bf8e0/icons/tree.svg
# Lucide: icons/<name>.svg, metadata (aliases), and LICENSE
curl -sSfL -o plus.svg  https://raw.githubusercontent.com/lucide-icons/lucide/2f44fd7ca3943a86f73de4416ab316c8261eb232/icons/plus.svg
curl -sSfL -o plus.meta https://raw.githubusercontent.com/lucide-icons/lucide/2f44fd7ca3943a86f73de4416ab316c8261eb232/icons/plus.json
curl -sSfL -o LICENSE   https://raw.githubusercontent.com/lucide-icons/lucide/2f44fd7ca3943a86f73de4416ab316c8261eb232/LICENSE
# Material Design Icons: svg/<name>.svg and LICENSE
curl -sSfL -o folder.svg https://raw.githubusercontent.com/Templarian/MaterialDesign/2424e748e0cc63ab7b9c095a099b9fe239b737c0/svg/folder.svg
```

- **SVG check:** Plain geometry only (`svg`, `path`, `rect`, `circle`, `line`, `polyline`, `g`). Reject `script`, `style`, `use`, `image`, `foreignObject`, event attributes, `href`, external URLs, `DOCTYPE`, and entities.
- **Lucide licence check:** Check name *and* `.json` aliases against the Feather list in Lucide's `LICENSE` (e.g. `trash` -> `trash-2`, `triangle-exclamation-point` -> `alert-triangle`). Matches are `MIT (Feather)`; others are `ISC`.

## Files and sizes

Under `Source/Weft.Editor/Resources/icons/`:

| Path | Contents |
| --- | --- |
| `source/{lucide,material-icon-theme,material-design-icons}/<upstream>.svg` | Unmodified upstream SVGs (24-, 16-, and 24-grid) |
| `source/lucide.css`, `source/material-design-icons.css` | `svg { color: #ffffff; }` and `svg { fill: #90a4ae; }` |
| `png/ui-<slug>-<size>.png`, `png/file-<slug>-<size>.png` | Embedded PNGs (`Weft.Editor.csproj`: `EditorIcons/<file name>`) |

SVGs are source-only. The editor picks the smallest PNG `>=` physical screen size (downscaling only):

- **UI (`ui-*`):** `16, 20, 24, 32, 48` px (text, buttons, 2× HiDPI).
- **File-type (`file-*`):** `16, 24, 32, 48, 64, 128, 256` px (tree/list/menus and 36–148 pt grid tiles).

## Rendering the PNGs

Requires `rsvg-convert` (`pacman -S librsvg`, `apt install librsvg2-bin`, `brew install librsvg`); produces 530 PNGs (71 × 5 + 25 × 7, ~390 KB):

```sh
cd Source/Weft.Editor/Resources/icons

# Interface icons (Lucide), white
for pair in new=plus new-file=file-plus new-folder=folder-plus delete=trash rename=pencil refresh=refresh-cw search=search filter=funnel folder=folder folder-open=folder-open grid-view=layout-grid list-view=list play=play stop=square pause=pause settings=settings save=save undo=undo-2 redo=redo-2 export=upload import=download copy=copy duplicate=copy-plus cut=scissors paste=clipboard-paste close=x check=check expand=chevron-down next=chevron-right up=arrow-up back=arrow-left forward=arrow-right visible=eye hidden=eye-off sort=arrow-up-down info=info warning=triangle-exclamation-point locked=lock open-external=external-link save-as=save-all open-project=folder-input history=rotate-ccw-clock quit=log-out paste-child=clipboard-plus preferences=sliders-horizontal entity=square-dashed light=lightbulb sun=sun camera=camera model=box component=component move=move rotate=rotate-3d scale=scale-3d transform=move-3d step=step-forward debugger=bug shapes=shapes engine-objects=boxes keys=keyboard key=key-round error=circle-x main-camera=video body=weight listener=ear reverb=audio-waveform prefab=package world=globe snap=magnet speed=gauge ortho=grid-3x3; do
  for n in 16 20 24 32 48; do
    rsvg-convert -s source/lucide.css -w $n -h $n source/lucide/${pair#*=}.svg -o png/ui-${pair%%=*}-$n.png
  done
done

# File-type icons (Material Icon Theme)
for pair in scene=tree prefab=template material=palette data=database curve=tune strings=i18n font=font physics-material=architecture model=3d texture=image sound=audio sound-event=lilypond shader=shader script=luau xml=xml document=document manifest=settings pack=zip imported=installation visual-shader=pipeline animation-graph=video skeleton=robot effect=firebase; do
  for n in 16 24 32 48 64 128 256; do
    rsvg-convert -w $n -h $n source/material-icon-theme/${pair#*=}.svg -o png/file-${pair%%=*}-$n.png
  done
done

# Folders (Material Design Icons), blue-grey
for name in folder folder-open; do
  for n in 16 24 32 48 64 128 256; do
    rsvg-convert -s source/material-design-icons.css -w $n -h $n source/material-design-icons/$name.svg -o png/file-$name-$n.png
  done
done
```

## Adding or changing an icon

1. Fetch from the pinned commit (or update it above), verify plain SVG shapes, and check Lucide `.json` aliases against the Feather list. New sets require notices in `Legal/icons/`, `Legal/THIRD_PARTY_NOTICES.md`, and `NOTICE`.
2. Copy the SVG to `source/`, update the loop above, and render PNGs.
3. Update `IconId`, `IconCatalog` (`IconCatalog.ForKind` for file kinds), and the tables below.
4. Run `./build.sh test` (`Tests/Weft.Editor.Tests` / `EditorIconsTests`).

## Icon catalog

### Interface icons — Lucide (`png/ui-<slug>-<size>.png`)

| `IconId` | Slug (upstream if different) | Licence |
| --- | --- | --- |
| `New` | `new` (`plus`) | MIT (Feather) |
| `NewFile` | `new-file` (`file-plus`) | ISC |
| `NewFolder` | `new-folder` (`folder-plus`) | ISC |
| `Delete` | `delete` (`trash`) | MIT (Feather) |
| `Rename` | `rename` (`pencil`) | ISC |
| `Refresh` | `refresh` (`refresh-cw`) | ISC |
| `Search` | `search` | MIT (Feather) |
| `Filter` | `filter` (`funnel`) | ISC |
| `Folder` | `folder` | ISC |
| `FolderOpen` | `folder-open` | ISC |
| `GridView` | `grid-view` (`layout-grid`) | ISC |
| `ListView` | `list-view` (`list`) | ISC |
| `Play` | `play` | ISC |
| `Stop` | `stop` (`square`) | MIT (Feather) |
| `Pause` | `pause` | ISC |
| `Settings` | `settings` | ISC |
| `Save` | `save` | ISC |
| `Undo` | `undo` (`undo-2`) | ISC |
| `Redo` | `redo` (`redo-2`) | ISC |
| `Export` | `export` (`upload`) | MIT (Feather) |
| `Import` | `import` (`download`) | MIT (Feather) |
| `Copy` | `copy` | ISC |
| `Duplicate` | `duplicate` (`copy-plus`) | ISC |
| `Cut` | `cut` (`scissors`) | ISC |
| `Paste` | `paste` (`clipboard-paste`) | ISC |
| `Close` | `close` (`x`) | MIT (Feather) |
| `Check` | `check` | MIT (Feather) |
| `Expand` | `expand` (`chevron-down`) | MIT (Feather) |
| `Next` | `next` (`chevron-right`) | MIT (Feather) |
| `Up` | `up` (`arrow-up`) | MIT (Feather) |
| `Back` | `back` (`arrow-left`) | MIT (Feather) |
| `Forward` | `forward` (`arrow-right`) | MIT (Feather) |
| `Visible` | `visible` (`eye`) | ISC |
| `Hidden` | `hidden` (`eye-off`) | ISC |
| `Sort` | `sort` (`arrow-up-down`) | ISC |
| `Info` | `info` | MIT (Feather) |
| `Warning` | `warning` (`triangle-exclamation-point`) | MIT (Feather) |
| `Locked` | `locked` (`lock`) | MIT (Feather) |
| `OpenExternal` | `open-external` (`external-link`) | MIT (Feather) |
| `SaveAs` | `save-as` (`save-all`) | ISC |
| `OpenProject` | `open-project` (`folder-input`) | ISC |
| `History` | `history` (`rotate-ccw-clock`) | ISC |
| `Quit` | `quit` (`log-out`) | MIT (Feather) |
| `PasteChild` | `paste-child` (`clipboard-plus`) | ISC |
| `Preferences` | `preferences` (`sliders-horizontal`) | ISC |
| `EntityEmpty` | `entity` (`square-dashed`) | ISC |
| `Light` | `light` (`lightbulb`) | ISC |
| `Sun` | `sun` | ISC |
| `Camera` | `camera` | ISC |
| `Model` | `model` (`box`) | ISC |
| `Component` | `component` | ISC |
| `Move` | `move` | MIT (Feather) |
| `Rotate` | `rotate` (`rotate-3d`) | ISC |
| `Scale` | `scale` (`scale-3d`) | ISC |
| `Transform` | `transform` (`move-3d`) | ISC |
| `Step` | `step` (`step-forward`) | ISC |
| `Debugger` | `debugger` (`bug`) | ISC |
| `Shapes` | `shapes` | ISC |
| `EngineObjects` | `engine-objects` (`boxes`) | ISC |
| `Keys` | `keys` (`keyboard`) | ISC |
| `Key` | `key` (`key-round`) | ISC |
| `Error` | `error` (`circle-x`) | MIT (Feather) |
| `MainCamera` | `main-camera` (`video`) | ISC |
| `Body` | `body` (`weight`) | ISC |
| `Listener` | `listener` (`ear`) | ISC |
| `Reverb` | `reverb` (`audio-waveform`) | ISC |
| `Prefab` | `prefab` (`package`) | ISC |
| `World` | `world` (`globe`) | ISC |
| `Snap` | `snap` (`magnet`) | ISC |
| `Speed` | `speed` (`gauge`) | ISC |
| `Ortho` | `ortho` (`grid-3x3`) | ISC |

### File-type icons (`png/file-<slug>-<size>.png`)

**Material Design Icons (Apache-2.0):** `FileFolder` (`folder`), `FileFolderOpen` (`folder-open`).

**Material Icon Theme (MIT):**

| `IconId` | Slug (upstream if different) |
| --- | --- |
| `FileScene` | `scene` (`tree`) |
| `FilePrefab` | `prefab` (`template`) |
| `FileMaterial` | `material` (`palette`) |
| `FileData` | `data` (`database`) |
| `FileCurve` | `curve` (`tune`) |
| `FileStrings` | `strings` (`i18n`) |
| `FileFont` | `font` |
| `FilePhysicsMaterial` | `physics-material` (`architecture`) |
| `FileModel` | `model` (`3d`) |
| `FileTexture` | `texture` (`image`) |
| `FileSound` | `sound` (`audio`) |
| `FileSoundEvent` | `sound-event` (`lilypond`) |
| `FileShader` | `shader` |
| `FileScript` | `script` (`luau`) |
| `FileXml` | `xml` |
| `FileDocument` | `document` |
| `FileManifest` | `manifest` (`settings`) |
| `FilePack` | `pack` (`zip`) |
| `FileImported` | `imported` (`installation`) |
| `FileVisualShader` | `visual-shader` (`pipeline`) |
| `FileAnimationGraph` | `animation-graph` (`video`) |
| `FileSkeleton` | `skeleton` (`robot`) |
| `FileEffect` | `effect` (`firebase`) |

`BrowserEntry.IconOf` maps formats via `AssetFormats` and `IconCatalog.ForKind`: unknown files fall back to `FileDocument`, folders to `FileFolder`/`FileFolderOpen`, and untyped engine XML documents (import settings, UI stylesheets) to `FileXml`.
