# Paths and file names

A game reads its files through one virtual file system, so a path means the same thing in a script, a scene and a definition whether the file is in a folder, in a pack or in a mod. A path is `scheme://a/b/c.txt`:

| Prefix | Holds | Writable |
| --- | --- | --- |
| `res://` | the game's content: its folders, and its packs and patch packs over them | no |
| `user://` | what the player's machine keeps for the game: saves, settings, downloaded mods | yes |
| `mod://<id>/` | one mod's own files | no |

A file is looked up in everything mounted at a prefix, **the one mounted last first**, so a mod's folder or a patch pack overrides what is under it. A path has a lowercase scheme, `/` separators and plain segments (no `.` or `..`, none of `\ : * ? " < > |`), at most 64 of them and 1024 characters in all. Paths are **case-sensitive** on every platform, even on a file system that is not: a texture asked for as `Ground.PNG` would load on Windows and fail on Linux, so write paths as they are on disk, in lowercase by convention. The rules, how sources are mounted and how to use the file system from C# are in [The virtual file system](../../engine/content/loading.md#file-system).

## File names

The engine's own formats have an extension that starts with `w`; the formats everyone knows (`.luau`, `.slang`, `.glb`, `.gltf`, `.fbx`, `.obj`, `.dae`, `.png`, `.xsd`, `.html`…) keep theirs. Binary formats start with a
four-letter magic: the extension in capitals, and `WXMB` for cooked XML. [File formats](formats.md) is the reference for each of them: layout, versions, and which are planned and not read yet.

| File | Holds | Form | Magic |
| --- | --- | --- | --- |
| `.wscn` | a [scene](../scenes/scenes.md) | XML; binary XML when cooked | `WXMB` when cooked |
| `.wprf` | a [prefab](../scenes/prefabs.md) | XML; binary XML when cooked | `WXMB` when cooked |
| `.wimp` | the [import settings](import.md#sidecars-wimp) of the file it sits beside (`car.glb.wimp`) and its UID | XML | none |
| `.wgam` | a game's [manifest](../packages/game-manifest.md) (`game.wgam`, at the root of the game folder) | XML | none |
| `.wmod` | a [package's or mod's manifest](../packages/packages.md) (`mod.wmod`, at the root of the package, also inside a zip or a Workshop folder) | XML | none |
| `.wpak` | a [pack](../packages/packs.md) (`game.wpak`; a bigger one goes on in `game_001.wpak`…) | binary | `WPAK`, or four bytes of a hash of the key when encrypted |
| `.wmdl` | an imported model (`imported/car.glb.wmdl`; its textures are `.wtex` files in `imported/car.glb/`) | binary, common container | `WMDL` |
| `.wshd` | a compiled shader (`imported/lit.slang.wshd`) | binary | `WSHD` |

A file that still has one of the names these formats had before is not read as any of them: it is a file like any other, and nothing converts it (a scene or a prefab is plain XML, so renaming it is enough;
import and pack again for the rest).

## In the editor

The Assets panel shows the virtual file system: `Game` is `res://`, and each package of the game is mounted as `<id> (package)`, which is its `mod://<id>/` path. Hovering a card shows its **path** (`res://models/Lantern.glb`), so a path to type into a scene or a script can always be read off the editor.

![The Assets panel: a folder tree with Game and my_game (package), the path Game / models above, and the cards of three models](../../assets/screenshots/getting-started/first-game-assets.png){ width="760" }

![A card's tooltip: name, type, size, modified, path res://models/Lantern.glb and the import status](../../assets/screenshots/assets/status-tooltip.png){ width="760" }

The **Status** column of the list view and the dot on a card say whether a file has been imported (see [Asset import](import.md#importing)); the `.wimp` file of an asset follows it when you move or rename it, and is not shown on its own.

![The list view: Name, Type, Modified, Status and Size](../../assets/screenshots/editor/assets-list.png){ width="760" }

**Try it:** open `models`, hover a card and read its path; select the file and press **F2** to rename it (its `.wimp` goes with it).
