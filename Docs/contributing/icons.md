# The editor's icons

The editor's icons are not drawn for Weft: they come from three open icon sets, are rendered to PNG files once, and are embedded in the editor. This page says which icon is which, where each one comes from, under which
licence, and the commands that made the PNGs, so that anyone can make them again or add one. How the editor draws them is in [the editor's manual](../manual/editor/assets-panel.md).

| Set | For | Licence | Notices |
|---|---|---|---|
| [Material Icon Theme](https://github.com/material-extensions/vscode-material-icon-theme) | the **file-type icons**: the picture of each kind of file | MIT, Copyright (c) 2025 Material Extensions | `Legal/icons/material-icon-theme-LICENSE.txt` |
| [Lucide](https://github.com/lucide-icons/lucide) | the **interface icons**: buttons and menu items | ISC, Copyright (c) 2026 Lucide Icons and Contributors; MIT, Copyright (c) 2013-present Cole Bemis, for the icons that come from Feather | `Legal/icons/lucide-LICENSE.txt` |
| [Material Design Icons](https://github.com/Templarian/MaterialDesign) | the two **folders** (closed and open), drawn in a muted blue-grey (`#90A4AE`) | Apache-2.0, under the Pictogrammers Free License | `Legal/icons/material-design-icons-LICENSE.txt` |

Material Icon Theme names Material Design Icons and Material Symbols as the sources of its shapes (its README, "Icon sources"); both are Apache-2.0, and the theme's own licence is the MIT text above. Weft is Apache-2.0, so
nothing here conflicts with it. The attribution is in `Legal/THIRD_PARTY_NOTICES.md` and `NOTICE`.

## What was taken from where

Each set was taken from one exact upstream commit, with `curl` from the repository's raw files, into an empty scratch folder. The downloads are untrusted data: nothing from them was run, each SVG was parsed as
data and checked (below) before it was copied into the repository.

| Set | Tag | Commit |
|---|---|---|
| Material Icon Theme | `v5.41.0` | `fc676cab6b20f7db908c22bebc518a51349bf8e0` |
| Lucide | none (the repository's last tags are far behind its icon names) | `2f44fd7ca3943a86f73de4416ab316c8261eb232` (the head of the default branch on 2026-12-06) |
| Material Design Icons | none (the same reason) | `2424e748e0cc63ab7b9c095a099b9fe239b737c0` (2025-01-20) |

The files of one icon are fetched from the commit, not from a branch, so the same bytes come back:

```sh
# Material Icon Theme: icons/<name>.svg
curl -sSfL -o tree.svg https://raw.githubusercontent.com/material-extensions/vscode-material-icon-theme/fc676cab6b20f7db908c22bebc518a51349bf8e0/icons/tree.svg
# Lucide: icons/<name>.svg and the icon's metadata file next to it (with the aliases the icon had), and the licence
curl -sSfL -o plus.svg  https://raw.githubusercontent.com/lucide-icons/lucide/2f44fd7ca3943a86f73de4416ab316c8261eb232/icons/plus.svg
curl -sSfL -o plus.meta https://raw.githubusercontent.com/lucide-icons/lucide/2f44fd7ca3943a86f73de4416ab316c8261eb232/icons/plus.json
curl -sSfL -o LICENSE   https://raw.githubusercontent.com/lucide-icons/lucide/2f44fd7ca3943a86f73de4416ab316c8261eb232/LICENSE
# Material Design Icons: svg/<name>.svg, and the LICENSE at the root of the repository
curl -sSfL -o folder.svg https://raw.githubusercontent.com/Templarian/MaterialDesign/2424e748e0cc63ab7b9c095a099b9fe239b737c0/svg/folder.svg
```

**What each SVG was checked for.** It must be a plain `svg` of shapes (`path`, `rect`, `circle`, `line`, `polyline` and `g`): no `script`, no `style`, no `use`, no `image` (nothing embedded as a raster), no `foreignObject`, no event attribute, no
`href`, no external URL, no `DOCTYPE` or entity. All 95 chosen files are only `svg`, `path`, `rect`, `circle`, `line` and `polyline` elements. An icon that was anything else would have been left out.

**The licence of each icon.** Material Icon Theme has one licence for all of its icons. Lucide's `LICENSE` is ISC for everything and lists, by name, the icons derived from Feather, which are MIT (Cole Bemis). Lucide has
renamed many icons since that list was written, and keeps the old name as an alias in the icon's metadata file; so for each chosen icon the name and every alias were looked up in that list: an icon whose name or alias
is in it is marked MIT (Feather) in the table below (`trash` is, through its alias `trash-2`; `triangle-exclamation-point` through `alert-triangle`), the others ISC. Both licences allow redistribution and modification with
the notice, and both texts are in `Legal/icons`. Material Design Icons' `LICENSE` (the Pictogrammers Free License) puts its icons under Apache-2.0, or under their own licences where an icon was redistributed from
elsewhere; the two folder icons are used under Apache-2.0, whose full text is the repository's `LICENSE`.

## Files

Everything is under `Source/Weft.Editor/Resources/icons/`:

| Path | What |
|---|---|
| `source/lucide/<upstream>.svg` | the Lucide SVGs, unmodified (strokes in `currentColor`, on a 24 grid) |
| `source/material-icon-theme/<upstream>.svg` | the Material Icon Theme SVGs, unmodified (flat colours, on a 16 grid) |
| `source/material-design-icons/<upstream>.svg` | the Material Design Icons SVGs, unmodified (no colour of their own, on a 24 grid) |
| `source/lucide.css` | the one line of CSS that makes `currentColor` white when rendering (`svg { color: #ffffff; }`) |
| `source/material-design-icons.css` | the one line of CSS that gives the folders their colour (`svg { fill: #90a4ae; }`) |
| `png/ui-<name>-<size>.png` | an interface icon, white on transparent, so the editor tints it (the text colour, dimmed when disabled) |
| `png/file-<name>-<size>.png` | a file-type icon, in the colours it has |

The PNGs are the only files the editor embeds (`Weft.Editor.csproj`, logical names `EditorIcons/<file name>`); the SVGs are the source of them and are not part of the program.

| | Sizes in pixels | Why |
|---|---|---|
| Interface icons | 16, 20, 24, 32, 48 | a line of text is 16 points or a little more; 24 and 32 for buttons; 32 and 48 are the 2x pictures of 16 and 24 on a high-density display |
| File-type icons | 16, 24, 32, 48, 64, 128, 256 | 16 to 32 in the tree, the list and menus (and their 2x); 48 to 256 for the tiles of the grid, which are 36 to 148 points |

The editor takes the smallest picture that is not smaller than the size on the screen in pixels (the size in points times the window's pixel density), so one picture is only ever scaled down.

## Rendering the PNGs

The PNGs are made with `rsvg-convert` (librsvg: `pacman -S librsvg`, `apt install librsvg2-bin`, `brew install librsvg`), from `Source/Weft.Editor/Resources/icons`. There is no script: each line is
`<our name>=<upstream name>`, and the loops render every size.

```sh
cd Source/Weft.Editor/Resources/icons

# Interface icons (Lucide), white
for pair in new=plus new-file=file-plus new-folder=folder-plus delete=trash rename=pencil refresh=refresh-cw search=search filter=funnel folder=folder folder-open=folder-open grid-view=layout-grid list-view=list play=play stop=square pause=pause settings=settings save=save undo=undo-2 redo=redo-2 export=upload import=download copy=copy duplicate=copy-plus cut=scissors paste=clipboard-paste close=x check=check expand=chevron-down next=chevron-right up=arrow-up back=arrow-left forward=arrow-right visible=eye hidden=eye-off sort=arrow-up-down info=info warning=triangle-exclamation-point locked=lock open-external=external-link save-as=save-all open-project=folder-input history=rotate-ccw-clock quit=log-out paste-child=clipboard-plus preferences=sliders-horizontal entity=square-dashed light=lightbulb sun=sun camera=camera model=box component=component move=move rotate=rotate-3d scale=scale-3d transform=move-3d step=step-forward debugger=bug shapes=shapes engine-objects=boxes keys=keyboard key=key-round error=circle-x main-camera=video body=weight listener=ear reverb=audio-waveform prefab=package world=globe snap=magnet speed=gauge ortho=grid-3x3; do
  for n in 16 20 24 32 48; do
    rsvg-convert -s source/lucide.css -w $n -h $n source/lucide/${pair#*=}.svg -o png/ui-${pair%%=*}-$n.png
  done
done

# File-type icons (Material Icon Theme), in their colours
for pair in scene=tree prefab=template material=palette data=database curve=tune strings=i18n font=font physics-material=architecture model=3d texture=image sound=audio sound-event=lilypond shader=shader script=luau xml=xml document=document manifest=settings pack=zip imported=installation visual-shader=pipeline animation-graph=video effect=firebase; do
  for n in 16 24 32 48 64 128 256; do
    rsvg-convert -w $n -h $n source/material-icon-theme/${pair#*=}.svg -o png/file-${pair%%=*}-$n.png
  done
done

# The folders (Material Design Icons), blue-grey
for name in folder folder-open; do
  for n in 16 24 32 48 64 128 256; do
    rsvg-convert -s source/material-design-icons.css -w $n -h $n source/material-design-icons/$name.svg -o png/file-$name-$n.png
  done
done
```

That is 71 icons at 5 sizes and 24 at 7: 523 files, about 380 KB in all. The pairs are the table below, which is also `IconCatalog` in code; a test checks that every picture the table names is embedded and
decodes as a square of its size, and that nothing else is embedded.

## Adding or changing an icon

1. Pick a picture. Fetch the SVG from the commit above (or from a newer one, then change the commit in this page) into an empty folder and check it is plain shapes. For a Lucide icon, fetch its metadata file too and
   look its name and aliases up in the Feather list of Lucide's `LICENSE`. An icon from a set that is not here needs its licence in `Legal/icons`, `Legal/THIRD_PARTY_NOTICES.md` and `NOTICE`.
2. Copy the SVG under `source/`, add it to the loop above and render it.
3. Add a value to `IconId` and a row to `IconCatalog` (the name, the upstream name, the licence), and the row to the table below. For a file kind, the one table `IconCatalog.ForKind` says which kind has it.
4. `./build.sh test` for `Tests/Weft.Editor.Tests` (`EditorIconsTests`).

## The icons

| Icon | Files | Upstream | Set | Licence |
|---|---|---|---|---|
| `New` | `ui-new-<size>.png` | `plus` | Lucide | MIT (Feather) |
| `NewFile` | `ui-new-file-<size>.png` | `file-plus` | Lucide | ISC |
| `NewFolder` | `ui-new-folder-<size>.png` | `folder-plus` | Lucide | ISC |
| `Delete` | `ui-delete-<size>.png` | `trash` | Lucide | MIT (Feather) |
| `Rename` | `ui-rename-<size>.png` | `pencil` | Lucide | ISC |
| `Refresh` | `ui-refresh-<size>.png` | `refresh-cw` | Lucide | ISC |
| `Search` | `ui-search-<size>.png` | `search` | Lucide | MIT (Feather) |
| `Filter` | `ui-filter-<size>.png` | `funnel` | Lucide | ISC |
| `Folder` | `ui-folder-<size>.png` | `folder` | Lucide | ISC |
| `FolderOpen` | `ui-folder-open-<size>.png` | `folder-open` | Lucide | ISC |
| `GridView` | `ui-grid-view-<size>.png` | `layout-grid` | Lucide | ISC |
| `ListView` | `ui-list-view-<size>.png` | `list` | Lucide | ISC |
| `Play` | `ui-play-<size>.png` | `play` | Lucide | ISC |
| `Stop` | `ui-stop-<size>.png` | `square` | Lucide | MIT (Feather) |
| `Pause` | `ui-pause-<size>.png` | `pause` | Lucide | ISC |
| `Settings` | `ui-settings-<size>.png` | `settings` | Lucide | ISC |
| `Save` | `ui-save-<size>.png` | `save` | Lucide | ISC |
| `Undo` | `ui-undo-<size>.png` | `undo-2` | Lucide | ISC |
| `Redo` | `ui-redo-<size>.png` | `redo-2` | Lucide | ISC |
| `Export` | `ui-export-<size>.png` | `upload` | Lucide | MIT (Feather) |
| `Import` | `ui-import-<size>.png` | `download` | Lucide | MIT (Feather) |
| `Copy` | `ui-copy-<size>.png` | `copy` | Lucide | ISC |
| `Duplicate` | `ui-duplicate-<size>.png` | `copy-plus` | Lucide | ISC |
| `Cut` | `ui-cut-<size>.png` | `scissors` | Lucide | ISC |
| `Paste` | `ui-paste-<size>.png` | `clipboard-paste` | Lucide | ISC |
| `Close` | `ui-close-<size>.png` | `x` | Lucide | MIT (Feather) |
| `Check` | `ui-check-<size>.png` | `check` | Lucide | MIT (Feather) |
| `Expand` | `ui-expand-<size>.png` | `chevron-down` | Lucide | MIT (Feather) |
| `Next` | `ui-next-<size>.png` | `chevron-right` | Lucide | MIT (Feather) |
| `Up` | `ui-up-<size>.png` | `arrow-up` | Lucide | MIT (Feather) |
| `Back` | `ui-back-<size>.png` | `arrow-left` | Lucide | MIT (Feather) |
| `Forward` | `ui-forward-<size>.png` | `arrow-right` | Lucide | MIT (Feather) |
| `Visible` | `ui-visible-<size>.png` | `eye` | Lucide | ISC |
| `Hidden` | `ui-hidden-<size>.png` | `eye-off` | Lucide | ISC |
| `Sort` | `ui-sort-<size>.png` | `arrow-up-down` | Lucide | ISC |
| `Info` | `ui-info-<size>.png` | `info` | Lucide | MIT (Feather) |
| `Warning` | `ui-warning-<size>.png` | `triangle-exclamation-point` | Lucide | MIT (Feather) |
| `Locked` | `ui-locked-<size>.png` | `lock` | Lucide | MIT (Feather) |
| `OpenExternal` | `ui-open-external-<size>.png` | `external-link` | Lucide | MIT (Feather) |
| `SaveAs` | `ui-save-as-<size>.png` | `save-all` | Lucide | ISC |
| `OpenProject` | `ui-open-project-<size>.png` | `folder-input` | Lucide | ISC |
| `History` | `ui-history-<size>.png` | `rotate-ccw-clock` | Lucide | ISC |
| `Quit` | `ui-quit-<size>.png` | `log-out` | Lucide | MIT (Feather) |
| `PasteChild` | `ui-paste-child-<size>.png` | `clipboard-plus` | Lucide | ISC |
| `Preferences` | `ui-preferences-<size>.png` | `sliders-horizontal` | Lucide | ISC |
| `EntityEmpty` | `ui-entity-<size>.png` | `square-dashed` | Lucide | ISC |
| `Light` | `ui-light-<size>.png` | `lightbulb` | Lucide | ISC |
| `Sun` | `ui-sun-<size>.png` | `sun` | Lucide | ISC |
| `Camera` | `ui-camera-<size>.png` | `camera` | Lucide | ISC |
| `Model` | `ui-model-<size>.png` | `box` | Lucide | ISC |
| `Component` | `ui-component-<size>.png` | `component` | Lucide | ISC |
| `Move` | `ui-move-<size>.png` | `move` | Lucide | MIT (Feather) |
| `Rotate` | `ui-rotate-<size>.png` | `rotate-3d` | Lucide | ISC |
| `Scale` | `ui-scale-<size>.png` | `scale-3d` | Lucide | ISC |
| `Transform` | `ui-transform-<size>.png` | `move-3d` | Lucide | ISC |
| `Step` | `ui-step-<size>.png` | `step-forward` | Lucide | ISC |
| `Debugger` | `ui-debugger-<size>.png` | `bug` | Lucide | ISC |
| `Shapes` | `ui-shapes-<size>.png` | `shapes` | Lucide | ISC |
| `EngineObjects` | `ui-engine-objects-<size>.png` | `boxes` | Lucide | ISC |
| `Keys` | `ui-keys-<size>.png` | `keyboard` | Lucide | ISC |
| `Key` | `ui-key-<size>.png` | `key-round` | Lucide | ISC |
| `Error` | `ui-error-<size>.png` | `circle-x` | Lucide | MIT (Feather) |
| `MainCamera` | `ui-main-camera-<size>.png` | `video` | Lucide | ISC |
| `Body` | `ui-body-<size>.png` | `weight` | Lucide | ISC |
| `Listener` | `ui-listener-<size>.png` | `ear` | Lucide | ISC |
| `Reverb` | `ui-reverb-<size>.png` | `audio-waveform` | Lucide | ISC |
| `Prefab` | `ui-prefab-<size>.png` | `package` | Lucide | ISC |
| `World` | `ui-world-<size>.png` | `globe` | Lucide | ISC |
| `Snap` | `ui-snap-<size>.png` | `magnet` | Lucide | ISC |
| `Speed` | `ui-speed-<size>.png` | `gauge` | Lucide | ISC |
| `Ortho` | `ui-ortho-<size>.png` | `grid-3x3` | Lucide | ISC |
| `FileFolder` | `file-folder-<size>.png` | `folder` | Material Design Icons | Apache-2.0 |
| `FileFolderOpen` | `file-folder-open-<size>.png` | `folder-open` | Material Design Icons | Apache-2.0 |
| `FileScene` | `file-scene-<size>.png` | `tree` | Material Icon Theme | MIT |
| `FilePrefab` | `file-prefab-<size>.png` | `template` | Material Icon Theme | MIT |
| `FileMaterial` | `file-material-<size>.png` | `palette` | Material Icon Theme | MIT |
| `FileData` | `file-data-<size>.png` | `database` | Material Icon Theme | MIT |
| `FileCurve` | `file-curve-<size>.png` | `tune` | Material Icon Theme | MIT |
| `FileStrings` | `file-strings-<size>.png` | `i18n` | Material Icon Theme | MIT |
| `FileFont` | `file-font-<size>.png` | `font` | Material Icon Theme | MIT |
| `FilePhysicsMaterial` | `file-physics-material-<size>.png` | `architecture` | Material Icon Theme | MIT |
| `FileModel` | `file-model-<size>.png` | `3d` | Material Icon Theme | MIT |
| `FileTexture` | `file-texture-<size>.png` | `image` | Material Icon Theme | MIT |
| `FileSound` | `file-sound-<size>.png` | `audio` | Material Icon Theme | MIT |
| `FileSoundEvent` | `file-sound-event-<size>.png` | `lilypond` | Material Icon Theme | MIT |
| `FileShader` | `file-shader-<size>.png` | `shader` | Material Icon Theme | MIT |
| `FileScript` | `file-script-<size>.png` | `luau` | Material Icon Theme | MIT |
| `FileXml` | `file-xml-<size>.png` | `xml` | Material Icon Theme | MIT |
| `FileDocument` | `file-document-<size>.png` | `document` | Material Icon Theme | MIT |
| `FileManifest` | `file-manifest-<size>.png` | `settings` | Material Icon Theme | MIT |
| `FilePack` | `file-pack-<size>.png` | `zip` | Material Icon Theme | MIT |
| `FileImported` | `file-imported-<size>.png` | `installation` | Material Icon Theme | MIT |
| `FileVisualShader` | `file-visual-shader-<size>.png` | `pipeline` | Material Icon Theme | MIT |
| `FileAnimationGraph` | `file-animation-graph-<size>.png` | `video` | Material Icon Theme | MIT |
| `FileEffect` | `file-effect-<size>.png` | `firebase` | Material Icon Theme | MIT |
`<size>` is one of the sizes above. The `File...` icons are chosen by kind of file: the kind of each format comes from `AssetFormats` (`BrowserEntry.IconOf`), and `IconCatalog.ForKind` maps it to the icon; a file no format
knows has `FileDocument`, and a folder `FileFolder` (`FileFolderOpen` for a folder that is open in the tree). A manifest, a pack, an import's artifact, a visual shader, an animation graph, a script and an XML document have their own; a document the engine reads that has no picture of its own (an
import setting, a UI style sheet) has `FileXml`.
