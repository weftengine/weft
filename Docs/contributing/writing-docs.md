# Writing docs

The documentation is Markdown in `Docs/`, built with [MkDocs](https://www.mkdocs.org/) and the Material theme, and published at [weftengine.github.io/docs](https://weftengine.github.io/docs/). It lives next to the code so that a pull request changes both.

## Two audiences

The site has two halves, and a page belongs to exactly one of them.

- **The Manual** (`Docs/manual/`) is for people who make a game with Weft: they work in the editor and write Luau and data. A page says what a game maker does and sees: the editor, a file format, a Luau library, a setting. It is organised by task, not by library.
- **Engine development** (`Docs/engine/`, with `Docs/contributing/` under it in the navigation) is for people who work on the engine or call its C# libraries: how it is built, the native code, the registry, the render graph, the frame loop, and the C# side of each feature.

Where does a new page go?

- A feature a game maker uses (a component, a Luau library, a file, an editor panel): a page of the Manual, in the folder of what they do (`scenes`, `assets`, `scripting`, `graphics`, `physics`...). Describe it from Luau, data and the editor.
- How the engine implements it, or how to drive it from C# (`Weft.Host`, a `SaveScene` call, an interop type, a native library): `engine/`. A feature with both sides has a Manual page and, when its C# side is more than a few lines, a page in `engine/hosting/` that the Manual page links to in one line. Do not put a heading such as "From C#" on a Manual page.
- A rule for contributors (CI, releases, icons, brand): `contributing/`.

```text
Docs/
  index.md          two entry points: making a game, working on the engine
  about/            introduction, FAQ, license
  getting-started/  building, samples, the first steps
  manual/           for game makers: editor, scenes, assets, scripting, running, graphics, physics, audio, ui, input, settings, network, packages, export
  engine/           for maintainers and C# users: architecture, core, native, platform, content, graphics, dev tools, hosting
  contributing/     for people who work on the engine: help wanted, CI, releases, docs, icons, brand
  api/              the generated reference (not committed, see below), with a committed index page each
```

A page is listed in `nav` in `mkdocs.yml`; a page that is not in it is still built but nobody finds it.

## Building the site

```sh
pip install mkdocs-material
./build.sh docs          # the API reference, then the site into Bin/site (mkdocs --strict: a broken link fails the build)
./build.sh docs serve    # the same, then a local server that reloads when a page changes
```

`./build.sh docs` first writes the API reference, which is why you do not run `mkdocs` directly:

- **C#:** [DocFX](https://dotnet.github.io/docfx/) (a pinned local dotnet tool, `.config/dotnet-tools.json`) reads the XML documentation comments of the libraries listed in `Tools/docfx/docfx.json` and writes one page per type into `Docs/api/csharp`.
  The raw bindings (`Weft.Native.*`) are left out. Document public members with `///` comments: that is the C# reference.
- **Luau:** `Weft.Runtime --luau-docs Docs/api/luau` writes one page per class and library from the registry. The text comes from the same `///` comments of `[WeftClass]`, `[Property]`, `[Method]` and `[Signal]` members, so documenting
  them documents the script API too.

Both folders are git-ignored apart from their `index.md`.

## Style

- A page explains how a feature fits together and why; the API reference lists the members. Show the smallest example that runs.
- Say what is missing and what is untested. A page that does not match the code is a bug.
- Relative links between pages (`../../engine/core/ecs.md`), so the strict build checks them. Links to a heading (`page.md#heading`) are checked too: renaming or moving a section breaks the links to it, and the build says which.
- **A heading must not end in `#`.** Markdown reads trailing `#` characters of a heading as a closing sequence and drops them, so `## From C#` is published as "From C". Write `C\#` (`## From C\#`) or reword. `./build.sh docs` and `./build.sh docs check` (the static checks of CI) and `dotnet test` (`Tests/Weft.Build.Tests/DocsHeadingTests.cs`) fail on such a heading, outside code blocks.
- Screenshots show the editor and what a game maker sees (see [Screenshots](#screenshots)). They are not reference images of the samples: samples are run by hand and no test compares against a picture.

## Screenshots

The manual shows the editor: a page that describes a panel or a workflow has a picture of it, and a step by step page has one per step. Pictures live in `Docs/assets/screenshots/<section>/`, one folder per section of the manual: `getting-started`, `editor`, `scenes`, `assets`, `scripting`, `graphics`, `packages`, `export`, `running`. A name is lower case with dashes and says what is shown (`hierarchy-drag.png`, `import-texture.png`).

In a page:

```markdown
![The Hierarchy while a row is dragged: a blue line shows where it will land](../../assets/screenshots/editor/hierarchy-drag.png){ width="320" }
*Dropping on the upper edge of a row inserts before it; on its middle, it makes a child.*
```

The alternative text says what is shown, not "screenshot". `{ width="..." }` (`attr_list` is enabled) keeps a small crop from being stretched to the width of the page. The line under the picture, in italics, is the caption: use it when the picture needs a sentence of explanation or a credit.

### How to capture

Pictures are taken in a fresh game folder with a neutral name, on the default dark theme, at one window size, so that all of them look alike and none shows a path of the machine that took them.

1. **A scratch game folder** such as `/tmp/demo/mygame`, with a few models (the glTF samples of Khronos, under `Samples/Viewer/Assets`, are fine), made by following [Your first game](../getting-started/first-game.md). Run the editor with `--user /tmp/demo/user` and `XDG_DATA_HOME` and `XDG_CONFIG_HOME` under `/tmp/demo` too: the Preferences window, the Project settings and the Console print these folders, and a picture must never show `/home/<name>` or a real project path.
2. **A virtual display** of 1920x1080 (`Xvfb :97 -screen 0 1920x1080x24`), with the editor window at 1600x900 and nothing else on it. The window is 1600 by 900 pixels, and a capture is cropped to it (`import -display :97 -window root -crop 1600x900+160+90 +repage shot.png`): there is no window manager, so there is no title bar and no host name. A picture of a part of the window is a crop of that capture.
3. **A software Vulkan driver** where there is no GPU: `VK_DRIVER_FILES=/usr/share/vulkan/icd.d/lvp_icd.json` (llvmpipe). It draws the same picture, only slowly (a handful of frames per second); the Profiler panel then reads "llvmpipe", which is fine, and a caption says so when the numbers are visible.
4. **No desktop services.** Start the editor with `env -u WAYLAND_DISPLAY -u DBUS_SESSION_BUS_ADDRESS` and a `PATH` that has no `zenity` or `kdialog`. With a session bus the Save and Open commands open the system file dialog of the real desktop, not on the virtual display; without one the editor shows its own small dialogs (a path field and Save, or a list of scenes), and these are what a picture shows.
5. **Driving the editor.** Any tool that sends X events works (`xdotool`, or the XTEST extension from Python with `python-xlib`). Frames are slow on a software driver and events are handled one per frame, so move, wait a second and click, and look at the capture before keeping it: a stale one shows the state before your click. Modifier keys do not reach the editor through XTEST; a number field is edited by a fast double click (the same as Ctrl+click), and menus replace the Ctrl shortcuts.
6. **Look at every picture** before it is kept: no path of the machine, no half drawn frame, no stray tooltip or menu, the right tab selected. The editor already writes the project's folder as `<project>` and the home folder as `~` in the Project settings, Export and Preferences windows (`DisplayPath`), so a capture taken in a home folder is safe there; the Console prints raw paths in its log lines, and any folder outside the project and the home folder (a scratch folder, `/tmp/...`, the runtime of a checkout) is shown as it is, so keep to the neutral `/tmp/demo` folders of step 1 and paint over anything else (the Export dialog's runtime folder: `.../Bin/publish/runtime`). Read the capture with OCR (`tesseract shot.png - | grep -E '/home|/Users|/mnt'`) when in doubt.

Keep the pictures small: crop to the panel the text is about, run `optipng -o5` on a PNG and save a photographic viewport as a JPEG (quality 85) when that is much smaller. A picture is under about 250 KB, and the whole folder stays under about 6 MB.

### Numbered callouts

When the text refers to a spot ("1 is the toolbar"), mark it with a numbered circle: a red `#e5484d` disc 28 pixels across, a white outline and a white number, drawn with ImageMagick:

```sh
magick shot.png -fill '#e5484d' -stroke white -strokewidth 1.5 -draw 'circle 260,15 274,15' \
  -stroke none -fill white -pointsize 17 -annotate +255+7 '1' shot-callout.png
```

Put the discs on empty space next to the thing they name, number them in the order the text lists them, and list every number in the text.

### What may be shown

Only images we own or may redistribute: the editor itself, the models of `Samples/` (the Khronos glTF sample assets are CC0) and the logo. A large scene such as Sponza (CC BY 4.0) is credited in the caption (`Sponza 2022, Intel, CC BY 4.0`) and is used for the one picture that needs a big scene. Do not capture a commercial game or a model from a store.

### Keeping them true

A picture is regenerated when the interface it shows changes (a renamed button, a moved panel): the person who changes the editor retakes the affected pictures, the same way a page is corrected when it no longer matches the code. There is no CI step that takes or compares screenshots.
