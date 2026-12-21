# Exporting a game

An export turns a game folder into a folder that runs on its own: the runtime built for a platform, renamed to the game's executable name, its native libraries and compiled shaders, the game's files in
`data/game.wpak`, and the game's `game.wgam`. It is made from the command line (`Weft.Runtime --export`, wrapped by `./build.sh export`), from the editor (*Project > Export...*, see [From the editor](#from-the-editor)) or from code (`GameExporter` in `Source/Weft.Export`).

```sh
./build.sh aot                                                          # publish the runtime for this machine: Bin/publish/runtime
./build.sh export Tests/Fixtures/ShippedGame Bin/export/linux --target linux-x64 --cooked
Bin/export/linux/FixtureGame                                           # runs from anywhere, with no environment variable
```

```text
Weft.Runtime --export <game folder> <out folder> --target <rid> [--cooked] [--runtime <dir>] [--console]
```

| | |
| --- | --- |
| `<game folder>` | the game: a folder with a [`game.wgam`](../packages/game-manifest.md). Before anything is written the export checks the materials' [custom shaders](../graphics/custom-material-shaders.md#the-export-check) (`GameExporter.Export` does it itself, so the command and the editor give the same answer): one with no usable compiled artifact that cannot be made here is an error (exit code 2). It is only read, except for the cache of [cooked textures](#cooked-textures) that a cooked export keeps in `imported/.cooked/`. |
| `<out folder>` | where the export goes: it does not exist, is empty, or holds an earlier export, which is then replaced (see [The output folder](#the-output-folder)). Anything else is an error, so that nothing of yours is deleted. It cannot be inside the game folder, nor contain it (also when a link hides it). |
| `--target <rid>` | the platform: `linux-x64`, `win-x64`, `osx-arm64` or `osx-x64` (the platforms the engine has complete native libraries for). Anything else is an error that lists these. |
| `--cooked` | pack the [imported](../assets/import.md) artifacts and the [cooked](../packages/packs.md#making-one) documents instead of the sources they replace (the game is imported first, in a copy), and the textures in the [form the target's GPUs sample](#cooked-textures). |
| `--runtime <dir>` | the folder the runtime for the target was published to. Default: the folder of the running program when it is the NativeAOT runtime, else the `Bin/publish/runtime` above the program or the current folder. |
| `--console` | Windows only: keep the console subsystem, so that the game opens a console window (to read its log). Without it the program is a windowed one, see [Windows](#windows). |

Exit codes: 0 fine, 1 bad arguments (an unknown target, a bad `WEFT_PACK_KEY`), 2 the export failed (the message says why). Warnings are printed to stderr, for example that no key is set.

## What is left out

An export never contains the profiler: `weft_tracy`, the Tracy client that development builds load ([Profiling with Tracy](../../engine/core/tracy.md)), is not copied, so a player's game opens no port and the profiling calls in its scripts do nothing.

## Where the runtime for a platform comes from

The runtime is a NativeAOT program, so it can only be built on its own operating system (`./build.sh aot`), and the folder that command publishes already holds every native library of that platform. An
export copies from such a folder. It reads the header of the program in it (PE, ELF or Mach-O, with its processor) and refuses a folder of another platform with what to do:

```text
/path/runtime holds a linux-x64 runtime; --target win-x64 needs one published for win-x64 (./build.sh aot on that operating system, or the CI artifact weft-win-x64), passed with --runtime <dir>.
```

So exporting for the machine you are on needs nothing but `./build.sh aot`; exporting for another platform needs a runtime published there (or downloaded from CI) and `--runtime`. A macOS runtime has to
be a thin binary for one processor, not a universal one. Left out of the copy: debug files (`*.pdb`, `*.dbg`, `*.dSYM`), import libraries (`*.lib`, `*.exp`), the Slang compiler's libraries and the shader
sources and their import settings (`Shaders/*.slang` and `Shaders/*.slang.wimp`; the compiled `Shaders/imported` stays: a shipped game never loads the compiler), `steam_appid.txt`, and the runtime folder's own `game.wgam` and `data/`.

The continuous integration publishes the runtime of each platform it builds (`weft-linux-x64`, `weft-win-x64`, `weft-osx-arm64`, `weft-osx-x64`) as a workflow artifact for 14 days: download one,
unzip it (an archive does not keep the executable bit; the export sets it on the program it writes), and pass the folder with `--runtime`. This is how to export for Windows or macOS without a computer of that kind.

## The layout

| | Linux and Windows | macOS |
| --- | --- | --- |
| executable and native libraries, `Shaders/` | `<out>/` | `<out>/<Name>.app/Contents/MacOS/` |
| `game.wgam`, `data/game.wpak` | `<out>/` | `<out>/<Name>.app/Contents/Resources/` |
| executable name | `<executable>` (`.exe` on Windows), from `game.wgam` | the same; the bundle is `<name>.app` |

The folder that holds `game.wgam` and `data/` is the game's **root**: the runtime finds it next to its executable, or in `../Resources` from a bundle's `MacOS` folder (see
[how the runtime finds it](../packages/game-manifest.md#how-the-runtime-finds-it)), and mounts only `data/*.wpak` as `res://`. A game that is exported does not read the files of the folder it
came from, only its pack.

`data/game.wpak` holds the game folder as [`GamePacker`](../../engine/hosting/content.md#packs) packs it (a very big game continues in `game_001.wpak`…), less what a shipped game does not have:
`data/` (the packs of the development folder), `dev_mods/` (a shipped game has no development mods), `game.wgam` (it is written beside the pack), the icon file, `steam_appid.txt` (the Steam app id
comes from `game.wgam`), and names that start with a dot. A cooked export imports a **copy** of the game folder (the existing `imported/` is reused, so only what changed is imported again), so the game
folder gets no `imported/` and no changed file, apart from the [texture cache](#cooked-textures) below.

### Cooked textures

A cooked export rewrites the portable textures that are **proven to be world textures** (a model's textures, and standalone images whose import settings name a `group`) to the form the GPUs of the target sample, in the same path of the
pack, so that the shipped game neither runs libktx nor transcodes them: it reads the blocks and uploads them ([wtex forms](../assets/formats.md#wtex-texture)). **Every other standalone image is packed as imported** and loads through libktx
as in development, because the user interface, which loads images as pixels, may be showing it and nothing in the export knows which images a document, a script or a mod names: no setting is needed for the interface, and
`group="ui"` is the explicit way to have an image cooked to RGBA8. The form belongs to the target (`ExportTarget.TextureProfile`). Every target the engine exports for is a desktop one, and so has the **desktop
profile**: BC7 for colour and data (and for normal maps, until the two channel form comes), BC4 for a mask of one channel (`channels="r"` in the sidecar), and RGBA8 for group `ui`. `linux-x64` and `win-x64` are every desktop Vulkan
GPU; `osx-arm64` and `osx-x64` are the Metal GPUs of Apple silicon and of Intel Macs, which are documented to sample BC as well, so no target needs ASTC and none is written. **BC textures on macOS are not verified end to end: the Metal backend
is untested.** A GPU that cannot sample BC refuses a cooked texture at load with a `ContentException` that names the texture, its form and the `group` setting; the runtime's own dev builds keep loading portable textures through libktx for any GPU.

The transcoding of a texture takes a moment, so a cooked export keeps what it made in **`imported/.cooked/` of the game folder** (the one place an export writes there; it holds a `.gitignore` that ignores it, so it is not kept in version
control even where the game keeps `imported/`, and names that start with a dot are never packed; for a game that was never imported in place this creates `imported/` too). A file is named after the first 16 bytes of the SHA-256 of the
portable texture, the profile and the version of the transcoder, so a texture that has not changed is read from the cache by the next export (for the same target or another, since they share the profile), a changed
texture is the only one transcoded again, and a new transcoder, profile or mapping of what a texture becomes makes new names. A cached file is used only when its whole description is what the cooker would write; the cache is exactly as
trusted as the game folder. Nothing is deleted from it: old files stay after an edit or an update, so delete the folder when it grows (a `--clean-cache` option is a possible addition). The export logs `Cooked 12 textures for linux-x64: 0 transcoded,
12 from the cache`. A cache that cannot be written (a read-only game folder) is a warning in the log and the export goes on, transcoding every time. The cooked files are the same bytes on the same build of libktx
(which compiles with floating-point contraction off so that other machines are expected to agree; not verified across architectures here), so an export of an unchanged game is unchanged.
unchanged game is unchanged.

The exported `game.wgam` is the game's, with the icon changed: the icon is in the executable or the bundle on Windows and macOS, and a file `icon.png` beside `game.wgam` on Linux, which the platform steps below write.

## The pack key

If `WEFT_PACK_KEY` is set (64 hexadecimal digits, in the environment or in the `.env` file that the `./build.sh` wrapper loads), the export encrypts the pack with it, and writes the key into the
executable, so that the game opens its own pack without the variable. Without a key the packs are plain, and the export warns about it. See [Encryption and the key](../packages/packs.md#encryption-and-the-key).

The key goes into a reserved **slot** of the runtime (`PackKeySlot`): the executable holds 68 bytes in its read-only data, which start with a 16-byte magic that appears nowhere else, and the export
patches the copy: it finds every copy of the whole slot (at least one, else it is not this engine's runtime and the export fails; a magic that is not followed by the rest of a slot is other data and is left
alone, and a file that ends inside a slot is refused), and writes the same key, masked with one random salt, into each. A compiler may emit the slot's data more than once (the NativeAOT executable for
macOS on Apple silicon has two copies), and the game reads whichever copy its code refers to, so all of them are patched; the export log says how many places it wrote when there is more than one. The
running game reads the key back before it looks at the environment. No recompiling is needed, which is why an export can be made for any platform.

!!! warning "Obfuscation, not protection"
    The key is in the file, one XOR away from anyone who reads this page and the source, and in the memory of the running game. The slot keeps it out of `strings`, out of a quick look in a hex
    editor, and away from the pack. It does not stop a determined person from reading your game's files. Do not put a key in an export that you cannot afford to have extracted, and use a key only for
    this game.

## Arguments a shipped game ignores

A game started with no command takes the runtime's [options](../running/runtime.md#running-a-shipped-game) (`--user`, `--headless`, `--frames`, `--size`...) and logs and ignores any other argument,
because Steam appends `+connect_lobby <id>` when a player accepts an invitation. Every runtime command stays in the shipped program (there are no feature toggles).

## Platform steps

The last step of an export depends on the operating system (`IPlatformPackaging`): the executable's icon and version information on Windows, the `.app` bundle on macOS, the icon file and desktop
entry on Linux. The Windows, Linux and macOS steps are described below. Code signing with a certificate (Authenticode, Developer ID) and notarization are outside the export: sign the result.

### Windows

The export copies the runtime built for `win-x64`, renames it `<executable>.exe`, and then changes the file in place with the export's own PE writer (`Source/Weft.Export/Windows`). It reads and
writes the executable's headers and resource section itself, with no Windows API, `rc.exe` or `rcedit`, so a Windows export can be made on Linux or macOS from a runtime published on Windows
(`--runtime`). Three things change:

- **The icon.** The game's `Icon` (a square PNG, 256x256 or more advised) is written as an icon group with seven images: 16, 24, 32, 48, 64 and 128 pixels as 32-bit images with an alpha channel
  (what every Windows version reads), and 256 pixels as a PNG (Windows Vista and later), each scaled from your image with a box filter. Explorer picks the size it needs; the window and the task bar take
  the first group, which is number 1. A smaller image is scaled up for the sizes above it and the export warns. A game without an icon keeps the runtime's.
- **The version information** (the Details tab of the file's properties, the name task managers show) is made from `game.wgam`: `CompanyName` is the organization, `FileDescription` the description (the
  name when there is none), `FileVersion` and `ProductVersion` the version as `major.minor.patch.0`, `InternalName` the executable's name, `OriginalFilename` the executable's file name,
  `LegalCopyright` the copyright, `ProductName` the name, `EngineVersion` the version of the engine the executable is made of (`0.2.0-alpha`, see [Versions](../../engine/core/versions.md)); language English (United States), code page Unicode. Each part of the version must be at most 65535. Any version or icon resource the runtime
  had is replaced; its other resources (the application manifest above all) are kept as they are.
- **The subsystem.** The runtime is a console program; a game started by a double-click would open a console window beside its own. The export makes it a windowed program (`IMAGE_SUBSYSTEM_WINDOWS_GUI`).
  A windowed program has no standard output: run the game from a terminal and nothing is printed. `--console` keeps the console subsystem for when you want to read the log.

How the file is changed: the resource section is rewritten where it is when it is the last section of the file and nothing else points into it; otherwise (linkers put the relocations last) a new `.rsrc` section is added after the
last one, and the old one is renamed `.rsrc0` and left in the file as unused data. No existing section moves, so the code, the pack key and everything that points into the program stay where they
are, and the key is written before this step so that the checksum in the header, which is written last, covers the final file. Adding a section header needs 40 free bytes between the section table and
the first section's data; a linker leaves hundreds, but an executable made some other way may not, and the export then stops with an error saying so. It also stops if the declared image size is larger than where the last section ends. The export refuses an executable that has other data after
its sections (an installer, an attached archive), and one that is damaged: the message says what is wrong.

- **Signing.** Signing the game (Authenticode, `signtool sign`) is outside the export: sign `<executable>.exe`, and
  the DLLs if you like, after the export. An unsigned program from the internet is held by Windows SmartScreen until enough people have run it, or until it is signed with a certificate that has a reputation;
  a game on Steam is not affected by that.
- **Version suffixes.** The version in `game.wgam` is `major.minor.patch` and nothing else: a suffix such as `-beta` or `+build` is an error when the manifest is read. The file version, the product version and the
  strings `FileVersion` and `ProductVersion` all say `1.2.3.0`. Put a label such as "beta" in the `description` if players should see it.
- **Signed runtimes.** A signed runtime loses its signature (the changes invalidate it) and the export warns. A runtime with `IMAGE_DLLCHARACTERISTICS_FORCE_INTEGRITY`, which Windows loads only when signed,
  is refused instead, because the unsigned result could not start.

What the tests prove, and what they do not. The unit tests write executables with the PE writer and read them back with `System.Reflection.PortableExecutable`, with their own parser of the resource
tree and version block, and with an independent sum for the checksum: the sections are contiguous and aligned, `SizeOfImage` is where the last one ends, every resource directory is ordered (names first,
then numbers) with the entry counts it declares, the checksum is right. They do this on small executables made by the tests, on the engine's vendored MSVC-linked `SDL3.dll` and on the signed
`steam_api64.dll` (a signature to strip, a resource type with a name), where the original sections, the import, exception, relocation, debug and load-configuration tables and the other resources must come out
byte for byte. They also damage the headers (truncations, every field set to the edge values, random bytes) and expect an `ExportException` every time. They cannot show that the Windows loader accepts the
file: **nothing in the project's tests runs an exported program on Windows**, and `PEReader` is more lenient than the loader. On Windows one test asks `FileVersionInfo` for the version information.

To look at an export with a second, independent implementation of the format, on Linux or macOS with LLVM installed (one test does this when `llvm-readobj` is on the `PATH`):

```sh
llvm-readobj --file-headers --sections --coff-resources Bin/export/win/FixtureGame.exe
```

Expected: `Subsystem: IMAGE_SUBSYSTEM_WINDOWS_GUI (0x2)` (without `--console`), a non-zero `CheckSum`, a section `.rsrc` that is the last one and, usually, `.rsrc0` before it (the old resources, now unused), and
under `.rsrc` the types `ICON (ID 3)` with 7 entries, `GROUP_ICON (ID 14)`, `VERSIONINFO (ID 16)` and `MANIFEST (ID 24)`. That Explorer shows the icon and the Details tab, and that a double-click opens no
console, is checked by hand on a Windows computer.

### Linux

An export for `linux-x64` is a folder that runs from anywhere:

```text
FixtureGame                      the program (mode 755), the game's executable name
lib*.so, libSDL3.so.0 ...        the native libraries, beside it
Shaders/imported/                compiled shaders
game.wgam, data/game.wpak        the game
icon.png                         the icon, 256x256
org.weft.fixturegame.desktop     the desktop entry
```

- **The executable bit.** The step sets the executable's mode to `rwxr-xr-x` (`File.SetUnixFileMode`). On a Windows computer there are no Unix modes, so the export warns that the bit is not set: set it
  (`chmod +x`) when the folder is unpacked on Linux, or export Linux from Linux or WSL, where the bit is kept (an archive made on Windows loses it again).
- **The icon.** The game's `Icon` is written as `icon.png`, scaled to 256x256 (a smaller icon is made bigger and the export warns, as it does for an icon below 256 pixels), and the exported `game.wgam`
  names it (`<Icon path="icon.png"/>`), which is the file the runtime draws the window's icon from. A game without an icon gets no `icon.png` and no `Icon` line.
- **The desktop entry**, `<identifier>.desktop`, follows the [Desktop Entry Specification](https://specifications.freedesktop.org/desktop-entry-spec/latest/): `Type`, `Name` and `Comment` (from
  `game.wgam`'s `name` and `description`), `Exec=<executable>`, `Icon=<identifier>`, `Categories=Game;` and `StartupWMClass=<identifier>`, which is the application id the runtime gives its window, so
  that a desktop matches the window to the entry. Values are escaped as the specification says (a backslash, a line break and a leading space). It is a **template for whoever packages the game**
  (a distribution package, a Flatpak, an AppImage, an installer): `Exec` is the program's name as found on the `PATH` and `Icon` is the name of an icon in a theme, which is where an installer puts
  `icon.png`. Nothing in the export reads it, and a game run through Steam does not use it.

**It does not depend on the working directory.** The runtime finds the game (`game.wgam`, `data/`), the compiled shaders and the native libraries from the folder of the executable, not from where it was
started (`AppContext.BaseDirectory`), and the libraries that load other libraries (for example `libcimgui.so`, `librmlui.so`, `libktx.so`) have the run path `$ORIGIN`, so they find them beside
themselves. No `LD_LIBRARY_PATH` is needed: `cd /tmp && /path/to/export/FixtureGame` works. The player's files are written under `~/.local/share/<organization>/<user folder>` (or `--user <dir>`), never in the
game's folder.

**What the player's system provides.** The native libraries are shipped; these are not:

- **The C and C++ libraries**: glibc, and libstdc++ (`libstdc++.so.6`) for the libraries that use it. How new a glibc and libstdc++ the export needs is decided by where its parts were built. SDL, OpenAL
  Soft and GameNetworkingSockets are the prebuilt libraries in `ThirdParty`, built in Valve's Steam Runtime "sniper" and needing glibc 2.31 at most (`ThirdParty/README.md`). The NativeAOT program and the
  libraries built by `./build.sh native` (Flecs, Luau, Jolt, ...) need the glibc and libstdc++ of the computer that built them: a runtime published on a current rolling distribution needs a current
  glibc (one published on Arch Linux in November 2026 needed 2.44) and will not start on an older one. Publish the runtime (`./build.sh aot`) on the oldest distribution you want to support, or in a container of it, and
  export from that. Steam's "sniper" runtime is the baseline to aim for for a game on Steam.
- **Vulkan**: the Vulkan loader (`libvulkan.so.1`) and a driver for the graphics card. The engine does not ship them (`ThirdParty/README.md`, "Not vendored").
- **OpenSSL** (`libssl`): the packs are encrypted with AES-GCM, which .NET takes from the system's OpenSSL on Linux. A game with encrypted packs needs it; a plain one does not.
- **Audio and windowing**: SDL and OpenAL Soft load the desktop's backends at run time (X11 or Wayland; PipeWire, PulseAudio or ALSA), so whatever the player's desktop has is used.

The unit tests export from a synthesized runtime folder, so they check the step's files, not that a real export starts on a given distribution.

### macOS

An export for `osx-arm64` or `osx-x64` is an application bundle. The runtime for the target must be a thin (single processor) one, see above.

```text
Fixture Game.app/                      the bundle, named after the game's name
  Contents/
    Info.plist                         generated from game.wgam
    PkgInfo                            APPL????
    MacOS/
      FixtureGame                      the program (mode 755), the game's executable name
      lib*.dylib                       the native libraries, beside it
      Shaders/imported/                compiled shaders
    Resources/
      game.wgam, data/game.wpak        the game: its root, see "The layout"
      game.icns                        the icon
```

- **`Info.plist`** is written as an XML property list (the text of `game.wgam` is escaped, so a name with `&` or `<` is fine). It holds `CFBundleName` and `CFBundleDisplayName` (the game's name),
  `CFBundleIdentifier` (its `identifier`), `CFBundleExecutable`, `CFBundleVersion` and `CFBundleShortVersionString` (its version, `major.minor.patch`: `game.wgam` accepts no suffix such as `-beta`, which `CFBundleVersion` could not hold, since it takes only integers separated by dots), `CFBundlePackageType` `APPL`, `CFBundleIconFile` `game.icns` (when the
  game has an icon), `CFBundleInfoDictionaryVersion` `6.0`, `LSMinimumSystemVersion`, `NSHighResolutionCapable`, `LSApplicationCategoryType` `public.app-category.games`, `WeftEngineVersion` (the version of the engine the bundle is made of, `0.2.0-alpha`) and
  `NSHumanReadableCopyright` (its copyright, when it has one). `LSMinimumSystemVersion` is the newest minimum system version (`LC_BUILD_VERSION`) among the program and the `.dylib` files beside it, for
  the target's processor, and never below 11.0, the first macOS for Apple silicon (also what it is when none of them says).
- **The icon** is made into `game.icns`, with PNG images at 16, 32, 64, 128, 256, 512 and 1024 pixels and the `@2x` images of 16 to 256 (the sizes Finder and the Dock use). A size above the game's icon is left
  out, not enlarged: macOS then scales the biggest image there is. **1024x1024 is advised**; below that the export warns that the 512 and 1024 pixel images are missing. The window's icon is the application's
  icon, so the exported `game.wgam` names no `Icon`.
- **The executable bit** is set as on Linux (`rwxr-xr-x`); a Windows computer has no Unix modes, so the export warns that it must be set where the bundle is unpacked, and an archive made on Windows loses
  it again. Archive a bundle on a Mac with `ditto -c -k --keepParent "Fixture Game.app" Game.zip`.

#### The code signature

An Apple-silicon Mac only runs a program that is signed, and the NativeAOT runtime comes with an *ad-hoc* signature: the linker signs it with no certificate, only hashes (`codesign -s -` makes the same kind, with an empty signature slot, and is accepted too). The signature is a table at the end of the
file (the CodeDirectory) with the hash of every 16 KiB page of the program; the kernel checks a page's hash when it is loaded and kills the program if it does not match (`Killed: 9`). The export
changes a page of the program, for it writes the [pack key](#the-pack-key) into it (into each copy of the slot), so it has to make the hashes right again. `MachOSignature.Rehash` does that once, after the key is
written everywhere and as the last change to the program:

1. It reads the Mach-O header and finds the `LC_CODE_SIGNATURE` load command, which says where the signature is.
2. It reads the signature's SuperBlob and finds every CodeDirectory in it (a program can have an alternate one with another hash function).
3. For each, it hashes every page of the program, from the start of the file up to where the signature begins, with that CodeDirectory's own hash function (SHA-1, SHA-256, SHA-256 cut to 20 bytes, or
   SHA-384) and page size, and writes the hashes over the old ones in place.

Nothing else is touched: not the length of the file, the header, the position of the signature, the identifier, or the other blobs. All of it is checked first: a file that is not a thin 64-bit Mach-O, or whose lengths
and offsets do not fit it (or whose CodeDirectory is shorter than its version needs, or uses a scatter vector, or does not have every copy of the pack key slot inside the hashed code), fails the export and is not written (the program is untrusted input to this code, so every length is checked against the file with 64-bit arithmetic, and nothing is allocated or looped over by what the file
claims).

What it does **not** do:

- **It does not sign.** A program without a signature (an x86-64 build the linker did not sign) is left as it is, which macOS runs; for an arm64 one the export warns that it will not run until it is signed
  (`codesign --force --sign - <executable>`, on a Mac).
- **It does not repair a signature made with a certificate.** Such a signature (a CodeDirectory without the ad-hoc flag, or a signature slot with a CMS message in it; an *empty* slot is what `codesign -s -`
  writes) also signs the CodeDirectory, so changing the CodeDirectory breaks it, and only the private key can make it again. The export stops with that message: publish the runtime unsigned, and sign the
  bundle after the export.
- **There is no Developer ID signing and no notarization.** The bundle is not *sealed* either: no signature covers `Info.plist` or the files in `Resources`; only the program (and each library, by the signature it
  came with) is signed.

#### Gatekeeper, signing and notarization

- **Downloaded builds** (a browser, a message, a mail attachment) get the quarantine attribute, and Gatekeeper refuses to open an application that is not notarized: the player has to open it with Control-click
  and *Open*, or allow it in System Settings, Privacy & Security, or remove the attribute (`xattr -dr com.apple.quarantine "Fixture Game.app"`). Files that Steam installs are not quarantined, so a game
  distributed through Steam opens without any of this.
- **Developer ID signing and notarization** are outside the export, and an exported bundle is **not ready for them**: the compiled shaders are data files in `Contents/MacOS`, which is for code only, and
  `codesign --strict` and notarization reject data there. The engine looks for them next to the program (`AppContext.BaseDirectory`), so moving them to `Contents/Resources` is a change to the engine's shader
  loading that has not been made. When it has, signing is done after the export, with Apple's tools and your own certificate, from the inside out as Apple advises (`--deep` is discouraged): sign each
  `.dylib`, then the executable with `--options runtime`, then the bundle, and then submit it (`xcrun notarytool submit`) and staple the ticket (`xcrun stapler staple`). Signing again replaces the ad-hoc
  signature this step repairs, so it comes after the export, never before.
- **Checking an export on a Mac.** `codesign` judges an executable inside a bundle as part of the bundle, which is not sealed and may fail `--strict` for reasons that have nothing to do with the program. To
  check only the program's own signature, copy it out of the bundle: `cp "Fixture Game.app/Contents/MacOS/FixtureGame" /tmp/exe && codesign --verify --strict --verbose=4 /tmp/exe` (exit status 0), and
  `codesign -dvvv /tmp/exe` shows its flags (`adhoc`) and CDHash. `codesign --verify --strict --verbose=4 "Fixture Game.app"` is informational. `plutil -lint "Fixture Game.app/Contents/Info.plist"` checks the
  plist, and starting the game with its encrypted pack and no key in the environment is a check of the page that holds the key slot, since the game reads it. The unit tests cannot run these tools; the macOS job
  of the continuous integration is to.
- **Metal.** Whether an exported game draws on a Mac depends on the engine's Metal backend, which is written but not tested yet (see [help wanted](../../contributing/help-wanted.md)), not on the export.

!!! note "Not run on a Mac"
    The bundle step was written and tested without a Mac. The tests build Mach-O programs and signatures by hand and check the hashes against an independent computation (the SHA-1 and SHA-256 of each
    page), and they rehash the real signatures of the libraries in `ThirdParty` to see that the result is byte for byte what the linker and `codesign -s -` made; `codesign --verify` and `plutil -lint` have not been run on an
    export. The macOS job of the continuous integration is where they will be.

## Testing an export

The three `aot` jobs of the continuous integration (`.github/workflows/*_builds.yml`) export `Tests/Fixtures/ShippedGame` for their own platform with the runtime they just published, `--cooked`, and then
check and run the result:

1. The export step sets `WEFT_PACK_KEY` to a fixed test key, `000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f`, on that step only. **The key is public and worthless**: it is made
   up, nothing is protected by it, and an exported game carries its key anyway. Never ship a game with it.
2. The result is checked: the pack does not start with the plain magic (it is encrypted), no debug file, Slang library, shader source or `steam_appid.txt` was copied, and the game folder in the
   repository has no changed or new file. On Windows the version information says `Fixture Game`; on macOS the program's signature is verified (`codesign --verify --strict --verbose=4` on a copy
   outside the bundle, then `codesign -dvvv`) and `Info.plist` and `game.icns` are read by `plutil -lint` and `iconutil`.
3. The exported game is run headless **from another folder**, with `WEFT_PACK_KEY` not in the environment (so the key can only come out of the executable's slot), a player's mod copied to the user
   folder, and `+connect_lobby 1` on the command line, which a shipped game ignores. The files that the fixture leaves in the user folder (`ran.txt`, `scene.txt`, `def.txt`, `prefab.txt`, `document.txt` and the mod's
   `moddata/patcher/ran.txt`) must exist. On Linux it is run once more, rendered, on the software rasterizer.
4. The export is uploaded as the artifact `export-<rid>`.

This is the test that runs an export on each operating system: the unit tests build the files for all platforms from any computer, but only these jobs start the result.

## From the editor

**Project > Export...** opens a window that makes the same export as `--export`, on a worker thread, so that the editor stays responsive. The page [The editor](../editor/editor.md#exporting-a-game) describes it; in short:

![The Export dialog: the platform, the output folder, Cooked, the runtime folder, the pack key line and the Export button](../../assets/screenshots/export/export-dialog.png){ width="520" }

- **Platform, output folder, cooked** (on by default) and, for a Windows target, whether to keep the console. The choices are remembered for the project in the editor's preferences (`project.<hash>.export.*`), never the key.
- **Runtime.** The folder of the published NativeAOT runtime: the one `./build.sh aot` made in `Bin/publish/runtime` (found by `RuntimeFolder.Find`), or one chosen with *Browse...* (the CI artifact `weft-<rid>`). When there is none for the
  target the window says what to build (`./build.sh aot`, on the operating system of the target) and does not export. The CoreCLR development build (a program with its `Weft.Runtime.dll` beside it) is never used: a game made from it would need .NET installed.
- **The key.** Packs are encrypted when `WEFT_PACK_KEY` was set when the editor started, or a key was typed into the window (masked, kept in memory for this run only, never written anywhere; it replaces the variable). The window
  says `key set (from WEFT_PACK_KEY)`, `key set (entered for this session)` or `no key: packs will not be encrypted`, and never shows the key. The `.env` file is read by the `./build.sh` wrappers, not by the editor.
- **Checks before the export** (errors refuse it, warnings do not): `game.wgam` valid, the engine range, the entry scene, the icon (decodes, size), the output folder (not the game's, not inside it, not holding it, not inside the engine's own folder or `Bin`, not a file,
  empty or an earlier export, whose record lists everything in the folder, that you confirm to replace; [see the output folder](#the-output-folder)), the runtime, and the playing and importing state. Warnings: unsaved changes in the scene (*Save the scene* is offered; an export reads the files on disk), unapplied changes of the
  Project settings window, assets that are not imported or are out of date (a cooked export imports them in a copy, which takes longer), a small icon, no key. A material whose [custom shader](../graphics/custom-material-shaders.md#the-export-check) has no compiled artifact (or an out-of-date one) is an error when the export is not cooked, or is cooked where there is no shader compiler: the game would draw it with the standard shading. The window looks at this while it is open (for an export that is not cooked it looks at the materials' shaders only, and it stops when you start the export), but the exporter checks again itself when you click Export, so that an export started before the look has ended, or after a file changed, is still refused with the same message and writes nothing.
- **The run.** The importer is paused while the export runs (the worker holds the same gate as an import, so the hot reloader does not write `imported/` while the game is copied) and Play, project switches and quitting wait for it. The game folder is not written to
  except for the cache of [cooked textures](#cooked-textures) in `imported/.cooked/`. *Cancel* stops the export between its steps (before the runtime is copied, between the files of a copy, before and after packing, before the platform's step): a step that
  has begun runs to its end, and what was written stays in the output folder, with a record that says it is unfinished, so that the next export replaces exactly that. The window shows the phase, the exporter's log lines and its warnings, and at the end the
  folder, the number of files and the size, with *Open folder* and *Copy log*; a failure shows the exporter's own message.

**Try it: export the first game.**

1. Build the runtime once: `./build.sh aot`. The dialog finds `Bin/publish/runtime` by itself.
2. Open your game in the editor, save the scene, and set its entry scene in **Project > Settings...**.
3. **Project > Export...**, choose the platform of the machine you are on, an empty output folder, and keep *Cooked* on. Press *Export*.
4. When it ends, the dialog says what was made, with *Open folder* and *Copy log*:

   ![The Export dialog after an export: "Exported mygame for linux-x64: 41 files, 74.0 MiB, in 1.4 s", a warning that WEFT_PACK_KEY is not set, the buttons Open folder, Copy log, Export again and Close, and the log](../../assets/screenshots/export/export-dialog-done.png){ width="520" }

5. Run the executable in the folder (`mygame`, or `mygame.exe`): the window opens on the entry scene, with no editor. The folder is the game: copy it to another computer of the same platform and it runs. (It draws the [dev overlay](../running/devtools.md) over the window until you press F1.)

The log is what the exporter did, in order: it copied the runtime's files, imported what had changed, packed the files into `data/game.wpak`, cooked the textures for the platform, and wrote the platform's launcher file (here the `.desktop` file of a Linux game):

```text
Exporting mygame 0.1.0 for linux-x64 into /tmp/demo/builds
Copied 38 runtime files
Imported 0, up to date 3, removed 0
Packed 30 files (54.6 MiB) into 1 part(s), 14.8 MiB, 8 cooked
Cooked 16 textures for linux-x64: 16 transcoded, 0 from the cache
Wrote com.lanternworks.mygame.desktop
```

## The output folder

An export only ever deletes what an earlier export says it made. The output folder of an export holds a file `.weft-export`, the **record** of that export: plain text, one line each, a version line (`weft-export 2`), a random `id`, the
`engine` version, the `target`, the `state` (`unfinished` while the export runs, after a cancel and after a failure; `finished` when it ended), then every folder and file the export made (`folder`, or `file` with its size, and the path
relative to the output folder) and a last line `end`. The record is written as the export starts (with nothing listed), brought up to date after the runtime is copied and after the game is packed, and written again, finished, at the end; a
cancelled or failed export writes it unfinished with what is in the folder then, so that the next export replaces exactly that.

When the output folder is not empty, the exporter (and the editor's checks, which use the same code, `ExportFolder.Inspect`) accept it as an earlier export only if all of this holds:

- `.weft-export` is a plain file (not a link, not a folder), is not bigger than 16 MiB, and **parses**: the right version, a valid id, every path relative and inside the folder (no `..`, no drive, no `\`, no control character, not the record itself), no path twice, every
  entry's folder listed too, and the final `end`. A record of another version of the format, an empty file, a file somebody else made (or an old marker, which was one line of free text) is not a record.
- **everything in the folder is in the record**: every file and folder found is listed, a listed file is not a folder (nor the other way), and no file has a size other than the recorded one (a file you changed is not the export's any more).
- there is **no link** in the folder (a symbolic link, a junction: anything with a reparse point). Links are never listed and never followed.

Then, and only then, it deletes the entries of the record one by one: the files first, then the folders that are empty by then, and the record last (so that a clearing that is stopped leaves a record that still holds). Before each deletion it looks
again that the path is inside the output folder and that no part of it is a link (so a link put there since the check is not followed), it clears a read-only attribute (Windows would refuse to delete the file), and a folder that got something new
is left. The output folder itself is never deleted. The paths of the output and the game are also compared with their links resolved, so that an output that reaches the game folder through a link is refused.

Anything else is refused with a message that names (up to five of) the things the record does not list, and **nothing is deleted**: choose another folder, or empty this one by hand. That includes a folder whose record you copied from an export
into a folder of your own files, and an earlier export where you put a file next to what it made, or where you ran the game (it may write files there). An export that was killed (the process, not a cancel) leaves a record of what was planned and written
up to its last update: what it wrote after that is not listed, and the folder has to be emptied by hand.

**From C#:** [Manifests, hot reload, packs and export from C#](../../engine/hosting/content.md#exporting-a-game).

## Tests

`Tests/Weft.Export.Tests`: the output folder's record (`ExportFolderTests`: a record written and read back, CRLF, texts that are not records, hostile entries (absolute, `..`, a drive, a stream, the record itself, a path twice, a folder not listed, a control character, a size that is not a number, too long, too many), a record that is a link, a folder or not UTF-8, a folder where the record has a file and the other way, links not followed in the check and again at each deletion, a folder that got something after the check, many foreign files reported a few at a time) and `GameExporterTests` over it (a file of yours next to an export, a marker that is not a record, a record copied into a folder of your own files, a recorded file that changed, links, a read-only file, an output that reaches the game through a link, a cancel and a failure leaving a record that the next export replaces exactly, the exporter's own raw log and message holding no form of the key); the targets, reading the platform from an executable header, what is left out of a runtime folder, the key slot (written into every copy of the slot and read back, a magic without the rest of the template left alone, no slot, a slot cut by the end of the file and too many copies an
error, the key is not in the file in the clear), the icon sizes, the PE writer (the resource tree, the section that is rewritten or added, header room, signatures and overlays, the subsystem, the checksum, files that are damaged or hostile, the engine's vendored Windows libraries, damaged and hostile files), the Windows step (the version information and the icon images read back, every copy of the key kept), the Linux step (the executable bit, `icon.png` and the manifest's icon, the escaping of the desktop entry), the macOS step (the plist and its escaping, the `icns` structure and sizes, the bundle layout, the minimum system version, and the Mach-O signature: page hashes of every hash type and page size checked against an independent computation, real signatures from `ThirdParty` reproduced, and hostile lengths and offsets, truncation and random damage all ending in an `ExportException`), and exports for all four targets from any host with a synthesized runtime folder (layout, renamed executable, what is packed, the game
folder untouched, encrypted packs, the output folder rules). `Tests/Weft.Runtime.Tests` runs an exported game from its folder, headless, on its encrypted pack.

`CookedExportTests` runs cooked exports of a game of three images (a world one, a `ui` one and one that says nothing): the form each target packs (BC7, RGBA8 for a `ui` image, and the third left portable, for all four targets), a target that is not one an export error, `ExportDoesNotTranscodeTwice` (the second export transcodes nothing and packs the same bytes, also for another target), a changed image being the only one transcoded again,
an export that is not cooked making no cache and keeping the portable texture, and the cache being the only thing written in the game folder.
