# Runtime and Luau tests

`Weft.Runtime` is the game executable (CoreCLR in dev builds, NativeAOT when published via `./build.sh aot`). It launches shipped games, runs loose project folders during development, hosts dedicated servers, runs Luau tests, and inspects binary assets.

## Command-line reference

| Command / Flag | Purpose |
| --- | --- |
| *(no arguments)* | Runs the shipped game beside the executable (`game.wgam` + `data/*.wpak`; `../Resources` on macOS). |
| `--game <dir> [--user <dir>]` | Runs a loose game folder (its packages, mods, and assets). Supports `--watch` ([Hot reload](hot-reload.md)). |
| `--run <file.luau>` | Runs a single script with a `world` global. |
| `--server` | Dedicated server mode (no window/GPU, ~60 Hz real-time loop until `game.quit()`, `Ctrl+C`, or `SIGTERM`). |
| `--host <port>` / `--connect <host:port>` | Hosts or joins a [replication](../network/replication.md) session. |
| `--net-lag <ms>` / `--net-loss <0-1>` | Simulates outbound network latency and packet loss. |
| `--scene <file.wscn>` / `--exit-on-disconnect` | Overrides entry scene; exits when disconnected from server. |
| `--headless [--frames <n>]` | Runs without a window or GPU (`n` defaults to `1`). |
| `--headless --screenshot <out.png>` | Offscreen GPU render at fixed 1/60 s step; writes the final frame as PNG. |
| `--headless --record <dir> [--record-every <n>]` | Offscreen render writing `frame-000000.png`, ... every `n` frames (`ffmpeg` turns them into GIF/video). |
| `--size <w>x<h>` / `--overlay` / `--gpu <name>` | Window/output resolution (`1280x720`), include the dev overlay in screenshots and in the window of an exported game (`--game` and `--run` always have it in theirs), select GPU. |
| `--debug` / `--debug-port <n>` / `--debug-wait` | Starts the [Luau DAP debugger](../scripting/debugging.md). |
| `--luau-test <dir> [--luau-filter <text>]` | Runs all `*.test.luau` files under `<dir>`. |
| `--luau-defs <dir>` | Writes `weft.d.luau`, `weft-ui.d.ts`, and `engine/*.luau` stubs for `luau-lsp` and JavaScript UI editors ([Scripting](../scripting/scripting.md#definitions-for-the-editor)). |
| `--export <game> <out> --target <rid> [--cooked]` | Builds a standalone game folder ([Exporting a game](../export/index.md#export-from-the-cli)). |
| `--dump <file> [--ktx2 <out.ktx2>]` | Inspects `.wtex`, `.wmdl`, `.wpak`, or cooked XML (`WXMB`); optionally extracts `.wtex` to KTX2. |
| `--workshop-upload <mod dir> [--confirm]` | Publishes a mod to Steam Workshop (dry-run without `--confirm`). |
| `--version` / `--smoke` | Prints engine version/ABI; runs NativeAOT native-binding smoke checks. |

**Exit codes:** `0` success, `1` bad arguments / missing files / test failure, `2` runtime/script/GPU error, `3` Vulkan validation errors.

## Shipped games vs. development

- **Shipped (no command):** Mounts only `data/*.wpak` as `res://` (loose files next to the binary are ignored). Window title/size come from `game.wgam` (`--size` overrides). Pack keys come from the [embedded export key](../export/index.md#export-from-the-cli) or `WEFT_PACK_KEY`. `--watch` is unavailable; `--user`, `--headless`, `--debug*`, and capture flags still work.
- **Dedicated server:** Use `Weft.Runtime --game MyGame --server` (incompatible with `--screenshot`, `--record`, `--overlay`, `--path-trace`). Scripts check `game.is_dedicated_server()` and `game.host_port()`.

### The dev overlay in an image

Pass `--overlay` with `--headless --screenshot` to capture frame timing and per-pass GPU breakdown in screenshots:

```sh
Weft.Runtime --game <folder> --user /tmp/user --headless --screenshot overlay.png --frames 40 --size 1280x720 --overlay
```

![The dev overlay's Weft window: the GPU's name, a frame-time graph, a stacked graph of the GPU passes, and a table of passes (local shadows, depth prepass, GTAO, forward, TAA, luminance histogram, bloom) with their milliseconds](../../assets/screenshots/running/dev-overlay.png){ width="360" }

*Frame and GPU pass breakdown captured headless at 1280×720 (`--overlay`).*

## Luau tests

`--luau-test <dir>` discovers and executes every `*.test.luau` recursively (ignoring dot-prefixed folders), each in an isolated VM using `@engine/test`:

```lua
local test = require("@engine/test")

test.describe("health", function()
	test.it("drops when hit", function()
		local world = test.world()
		local Health = world:component("Health", { hp = "i32" })
		local hero = world:create_entity()
		world:set(hero, Health, { hp = 10 })
		world:system("Poison", { Health }, function(_, h) h.hp -= 1 end)

		test.frames(3)
		test.expect(world:get(hero, Health).hp).toBe(7)
	end)
end)
```

- **Matchers:** `toBe`, `toEqual` (deep), `toBeNear(n, eps)`, `toBeTruthy`, `toBeFalsy`, `toBeNil`, `toThrow(text?)`, `toContainText(text)`, each negatable with `.never`.
- **Filtering & limits:** `--luau-filter <text>` matches `describe > case` names. Cases fail if they exceed 100,000 frames or the 10 s call budget.
- **Fixtures:** If a `fixture/` folder sits beside the test file, `assets` is exposed read-only as `res://` (with schemas in `fixture/schemas`).

## Inspecting artifacts (`--dump`)

`--dump <file>` prints binary asset metadata and verifies CRC-32C block checksums without needing a GPU or game folder:

- **`.wtex` / `.wmdl`:** Prints container header, UID, import hash, block table, and `META` (mip table, meshes, materials, nodes, sockets). Use `--ktx2 <out.ktx2>` on `.wtex` to export an uncompressed KTX2 image.
- **Cooked XML (`WXMB`):** Prints reconstructed XML text (capped at 16M chars with control chars escaped).
- **`.wpak`:** Lists contained files (set `WEFT_PACK_KEY` for encrypted packs).

## The `game` script global

| Call | Description |
| --- | --- |
| `game.quit()` | Ends the run cleanly at the end of the current frame; in the editor, it does what **Stop** does. |
| `game.set_time_scale(scale)` / `game.time_scale()` | Sets/gets the game-clock multiplier (`0`–`100`; [Tasks](../scripting/tasks.md#time-scale)). |
| `game.is_dedicated_server()` / `game.host_port()` | Checks `--server` mode and `--host` port. |
| `game.set_escape_quits(bool)` | Disables (`false`) or enables (`true`, default) closing windowed runs with `Esc`. |

**From C#:** [Weft.Host and the session](../../engine/hosting/runtime.md).
