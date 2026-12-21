# Profiling with Tracy

Tracy is a frame profiler: the program records *zones* (a named span of time on a thread), *plots* (a number a frame), *frame marks* and messages, and a separate viewer draws them on a timeline while
the program runs. It is the first tool to reach for when a frame is too long: unlike the [dev overlay](../devtools.md), it shows what every thread did and in what order, and it costs nothing until a viewer connects.
The rest of the tools are in [Profiling, SIMD and the shipped instruction set](profiling.md#where-to-look).

Weft uses the Tracy **client** only (version 0.15.1, BSD-3-Clause). The viewer is not part of the repository and is not built by it: download the one of the same major and minor version from the
[releases page of Tracy](https://github.com/wolfpld/tracy/releases) (0.15.x), run it and press **Connect**.

## Running it

1. Build as usual (`./build.sh`): the client is a small shared library, `weft_tracy`, built by `./build.sh native` from the vendored source, next to the other native libraries.
2. Run the editor, or `Weft.Runtime --game <folder>`, on CoreCLR or NativeAOT; both load the library if it is beside the program. The editor's **Debug > Profiling with Tracy...** says the same in a window, with the client's
   version, and the top line of the Profiler panel reads **Tracy: connected** or **Tracy: not connected**.
3. Start the viewer on the same machine and connect to `127.0.0.1`. The client listens on **localhost only** (port 8086, and up from there when it is taken, for a second program), so another computer needs an SSH tunnel.

A program that nobody is connected to records nothing (Tracy's on-demand mode): every zone is one atomic read and a return. A viewer that connects late sees the frames from then on, plus the names of the threads and the
program's description (`Weft.Editor 0.x.y`), which the client keeps for it.

There are no call stacks, no sampling and no code transfer: zones are what the engine and scripts write down, which keeps the client small and its cost predictable, and means that nothing is sent over the connection but timings.

### What a shipped game does

A game exported from the editor has **no profiler**: the exporter leaves `weft_tracy` out of the folder (`RuntimeFolder.Ships`), `Profiler.Enabled` is then `false`, and every call below returns at once. This is by design (a player's machine should
not listen on a port, even a local one), and it needs no switch: the library being absent *is* the switch. To profile a shipped build, copy the library from `Bin/native/<rid>` beside its executable.

Configuring the native build with `-DWEFT_TRACY=OFF` (`cmake -S Native -B Bin/native-build -G Ninja -DWEFT_TRACY=OFF`; the CMake option `WEFT_TRACY` is on by default) builds the library with the same entry points as no-ops, for a build that must not contain the client at all: `tr_enabled()` then returns 0 and
`Profiler.Enabled` is `false`. It is a build mode like `Debug` and `Release`, not a feature toggle in the code.

## The C# side

`Weft.Core.Diagnostics.Profiler` is a static class every project can use (`Weft.Core` references the bindings, `Weft.Native.Tracy`). Everything branches on `Profiler.Enabled`, a `static readonly` bool that the JIT and NativeAOT fold,
so with the library missing the calls compile down to nothing worth measuring.

```csharp
using Weft.Core.Diagnostics;

// A place that runs every frame: register it once, begin it with the handle.
private static readonly ProfilerSite s_cull = Profiler.Site("Culling");

void Cull()
{
    using ProfilerZone zone = Profiler.Zone(s_cull);   // ends where the block ends
    zone.Text("1200 draws");                           // optional detail, shown in the viewer
    ...
}

// Anything else: the name is looked up (a dictionary read), still cheap.
using ProfilerZone load = Profiler.Zone("Load scene");

Profiler.FrameMark();                      // one per frame, where the frame ends
Profiler.Plot("Draws", draws);             // a number a frame; Profiler.PlotName gives a handle for a hot one
Profiler.Message("scene loaded");          // an event on the timeline
```

| Member | Does |
|---|---|
| `Enabled`, `Connected`, `ClientVersion` | whether the library is there, whether a viewer is connected right now (only then is anything recorded), the client's version number (1501 is 0.15.1) |
| `Site(name)` | a place for zones; the file, line and member are filled in by the compiler |
| `Zone(site)`, `Zone(name)` | begin a zone; the result is a `readonly struct` that is disposed to end it (`Text`, `Value` add detail) |
| `FrameMark()`, `FrameMark(set)` | the end of a frame, of the main set or of a named one |
| `Plot(name, value)`, `PlotConfig(name, format, ...)` | a plotted number, and how the viewer shows it (number, memory or percentage) |
| `Message(text)`, `AppInfo(text)`, `ThreadName(name)`, `Announce(program)` | a timeline event, the program's description, the name of the current thread; `Announce` does the last two for a program's `Main` |
| `GpuContext(name, ticks, nanosecondsPerTick)` | a GPU timeline (below) |

A zone is balanced by construction (`using`), which Tracy requires: a zone must end on the thread that began it, and zones on a thread nest. The one place that cannot be a `using` is a script's `profiler.begin` and `profiler.end`,
whose pairing the host checks ([Dev tools](../../manual/running/devtools.md#profiling-a-script)).

### Why it starts on its own thread

Tracy calibrates its timer when it starts, which takes about 200 ms; run when the library loads, that would be a visible delay in every start of the editor. The shim (`Native/tracy/weft_tracy.cpp`) uses Tracy's manual lifetime and
delayed initialization: the first call of `tr_enabled()` starts the client on a detached thread, and every other call returns at once until it is ready (a name given to a thread before then is remembered and applied
when it is). Loading the library costs about 0.4 ms. There is no shutdown call: the process ending ends the thread.

## What the engine records

About thirty zones per frame, deliberately coarse (a zone costs a few nanoseconds when nobody listens, but a viewer that is connected pays for each in memory, so there is none in a per-entity loop).

| Where | Zones |
|---|---|
| Runtime and editor loops | `Events and input`, `Update`, `ImGui frame`, `Render frame` (the editor: `Events and file dialogs`, `Project update`, `Editor UI`, `Record and submit frame`) and a frame mark per frame |
| Session (`ScriptSession`) | `Session progress`, `Steam, network and input`, `Animation update`, `Audio update`, `UI update`, `Session end of frame` |
| ECS | `ECS Progress`, one zone for each system (`System <name>`) and task (`Task <name>`) |
| Physics | `Physics update`, `apply changes`, `step`, `drain events`, `write back poses`, `dispatch events` |
| Scripts | `Behaviours on_fixed_update`, `Script tasks and tweens`, `Script deferred tasks`, `Script object cleanup`, `Script devtools gui`, `Hot reload` (when something changed) |
| Rendering | `Render scene`, `Gather render world`, `Build instances`, `Lay out draw commands`, `Cull blended draws`, `Render graph compile`, `Render graph record`, one zone for each render graph pass |
| Graphics | `Begin frame (wait for the GPU)`, `Submit frame`, `Present` |
| Jobs and import | a `Job` zone on each worker thread of the job system (and the workers are named), `Import asset` (with the file as its text) |

Plots: `CPU frame time (ms)`, `Entities`, `Draws` and `Culled draws` (the GPU's counts are those of an earlier frame, see [Rendering](../graphics/rendering.md)), `Lights`, `Bindless sampled images` and `GPU memory allocated (MB)` (from the allocator's budgets; read only while a viewer is connected).

### GPU zones

The Vulkan frame loop already writes a timestamp before and after every render graph pass and section (see `FrameLoop.Timings`). When a viewer is connected, the same stamps are sent to Tracy as a GPU timeline named
`GPU`: a custom context, with one zone for each pass or section, nested the way they were recorded. They sit under the thread list in the viewer, with the pass names as in RenderDoc.

This is an approximation, and the viewer can show it: the GPU clock is not calibrated against the CPU's (that needs `VK_KHR_calibrated_timestamps`, which not every driver has), so the first frame's first tick is aligned with
the CPU time at which it was submitted, and the lanes are placed to within the time the work waited in the queue. Zone *lengths* are exact; where a zone sits against the CPU zones is not. The clock is not corrected for
drift either (over minutes the two lanes may slip), and `timestampValidBits` is not handled (drivers with fewer than 64 bits wrap). A frame that ran out of its 128 timestamps is rebalanced so that its zones still nest.
The Metal frame loop records no timings yet, so it sends no GPU zones.

## Adding zones

- **Put a zone around a phase, not a unit of work.** One zone for "Culling", not one for each draw. If a viewer shows thousands of zones of a few microseconds, remove them: each one is a record that must be sent.
- **Register the site once**: `static readonly ProfilerSite` for anything that runs every frame. `Profiler.Zone("name")` is fine for something rare (a load, an import).
- **A zone is `using`**, in the method that does the work. A zone must end on the thread it began on, so never hold one across an `await`.
- **No work for the profiler's sake**: compute nothing only to show it. Guard text and plots that cost something with `Profiler.Connected`, as the loops do for `Entities` (a count over the world).
- **Names are for people**: a phrase with a capital (`Physics step`), the same on every frame, no numbers in it (a name with a number is a new place every time). Use `zone.Text(...)` for the number.
- **Test the pairing, not the picture**: `Tests/Weft.Core.Tests/ProfilerTests` checks that every call is safe with the profiler off and that the types behave; nothing tests what the viewer draws.

## Cost

Measured in a Release build (Core i7-14700K, .NET 10) with the library present and no viewer connected:

| | Cost |
|---|---|
| `Profiler.Zone(site)` begin and end | 6 ns |
| `Profiler.Zone("name")` begin and end | 4 ns (the name is looked up only while connected) |
| `FrameMark()` | 7 ns |
| a frame with 26 zones (about 0.6 ms of work: 600 bodies, physics, scripts) | about 0.2 µs, 0.03 percent |
| the same program, the whole process, 10 000 frames, library present against absent | +0.5 percent of the fastest runs and +1.7 percent of the median, which is within what a loaded machine varies |

Connected, a zone costs what Tracy documents (a few tens of nanoseconds, and a record sent to the viewer); the numbers above are the cost of *having* the profiler, which is what a development build always pays.

### Machines without an invariant TSC

Tracy reads the CPU's time-stamp counter (TSC), and by default it aborts the program when that counter is not invariant, as on some virtual machines (the macOS x64 CI runner is one). The library is built with `TRACY_TIMER_FALLBACK`: a CPU without the invariant counter gets a slower operating-system clock, and every other CPU still reads the counter, so the zones keep their cost. (`TRACY_NO_INVARIANT_CHECK` would also start the program, but Tracy reads it from the environment, not from the build.)

## Where it is

- `Native/tracy/weft_tracy.{h,cpp}` is the C API (`tr_*`), built with the vendored client from `ThirdParty/tracy` ([ThirdParty](https://github.com/weftengine/weft/blob/main/ThirdParty/README.md) says which tag and how it is built). Function names and the struct `TrZone` are generated into `Weft.Native.Tracy` ([Native libraries](../native/native-libraries.md#tracy-weftnativetracy)).
- `Source/Weft.Core/Diagnostics/` has `Profiler`, `ProfilerSite`, `ProfilerZone`, `ProfilerPlot` and `ProfilerGpuContext`.
- `Source/Weft.Graphics/Vulkan/VulkanFrameLoop.cs` sends the GPU zones (`Slot.SendGpuZones`); `Source/Weft.DevTools/ProfilerLibrary.cs` is the Luau table; `Source/Weft.Editor/Panels/ProfilerPanel.cs` is the panel's status line.
- Tests: `ProfilerTests` (`Weft.Core.Tests`), `TracySmokeTests` (`Weft.Native.Tests`: the library loads, zones, plots and messages are safe with nobody connected, the client version is 1501), `LuauProfilerTests` (`Weft.DevTools.Tests`) and `RuntimeFolderTests` (the exporter does not ship the library).
- To move to a newer Tracy, follow the *update* notes in `ThirdParty/README.md`, regenerate the bindings (`./build.sh bindings tracy`) and change the version the smoke test expects.
