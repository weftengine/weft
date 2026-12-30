# Asset identity: paths and UIDs

Assets can be referenced by virtual path (`res://models/car.glb`) or by UID (`uid://3c5v7b9n1m2kx`, 13-character Crockford base32).

## Combined references (`path|uid`)

Scenes, prefabs, and materials store `res://path|uid://...`.
- The engine takes the file at the **path first**: a file you put at that path is the one that is used. When there is no file at the path, it looks for the one that has the UID, wherever that was moved, and logs that the reference is out of date.
- Renaming or moving an asset in the [Assets panel](../editor/assets-panel.md) updates paths across referencing files while keeping the UID intact.
- Scripts and UI documents (`.html`, `.css`, `.js`) are never rewritten. Before the move, the dialog lists the places in them that name the file (by its path, or relative to themselves as in `require("./util")` and `src="coin.png"`), and the relative names in a script or UI document that itself moves to another folder.

## A clip in a model file

A model file can hold any number of animation clips. A reference to one is the file's, then `#` and the name of the clip: `res://anims/walk.glb#Walk`, or `uid://7c8k4x27vxwd5#Walk`. A scene stores `res://anims/walk.glb#Walk|uid://7c8k4x27vxwd5`. The file alone means its first clip. See [Clips of other files](../graphics/animation.md#clips-of-other-files).

## Where UIDs live

| Asset kind | UID location |
| --- | --- |
| Imported files (`.glb`, `.png`, `.wav`, `.slang`, ...) | `<file>.wimp` sidecar (`uid` and `<SubAsset>` elements) |
| Authored XML (`.wscn`, `.wprf`, `.wmat`, `.wdat`, `.vshd`, `.wagh`, ...) | `uid` attribute on the root XML element |

## From Luau

```lua
local model = models:load("res://models/car.glb")
local same  = models:load("uid://3c5v7b9n1m2kx")
```
