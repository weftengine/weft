# Profiling with Tracy

Tracy is a real-time frame profiler recording thread *zones*, *plots*, *frame marks*, and messages with near-zero cost until a viewer connects. Unlike the [dev overlay](../devtools.md), it shows every thread's full timeline ([Profiling overview](profiling.md#where-to-look)).

Weft vendors only the Tracy **client** (`0.15.1`, BSD-3-Clause); download the matching `0.15.x` viewer from [Tracy releases](https://github.com/wolfpld/tracy/releases) and click **Connect**.

## Running it

1. Run `./build.sh` (`./build.sh native` builds `weft_tracy` from vendored source beside the other native libraries).
2. Launch the editor or `Weft.Runtime --game <folder>` (CoreCLR or NativeAOT). Editor **Debug > Profiling with Tracy...** and the Profiler panel show client version and connection state.
3. Connect the viewer to `127.0.0.1`. The client listens on **localhost only** (port `8086`+); use an SSH tunnel remotely.

On-demand mode records nothing until a viewer connects (zones reduce to one atomic read); late connections still receive thread names and `AppInfo` (`Weft.Editor 0.x.y`). Call stacks, sampling, and code transfer are disabled.

### Shipped builds and build modes

- **Exported games:** The exporter omits `weft_tracy` (`RuntimeFolder.Ships`), making `Profiler.Enabled` `false` so shipped builds never open a port. Copy `weft_tracy` from `Bin/native/<rid>` beside the executable to profile one.
- **No-op native build:** Pass `-DWEFT_TRACY=OFF` (`cmake -S Native -B Bin/native-build -G Ninja -DWEFT_TRACY=OFF`; default `ON`) to stub all entry points (`tr_enabled()` returns `0`).

## C# API

`Weft.Core.Diagnostics.Profiler` (via `Weft.Core` -> `Weft.Native.Tracy`) branches on `static readonly bool Profiler.Enabled`, which JIT and NativeAOT fold away when disabled.

```csharp
using Weft.Core.Diagnostics;

private static readonly ProfilerSite s_cull = Profiler.Site("Culling"); // register hot sites once

void Cull()
{
    using ProfilerZone zone = Profiler.Zone(s_cull);
    zone.Text("1200 draws");
}

using ProfilerZone load = Profiler.Zone("Load scene"); // cold path: dictionary lookup while connected
Profiler.FrameMark();                                  // once per frame
Profiler.Plot("Draws", draws);                         // use Profiler.PlotName for hot plots
Profiler.Message("scene loaded");
```

| Member | Purpose |
| --- | --- |
| `Enabled`, `Connected`, `ClientVersion` | Library presence, active viewer, and client version (`1501` = `0.15.1`) |
| `Site(name)` | Pre-registers a zone site (compiler supplies file, line, member) |
| `Zone(site)`, `Zone(name)` | Begins a `readonly struct` zone ended on `Dispose` (`Text`, `Value`) |
| `FrameMark()`, `FrameMark(set)` | Marks frame end for main or named set |
| `Plot(name, value)`, `PlotConfig(...)` | Records numeric, memory, or percentage plots |
| `Message`, `AppInfo`, `ThreadName`, `Announce` | Timeline events, app info, thread labels (`Announce` sets both for `Main`) |
| `GpuContext(name, ticks, nanosecondsPerTick)` | Creates a GPU timeline context |

`using` guarantees proper same-thread nesting; script `profiler.begin`/`end` pairing is validated by the host ([Dev tools](../../manual/running/devtools.md#profiling-a-script)).

### Deferred initialization

Tracy's ~200 ms timer calibration runs on a detached thread on first `tr_enabled()` (`Native/tracy/weft_tracy.cpp`), keeping library load at ~0.4 ms. Early calls return immediately (thread names queue until ready); process exit ends the thread.

## Engine instrumentation

The engine emits ~30 coarse per-frame zones (none inside per-entity loops):

| Area | Zones |
| --- | --- |
| **Loops** | `Events and input`, `Update`, `ImGui frame`, `Render frame` (editor: `Events and file dialogs`, `Project update`, `Editor UI`, `Record and submit frame`) + `FrameMark` |
| **Session (`ScriptSession`)** | `Session progress`, `Steam, network and input`, `Animation update`, `Audio update`, `UI update`, `Session end of frame` |
| **ECS** | `ECS Progress`, `System <name>`, `Task <name>` |
| **Physics** | `Physics update`, `apply changes`, `step`, `drain events`, `write back poses`, `dispatch events` |
| **Scripts** | `Behaviours on_fixed_update`, `Script tasks and tweens`, `Script deferred tasks`, `Script object cleanup`, `Script devtools gui`, `Hot reload` |
| **Rendering** | `Render scene`, `Gather render world`, `Build instances`, `Lay out draw commands`, `Cull blended draws`, `Render graph compile`, `Render graph record`, per-pass zones |
| **Graphics & jobs** | `Begin frame (wait for the GPU)`, `Submit frame`, `Present`, worker `Job`, `Import asset` |

**Plots:** `CPU frame time (ms)`, `Entities`, `Draws`, `Culled draws` (lagged by GPU readback; [Rendering](../graphics/rendering.md)), `Lights`, `Bindless sampled images`, `GPU memory allocated (MB)` (read only when connected).

### GPU zones

Vulkan forwards `FrameLoop.Timings` timestamps to a `GPU` timeline when connected. Zone durations are exact, but without `VK_KHR_calibrated_timestamps` initial alignment uses submission time and drifts over minutes; `< 64` `timestampValidBits` wraps, and `> 128` timestamps rebalance to keep nesting. Metal records no GPU timings yet.

## Adding zones

- **Instrument phases, not items:** One zone per pass/system, never per draw or entity.
- **Pre-register hot sites:** `static readonly ProfilerSite` for per-frame code; `Profiler.Zone("name")` for rare work.
- **Use `using` on one thread:** Never hold a zone across `await`.
- **Guard expensive metrics:** Wrap costly formatting or counts in `if (Profiler.Connected)`.
- **Use static names:** Capitalized phrases (`Physics step`) without numbers; put dynamic data in `zone.Text(...)`.

## Overhead and TSC fallback

Release (Core i7-14700K, .NET 10), `weft_tracy` present, **disconnected**:

| Operation | Cost |
| --- | --- |
| `Zone(site)` / `Zone("name")` / `FrameMark()` | 6 ns / 4 ns / 7 ns |
| 26-zone frame (~0.6 ms work: 600 bodies, physics, scripts) | ~0.2 µs (0.03%) |
| 10,000 frames (library present vs absent) | +0.5% fastest, +1.7% median |

Built with `TRACY_TIMER_FALLBACK` so VMs without an invariant TSC (e.g. macOS x64 CI) fall back to an OS clock instead of aborting.

## Source layout and tests

- **Files:** `Native/tracy/weft_tracy.{h,cpp}`, `ThirdParty/tracy`, `Weft.Native.Tracy` ([Native libraries](../native/native-libraries.md#tracy-weftnativetracy)), `Source/Weft.Core/Diagnostics/`, `VulkanFrameLoop.cs` (`Slot.SendGpuZones`), `Source/Weft.DevTools/ProfilerLibrary.cs`, `Source/Weft.Editor/Panels/ProfilerPanel.cs`.
- **Upgrading:** Follow `ThirdParty/README.md`, run `./build.sh bindings tracy`, and update `TracySmokeTests`'s version (`1501`).
- **Tests:** `ProfilerTests` (`Weft.Core.Tests`), `TracySmokeTests` (`Weft.Native.Tests`), `LuauProfilerTests` (`Weft.DevTools.Tests`), `RuntimeFolderTests` (exporter omits `weft_tracy`).
