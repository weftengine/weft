# The game manifest (`game.wgam`)

`game.wgam` sits at the root of a game folder (next to `packages/` and `data/`) and defines its identity, version, window defaults, Steam App ID, entry scene, icon, and default import settings. It is required for exporting and read automatically on launch (`Weft.Runtime --game <folder>` and editor Play). Folders without `game.wgam` still run in development with fallback defaults, but skip mod `gameVersion` checks.

Invalid manifests (schema or validation errors) prevent startup with exit code `2` and file/line diagnostics.

```xml
<Game name="Fixture Game" organization="Weft" version="1.0.0" executable="FixtureGame" identifier="org.weft.fixturegame"
      description="The shipped-game fixture of the CI." copyright="Copyright 2026 The Weft Authors">
  <EntryScene path="scenes/main.wscn"/>
  <Icon path="icon.png"/>
  <Window width="1280" height="720" fullscreen="false" resizable="true"/>
  <ImportDefaults maxSize="2048"/>
</Game>
```

## Schema reference

### `<Game>` attributes

| Attribute | Default | Description |
| --- | --- | --- |
| `name` | *(required)* | Display name, window title, bundle/product name. |
| `organization` | *(required)* | Parent folder for player files and executable company name. |
| `version` | *(required)* | `major.minor.patch` (all three parts); mods check `gameVersion` against this. |
| `engine` | `*` | Allowed engine version range (e.g., `>=0.2`, `^0.2.1`; pre-release tags like `-alpha` ignored). Enforced on run and export ([Versions](../../engine/core/versions.md)). |
| `executable` | Alphanumerics of `name` (`Game` if empty) | Exported binary filename without extension (`[A-Za-z0-9_.-]`, starts with alphanumeric, max 64 chars). |
| `identifier` | `com.<org>.<exec>` | Reverse-DNS ID (`>= 2` lowercase `[a-z0-9-]` segments) for macOS bundle ID and Linux/Wayland app ID. |
| `userFolder` | `name` | Subfolder name under the organization folder for `user://`. |
| `steamAppId` | `0` (none) | Numeric Steam App ID ([Steam](../network/steam.md#app-id-setup-and-notes)). Replaces deprecated `steam_appid.txt`. |
| `description`, `copyright` | empty | Executable and installer metadata. |

### Child elements (at most one each)

All paths must be relative inside the game folder (no `..`, drive letters, or schemes).

| Element | Attributes / Defaults | Description |
| --- | --- | --- |
| `<EntryScene>` | `path="…"` | Scene loaded before package scripts run (also opened by the editor if no previous scene exists). Missing file is an error. |
| `<Icon>` | `path="…"` | Square `.png` (`>= 256` px; `1024` px recommended for macOS). Used for exported platform icons and Linux window icon. |
| `<Window>` | `width` (`1280`), `height` (`720`), `fullscreen` (`false`), `resizable` (`true`) | Initial window settings (`16`–`16384` px). Overridden by player settings or `--size`. |
| `<ImportDefaults>` | `maxSize` (`none` or power of two `32`–`16384`), `rdo` (`false`) | Project-wide fallback texture import settings when `.wimp` omits them ([Asset import](../assets/import.md#texture-settings)). |

## What it drives

**User data directory (`user://`):** Unless overridden by `--user <dir>`, `user://` resolves to `<local app data>/<organization>/<userFolder>` (sanitized):

- **Linux:** `~/.local/share/<organization>/<userFolder>`
- **Windows:** `%LOCALAPPDATA%\<organization>\<userFolder>`
- **macOS:** `~/Library/Application Support/<organization>/<userFolder>`
- **Without `game.wgam`:** `<local app data>/Weft/<game folder name>`

## Editing in the editor

Open **Project > Settings...** to create or edit `game.wgam` with live validation and computed defaults. Saving preserves hand-written comments and formatting, writes atomically (refusing if modified externally), and writes through symlinks. Moving an entry scene or icon does not rewrite its path automatically—update it in Project Settings.

![The upper part of the Project settings window: Game (name, organization, version, description, copyright), Engine, Names of an export with their defaults, Steam and Start and icon with the entry scene main.wscn](../../assets/screenshots/packages/project-settings.png){ width="635" }

![The lower part: the entry scene and icon fields, the window's width, height, fullscreen and resizable, the texture max size, and the Apply, Revert and Reload buttons](../../assets/screenshots/packages/project-settings-bottom.png){ width="635" }
*Project Settings form: **Reload** re-reads `game.wgam`; **Revert** discards unsaved edits.*

## Runtime discovery and icons

- **Exported launch (no CLI command):** The runtime searches next to its executable, then `../Resources` (macOS app bundle). When found, only `data/*.wpak` mounts as `res://`, and unknown launcher arguments (such as Steam `+connect_lobby` or macOS `-psn_…`) are ignored safely. If no manifest is found, it exits with code `1`.
- **Development launch (`--game <folder>`):** Uses `game.wgam` for title, window, and metadata while mounting the whole folder as `res://`.
- **Window icon fallback:** Development runs show the Weft mark if `<Icon>` is omitted; exported builds never embed the Weft mark and show only your `<Icon>` (or the OS default).

**From C\#:** [Manifests, hot reload, packs and export from C\#](../../engine/hosting/content.md#the-game-manifest).
