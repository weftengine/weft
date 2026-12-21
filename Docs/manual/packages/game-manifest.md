# The game manifest (game.wgam)

A game folder describes itself in a `game.wgam` at its root, next to `packages/` and `data/`. It says what the game is called, who made it, which version it is, where the player's files go, its Steam app id,
and what its window looks like. The runtime reads it when it starts a game (`Weft.Runtime --game <folder>`, the editor's Play), and a game that is exported needs it.

A folder **without** a `game.wgam` still runs, as it always did: it has no version (so the `gameVersion` of its mods is not checked), its player's files go in a folder named after the game folder,
and its Steam app id is the one in a `steam_appid.txt`, if there is one. Add a `game.wgam` to give it all of that.

```xml
<Game name="Fixture Game" organization="Weft" version="1.0.0" executable="FixtureGame" identifier="org.weft.fixturegame"
      description="The shipped-game fixture of the CI." copyright="Copyright 2026 The Weft Authors">
  <EntryScene path="scenes/main.wscn"/>
  <Icon path="icon.png"/>
  <Window width="1280" height="720" fullscreen="false" resizable="true"/>
  <ImportDefaults maxSize="2048"/>
</Game>
```

## What it holds

Attributes of `<Game>`:

| | | Default |
| --- | --- | --- |
| `name` | the game's name, required: the window title, the bundle name, the product name of an executable | none |
| `organization` | who made it, required: the folder that holds the player's files of all your games, the company of an executable | none |
| `version` | `major.minor.patch`, required (all three parts): the version of the game that mods are checked against, the file and bundle version | none |
| `engine` | the versions of the engine the game runs on, as a range (`>=0.2`, `^0.2.1`, `~0.2.0 <0.4`; the syntax of a package's `gameVersion`), optional: `--game`, a launch and an export refuse a game whose range does not hold the engine, with a message that says which it needs. The status of the engine (`-alpha`) is ignored: `>=0.2` holds 0.2.0-alpha. See [Versions](../../engine/core/versions.md) | any (`*`) |
| `executable` | the name of the executable of an export, without extension: letters, digits, `_`, `.`, `-`, up to 64, starting with a letter or digit | the letters and digits of `name` (`Game` if there are none) |
| `identifier` | the reverse-DNS name of the game, lowercase letters, digits and dashes in at least two parts (`org.weft.fixturegame`): the macOS bundle identifier, the Linux application id | `com.<organization>.<executable>`, lowercase, letters, digits and dashes only |
| `userFolder` | the name of the folder of the player's files, under the organization's | `name` |
| `steamAppId` | the game's Steam app id (a number) | 0, none |
| `description`, `copyright` | text for the executable's properties and for installers | empty |

Children, each at most once:

| | |
| --- | --- |
| `<EntryScene path="…"/>` | a scene that is loaded before the packages' scripts run, as a path inside the game folder (`scenes/main.wscn`). The scripts then find its entities. A file that is not there is an error of the game. |
| `<Icon path="…"/>` | a square PNG inside the game folder, 256 pixels or more (1024 for macOS). An export makes the icons of each platform from it. |
| `<Window width height fullscreen resizable/>` | the window the game opens with: 16 to 16384 pixels wide and high, defaults 1280 x 720, windowed, resizable. |
| `<ImportDefaults maxSize="…" rdo="…"/>` | the settings the game's assets are imported with when their own `.wimp` does not say: `maxSize` is the longest side in pixels that a texture keeps (`none`, the default, or 32, 64, 128, 256, 512, 1024, 2048, 4096, 8192, 16384); a bigger image, and a bigger texture of a model, is made smaller when it is imported ([Asset import: maximum texture size](../assets/import.md#texture-settings)). `rdo` (`false`, the default, or `true`) makes the textures slightly smaller and their import several times slower ([Asset import: RDO](../assets/import.md#texture-settings)). |

Paths are plain relative paths inside the game folder: no `..`, no drive or scheme, and the icon is a `.png`. The file is checked against the engine's schema (`game.xsd`, embedded in the
`Weft.Content` library) and then for what a schema cannot say; every problem comes with the file and line, and **a `game.wgam` with problems is an error of the game**: it does not start (exit code 2).

## What it drives

- **The player's folder** (`user://`). `--user <dir>` wins; otherwise it is `<local application data>/<organization>/<userFolder>` with `<>:"/\|?*`, control characters and trailing dots and
  spaces left out of both names (`~/.local/share` on Linux, `AppData/Local` on Windows, `~/Library/Application Support` on macOS). Without a `game.wgam` it is
  `<local application data>/Weft/<game folder name>`.
- **The game version.** `version` is what each package's `gameVersion` range is checked against ([Packages and mods](packages.md)): a mod that needs `^2.0` does not load in game 1.4.0, with a
  reason the game can show the player.
- **The engine version.** `engine` is checked at `--game`, at a launch of an exported game and at export (against the engine that runs, which is the one whose runtime is exported): a game made for `>=0.3` does not start on 0.2.0, and the message names the range and the engine. Without it the game runs on any engine.
- **The Steam app id.** `steamAppId` is the app id that `StartGame` hands to Steam (see [Steam](../network/steam.md#starting-a-game-under-steam)). A game that has none in its `game.wgam` but a
  `steam_appid.txt` in its folder still works, with a warning in the log that the file is deprecated.
- **The entry scene**, when the game starts without a scene of its own (the editor's Play starts from the scene being edited). The editor opens it when the project is opened and no scene that was open last is there to return to.

## Editing it in the editor

**Project > Settings** in [the editor](../editor/play-and-project.md#project-settings) edits every field above with a form: each value is checked by this page's own reader (`GameManifest.TryParse`), so the editor never writes a
`game.wgam` the engine refuses, the `engine` range shows whether the running engine satisfies it, and a missing file can be created from it. An existing file is changed as text, so a hand-written one keeps its comments,
attribute order and layout; the write is atomic and refuses a file that changed since it was read (it compares the bytes before it writes and once more just before it replaces the file; a program that writes in the milliseconds between that
last comparison and the replace cannot be detected portably, so its change would be lost), and a `game.wgam` that is a symbolic link is written through: the file it points to is replaced and the link stays. The paths of `<EntryScene>` and `<Icon>` are not rewritten when you move the files (they are paths, not
[asset references](../assets/assets.md)): the editor offers the new path in that window after the move.

**Try it: make a `game.wgam` from the editor.**

1. Open the game folder and choose **Project > Settings...**. A folder with no `game.wgam` has a *Create* button where an existing one has *Apply*.
2. Give the game a *Name* and an *Organization* (both are required: the form says so under an empty field) and keep the version `0.1.0`. The lines in grey under *Executable*, *Identifier* and *User folder* show what they will be when left empty, and where the player's files will go.
3. Set the *Entry scene*: click the field for a picker, or drag a `.wscn` from the Assets panel onto it.
4. Press *Create* (it becomes *Apply* afterwards). The file is written next to the `packages` folder:

```xml
<Game name="mygame" organization="Lanternworks" version="0.1.0">
  <EntryScene path="scenes/main.wscn"/>
</Game>
```

![The upper part of the Project settings window: Game (name, organization, version, description, copyright), Engine, Names of an export with their defaults, Steam and Start and icon with the entry scene main.wscn](../../assets/screenshots/packages/project-settings.png){ width="635" }

![The lower part: the entry scene and icon fields, the window's width, height, fullscreen and resizable, the texture max size, and the Apply, Revert and Reload buttons](../../assets/screenshots/packages/project-settings-bottom.png){ width="635" }
*The window is taller than a small screen: scroll over it. Reload reads `game.wgam` again, Revert throws away what is not applied.*

## How the runtime finds it

A runtime started with no command looks for `game.wgam` in the folder of its executable, then in `../Resources` (the `Contents/Resources` of a macOS app whose executable is in `Contents/MacOS`), and
the folder it finds is the game's root: `data/*.wpak` is there too. That game is run with its packs only (nothing else in the folder is `res://`), with the window of `<Window>` and the name of `name`
as its title (`--size <w>x<h>` overrides the size). Both places are tried on every system. Arguments the runtime does not know are logged and ignored when a game is found that way, because Steam
adds `+connect_lobby <id>` to the command line when a player accepts an invitation, and an older macOS adds `-psn_…`; after any command (`--game`, `--pack`, …) they are still mistakes. A development run
(`--game <folder>`) takes the title and the window from `game.wgam` too, but the whole folder stays `res://`. With no `game.wgam` anywhere the runtime exits with code 1 (use `--game <folder>`, `--smoke` or `--help`).

The window gets the application's name, version and identifier from the manifest before it is created (SDL's application metadata: the macOS menu, Wayland's application id, the audio stream's name).
On Linux the icon of the window is `<Icon>`'s file, read from the game's root when it is there; on Windows and macOS it is the executable's icon and the bundle's.

A game without an `<Icon>` has the engine's mark only while it is being developed: `--game <folder>` (and `--run`) show the Weft mark as the window icon, so that a window of a game in progress is not mistaken for something else. An
exported game never has it: its export adds no icon of the engine's, so the window and the file keep what the operating system shows for a program without one. A game's own `<Icon>` always wins.

**From C#:** [Manifests, hot reload, packs and export from C#](../../engine/hosting/content.md#the-game-manifest).
