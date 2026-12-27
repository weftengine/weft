# Continuous integration

GitHub Actions builds and tests every pull request and every push to `main`, publishes a release when the version is new, and runs the long checks every night. This page is the map: what runs when, which job owns which tests, and what is reused.

## What runs when

| | Pull request | Push to `main` | Every night | [Release](releases.md) |
| --- | --- | --- | --- | --- |
| Static checks | yes | yes, and whether a [release is due](releases.md#when-to-release) | | yes |
| Linux, Windows, macOS (Apple silicon): tests and NativeAOT | when the engine changed | when the engine changed | | yes |
| Docs | built | built and published | | built and published |
| Prefab fuzz with every seed; macOS (Intel) | | | yes | yes |
| The tag, the archives and the notes | | | | yes |

```text
Static checks ─┬─ Linux ───┬─ Tests ─────┐
               │           └─ NativeAOT ─┤
               ├─ Windows ─┬─ Tests ─────┤
               │           └─ NativeAOT ─┤
               ├─ macOS ───── both ──────┼─ CI passed
               ├─ Docs ──────────────────┤
               └─ Nightly checks ────────┘ └─ Release
                  (a release only)            (a release only)
```

| Workflow | What it is |
| --- | --- |
| `runner.yml` | *CI*, the entry point: calls the ones below. **CI passed** is its last job and the only check that a branch rule needs: it fails when any job failed or was cancelled |
| `static_checks.yml` | what needs no build: the DCO sign-off of a pull request's commits, line endings, Git LFS pointers, [actionlint](https://github.com/rhysd/actionlint), `./build.sh version check`, the documentation's headings. It also finds out whether the engine changed |
| `platform.yml` | one platform, in two parts: **Tests** and **NativeAOT**. They are two parallel jobs on Linux and Windows and one job on macOS, where GitHub has few runners: a job that waits fifteen minutes for one fails |
| `release.yml` | the last job of a push to `main` whose version has no tag yet: it makes the tag and the page, with the archives of this run and the notes of `cliff.toml` ([Releases](releases.md)) |
| `rerun.yml` | when all that went wrong in a run is that GitHub had no runner to give (it has few Macs), it runs those jobs again, up to four times |
| `docs.yml` | `./build.sh docs`; on `main` it publishes the site to the [`weftengine/docs`](https://github.com/weftengine/docs) repository's GitHub Pages |
| `nightly.yml` | what is worth running but not worth waiting for on every push: all the seeds of the prefab fuzz and the GPU tests with synchronization validation, on Linux, and the whole suite on an Intel Mac. A release runs it too, and it can be started by hand |
| `vendored_libraries.yml` | started by hand, to update SDL, OpenAL Soft or GameNetworkingSockets: it runs `ThirdParty/build.sh`, which builds the binaries that upstream does not publish in a form we can ship (`ThirdParty/README.md`) |

**Whether the engine changed** is decided by a list of what no build or test reads (`Docs/`, `mkdocs.yml`, the Markdown files at the root, the issue templates): anything else is the engine. A pull request is compared with its base, and a push to `main` with the last commit whose whole run was green, so a change whose run failed or was skipped over is still tested by the next one.

## Which job owns which tests

Every test has one owner, and the same command runs it on your machine.

| Tests | Owner | By hand |
| --- | --- | --- |
| Every project in `Tests/` | *Tests*, on each platform | `./build.sh test` |
| What ships: the Luau tests in the native runtime, the fixture game (`Tests/Fixtures/ShippedGame`) from its folder, from a pack and exported | *NativeAOT*, on each platform | `./build.sh aot`, then `./build.sh test-shipped` (`--render` to draw too) |
| The archive of a release: unpacked, without .NET, the editor starts, and a game runs and is exported | *NativeAOT*, on each platform | `./build.sh dist`, then `./build.sh test-dist` |
| All 600 seeds of the prefab fuzz | *Nightly* | `WEFT_FUZZ_SEEDS=600 Bin/Weft.Ecs.Tests/Debug/net10.0/Weft.Ecs.Tests -class "*FuzzTests"` |
| The GPU tests with synchronization validation | *Nightly* | `VK_KHRONOS_VALIDATION_VALIDATE_SYNC=true Bin/Weft.Rendering.Tests/Debug/net10.0/Weft.Rendering.Tests -parallel none` (with a recent validation layer: Ubuntu 26.04's 1.4.341 is, and 24.04's 1.3.275 reports hazards that are not there) |

- **The solution is the list of test projects.** `dotnet test --solution Weft.slnx` runs what is in it, and a test (`SolutionTests`) fails when a project in `Tests/` is not.
- **The Luau tests run twice on purpose**: `Weft.Scripting.Tests` runs `Tests/Luau` on the JIT, `test-shipped` in the NativeAOT runtime that games ship with, where different things break.
- **The rendering tests are three projects** (`Weft.Rendering.Tests`, `.Shaders.Tests`, `.RayTracing.Tests`) because `dotnet test` runs projects side by side, and inside one process nearly all of them wait for each other: one Vulkan device
  serves the GPU tests one at a time, and the Slang compiler takes one caller at a time. They are the longest tests, so put a new one where its subject is. GPU tests give their `SceneRenderer` the folder `GpuFixture.ShaderCacheFolder`: without it a renderer compiles its shaders again.
- **Tests are not samples.** Nothing runs `Samples/` and no test depends on one; the solution only builds them.

### What a platform must have

A missing library or device skips a test on your machine. In CI it fails, wherever the job is meant to have it:

| Variable | Set on | Without it |
| --- | --- | --- |
| `WEFT_REQUIRE_NATIVE` | every platform, with the libraries it must load | the tests of a missing library skip |
| `WEFT_REQUIRE_VULKAN` | Linux: lavapipe, Mesa's software Vulkan, with the validation layer | the GPU tests skip (Windows and macOS runners have no usable device) |
| `WEFT_REQUIRE_CLANG` | Linux | the bindings generator's tests skip |
| `WEFT_REQUIRE_METAL_COMPILER` | macOS | the engine's shaders are not compiled by Apple's compiler |
| `WEFT_REQUIRE_METAL` | macOS, when the runner's GPU meets the Metal baseline | the Metal GPU tests skip |

Two groups run nowhere in CI and are started by hand: the tests against a running Steam client (`WEFT_STEAM_TESTS=1`) and those that open a window (`WEFT_WINDOW_TESTS=1`).

### The prefab fuzz

A normal run takes 120 seeds, spread evenly over the 600; the nightly run takes them all. `FuzzSeeds.Regressions` (`Tests/Weft.Ecs.Tests/FuzzSeeds.cs`) holds every seed that has found a bug, and those run always. When a seed fails, the
test's name has it (`(seed: 326)`):

1. `WEFT_FUZZ_SEED=326 Bin/Weft.Ecs.Tests/Debug/net10.0/Weft.Ecs.Tests -class "*FuzzTests"` replays it alone.
2. Fix the bug, with a test of its own for the case: a seed replays the same edits only until the generator changes.
3. Add the seed to `FuzzSeeds.Regressions`.

## What is built once, and what is not

- **The native libraries** (`Native/`: Jolt, RmlUi, Luau...) are cached. The key is the git trees of `Native/` and `ThirdParty/`, the setup recipe and the runner's image (its compiler and SDK); only an exact match is used, and a new image or a changed source builds them again. They are saved as soon as they are built, so a test that fails later does not cost the next run the build.
- **Git LFS objects** are cached by object id, so a push does not spend the repository's bandwidth.
- **The C# is built by each job**, on purpose. A NativeAOT publish compiles it again even straight after a build of the solution (it is another configuration), so *Tests* and *NativeAOT* have nothing to share. The
  outputs of the test projects are over a gigabyte compressed: handing them from job to job costs more than building them.
- **The artifacts** of a run (kept 14 days): `weft-<rid>` is the archive of a release, which the *Release* job publishes as it was tested and which lets people try any commit; `export-<rid>` is the exported fixture game, for people.

`.github/actions/setup` is all of that preparation; every job that builds uses it.

## Changing it

- A new test project goes into `Weft.slnx`, and that is all.
- A new check of what ships goes into `Tests/shipped-game.sh`, not into a workflow: all the platforms then have it, and so do you.
- A check that takes minutes, or that may fail for reasons outside the change, goes into `nightly.yml`.
- To require CI on a branch, require **CI passed** only. The other jobs may be skipped, and their names may change.

## Reproducing a failure

Linux needs `mesa-vulkan-drivers` and `vulkan-validationlayers` for the GPU tests; `WEFT_GPU=llvmpipe` picks lavapipe on a machine that has a GPU too, and `WEFT_REQUIRE_VULKAN=1` makes a missing device an error. A GPU test that skips on Windows or macOS ran on Linux.
