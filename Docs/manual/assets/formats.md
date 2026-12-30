# File formats

Engine-specific formats start with `w` (`.wscn`, `.wmdl`, `.wpak`, ...), except visual shaders (`.vshd`). Standard formats (`.luau`, `.slang`, `.html`, `.css`, `.js`, `.glb`, `.gltf`, `.fbx`, `.obj`, `.dae`, `.png`, `.jpg`, `.ktx2`, `.hdr`, `.exr`, `.ogg`, `.wav`, `.flac`, `.mp3`, `.ttf`, `.otf`, `.xsd`) keep their extensions.

- **XML formats** are UTF-8 text authored by users or tools (with embedded `.xsd` schemas).
- **Binary formats** are generated caches or packs, little-endian, starting with a 4-byte magic. See [Binary formats](../../engine/content/binary-formats.md) for byte layouts.

## Implemented formats

| Extension | Holds | Form | Details |
| --- | --- | --- | --- |
| `.wscn` | Scene (entities, components, prefab instances) | XML (`WXMB` when cooked) | [Scenes](../scenes/scenes.md) |
| `.wprf` | Prefab | XML (`WXMB` when cooked) | [Prefabs](../scenes/prefabs.md) |
| `.wimp` | Import settings, UID, hash, sub-asset UIDs | XML (version 2) | [Asset import](import.md) |
| `.wgam` | Game manifest (`game.wgam`) | XML | [Game manifest](../packages/game-manifest.md) |
| `.wmod` | Package or mod manifest (`mod.wmod`) | XML | [Packages](../packages/packages.md) |
| `.wmat` | Material parameters and textures | XML (`WXMB` when cooked) | [Materials](../graphics/materials.md) |
| `.wdat` | Typed data record | XML (`WXMB` when cooked) | [Definitions](defs.md) |
| `.wcur` | Curve: a number that changes over time | XML (`WXMB` when cooked) | [Curves](../editor/curves.md) |
| `.wloc` | Localization string table | XML (`WXMB` when cooked) | [Localization](localization.md) |
| `.wfnt` | Font family and fallbacks | XML (`WXMB` when cooked) | [UI](../ui/index.md) |
| `.wphy` | Physics material (friction, restitution, density) | XML (`WXMB` when cooked) | [Physics](../physics/physics.md) |
| `.wsfx` | Sound event (clips, pitch/volume, bus, 3D range) | XML (`WXMB` when cooked) | [Sound events](../audio/sound-events.md) |
| `.vshd` | Visual shader node graph | XML (`WXMB` when cooked) | [Custom shaders](../graphics/custom-material-shaders.md) |
| `.wagh` | Animation graph | XML (`WXMB` when cooked) | [Animation](../graphics/animation.md) |
| `.wskl` | Skeleton that several models share (joints, reference pose, humanoid roles, sockets, masks, constraints, springs) | XML (`WXMB` when cooked) | [Animation](../graphics/animation.md) |
| `.wfx` | Particle effect (emitters, spawn, motion, colour, size) | XML (`WXMB` when cooked) | [Particle effects](../graphics/particle-effects.md) |
| `.wter` | Terrain (heightmap, layers, holes; the maps are PNG files beside it) | XML (`WXMB` when cooked) | [Terrain](../terrain/terrain.md) |
| `.wpak` | Compressed, optionally encrypted pack | Binary (`WPAK`) | [Packs](../packages/packs.md) |
| `.wmdl` | Imported model (parts, materials, geometry) | Binary (`WMDL`, v9) | [Binary formats](../../engine/content/binary-formats.md) |
| `.wshd` | Compiled shader module | Binary (`WSHD`, v1) | [Binary formats](../../engine/content/binary-formats.md) |
| `.wtex` | Imported texture (portable or GPU-compressed) | Binary (`WTEX`, v1) | [Binary formats](../../engine/content/binary-formats.md) |
| `.wsnd` | Imported sound | Binary (`WSND`, v1) | [Binary formats](../../engine/content/binary-formats.md) |
| `.wnav` | Navigation mesh (baked from the physics world; read as it is, not an import) | Binary (`WNAV`, v1 and v2) | [Navigation](../navigation/navigation.md#the-mesh-file) |
| `.wsav` | Save slot | Binary (`WSAV`, v1) | [Save games](saves.md) |

## Sidecars and artifacts

Imported assets follow one layout:

```text
models/car.glb                 source (kept, edited externally)
models/car.glb.wimp            sidecar XML (UID + import settings; commit to VCS)
imported/models/car.glb.wmdl   imported binary artifact (cache)
imported/models/car.glb/0.wtex sub-asset textures
```

Authored XML documents (`.wscn`, `.wprf`, `.wmat`, etc.) store their `uid` directly on the root element and have no `.wimp` sidecar.

## Planned formats

Not yet read or written by the engine; layouts may change.

| Extension | Purpose | Form |
| --- | --- | --- |
| `.wcol` | Cooked collision shapes | Binary (`WCOL`) |
| `.wsky` | Sky and environment | XML |
| `.wpp` | Post-process volume | XML |
| `.wwld` | Streamed world | XML |
| `.wbak` | Baked lighting | Binary (`WBAK`) |
