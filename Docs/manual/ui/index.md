# User interface

Weft's game UI is made of **HTML pages** styled with CSS and scripted in **Luau**—or, inside a page only, in [JavaScript](javascript.md)—drawn by **RmlUi** and exposed through the Luau global `ui`. Both the base game and mods build screens, HUDs, and widgets using documents with embedded [Luau scripts](#scripts-in-documents), [JavaScript](javascript.md), and [data models](#data-models). Documents can also stand [in the world](in-the-world.md). (For developer overlays and editor tools, see [Dev tools](../running/devtools.md).)

```lua
local doc = ui:load_document("res://ui/menu.html")   -- or ui:load_document_text(html) / ui:create_document()
doc:show()
doc:by_id("start"):listen("click", function(event)
	print("clicked", event.target.id, event:get_number("mouse_x"))
end)

local toast = doc:create_element("div")
toast.class_name = "toast"
toast:append(toast:create_text("Saved"))
doc:append(toast)
```

## Documents and built-in defaults

Every document automatically receives a base stylesheet (`box-sizing: border-box`, block defaults, form controls, scrollbars, full-screen `body`, and the built-in **Inter** font in regular/bold/italic) layered beneath your own CSS rules. Paths in `<link>` and `src` resolve through the virtual file system (`res://`, `mod://<id>/`, `user://`, or relative to the document).

```html
<!DOCTYPE html>
<html>
<head>
  <link rel="stylesheet" href="theme.css">
  <script type="text/luau" src="menu.luau"></script>
</head>
<body>
  <div class="card">
    <h1>Crate Runner</h1>
    <button id="start" class="primary" onclick="on_start()">Start</button>
    <button id="options" onclick="on_options()">Options</button>
    <button id="quit" onclick="on_quit()">Quit</button>
  </div>
</body>
</html>
```

![A dark card in the middle of the screen with the title Crate Runner, the line Knock down the pyramid and three buttons, Start in blue, Options and Quit](../../assets/screenshots/ui/menu.png){ width="720" }

*Main menu document centered with flexbox and styled via a shared `theme.css`.*

![A card titled Options with a Theme button showing dark, a Volume row at 80 percent with minus and plus buttons around a blue bar, and a Back button](../../assets/screenshots/ui/options.png){ width="720" }

*Options screen bound to a data model (`{{theme}}`, `data-style-width="volume_width"`).*

![A card titled Paused with Resume, Options and Main menu buttons over the dimmed HUD and the wireframe scene](../../assets/screenshots/ui/pause.png){ width="720" }

*Pause card layered over the active HUD with a translucent scrim.*

- **Element handles:** Elements held in Luau are weak handles (`el.is_alive`). Unattached elements created via `create_element`/`create_text` are destroyed when garbage-collected or via `el:destroy_element()`; `doc:close()` unloads a document and all its elements.
- **DOM names in Luau:** Members use the engine's `snake_case` naming; the existing names (`by_id`, `create_text`, `listen`, `unlisten`, `rect`, `child_count`, `child`, `parent`) remain available. Dead or destroyed handles (after `destroy_element()`, replacing `inner_html`/`text_content`, or closing a document) return `nil`, empty strings/tables, or `false` and ignore writes. Detached handles (`remove()` / `remove_child()`) stay alive until re-inserted, destroyed, or garbage-collected.

| DOM name | Luau name | Notes |
|---|---|---|
| `getElementById` | `get_element_by_id(id)` | Searches this element and its descendants (including `<select>` options); `nil` when absent. |
| `querySelector` | `query_selector(selector)` | First match below this element (root included on a document); `nil` when absent or selector invalid. Errors over 512 bytes. |
| `querySelectorAll` | `query_selector_all(selector)` | Array table of matches (root included on a document), skipping control parts; empty table when absent or selector invalid. Errors over 512 bytes. |
| `createElement` | `create_element(tag)` | Makes a detached element in this element's document. |
| `createTextNode` | `create_text_node(text)` | Makes a detached text node. |
| `appendChild` | `append_child(child)` | Moves `child` (detached or already in a tree) to the end and returns it; `nil` for invalid moves (loops, documents, control parts, excessive depth). |
| `insertBefore` | `insert_before(child, before?)` | Existing method; returns a boolean and requires `child` to be detached first. |
| `append` | `append(child)` | Existing method; takes one detached `UiElement` and returns a boolean (not variadic). |
| `removeChild` | `remove_child(child)` | Detaches a direct child and returns it; `nil` when not a direct child. |
| `remove` | `remove(child?)` | With no argument, detaches this node (handle stays alive). With `child`, removes that child (existing API). Returns a boolean. |
| `replaceChild` | `replace_child(new_child, old_child)` | Replaces direct child `old_child` with `new_child` and returns `old_child`; `nil` when invalid. |
| `cloneNode` | `clone_node(deep?)` | Detached copy (attributes, inline styles, form value, and descendants when `deep` is true); `nil` for documents or dead elements. |
| `textContent` | `text_content` | Concatenated descendant text; setting replaces children with one plain text node (no HTML parsing). |
| `innerHTML` | `inner_html` | Existing property; setting replaces children by parsing HTML. |
| `id` | `id` | Existing property. |
| `className` | `class_name` | Existing property. |
| `classList` | `class_list` | `add(...)`, `remove(...)`, `toggle(name, force?)`, `contains(name)`. `nil` for a dead element. |
| `getAttribute` | `get_attribute(name)` | Existing method (ASCII case-insensitive); `nil` when absent. |
| `setAttribute` | `set_attribute(name, value)` | Existing method (ASCII case-insensitive). |
| `hasAttribute` | `has_attribute(name)` | Existing method (ASCII case-insensitive). |
| `removeAttribute` | `remove_attribute(name)` | Existing method (ASCII case-insensitive). |
| `style` | `style` | `css_text`, `get_property_value(name)`, `set_property(name, value)`, `remove_property(name)` (camelCase or kebab-case). `nil` for a dead element. |
| `parentElement` | `parent_element` | `nil` for a document, detached element, or text parent. Skips `<select>`'s internal box. |
| `children` | `children` | Array table of direct element children (skipping text nodes; `<option>`s for `<select>`). |
| `firstElementChild` | `first_element_child` | First direct element child (skipping text nodes); `nil` when none. |
| `lastElementChild` | `last_element_child` | Last direct element child (skipping text nodes); `nil` when none. |
| `nextElementSibling` | `next_element_sibling` | Next sibling element (skipping text nodes); `nil` when none. |
| `previousElementSibling` | `previous_element_sibling` | Previous sibling element (skipping text nodes); `nil` when none. |
| `closest` | `closest(selector)` | Nearest matching element going up (self included); `nil` when absent or invalid. Errors over 512 bytes. |
| `matches` | `matches(selector)` | Whether this element matches the selector. Errors over 512 bytes. |
| `contains` | `contains(other)` | Whether `other` is this element or inside it (`false` for `nil` or dead elements). |
| `addEventListener` | `add_event_listener(type, handler, capture?)` | Same as `listen`; returns a numeric listener token. |
| `removeEventListener` | `remove_event_listener(token)` | Same as `unlisten`; takes the token returned by `add_event_listener` / `listen`. |
| `dispatchEvent` | `dispatch_event(type, bubbles?, cancelable?)` | Dispatches an event of `type`; returns `false` if canceled (`event:stop_propagation()` when cancelable) or dead. |
| `focus` / `blur` / `click` | `focus()` / `blur()` / `click()` | Existing methods (`focus()` returns a boolean). |
| `getBoundingClientRect` | `get_bounding_client_rect()` | Table with `x`, `y`, `left`, `top`, `width`, `height`, `right`, `bottom` (previous frame's border box; all `0` when dead). `rect()` still returns `x, y, width, height`. |
| `value` | `value` | Live form control value (`input`, `textarea`, `select`), option text without `value` attr, or `value` attribute. |
| `checked` | `checked` | Boolean backed by the `checked` attribute. |
| `disabled` | `disabled` | Boolean backed by the `disabled` attribute. |
- **In a handler:** A handler of an event may remove the element it is on, close its document or replace the form it is in: the elements are gone at once. `ui:update()` does nothing there. An input whose `type` a handler changes has the new one from the next frame.
- **Parts of a control:** The elements that a control or a scrollbar is made of (the arrow of a select, the bar of a slider) can be styled and be the target of an event, but scripts cannot move, fill or remove them.
- **Hot reload:** Reloading a script module automatically closes documents and removes listeners created while that module loaded.
- **Inspector:** Set `ui.debugger = true` to toggle RmlUi's live element and style inspector over the viewport.

## HTML pages

A document is read as a browser reads HTML: tags may be left open, names are not case-sensitive, attributes need no quotes, and a `<p>` closes the one before it. What a script puts in a page with `inner_html` is read the same way, and what `inner_html` gives back is HTML.

Every document is read this way. What differs from a browser:

- **Styles** are CSS, but not all of it: see [Styles](#styles). The log names what is not understood.
- **Scripts** are Luau, `<script type="text/luau">`, or [JavaScript](#javascript), a `<script>` with no type or with `type="text/javascript"`. A `<script>` of another type, `module` included, is not run, and the log says so.
- **Not read:** `<svg>`, `<math>` and `<template>`, and a `<link>` that is not a style sheet.
- **A slash does not close a tag:** `<div/>` is an open `<div>`, as in a browser. Write `<div></div>`.
- **In `{{ }}`**, put spaces around `<`, or the parser takes it for the start of a tag.
- **Limits**, so that a mod cannot use up the machine: 1 MiB a page, 256 elements nested, 64 grids inside one another (what is inside the deepest is not laid out, and the log says so), 512 attributes on a tag. A page over them is not loaded, and the log says why. Text is drawn at 800 px at most, and all large text together (over 64 px) has a memory limit of 256 MB: past it letters are left out, until the memory is released a few seconds later at most. A text effect has an outline of 32 px and a blur of 100 px at most, and is left out where it would take too long to draw.

## Styles

Write declarations as you would for a browser. A property or a value that is not understood is left out on its own, never its whole rule, and the log names the file, the line, the property and the value, once.

| What | Works | Differs from a browser | Not there |
|---|---|---|---|
| Borders | `border`, `border-top` and the other sides in any order (`1px solid #888`, `solid 2px red`, `none`, `0`), `border-style`, `thin` `medium` `thick` | `dashed`, `dotted`, `double` and the other styles are drawn solid. `border: 1px #888`, with no style word, draws a border (a browser draws none) | `outline` |
| Colours | All named colours, `#rgb` to `#rrggbbaa`, `rgb()`, `hsl()`, `hwb()`, `lab()`, `lch()`, `oklab()`, `oklch()`, `color-mix()` in `srgb` or `oklab`, `currentcolor`, `transparent` | `color-mix()` takes constant colours only | Other colour spaces |
| Backgrounds | `background` and `background-color`, `-image`, `-size`, `-position`, `-repeat`, several layers, images and gradients | A gradient always fills the box. `space` and `round` repeat plainly | `data:` addresses, `background-attachment`, `-clip`, `-origin` |
| Sizes | `px` `em` `rem` `%` `vw` `vh` `vmin` `vmax` `in` `cm` `mm` `q` `pt` `pc` `dp`, `calc()` `min()` `max()` `clamp()` (including mixed `%` and lengths on `width`, `height`, `min-*`, `max-*`, `margin`, `padding`, `top`/`right`/`bottom`/`left`/`inset`, `gap`, `flex-basis`, `font-size`, `line-height`, `vertical-align`, `transform-origin`, `perspective-origin`, `translate*()`, and `background-size`) | Physical units grow with the display scale. Mixed `calc()` values cannot be interpolated smoothly by transitions/animations (they step discretely). Expressions are capped at 32 nested levels, 256 terms, and 64 arguments | Mixed `%` and lengths on `border-width`, `border-radius`, `letter-spacing`, `background-position`, `translateZ()`, `perspective`, `box-shadow`, filters, decorator arguments, and gradient color stops (logged once and ignored) |
| Text | `font`, lists of families (the first loaded one is used), `bolder` `lighter`, `text-align: start` and `end` | `serif`, `sans-serif`, `monospace` and the other generic names are the built-in font | `small-caps`, list markers |
| Motion | `transition` and `animation` and their long names, `ms` and `s`, `ease` and its kin, `linear`, `cubic-bezier()`, `steps()` | RmlUi's names (`quadratic-out`) work too | Negative durations and delays, `animation-direction: reverse`, `animation-fill-mode: forwards` |
| Cascade | `!important`, `inherit`, `initial`, `unset`, custom properties and `var()`, `html`, `:root`, `:is()`, `:where()`, escaped names and values | `html` and `body` are one element. `revert` is `unset`. `:is()` takes the greatest specificity of its arguments; `:where()` adds none. What a script sets counts as the element's own style; a running animation wins over `!important` | Nested rules, `::before`, `::after` |
| Effects | `opacity`, `box-shadow`, `filter`, `transform`, `decorator` | `opacity` applies to each thing drawn, not to the element as one picture: where its own parts overlap, what is behind them shows through more. A child that sets `opacity` replaces its parent's | |
| Layout | Block, inline, flex, grid (`display: grid` and `inline-grid`, tracks with `px` `%` `em` `fr` `auto` `min-content` `max-content` `minmax()` `repeat()` with `auto-fill`/`auto-fit`, `grid-template-areas`, `grid-column`/`grid-row`/`grid-area` with positive/negative lines and `span`, `grid-auto-flow` `row`/`column`/`dense`, `grid-auto-rows`/`columns`, `gap`, `justify-`/`align-`/`place-` items, self and content, positioned children), tables, `position`, `inset`, `overflow` | `box-sizing` is `border-box` unless you set it. Flex items follow `order`, and `overflow-wrap: break-word` breaks a long word. See [what differs from a browser](#what-differs-from-a-browser) | `subgrid`, `masonry`, named grid lines other than those of `grid-template-areas` |
| At-rules | `@media` (size, ratio, resolution, `orientation`, `print`, `prefers-reduced-motion`), `@keyframes`, `@font-face` | `prefers-reduced-motion: reduce` never matches | `@supports`, `@import`, `@layer`, `@container` (skipped whole) |

A style sheet is read up to 2 MiB and 8192 selectors, so that a mod cannot use up the machine.

## What differs from a browser

Pages are compared with a browser, element by element, to within a pixel. What is still different:

- A child's top or bottom margin stays inside its parent instead of collapsing through it. Give the margin to the parent, or use `gap`.
- A table whose columns have no widths shares its width equally, not by what the cells hold. Set widths on the first row.
- A field or list box sits on its line by its bottom edge, so a line that holds only one is a few pixels taller than in a browser. A flex container avoids it.
- Text can be a pixel or two wider or narrower, as letters advance by whole pixels.
- There are no list markers: draw them yourself.
- `overflow-wrap: normal` does not turn off an earlier `break-word`; `word-break: normal` does.
- Boxes inside boxes can get slow, where a browser does not: each level of `display: flex` rows inside one another costs three to four times the one before (8 levels take about 16 ms to lay out, 10 about 200 ms). Columns, and rows and columns alternating, go much further; tables, floats, inline blocks and absolute boxes slow down the same way from about 20 levels.

## Preview in a browser

A page is an HTML file, so a browser opens it directly, which is quick for working on layout and colors. What the browser does not have:

- Luau scripts, and so the clicks and screens they make. A page's [JavaScript](#javascript) does run, without the messages from Luau.
- Data binding: `{{speed}}` shows as written.
- The base style sheet (`border-box`, a body that fills the screen, the Inter font). Say in your own style sheet what your layout relies on, as the UI sample's `theme.css` does.
- `res://` and `mod://` paths. Use paths relative to the page.

## Menus: gamepad and keyboard

HUD documents shown with `doc:show()` stay untouched by arrow keys and gamepads. For a menu, call `doc:show_modal()`:

- It traps focus in that document, stops other documents from reacting to the pointer or keys, and gives `body` the `:modal` pseudo-class (the base stylesheet turns on Tab, arrow navigation and a focus ring only inside `body:modal`, skipping `[disabled]` controls).
- Focus starts on the element with an `autofocus` attribute, or else the first enabled control (`button`, `a`, `input`, `select`, `textarea`).
- The focus ring (`:focus-visible`) is shown unless the mouse was the last input used in the UI.
- `ui.wants_navigation` stays `true` while a modal document is open and until the end of the frame in which the last one closes, so the press that closes a menu does not also reach game actions or quit on `Escape`.
- Stacking a second modal document sends input to the top one; hiding or closing it restores focus to the document underneath.
- Typing text with a gamepad needs the system's own on-screen keyboard.

| Input | Action |
| --- | --- |
| D-pad / Left stick / Arrow keys | Move focus (`nav-up`, `nav-down`, `nav-left`, `nav-right`), adjust a range slider (`Left`/`Right`), or pick options in an open `select`. Held gamepad directions repeat after 0.4 s, then every 0.1 s. |
| `Tab` / `Shift+Tab` | Move focus forward / backward. |
| South (`A`) / `Enter` / `Space` | Click the focused control (opens a `select`). |
| East (`B`) / `Escape` | Close an open `select` list, or else send `cancel` to the modal document. |
| `LB` / `RB` | Send `page` to the modal document with `direction` `-1` or `1`. |
| Right stick | Scroll the nearest scrollable box around the focused control. |

### `cancel` and `page` events

```lua
local pause = ui:load_document("res://ui/pause.html")
pause:listen("cancel", function()
	pause:hide()
end)
pause:listen("page", function(event)
	local step = event:get_number("direction") -- -1 for LB, 1 for RB
	switch_tab(step)
end)

input.action_fired:connect(function(action)
	if action == "pause" and not ui.wants_navigation then
		pause:show_modal()
	end
end)
```

### Focus order and styling

- Add `autofocus` to the control that should start focused when the menu opens.
- Override where arrows move with `nav-up`, `nav-down`, `nav-left`, `nav-right` (for example `nav-right: "#apply";`, `nav-down: none;`, or `nav: auto;`).
- Restyle the default blue focus ring (`box-shadow: 0 0 0 2px #3b82f6;`) in your CSS with `body:modal button:focus-visible` (and `a`, `input`, `select`, `textarea`) to match its specificity.

## Fonts

Load a single face with `ui:load_font(path, family, bold, italic, fallback)` or a complete **font family asset** ([`.wfnt`](../assets/formats.md#implemented-formats)):

```xml
<FontFamily version="1" name="Game Sans">
  <Face file="res://fonts/GameSans-Regular.ttf"/>
  <Face file="res://fonts/GameSans-Bold.ttf" weight="bold"/>
  <Face file="res://fonts/GameSans-Italic.ttf" style="italic"/>
  <Fallback ref="res://fonts/cjk.wfnt"/>
  <Fallback ref="res://fonts/Emoji.otf"/>
</FontFamily>
```

```lua
local family = ui:load_font_family("res://fonts/game.wfnt") -- returns "Game Sans"
```

- **Weights & styles:** `regular` / `bold`, `normal` / `italic`.
- **Global fallback list:** Fallbacks are appended to one UI-wide fallback chain searched in load order whenever the active font lacks a glyph (max 4 nested `.wfnt` levels; cycles error).
- **No unloading:** Loaded font faces cannot be removed or replaced at runtime; reloading a `.wfnt` only adds newly declared faces (restart to update an existing font file).

## Events and input

Attach listeners with `local id = element:listen(type, handler, capture?)` and remove them with `ui:unlisten(id)`. Standard DOM events (`click`, `mousedown`, `mouseup`, `mouseover`, `mouseout`, `mousemove`, `keydown`, `keyup`, `textinput`, `focus`, `blur`, `change`, `submit`, `scroll`, `resize`, `transitionend`, `animationend`) capture down and bubble up.

- **`event` object** (valid only inside the handler): `event.type`, `event.target`, `event.current`, `event.phase`, `event:stop_propagation()`, `event:get_number(key)`, `event:get_string(key)`, `event:has(key)`.
- **Input routing:** While `ui.wants_mouse` (cursor over UI) or `ui.wants_keyboard` (text input focused) is `true`, [input actions](../input/index.md) are suppressed automatically.

## Scripts in documents

Documents support inline `<script type="text/luau">`, `<script type="text/luau" src="...">`, and `on*` attributes in **Luau** (there is no Lua 5.x runtime):

```html
<!DOCTYPE html>
<head>
  <script type="text/luau">
    clicks = 0
    function bump(element, event)
      clicks += 1
      element.inner_html = "Clicked " .. clicks
    end
  </script>
</head>
<body>
  <button onclick="bump(element, event)">Click</button>
</body>
```

- **Execution timing:** As in a browser, a script in the `<head>` runs before the body is there: define functions and open the data models the page uses there. A script in the body, and one in the head with `src` and `defer`, runs once the whole page is built, before its `load` event, so `document:by_id` finds everything. A `<script>` put in with `inner_html` is not run.
- **Scope:** Each document has isolated globals (`document` is the root `UiElement`). Inline `on*` attributes receive `element` (`event.current`) and `event`. Share state across documents via `require`.
- **Mod sandboxing:** Code and files belong to whoever wrote the markup, not to the document it is in. `<script>` and `on*` handlers run under the memory/time budget and VFS permissions of the script that loaded the document or, for markup that another script put in with `inner_html` or `set_attribute`, of that script, also when the UI makes the elements later (`data-for`, `data-html`). A mod that injects a panel into a HUD cannot reach the HUD document's globals. If the element and the data model it is bound to are of different packages, the mod's rights apply; between two mods nothing runs. Documents, stylesheets, images and fonts are refused, with an error in the log, when the script they are for may not read them.

## JavaScript

A `<script>` with no `type` or `type="text/javascript"` runs JavaScript in that page's own sandboxed runtime ([JavaScript in pages](javascript.md)), enough of the DOM to drive UI frameworks such as Preact alongside Luau:

| In the page (JS) | In Luau |
| --- | --- |
| `game.post("buy", { id: 3 })` | `document:on_post("buy", function(v) … end)` |
| `game.on("gold", n => …)` | `document:post("gold", 120)` |

JavaScript runs only inside UI pages—never in game logic or mods outside a page—and talks to the game only through `game.post` and `game.on`. See [JavaScript in pages](javascript.md) for the setup guide, limits, mod rules, and supported DOM surface.

## Data models

Bind a Luau table to RmlUi's reactive bindings (`{{expr}}`, `data-if`, `data-for`, `data-class-*`, `data-style-*`, `data-value`, `data-event-*`). Open the model before loading documents that reference it:

```lua
local state = { volume = 0.8, name = "Ada", items = { { name = "Sword", qty = 1 } }, player = { hp = 100 } }
function state.buy(event, amount)
	table.insert(state.items, { name = "Arrow", qty = amount })
	model:dirty("items")
end
model = ui:open_data_model("game", state)
```

```html
<body data-model="game">
  <p>{{name}} has {{player.hp}} hp</p>
  <div data-for="item : items">{{item.name}} x{{item.qty}}</div>
  <div data-if="player.hp < 20">Low health!</div>
  <input type="range" min="0" max="1" step="0.1" data-value="volume"/>
  <button data-event-click="buy(3)">Buy</button>
</body>
```

- **Dirty tracking:** Notify RmlUi after mutations via `model:dirty("field")` (dirty the top-level field for nested table/list changes), `model:dirty()` (all fields), or `model:set("field", value)`.
- **Schema stability:** Top-level keys must exist when `open_data_model` runs and keep their type (number, string, bool, struct table, or array list—empty `{}` binds as a list).
- **Two-way & events:** `data-value` writes user edits back into the table; functions on the table handle `data-event-*` (`(event, ...args)`).
- **Lifecycle:** `model:close()` releases a model, also from a handler of its own events; a document that is still open keeps what it shows and no longer follows the model. Hot reload closes models opened by the reloaded module. Duplicate names return `nil`.

![A game view with a panel of speed numbers in the top left, an fps counter in the top right, a minimap square in the bottom left and a Crate Panel from a mod with a Boost button](../../assets/screenshots/ui/hud.png){ width="720" }

*Data-model HUD with a dedicated slot element (`#slot_hud_right`) where a mod injects its own panel.*

## Luau API quick reference

Weft keeps RmlUi's model using snake_case names:

| Operation | Weft Luau API |
| --- | --- |
| Load / create document | `ui:load_document(path)`, `ui:load_document_text(html, url?)`, `ui:create_document()` |
| Show / hide / close | `doc:show()`, `doc:show_modal()`, `doc:hide()`, `doc:close()` |
| Menu navigation | `ui.wants_navigation`, `cancel` and `page` (`direction`) events, `autofocus`, `nav-up` / `nav-down` / `nav-left` / `nav-right`, `:focus-visible` |
| Query & tree edits | `doc:by_id(id)`, `el:append(child)`, `el:insert_before(child, ref)`, `el:remove(child)` |
| Properties & styles | `el.id`, `el.class_name`, `el.inner_html`, `el:set_attribute(k, v)`, `el:get_attribute(k)`, `el:set_property(k, v)` |
| Events | `el:listen(type, fn, capture?)`, `ui:unlisten(id)`, `event:stop_propagation()`, `event:get_number(k)` |
| Data models | `ui:open_data_model(name, tbl)`, `model:set(k, v)`, `model:dirty(k?)`, `model:close()` |

## Effects and animations

Supported visual effects: `border-radius` (including `overflow: hidden` rounded clip masks), `box-shadow`, `mask-image`, `transform`, `decorator: linear-gradient() / radial-gradient() / conic-gradient()` (and `repeating-*`), and `filter: opacity() blur() drop-shadow() brightness() contrast() grayscale() hue-rotate() invert() saturate() sepia()`.

![Twelve swatches on a dark background, each captioned with the style that draws it: rounded corners, a box shadow, linear, radial and conic gradients, a blurred gradient, a drop shadow, a gray gradient, a hue-rotated one, an inverted one, a rotated rectangle and a fading mask](../../assets/screenshots/ui/rcss-effects.png){ width="720" }

*Supported effects rendered by the UI pass.*

- **Grouped opacity:** Plain `opacity` multiplies per-element alpha (overlapping children show through each other); use `filter: opacity()` to composite a subtree as one group.
- **Animations & transitions:** Driven by UI frame updates (capped at 0.1 s per step) with CSS easing (`ease`, `cubic-bezier()`, `steps()`) or RmlUi easing names (`quadratic-out`, `cubic-in-out`). See [Styles](#styles).
- **Unsupported:** `backdrop-filter` and `filter` on the context root element.
