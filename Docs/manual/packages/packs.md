# Packs

A `.wpak` pack bundles a game's content into one or more zstd-compressed, optionally AES-256-GCM-encrypted archives mounted as `res://` in shipped games. Mods remain loose folders or `.zip` files so players can create them without build tools.

## Creating packs

Use `./build.sh pack` (loads `.env`, picking up `WEFT_PACK_KEY`) or run `Weft.Runtime --pack` directly:

```sh
./build.sh pack Samples/Mods/res Bin/data/game.wpak                      # plain or encrypted pack
./build.sh pack Content Bin/data/game.wpak --split-mb 1024 --level 15    # 1 GiB parts, higher compression
./build.sh pack Content Bin/data/patch.wpak --base Bin/data/game.wpak    # delta patch pack
./build.sh pack Content Bin/data/game.wpak --cooked                      # shipped/cooked pack
```

Files and folders starting with `.` are skipped; all relative paths must be valid virtual paths (no `..` or reserved names).

| Flag | Default | Behavior |
| --- | --- | --- |
| `--level <1-22>` | `12` | Zstd compression level. Files >= 64 B compress only if savings are >= 10%; pre-compressed formats (PNG, KTX2, OGG) store raw. |
| `--split-mb <MB>` | `1536` | Splits output into `game.wpak`, `game_001.wpak`, `game_002.wpak`, … (individual files are never split; missing parts fail open). |
| `--base <pack>` | none | Creates a **patch pack** storing only added/changed files and removal tombstones relative to the base pack(s) (must share the same key). |
| `--cooked` | off | Produces a shipped pack (requires prior `--import`). See below. |

### Cooked packs (`--cooked`)

A `--cooked` pack replaces raw source assets with runtime-ready binaries:

- **Imported assets & cooked XML:** Ships imported artifacts instead of sources and `.wimp` files; converts scenes, prefabs, base-package definitions (`Content` folders in `packages/<id>/mod.wmod`), and `imported/assets.xml` into binary [cooked XML](../assets/import.md#cooking) at the same paths. `mod.wmod`, `.xsd`, `.html`, `.css`, `.js`, Luau scripts, and `dev_mods/` stay text. Scripts must read cooked XML via `defs`, `world:load_scene_file`, or `xml.load` (never `fs.read_text`).
- **GPU-ready world textures:** Transcodes model textures and standalone images with `<Import group="world"/>` into native GPU block formats (BC7 for color/data, BC4 for `channels="r"` masks, RGBA8 for `group="ui"`) so the runtime uploads without libktx. Unclassified standalone images stay portable for UI pixel decoding. Transcoded results cache in `imported/.cooked/` (auto-gitignored, excluded from packs) so repeated packs are fast and deterministic for patch packs.

## Mounting at runtime

`Weft.Runtime --game <folder>` mounts `<folder>` as `res://`, then overlays every `<folder>/data/*.wpak` in alphabetical order (so `patch.wpak` overrides `game.wpak`). Exported builds mount only `data/*.wpak`. Reads are thread-safe; uncompressed, unencrypted entries stream directly.

## Encryption (`WEFT_PACK_KEY`)

Set `WEFT_PACK_KEY` to a 64-character hex string (32 bytes) to encrypt packs; omit it for plain packs. Put the key in gitignored `.env` (loaded by `./build.sh`) and never commit it or ship the public CI test key.

- **How it works:** Each part derives a per-part key via `HKDF-SHA256(key, random 32B salt)` and encrypts every file and index entry as authenticated **AES-256-GCM** (authenticating the file path and hiding the `WPAK` header magic). Requires OpenSSL (`libssl`) on Linux; uses OS crypto on Windows/macOS. Unencrypted packs verify integrity via zstd checksums and SHA-256 prefixes.
- **Development vs exported builds:** Development tools (`--game`, editor, `--pack`, `--export`) read `WEFT_PACK_KEY` from the environment. `--export` masks and embeds the key directly into the exported executable, which reads the embedded key first (ignoring environment overrides).

!!! warning "Obfuscation, not copy protection"
    Because a shipped executable must open its own packs, the embedded key can be extracted by a determined user from the binary or process memory. Encryption deters casual unpacking, and a file that was changed inside an encrypted pack is an error when it is read. It does not keep other content out: a game with a key also mounts plain packs, so one that is added to `data/` overrides yours. Use a unique key per game and do not treat it as DRM.

**From C\#:** [Packs from C\#](../../engine/hosting/content.md#packs).
