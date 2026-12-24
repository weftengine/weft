# Help wanted

Weft is developed on Linux/Vulkan and CI-checked on Windows and macOS, leaving platform- and hardware-specific tasks open. Read [CONTRIBUTING.md](https://github.com/weftengine/weft/blob/main/CONTRIBUTING.md) and open an issue or discussion before starting big changes.

## Metal backend

- **Status:** `Native/metal_c`, `Weft.Native.Metal`, MSL compilation, and `Weft.Graphics.Metal` build in CI, but GitHub macOS runners lack Metal 3—**no Metal GPU test has ever run**.
- **Needs:** macOS 15+ with Metal 3 + tier 2 argument buffers (Apple silicon or 2017+ Intel Mac).

| Task | Where to look | Done when |
| --- | --- | --- |
| **Bring up GPU tests:** Run `--gpu-info`, `WEFT_REQUIRE_METAL=1 ./build.sh test`, viewer, and samples. | [Metal on a Mac](../engine/graphics/metal.md), `Source/Weft.Graphics/Metal/`, `Native/metal_c/` | GPU tests pass with no skips; viewer renders courtyard |
| **Measure reference tolerance:** Current bound (mean 2, worst 64 vs Mesa) is a guess. | `GpuTest.ReferenceTolerance` (`Tests/Weft.Graphics.Tests/GpuFixture.cs`) | Tightened to measured Mac bounds or Metal references added |
| **Auto-exposure on Metal:** Check MSL `InterlockedAdd` (pointer + groupshared) and fast-math `isnan`. | `exposure.slang`, `tonemap.slang`, `MetalShaderTests.cs`, `ExposureTests` | `MetalShaderTests` includes `exposure.slang`; `ExposureTests` passes |
| **GPU timings:** Populate `FrameLoop.Timings` with `MTLCounterSampleBuffer`. | `MetalFrameLoop`, `MetalDevice.SupportsTimestamps`, `weft_metal.h` | `GpuScopesAreTimedAndLabelled` runs unskipped and passes |
| **Shader library cache:** Cache `newLibraryWithSource` via `MTLBinaryArchive`. | `MetalDevice.CreateComputePipeline`, `CreateGraphicsPipeline` | Second startup skips compilation |
| **Metal GPU CI runner:** Point `macos_builds.yml` at a self-hosted Mac (probe already sets `WEFT_REQUIRE_METAL=1`). | `.github/workflows/macos_builds.yml` ("GPUs (Metal probe)") | Metal tests are required in CI |
| **Ray tracing on Metal:** Add `MTLAccelerationStructure` (`BuildBlas`, `BuildTlas`) and bindless `tlas` (`rt.slang` is ready). | `Source/Weft.Graphics/Metal/`, [Ray tracing](../engine/graphics/ray-tracing.md), `RayTracingTests.cs` | `SupportsRayQuery` is `true` and `RayTracingTests` passes |
| **Verify Intel (`osx-x64`) NativeAOT:** Built in CI, never run on hardware. | `weft-osx-x64` artifact | Fixture game, sample, and Luau tests run |

## Windows testing

- **Status:** CI runs headless Release tests on software GPUs; editor, samples, and GPU tests have not run on real Windows hardware.
- **Needs:** Windows 10/11 with a Vulkan 1.3 GPU (AMD, NVIDIA, Intel, or Windows on Arm).

| Task | Done when |
| --- | --- |
| Run `./build.sh test`, viewer sample, and `dotnet run --project Source/Weft.Editor -- Samples/Mods/game`; include `--gpu-info`. | Issues filed per bug, or "works" note with GPU/driver |
| Check controllers, high-DPI, multi-monitor, and fullscreen (Linux-tested only). | Breakages reported or fixed |
| Test `./build.sh aot` ([Building](../getting-started/building.md)). | Fixture game and Luau tests run from published binary |

## Game export on real hardware

`Weft.Runtime --export <game folder> <out dir> --target <linux-x64|win-x64|osx-arm64|osx-x64>` (`./build.sh export`) is tested only on Linux with synthetic binaries. Needs Windows 10/11, Apple silicon Mac, and an older Linux distro (CI release runtimes also need building on the oldest supported distro).

| Platform & task | Where to look | Done when |
| --- | --- | --- |
| **Windows:** Export `Tests/Fixtures/ShippedGame` (`win-x64`, NativeAOT) and double-click `.exe`. | `Docs/manual/export/index.md`, `Source/Weft.Export/Windows/` | No console window; icon & Details version appear; loader accepts image |
| **macOS:** Export `osx-arm64`; run `codesign --verify --strict --verbose=4` on copied binary, `plutil -lint Contents/Info.plist`, launch `.app`. | `Source/Weft.Export/Mac/`, `Docs/manual/export/index.md` | Signature verifies and `.app` runs on Apple silicon |
| **Linux:** Run exported folder on oldest distro available (glibc check). | `Docs/manual/export/index.md` | Runs without `LD_LIBRARY_PATH`, or missing lib/glibc reported |

## Reviewing and expanding

- **Reviewing:** `unsafe`/interop (`Weft.Interop`, binding layout checks, `Native/` shims), public APIs, shaders, and Manual accuracy.
- **Expanding:** Features within [CONTRIBUTING.md](https://github.com/weftengine/weft/blob/main/CONTRIBUTING.md) scope—rendering, editor panels/workflows, samples, Luau API, and `Samples/Benchmarks` performance work (include tests and Manual docs; ask first if large).

## Known intermittent issue

`Weft.Ecs.Tests` intermittently crashed with `SIGFPE` on a non-main thread on the experimental Intel macOS CI runner; open an issue with the crash report if reproduced.
