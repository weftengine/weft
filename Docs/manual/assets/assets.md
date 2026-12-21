# Asset identity: paths and UIDs

Assets can be referenced by virtual path (`res://models/car.glb`) or by UID (`uid://3c5v7b9n1m2kx`, 13-character Crockford base32).

## Combined references (`path|uid`)

Scenes, prefabs, and materials store `res://path|uid://...`.
- The engine resolves by **UID first**, then falls back to the path if the UID is missing.
- Renaming or moving an asset in the [Assets panel](../editor/assets-panel.md) updates paths across referencing files while keeping the UID intact.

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
