# Native libraries

Our C APIs over the C and C++ libraries of `ThirdParty/`, and the CMake build that makes each of them one shared library (`./build.sh native`). What each library is for: `Docs/engine/native/native-libraries.md`.

## Patches of vendored sources

`ThirdParty/` holds the sources as upstream shipped them. A change that we need goes into a patch file, `Native/<library>/patches/NNNN-what-it-does.patch`. `weft_patched_sources` (`CMakeLists.txt`) copies the files into
the build directory, applies the patches to the copies in the order of their names, and the copies are compiled. A patch that does not apply exactly stops the build with its name and git's message.

| Library | Patches |
|---|---|
| `audio_decode` (stb_vorbis) | `audio_decode/patches/` |
| `flecs` | `flecs/patches/` |
| `imgui` (Dear ImGui) | `imgui/patches/` |
| `recast` (Detour, DetourTileCache) | `recast/patches/` |
| `rmlui` (RmlUi) | `rmlui/patches/`; they use `rmlui/weft_scripts.h` |
| `rmlui` (QuickJS-NG) | `rmlui/quickjs-patches/` |

To add a patch, or to make one again after an update of the library:

1. Copy the library's folder out of the repository, `git init` there and commit it. Apply the patches that come before yours (`git apply <patch>`), and commit.
2. Make the change. One patch is one reason.
3. Write a first line `<library>: <what the patch does>` and why it is needed into the new file, an empty line, and the output of `git diff` after it.
4. `./build.sh native`, and run `Tests/Weft.Native.Tests`: each patch has a test there that fails without it, where a test can show it.

When upstream has the fix, delete the patch. A library without patches is compiled from `ThirdParty/` directly.
