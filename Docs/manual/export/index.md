# Exporting a game

Exporting packages your game, its runtime binaries, and its data into a standalone folder that runs without the editor or .NET SDK.

## Prerequisites

An export is made from the NativeAOT runtime of the system that the game is for:

- **A [downloaded engine](../../getting-started/download.md)** has the one of its own system (`runtime/`), and the editor finds it. For another system, download that system's archive and choose its `runtime/` folder (**Runtime folder** in the dialog, `--runtime <dir>` on the command line).
- **A checkout of the engine** builds it once with `./build.sh aot`.

## Export from the editor

Open **Project > Export...**, pick an output folder, target platform (`linux-x64`, `win-x64`, `osx-arm64`, `osx-x64`), and optionally **Cooked**, then click **Export**. See [Play, diagnostics, and project](../editor/play-and-project.md#exporting-a-game).

## Export from the CLI

```sh
./build.sh export <game folder> <out dir> --target <linux-x64|win-x64|osx-arm64|osx-x64> [--cooked]
```

With a downloaded engine: `runtime/Weft.Runtime --export <game folder> <out dir> --target <rid> [--cooked]`.

`./build.sh export` loads `.env` automatically; if `WEFT_PACK_KEY` is set, `.wpak` archives are encrypted and the key is embedded in the exported executable.

## Output layout

```text
<out dir>/
  <game-name>          # executable (.exe on Windows)
  *.so / *.dll / *.dylib
  licenses/            # the licenses of the engine and its libraries: ship it with the game
  data/
    game.wpak          # packed game assets (and base packages)
```

- **`licenses/`** has the texts that the engine's libraries ask to travel with every copy. Keep the folder with the game, and name FreeType in your credits with the line that
  `licenses/THIRD_PARTY_NOTICES.md` gives.
- **`--cooked`** converts XML assets to `WXMB` and textures to GPU-ready `.wtex`, and omits source files and `.wimp` sidecars.
- **Command line of an exported game**: the program is the engine's runtime, and started with no command it runs the game beside it. An argument it does not know is ignored (Steam adds its own), and logged. The commands of the
  [runtime](../running/runtime.md) (`--import`, `--pack`, `--export`, `--luau-test`...) still work in it, so do not count on a player not having them; `--watch` is refused without `--game`.

## Platform notes

- **Windows (`win-x64`)**: produces `<game>.exe` and `.dll`s.
- **Linux (`linux-x64`)**: produces `<game>` and `.so`s.
- **macOS (`osx-arm64`, `osx-x64`)**: produces `<Name>.app`, with the program and its `.dylib`s in `Contents/MacOS` and everything else (`data/`, `Shaders/`, `licenses/`, the icon) in `Contents/Resources`. Sign and notarize the bundle on
  a Mac before you distribute it: a game that is not signed is blocked when it was downloaded.

## Testing an export

Run the exported executable from a separate working directory to verify it has no dependency on the source tree:

```sh
cd <out dir> && ./<game-name>
```
