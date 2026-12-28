# The Weft mark

The mark is a hand-drawn **W** styled as a planet: a slanted weft thread weaves **over** the outer strokes and **under** the middle apex inside a hairline orbit (original artwork, Apache-2.0). Editor panel icons come from separate open sets ([The editor's icons](icons.md)).

![The Weft mark](../assets/brand/weft-mark.svg){ width="256" }

## Files

Located in `Docs/assets/brand/`. SVGs are hand-written `path`-only files (< 2 KiB, no filters, fonts, or rasters) on a `0 0 256 256` viewBox (body radius `88` at `(128, 128)`, orbit radius `116`):

| File | Description | Use |
| --- | --- | --- |
| `weft-mark.svg` | White glyph on black square | App icon, social image, square marks |
| `weft-mark-dark.svg` / `-light.svg` | White / black glyph, transparent | Dark / light backgrounds |
| `weft-mark-mono.svg` | `currentColor`, transparent | Inline HTML or themed UI |
| `weft-wordmark.svg` | Mark + path-drawn `WEFT` (`currentColor`) | Headers, README banner, splash screens |
| `png/weft-mark[-dark\|-light]-<n>.png` | `16, 32, 48, 64, 128, 256, 512, 1024` px | Window icons, installers, raster targets |
| `badges/` | "Made with Weft" SVGs and PNGs | [Made with Weft](../manual/export/made-with-weft.md) |

## Where it is used

| Location | Variant & asset |
| --- | --- |
| README header | A (`weft-mark-light.svg` / `-dark.svg` via `<picture>` `prefers-color-scheme`) |
| Documentation site | A (`weft-mark-dark.svg`) `theme.logo`; C `theme.favicon` in `mkdocs.yml` (shared by DocFX pages) |
| Editor's menu bar | B without its square, and the letters of the wordmark, 64 px wide in the color of quiet text (`Source/Weft.Editor/Resources/icons/source/weft/weft-wordmark.svg`) |
| Editor's start screen | A (`weft-mark-dark.svg`) at 64 px in the color of text |
| Editor & dev runtime window | B at `256, 128, 64, 32` px (`Source/Weft.Host/Resources/weft-icon-<n>.png`, via `EngineIcon` / `Window.SetIcon` when game has no `Icon`) |
| Exported game | None (keeps OS default when game sets no `Icon`) |

## Colours

Flat single colour only—no gradients or multi-colour fills: **Ink** `#000000` (glyph on light; `weft-mark.svg` background), **Paper** `#FFFFFF` (glyph on dark), or any single colour with ≥ 4.5:1 contrast for mono/wordmark. Never outline, shadow, rotate, stretch, recolour parts, or place on busy photos.

## Clear space

Keep **32 units** (12.5% of the 256 box width, or 32 units of wordmark height) clear on all sides.

## Minimum size

- **≥ 48 px:** Full mark (A).
- **24–47 px (and app icons/banners at any size):** Compact mark without orbit (B).
- **< 24 px (16 px favicons):** Thread behind body (C).
- **Wordmark:** ≥ 96 px high; below that without the orbit, as in the editor's menu bar.

## Rendering the PNGs

Requires `rsvg-convert` (`pacman -S librsvg`, `apt install librsvg2-bin`, `brew install librsvg`):

```sh
cd Docs/assets/brand && mkdir -p png
for n in 16 32 48 64 128 256 512 1024; do
  rsvg-convert -w $n -h $n weft-mark.svg       -o png/weft-mark-$n.png
  rsvg-convert -w $n -h $n weft-mark-dark.svg  -o png/weft-mark-dark-$n.png
  rsvg-convert -w $n -h $n weft-mark-light.svg -o png/weft-mark-light-$n.png
done
```

- **Host icons** (repo root): `for n in 256 128 64 32; do rsvg-convert -w $n -h $n Docs/assets/brand/variants/weft-mark-B.svg -o Source/Weft.Host/Resources/weft-icon-$n.png; done`
- **Windows `.ico`:** `magick png/weft-mark-16.png png/weft-mark-32.png png/weft-mark-48.png png/weft-mark-256.png weft-mark.ico`

## The three variants

In `Docs/assets/brand/variants/`: **A** is primary, **B** is compact (app icons, banners, black backgrounds), and **C** is < 24 px favicons only.

| | A | B | C |
| --- | --- | --- | --- |
| | ![Variant A](../assets/brand/variants/weft-mark-A.svg){ width="220" } | ![Variant B](../assets/brand/variants/weft-mark-B.svg){ width="220" } | ![Variant C](../assets/brand/variants/weft-mark-C.svg){ width="220" } |
| **Construction** | W + weaving band + orbit | A without orbit | Orbit + band behind all strokes |
| **Use** | ≥ 48 px primary | 24–47 px, app icons, banners | < 24 px favicons |
| **Trade-off** | Busy < 32 px | No orbit | Cleanest 16 px W; no weave |
