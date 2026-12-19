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
- No screenshots of samples as references: samples are run by hand.
