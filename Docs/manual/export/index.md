# Exporting a game

Exporting packages your game, its runtime binaries, and its data into a standalone folder that runs without the editor or .NET SDK.

## Prerequisites

Build the NativeAOT runtime once before exporting:

```sh
./build.sh aot
```

## Export from the editor

Open **Project > Export...**, pick an output folder, target platform (`linux-x64`, `win-x64`, `osx-arm64`, `osx-x64`), and optionally **Cooked**, then click **Export**. See [Play, diagnostics, and project](../editor/play-and-project.md#exporting-a-game).

## Export from the CLI

```sh
./build.sh export <game folder> <out dir> --target <linux-x64|win-x64|osx-arm64|osx-x64> [--cooked]
```

`./build.sh export` loads `.env` automatically; if `WEFT_PACK_KEY` is set, `.wpak` archives are encrypted and the key is embedded in the exported executable.

## Output layout

```text
<out dir>/
  <game-name>          # executable (.exe on Windows)
  *.so / *.dll / *.dylib
  data/
    game.wpak          # packed game assets (and base packages)
```

- **`--cooked`** converts XML assets to `WXMB` and textures to GPU-ready `.wtex`, and omits source files and `.wimp` sidecars.
- **Arguments ignored in shipped builds**: `--watch`, `--import`, `--pack`, `--export`, `--luau-test`, `--luau-docs`.

## Platform notes

- **Windows (`win-x64`)**: produces `<game>.exe` and `.dll`s.
- **Linux (`linux-x64`)**: produces `<game>` and `.so`s.
- **macOS (`osx-arm64`, `osx-x64`)**: produces `<game>` and `.dylib`s; sign/notarize as needed for distribution.

## Testing an export

Run the exported executable from a separate working directory to verify it has no dependency on the source tree:

```sh
cd <out dir> && ./<game-name>
```
