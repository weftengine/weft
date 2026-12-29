# Made with Weft

If you made a game, a tool or a site with Weft, you can say so. The "Made with Weft" badges are artwork you may place anywhere: a loading or splash screen, the credits, the store page, a website, a README. Using them is optional and needs no permission, and it does not mean the engine endorses what you made. They are licensed with the repository ([Apache-2.0](../../about/license.md)), so you can also change their size and put them in a design of yours.

## The files

All of them are in [`Docs/assets/brand/badges/`](https://github.com/weftengine/weft/tree/main/Docs/assets/brand/badges), as SVG (any size, no loss) and as PNG for places that do not take SVG.

<table>
<tr>
<th>File</th><th>Looks like</th><th>Use it</th>
</tr>
<tr>
<td><code>made-with-weft-badge.svg</code></td>
<td><img src="../../../assets/brand/badges/made-with-weft-badge.svg" alt="The Made with Weft badge" width="208"></td>
<td>A button with its own dark background: works on any page or image. 208 × 80, PNG at 1×, 2× and 4×.</td>
</tr>
<tr>
<td><code>made-with-weft-inline-white.svg</code><br><code>made-with-weft-inline-black.svg</code></td>
<td style="background:#202226"><img src="../../../assets/brand/badges/made-with-weft-inline-white.svg" alt="Made with Weft, on one line, white" width="260"></td>
<td>The mark and the words on one line, 684 × 256. White for dark backgrounds, black for light ones. Credits, footers, a loading screen.</td>
</tr>
<tr>
<td><code>made-with-weft-stacked-white.svg</code><br><code>made-with-weft-stacked-black.svg</code></td>
<td style="background:#202226"><img src="../../../assets/brand/badges/made-with-weft-stacked-white.svg" alt="Made with Weft, stacked, white" width="130"></td>
<td>The mark above the words, 360 × 420: a splash screen, a poster, a square space.</td>
</tr>
<tr>
<td><code>made-with-weft-inline.svg</code></td>
<td>(takes the text colour)</td>
<td>The one-line badge in <code>currentColor</code>: put the SVG inline in HTML (not as an <code>&lt;img&gt;</code>) and it follows the colour of the text around it, themes and hover included.</td>
</tr>
</table>

The PNGs are in `png/`, named `made-with-weft-<kind>-<colour>-<width>.png`. They are made like the other brand PNGs (see [The Weft mark](../../contributing/brand.md#rendering-the-pngs)).

## On a website or a README

```html
<a href="https://weftengine.github.io/docs/">
  <img src="made-with-weft-badge.svg" alt="Made with Weft" width="208">
</a>
```

In Markdown (GitHub shows SVG files from a repository as they are):

```markdown
[![Made with Weft](made-with-weft-badge.svg)](https://weftengine.github.io/docs/)
```

Copy the file next to your page: do not link to the files of the engine's repository from your site, since they can move.

## On a loading or splash screen

A game shows it as any other image. Copy the PNG next to a game [interface document](../ui/index.md) (an image's path in a document is relative to the document), for example `ui/splash.html`, with the stacked badge in white on a dark screen:

```html
<!DOCTYPE html>
<html>
  <head>
    <style>
      body { width: 100%; height: 100%; background-color: #101114; }
      img  { position: absolute; left: 50%; top: 50%; width: 180dp; margin-left: -90dp; margin-top: -105dp; }
    </style>
  </head>
  <body>
    <img src="made-with-weft-stacked-white-360.png">
  </body>
</html>
```

```lua
local splash = ui:load_document("res://ui/splash.html")
splash:show()
task.wait(3)          -- from a task: see Tasks and game time
splash:hide()
```

The engine adds nothing by itself: an exported game keeps the window icon and the screens you give it.

## Rules

- Keep the artwork as it is: do not recolour parts of it, outline it, rotate or stretch it, or change the letters. Use the black, white or `currentColor` variant that fits your background, with at least 4.5:1 contrast.
- Leave a margin of one eighth of the badge's width around it ([clear space](../../contributing/brand.md#clear-space)).
- Do not use the badge in a way that suggests the Weft project made, sells or endorses your product.
