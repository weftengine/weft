# Runtime and Luau tests

`Weft.Runtime` is the game host: one executable, CoreCLR in dev builds and NativeAOT when shipped (`./build.sh aot` publishes it to
`Bin/publish/runtime`). Its command line is parsed by hand so that it stays AOT-safe.

```text
Weft.Runtime                                      run the game next to the program (its game.wgam and data/*.wpak); see below
Weft.Runtime --version                            print the engine's version: Weft 0.2.0-alpha (abc1234) linux-x64 NativeAOT
Weft.Runtime --smoke                              load the native libraries and run the smoke tests
Weft.Runtime --luau-test <folder> [--luau-filter <text>]
Weft.Runtime --run <file.luau> [--frames <n>]     a script with a `world` global, in a window (until it is closed, or n frames)
    --headless                                    no window and no GPU: n frames (default 1)
    --headless --screenshot <file.png>            no window, rendered on the GPU: the last frame as an image
    --headless --record <folder> [--record-every <n>]  the same, every n-th frame (default 1) as a numbered image in the folder
    --size <w>x<h>  --overlay  --gpu <name>       the window or image size (1280x720), the dev overlay in images, which GPU
Weft.Runtime --game <folder> [--user <folder>]  a game: its packages and mods (see Packages and mods), then the same loops as --run
    --server                                      a dedicated server: no window and no GPU, real time, until quit (see A dedicated server)
    --host <port>  --connect <host:port>           host or join a replication session (see Replication)
    --net-lag <ms>  --net-loss <0-1>              a bad network on what this program sends
    --scene <file.wscn>  --exit-on-disconnect      the first scene instead of the entry scene; quit when the server is gone
    --debug  --debug-port <n>  --debug-wait        the Luau debugger's server for an editor to attach to (see Debugging scripts)
Weft.Runtime --export <game folder> <out> --target <rid> [--cooked]  export the game as a folder that runs on its own (see Exporting a game)
Weft.Runtime --dump <file> [--ktx2 <out.ktx2>]    write an artifact as text: its header, UID, import hash, blocks and META; a .wtex also as a KTX 2 file (see Dumping an artifact)
Weft.Runtime --workshop-upload <mod folder> ... publish a mod folder as a Steam Workshop item (only describes it without --confirm; see Steam)
Weft.Runtime --luau-defs <folder>                 weft.d.luau and the engine's Luau modules, for luau-lsp
```

Exit codes: 0 fine, 1 bad arguments, missing files or failed tests, 2 a script or the engine failed (including Vulkan and window errors), 3 the Vulkan validation
layer reported errors.

## Running a shipped game

With no command, the runtime is a game: it looks for a `game.wgam` in the folder of its own executable (and, for a macOS app, in `../Resources`, where `Name.app/Contents/MacOS/<exe>` keeps it
beside `data/`) and runs that game. The game is its packs: only `data/*.wpak` are mounted as `res://`, so loose files next to the executable are not part of it and scripts cannot read them
(`--game <folder>`, the development run, still mounts the folder). The window, its title and its size come from `game.wgam` (`--size` wins), and the packs' key from the executable, where an [export](../export/index.md#export-from-the-cli) wrote it, else from the environment (`WEFT_PACK_KEY`).
`--user`, `--headless`, `--frames`, `--size`, `--gpu`, `--screenshot`, `--record` and `--overlay` work as they do for `--game`; `--watch` does not (there are no loose files to watch); `--debug`, `--debug-port` and `--debug-wait` do (see [Debugging scripts](../scripting/debugging.md)).
See [The game manifest](../packages/game-manifest.md#how-the-runtime-finds-it).

The tests that go with it are `--smoke`, which proves under NativeAOT that every native library loads through its bindings and that the generated registry and the scripting layer work (CI runs it
on the published runtime). Without a `game.wgam` next to the program and without a command, the runtime prints `No game.wgam next to the program` and exits with 1.

The globals a script sees (`input`, `physics`, `audio`, `steam`, `net`) are described with each system. How a session wires them into a frame, and what `Weft.Host` is, is in [Weft.Host and the session](../../engine/hosting/runtime.md).

## The frame loop of `--run`

Each frame steps the world, runs an ImGui frame in which the scripts' `devtools.on_gui` functions draw, and draws that over a cleared background. There are
three loops, which differ only in where the frame goes (`RuntimeLoop`):

- **A window** (the default): an SDL window with a Vulkan swapchain, set up as the [viewer sample](../../getting-started/samples/viewer.md) does it. ImGui gets the window's input, so the
  panels are live, and the dev overlay is on (F1 toggles it). Esc, closing the window, or `--frames` ends it. The time step is the real one, capped at a quarter second.
- **`--headless --screenshot`**: no window, an offscreen image of `--size`, and a fixed 1/60 s step, so that frame n always looks the same. The last frame is
  written as a PNG (the folder of `<file.png>` is created when it is not there). The overlay is left out unless `--overlay`, because its timings change from run to run. CI renders the fixture game (`Tests/Fixtures/ShippedGame`) this way on lavapipe.
- **`--headless --record <folder>`** renders the same way and writes the picture of every n-th frame (`--record-every`, default 1) as `frame-000000.png`, `frame-000001.png` and so on in the folder, which is how the animated pictures of
  this manual are made: `ffmpeg -framerate 15 -i frame-%06d.png out.gif` turns them into an animation (`--screenshot` can be given as well, for the last frame). A 60 frames-per-second run with `--record-every 4` is 15 images per second of game time.
- **`--headless`**: no window and no GPU. The frames run and nothing is shown, but everything a script does with `imgui` runs. This is what CI runs on machines
  without Vulkan.

The scripts' `imgui` calls do nothing outside an ImGui frame, so the same script works in all three.

### A dedicated server

`--server` (with `--game`, or with no command for a shipped game) runs a game as a server for [replication](../network/replication.md): like `--headless` it opens no window and uses no GPU, but it does not stop after a number of frames
unless `--frames` says so. It runs in real time at about 60 frames a second (the step capped at a quarter second, so that a stopped process does not make a leap), and ends on `game.quit()`, on Ctrl+C and on SIGTERM. Its scripts see
`game.is_dedicated_server()` as true, and decide for themselves to call `replication:host(port)`; `--host <port>` says which port, which they read as `game.host_port()` (see [Host or join, as asked](../network/replication.md#host-or-join-as-asked)). `--server` does not go with `--screenshot`, `--record`, `--overlay` or `--path-trace`.

```sh
Weft.Runtime --game MyGame --server
```

### The dev overlay in an image

`--overlay` puts the dev overlay in the picture, so a headless run can show what the overlay shows: the frame time and the GPU's passes, one row each, with the milliseconds they took.

```sh
Weft.Runtime --game <folder> --user /tmp/user --headless --screenshot overlay.png --frames 40 --size 1280x720 --overlay
```

![The dev overlay's Weft window: the GPU's name, a frame-time graph, a stacked graph of the GPU passes, and a table of passes (local shadows, depth prepass, GTAO, forward, TAA, luminance histogram, bloom) with their milliseconds](../../assets/screenshots/running/dev-overlay.png){ width="360" }

*The Frame and GPU passes sections of the overlay, cropped from a 40-frame run at 1280x720 on a software Vulkan driver (llvmpipe), which is why the passes take milliseconds and the frame time is a fixed 16.00: a headless run steps by 1/60 s whatever the machine does. The passes are those of the [render graph](../graphics/index.md#what-a-frame-is-made-of).*

What a frame does before the render is in [One frame](../scripting/scripting.md#one-frame): Steam and the network, input, physics, the world's systems and behaviours, animation, tasks and tweens, audio and the UI, then the picture.

## Luau tests

`--luau-test` runs every `*.test.luau` under a folder, sorted, skipping folders that start with a dot. Each file gets a VM of its own, so one file's
globals, modules and worlds cannot touch another's; the file may `require` anything under the folder, with the `@engine/test` library:

```lua
local test = require("@engine/test")

test.describe("health", function()
    test.it("drops when hit", function()
        local world = test.world()                      -- this case's own World, destroyed after it
        local Health = world:component("Health", { hp = "i32" })
        local hero = world:create_entity()
        world:set(hero, Health, { hp = 10 })
        world:system("Poison", { Health }, function(_, health) health.hp -= 1 end)

        test.frames(3)                                   -- three frames of that world

        test.expect(world:get(hero, Health).hp).toBe(7)
    end)
end)
```

A file's `describe` bodies run as it loads and collect its cases; the cases then run in order, one frame at a time, each in a coroutine. An error in a `describe` body
is reported as a failure named after it. Expectations are `toBe`, `toEqual` (deep), `toBeNear(n, epsilon)`, `toBeTruthy`, `toBeFalsy`, `toBeNil`, `toThrow(text)` and
`toContainText(text)`, and `.never` negates any of them. `print` goes to the output. `--luau-filter text` runs the cases whose full name (`describe > case`) contains it.
A case that waits for more than 100 000 frames, or one call that outlives the 10 s time budget, fails the file.

The output, and the same from code (`LuauTestRunner.Run`):

```text
ok   ecs.test.luau (8 passed)
FAIL bad.test.luau (1 passed, 1 failed)
  - group > fails
    bad.test.luau:5: expected: 1 to be 2

Luau tests: 9 passed, 1 failed, in 2 files (0.02 s).
```

The engine's own Luau tests are in `Tests/Luau`. They run in `dotnet test` (in the JIT build) and in CI against the published NativeAOT binary.

A test run by the runtime has no game, so a test that reads assets (`assets:load_data`) has a folder named `fixture` beside it: the runtime gives its VM the global `assets` over that folder, read-only, with the
folder as `res://` and the schemas in its `schemas` folder (`ScriptSession.InstallTestAssets`; `LuauTestRunner.Run` calls a `prepare` action with each file's VM). A host that gives a test no `assets` (the scripting
tests') leaves the global nil, and a test that needs it checks `if assets == nil then return end`, as the settings tests do for `Settings`.

## Editor definitions

`--luau-defs <folder>` writes `weft.d.luau`, the API from the registry (see [Scripting](../scripting/scripting.md#definitions-for-the-editor)), and `engine/<name>.luau`, copies of the engine's
modules, so that luau-lsp can resolve `require("@engine/test")`. A project's `.luaurc` points the `engine` alias at that folder; at run time the alias is built in.

## Dumping an artifact

`--dump <file>` writes a binary file as text on the standard output, to see what an import made or why a file is refused. It needs no window, no GPU and no game folder.

- A file on the [common container](../../engine/content/binary-formats.md#common-binary-container) is written as its header (the magic and version, the flags, the asset's UID, the import hash), its block table (kind, codec,
  alignment, offset, stored and raw size, CRC-32C, and whether the CRC holds: `ok`, or `BAD` with the reason, so that one damaged block does not hide the rest), and then its `META` as `name = value` lines
  by the dumper that the format registered (`AssetDumpers.Register`). A format that has none shows the size of its `META`.
- A `.wtex` texture's `META` is its shape, payload, flags, group, channels and sampler, with one line for where each mip level is (the [wtex](../../engine/content/binary-formats.md#wtex-texture-v1) dumper). `--dump x.wtex --ktx2 out.ktx2` also writes
  the texture as a KTX 2 file, the same level bytes without supercompression, to open it in a KTX tool or in libktx; it is refused (exit 1) for a file that is not a `.wtex` and when `out.ktx2` is the file that is dumped,
  and `--ktx2` without `--dump` is a command line error.
- A `.wmdl` model's `META` is its name and bounds, its textures with their UIDs, its materials (UID, parameters, remap), its meshes with the blocks that hold their vertices and indices, its nodes, lights and sockets
  (the [wmdl](../../engine/content/binary-formats.md#wmdl-model-v6) dumper); the block table before it shows the `V000`, `I000`… geometry blocks and whether their checksums hold.
- A block with a codec whose raw size is over 64 MiB is listed as `not checked`: a dump does not decode what a hostile file could make it decode.
- A dumper that fails on a `META` that makes no sense to it is reported on a line and the dump ends there.
- Cooked XML (`WXMB`) is written as the XML it holds, as at most 16 million characters (a cooked file shares its strings, so a small one can expand a great deal), with every control character as a
  numeric entity so that a file cannot write escape sequences to the terminal.
- A `.wpak` is written as its list of files. An encrypted pack needs `WEFT_PACK_KEY`; a plain one is listed whatever the variable holds, and the key is never written out.

Exit codes: 0 fine, 1 the file does not exist or is not a valid file of these kinds (a damaged or foreign `.wpak` too; the message names the file and what is wrong), 2 it could not be read.

## What a game asks of the program

The script table `game` is for a game that runs inside `Weft.Runtime`: `game.quit()` ends the run at the end of the frame (a menu's Quit; a headless run stops too), `game.set_time_scale(scale)` and `game.time_scale()` change how fast game time runs next to real time ([Tasks and game time](../scripting/tasks.md#time-scale)), `game.is_dedicated_server()` says whether the program was started with `--server`, and `game.set_escape_quits(false)` stops the Escape key from ending a run in a window, which is the default so that a script or a sample can be closed: a game whose Escape opens its own menu turns it off. See the [UI sample](../../getting-started/samples/ui.md).
