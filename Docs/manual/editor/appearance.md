# Appearance

Change the editor's theme and accent colour in **Edit > Preferences > General** under **Interface**. Changes apply immediately without restarting.

| Theme | Description |
| --- | --- |
| **Dark** | Neutral charcoal surfaces (default). |
| **Slate** | Cooler blue-grey dark surfaces. |
| **Light** | Dark text on light grey and white surfaces. |

![The editor in the Dark theme: the hierarchy, the viewport, the inspector and the assets panel](../../assets/screenshots/editor/theme-dark.png){ width="900" }
*Dark.*

![The editor in the Slate theme](../../assets/screenshots/editor/theme-slate.png){ width="900" }
*Slate.*

![The editor in the Light theme](../../assets/screenshots/editor/theme-light.png){ width="900" }
*Light.*

## Accent colour

Pick one of the seven preset swatches or use the custom colour picker (**Reset** restores the default blue `#4C8BF5`). If an accent has too little contrast against the active theme, the editor automatically adjusts its lightness to maintain at least 3:1 contrast while preserving your chosen hex value.

## Preferences file

| Key | Values |
| --- | --- |
| `editor.theme` | `Dark`, `Slate`, or `Light` |
| `editor.accent` | `#RRGGBB` (default `#4C8BF5`) |

See [Preferences](index.md#preferences).
