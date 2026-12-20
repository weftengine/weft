# Appearance: themes and the accent

The editor has three looks and an accent colour. Both are in **Edit > Preferences > General**, under *Interface*, and both apply the moment you change them: nothing needs a restart, and the whole editor is the preview.

| Theme | What it is |
| --- | --- |
| **Dark** | The look the editor started with: neutral charcoal surfaces. It is the default, and what an unknown name in the preferences file falls back to. |
| **Slate** | A cooler dark: blue-grey surfaces, a little lighter than Dark. |
| **Light** | Dark text on pale grey and white surfaces. |

![The editor in the Dark theme: the hierarchy, the viewport, the inspector and the assets panel](../../assets/screenshots/editor/theme-dark.png){ width="900" }
*Dark.*

![The editor in the Slate theme](../../assets/screenshots/editor/theme-slate.png){ width="900" }
*Slate.*

![The editor in the Light theme](../../assets/screenshots/editor/theme-light.png){ width="900" }
*Light.*

## The accent

The accent is the one colour that marks what is on or chosen: a selected row, a check mark, the grab of a slider, a toggle button that is on, the outline of a selected node, the line that shows where a dragged entity will land. Pick one of the seven swatches (the editor's blue is the first), or the last swatch for any colour you like: it opens a colour picker with a hex field. **Reset** puts the blue back.

A colour that would be hard to see on the theme you use (a dark blue on Dark, a pale yellow on Light) is moved lighter or darker until it has a contrast of 3 to 1 against the editor's surfaces, and the window says which colour it is shown as. The accent you chose is kept as you chose it, so changing the theme back shows it unchanged.

The **Preview** under the accent shows a selected row, a button, a toggle that is on, a checkbox, a slider, a combo, disabled and muted text and the two kinds of message in the colours in use.

## What stays the same in every theme

- **Meaning.** Errors are red, warnings amber and what went well green in every theme, and the X, Y and Z axes stay red, green and blue; their shades are tuned so that each can be read on the theme's surfaces.
- **The viewport.** The 3D view shows the scene, not the interface: its helpers, the selection outline, the drop hint and the selection box are drawn over the scene and keep their own colours.
- **Node headers.** The header band of a node in the graph editors is a colour for its category, with white text, in every theme; the canvas, the node bodies, the grid and the links follow the theme, and a pin that would be too pale on a light node is darkened.

## Readability

The palettes are checked by a test (`ThemeTests`): body text has a contrast ratio of at least 4.5 to 1 against every surface it is drawn on, muted and disabled text 3 to 1 or better (muted text is held to 4.5), and the accent 3 to 1 against the windows, fields, tiles and graph canvas, for each theme and for a set of extreme accents (black, white, yellow, pure red and others).

## In the preferences file

| Key | Holds |
| --- | --- |
| `editor.theme` | `Dark`, `Slate` or `Light` (any other name is read as `Dark`) |
| `editor.accent` | the accent as `#RRGGBB` (`#4C8BF5` by default; text that is not a colour is read as the default) |

A preferences file written by an earlier editor has neither key and reads as Dark with the blue accent; only a value that differs from the default is written. See [Preferences](editor.md#preferences).

## How it works (for contributors)

A theme is data. `ThemePreset` (`Source/Weft.Editor/Themes`) lists the surface colours of one theme, and `ThemePreset.Build(accent)` makes a `ThemePalette` from it: a colour for every `ThemeSlot`, with everything that follows the accent (the hovered and pressed shades, the selected-row washes, the drop marks, the graph frames and links) made from the accent. `ThemeColor` holds a colour as plain numbers and measures contrast, so a palette is tested without Dear ImGui.

`EditorTheme` holds the palette in use. `EditorTheme.Sync(preferences)` runs every frame and, when the theme or accent changed, selects the new palette and writes Dear ImGui's style colours again; whatever a panel draws itself (tiles, graph canvases, wells behind pictures, message text) reads its colour from `EditorTheme` each frame, so it follows at once. A panel never hard-codes a colour that belongs to the interface: it adds a slot to `ThemeSlot`, a value to each preset, and the test then checks it.
