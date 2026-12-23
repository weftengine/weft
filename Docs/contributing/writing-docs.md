# Writing docs

The documentation is Markdown in `Docs/`, built with [MkDocs](https://www.mkdocs.org/) and the Material theme, and published at [weftengine.github.io/docs](https://weftengine.github.io/docs/).

## Two audiences

Every page belongs to one half of the site:

- **The Manual** (`Docs/manual/`): for game makers using the editor, Luau, and XML data. Organised by task, not by library. Never include C# internals, `Source/` paths, or `## Tests` sections.
- **Engine development** (`Docs/engine/` and `Docs/contributing/`): for engine maintainers and C# users—architecture, native bindings, render graph, frame loop, binary formats, and `Weft.Host`.

If a feature has both sides, document the user workflow in `Docs/manual/` and link in one line to `Docs/engine/` for C# hosting or internals.

## Style and conciseness

- **Target length**: 400–1,200 words for Manual pages (split before exceeding ~2,500 words); 500–1,800 words for Engine pages.
- **Scannable structure**: 1–2 sentence lead, property/option tables (`Property | Default | Description`), tight bullet lists, and the smallest runnable example. Keep paragraphs to 3–4 lines.
- **Single source of truth**: explain each concept once and link to it elsewhere. Never duplicate a "tour" and a "reference" on the same page.
- **Accuracy**: document what the code actually does and note what is missing or untested.
- **Relative links**: use relative paths (`../../engine/core/ecs.md`) so `mkdocs build --strict` checks every page and `#heading` anchor.
- **No trailing `#` in headings**: Markdown strips trailing `#` characters, turning `## From C#` into "From C". Write `## From C\#` or reword. `./build.sh docs check` and `Tests/Weft.Build.Tests/DocsHeadingTests.cs` enforce this.

## Building the site

```sh
pip install mkdocs-material
./build.sh docs          # generates C# (DocFX) + Luau (--luau-docs) API refs, then mkdocs --strict into Bin/site
./build.sh docs serve    # build and serve locally with live reload
./build.sh docs check    # heading check only (fast CI check)
```

Document public C# members and `[WeftClass]` / `[Property]` / `[Method]` / `[Signal]` members with `///` XML comments—both API references are generated from them into `Docs/api/` (git-ignored except `index.md`).

## Screenshots

Manual pages covering editor panels or workflows include screenshots in `Docs/assets/screenshots/<section>/` (lowercase, dashed names like `hierarchy-drag.png`).

```markdown
![Hierarchy row dragged onto upper edge of another](../../assets/screenshots/editor/hierarchy-drag.png){ width="320" }
*Dropping on the upper edge inserts before; on the middle, makes a child.*
```

- Alt text describes what is shown (never "screenshot"). Use `{ width="..." }` to prevent small crops from stretching.
- Capture on a fresh neutral game folder (`/tmp/demo/mygame`) with `--user /tmp/demo/user`, `XDG_DATA_HOME=/tmp/demo`, `XDG_CONFIG_HOME=/tmp/demo` on the default dark theme. Never expose `/home/<name>` or personal paths.
- Use a 1920×1080 virtual display (`Xvfb :97 -screen 0 1920x1080x24`) with the editor at 1600×900, `env -u WAYLAND_DISPLAY -u DBUS_SESSION_BUS_ADDRESS`, and `VK_DRIVER_FILES=/usr/share/vulkan/icd.d/lvp_icd.json` if no GPU is present.
- Crop captures to the window or panel (`import -display :97 -window root -crop 1600x900+160+90 +repage shot.png`), optimize PNGs (`optipng -o5`) or use JPEG (quality 85) for viewports, and keep each image under ~250 KB.
- For numbered callouts, draw 28 px `#e5484d` circles with white borders and numbers using ImageMagick:

```sh
magick shot.png -fill '#e5484d' -stroke white -strokewidth 1.5 -draw 'circle 260,15 274,15' \
  -stroke none -fill white -pointsize 17 -annotate +255+7 '1' shot-callout.png
```

- Only capture assets we own or may redistribute (editor UI, `Samples/` CC0 models, or Sponza CC BY 4.0 with credit). Regenerate affected screenshots when the UI changes.
- **Animated pictures** (GIFs) are for what motion explains better than a still: a joint moving between its limits, an agent walking round a wall. They are recorded from small scenes in `Samples/DocsCaptures` with `Weft.Runtime --headless --record` (see its `record.sh`), not screen-grabbed: about 600 px wide, 10 to 15 frames a second, 2 to 6 seconds, looping where the motion does, and under 1.5 MB each (the pages are committed as they are, not through LFS). Give each the same alt text and caption as a still.
