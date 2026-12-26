# Download

Every version of the engine is on the [releases page](https://github.com/weftengine/weft/releases), with what changed and one archive per system. It needs no .NET and no compiler.

| Your system | Archive | You need |
| --- | --- | --- |
| Linux (x64) | `weft-<version>-linux-x64.tar.gz` | glibc 2.38 or later (Ubuntu 24.04, Debian 13, Fedora 39), the ICU library (`libicu`, which desktop systems have), a GPU and driver with Vulkan 1.3 |
| Windows (x64) | `weft-<version>-win-x64.zip` | Windows 10 or later, a GPU and driver with Vulkan 1.3. Networking also needs the [Visual C++ runtime](https://aka.ms/vs/17/release/vc_redist.x64.exe), which many programs install |
| Mac (Apple silicon, Intel) | `weft-<version>-osx-arm64.tar.gz`, `weft-<version>-osx-x64.tar.gz` | macOS 15 or later. **Drawing on a Mac has never been tested**: see [Metal](../engine/graphics/metal.md) |

Unpack it anywhere and start `editor/Weft.Editor`. It opens the start screen, where **New project...** makes a game folder; [Your first game](first-game.md) goes on from there.

| In the archive | What it is |
| --- | --- |
| `editor/` | [The editor](../manual/editor/index.md) |
| `runtime/` | The runtime that games ship with: `Weft.Runtime --game <folder>` [runs a game](../manual/running/runtime.md), and the editor [exports](../manual/export/index.md) with it. To export for another system, take the `runtime/` folder of that system's archive |
| `licenses/` | The notices of the libraries that come with the engine |

`SHA256SUMS`, next to the archives, has their checksums. The programs are not signed yet: Windows asks before it starts them (**More info > Run anyway**), and on a Mac run `xattr -dr com.apple.quarantine <folder>` once.

The engine is an alpha: a version may break what the one before it made, and the notes say so under *Breaking changes*. To change the engine itself, [build it from source](building.md).
