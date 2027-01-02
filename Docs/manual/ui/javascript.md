# JavaScript in UI pages

UI pages are HTML over RmlUi. Alongside HTML, CSS, and `<script type="text/luau">`, a page can run JavaScript inside its own document for interface behaviour such as DOM updates, local form state, animations, and event handling.

Luau is the language of games and mods; JavaScript runs only inside UI pages.

## What it is for and what not

Use JavaScript in a page for view logic that belongs to that page: toggling classes, building list items from state, formatting text, handling input events, or driving `requestAnimationFrame` transitions.

Do not try to reach into the game world from JavaScript. A page's JavaScript cannot read ECS entities, physics, files, networking, save data, or another page's DOM. Keep game state, rules, saving, and world interactions in Luau, and pass only the data the UI needs through `document:post` and `game.post`.

<a id="a-first-page"></a>
## A first page

A `<script>` tag without a `type` attribute, or with `type="text/javascript"`, runs as JavaScript. You can write it inline or load a `.js` file with `src`:

```html
<!-- res://ui/hud.html -->
<html>
<head>
  <link rel="stylesheet" href="hud.css">
  <script src="hud.js" defer></script>
</head>
<body>
  <div id="health">100</div>
  <button id="heal">Heal</button>
</body>
</html>
```

```js
// res://ui/hud.js
const healthEl = document.getElementById("health");
const healButton = document.getElementById("heal");

game.on("health", (value) => {
  healthEl.textContent = String(value);
});

healButton.addEventListener("click", () => {
  game.post("heal", { amount: 25 });
});
```

- A `<script>` in `<head>` without `defer` runs before `<body>` exists. Put scripts at the end of `<body>`, or use `<script src="..." defer>` in `<head>` to run after the body is built and before the `load` event fires.
- `<script type="text/luau">` runs Luau instead. Other `<script type="...">` values (including `"module"`) are not run and log a warning.
- HTML `on*` attributes (such as `onclick="..."` in HTML or set from Luau) still run as Luau. JavaScript can attach listeners with `addEventListener` or `element.onclick = fn`, and `on*` attributes written by JavaScript through `innerHTML` or `setAttribute` do not run.
- `<script>` and `<style>` elements created or inserted by JavaScript (including `<script>` tags inside `innerHTML`) do nothing.

For the TypeScript editor experience, generate the type definition file with `--luau-defs` (see [Runtime CLI](../running/runtime.md)):

```sh
Weft.Runtime --luau-defs path/to/project
```

That writes `weft-ui.d.ts` right beside `weft.d.luau`, declaring `game.post`, `game.on`, and `WeftJsonValue` for editors and type checkers.

## Talking to Luau

JavaScript and Luau communicate asynchronously through named JSON messages on the document.

### From JavaScript to Luau

In JavaScript, call `game.post(name, value?)`:

```js
game.post("buy", { item: "potion", count: 2 });
game.post("close"); // omits value -> Luau receives nil
```

In Luau, listen on the matching `UiElement` document with `document:on_post(name, handler)`:

```lua
local token = doc:on_post("buy", function(payload)
  if payload and payload.item == "potion" then
    give_potion(payload.count or 1)
  end
end)

-- Stop listening later if needed:
doc:unlisten(token)
```

`document:on_post` returns a listener token that works with `document:unlisten(token)` and `ui:unlisten(token)`. Calling `game.post` throws a `TypeError` for values that cannot be converted to JSON (functions, symbols, `BigInt`, cyclic objects) or a `RangeError` if the serialized payload is larger than 1 MiB or deeper than 64 levels. `undefined` or an omitted argument arrives in Luau as `nil`.

### From Luau to JavaScript

In JavaScript, register one handler per message name with `game.on(name, handler)`:

```js
game.on("inventory", (items) => {
  renderInventory(items);
});

// Passing anything other than a function removes the handler:
game.on("inventory", null);
```

Registering a new function for the same `name` replaces the previous one. A page can keep at most 256 active `game.on` handlers at once (`RangeError` beyond that).

In Luau, call `document:post(name, value)`:

```lua
doc:post("inventory", {
  { id = "potion", count = 3 },
  { id = "key", count = 1 },
})
```

`document:post` accepts `nil`, booleans, integers, finite numbers (`NaN` and `±Infinity` error), strings, lists, and record tables up to 1 MiB and 64 nesting levels. If no `game.on` handler is registered for `name` (or JavaScript has been turned off on that page), the message is dropped. Deliveries run within the owner's per-frame budget; extra messages wait in a per-page queue of up to 1,024 messages / 4 MiB across frames.

## Limits

Every page runs in its own isolated JavaScript runtime, created only if the page actually runs JavaScript (pages with only HTML, CSS, or Luau use zero JavaScript memory). Each runtime enforces fixed safety limits:

| Limit | Value | What happens when exceeded |
| --- | --- | --- |
| Heap memory per page | 64 MiB | Stops the running script (`RangeError` / out of memory) and adds a strike |
| Call stack | 512 KiB (up to 8 nested entries, 16 nested `dispatchEvent` calls) | Throws `RangeError` / `InternalError` |
| Time per entry | 50 ms per script tag, event, timer, or `game.on` delivery (including microtasks; host work inside `game.post` does not count) | Interrupts the script and adds a strike |
| Strikes per page | 3 timeouts or out-of-memory stops | Turns off JavaScript on that page and frees its runtime |
| Frame budget per owner | 8 ms per frame shared across all pages owned by the base game or by one mod (timers, `requestAnimationFrame`, `game.on` delivery) | Remaining work waits for the next frame; a mod whose pages run over in 600 net frames loses JavaScript on its pages |
| Script source size | 4 MiB | Script does not run; `eval` and `Function` throw `RangeError` |
| Single text / JSON payload | 1 MiB (JSON depth 64; selector length 512 chars) | Throws `RangeError` or errors on `document:post` |
| DOM size and depth | 50,000 units (elements plus 1 per KiB, rounded up, of script-written text, comments, attributes, styles, and classes), max tree depth 256 | Throws `RangeError` |
| Active timers / event listeners | 4,096 timers, 50,000 listeners per page | Throws `RangeError` |
| Variadic arguments | 4,096 per call | Throws `RangeError` |
| Console messages | 100 calls per entry; 100 distinct messages remembered per page | Extra calls are dropped |
| Waiting `game.on` queue | 1,024 messages or 4 MiB per page | New deliveries are dropped once full |

## What mods may do

Mods follow the same package permissions as assets and Luau scripts:

- A package that includes HTML/CSS/JS UI pages must set `apiVersion = 2` (or `"2"`) in `mod.wmod` (the package manifest declaration for UI support). See [Packages](../packages/packages.md).
- Page JavaScript runs under the identity of the package that loaded the document (or inserted elements through `inner_html`).
- `<script src="...">` can only read files that owner is allowed to read: `res://` and the owner's package and declared dependencies.
- Each mod gets its own 8 ms per-frame execution budget across its pages. If a mod repeatedly overshoots that share (600 net slow frames: +1 per frame work has to wait, -1 per frame it fits), the engine turns off JavaScript on that mod's pages so it cannot stall the game.

## Hot reload

When running with `--watch` or in the editor, editing a `.js`, `.html`, or `.css` file under `res://` or `mod://` reloads any open screen document that loaded it (keeping its shown/modal state and document `listen`/`on_post` listeners) and reloads matching [in-world UI panels](in-the-world.md). See [Hot reload](../running/hot-reload.md).

## What the DOM has and lacks

Pages run on RmlUi rather than a full browser engine, so only the subset below is exposed.

| Area | Available | Not available |
| --- | --- | --- |
| Globals | `window`, `self`, `globalThis`, `document`, `Event`, `CustomEvent`, `AbortController`, `AbortSignal`, `getComputedStyle(el, pseudo?)` (pseudo empty/`null`/`undefined` only), `addEventListener`, `removeEventListener`, `dispatchEvent` (forwarded to `document`), `setTimeout`, `setInterval`, `requestAnimationFrame`, `clearTimeout`, `clearInterval`, `cancelAnimationFrame`, `console` (`log`, `info`, `debug`, `warn`, `error`), `game` (`post`, `on`), `performance.now`, `queueMicrotask`, `atob`, `btoa` | `fetch`, `XMLHttpRequest`, `WebSocket`, `localStorage`, `sessionStorage`, `IndexedDB`, `URL`, `history`, `location`, `navigator`, `MutationObserver`, `ResizeObserver`, `IntersectionObserver`, `<canvas>`, WebGL, WebAudio |
| JavaScript language | Standard built-ins (`Object`, `Array`, `Map`, `Set`, typed arrays, `Promise`, `Proxy`, `JSON`, `Date`, `RegExp`, `eval`) | `WeakRef`, `FinalizationRegistry`, `SharedArrayBuffer`, `Atomics`, ES modules (`import`, `export`, `import()`), filesystem/OS/env access |
| `document` | `body`, `documentElement`, `head` (`null`), `nodeType` (`9`), `nodeName` (`"#document"`), `childNodes`, `activeElement`, `getElementById`, `querySelector`, `querySelectorAll`, `contains`, `createElement` (`body`/`html`/`head` rejected), `createElementNS`, `createTextNode`, `createComment`, `createDocumentFragment`, `addEventListener`, `removeEventListener`, `dispatchEvent` | `write`, `open`, `close`, `cookie`, `title`, `domain`, `readyState`, `forms`, `images`, `scripts` |
| `Node` & `DocumentFragment` | `parentNode`, `firstChild`, `lastChild`, `nextSibling`, `previousSibling`, `childNodes`, `nodeType` (`1`, `3`, `8`, `11`), `nodeName`, `nodeValue`, `data`, `textContent` (setting destroys existing children—held refs fail as removed), `isConnected`, `ownerDocument`, `appendChild`, `insertBefore`, `removeChild`, `replaceChild`, `remove`, `before`, `after`, `replaceWith`, `cloneNode(deep)`, `contains`, `children`, `append`, `prepend`, `replaceChildren`, `querySelector`, `querySelectorAll` (on fragments) | `compareDocumentPosition`, `isEqualNode`, `normalize`, `baseURI`, `getRootNode`, Shadow DOM, `<template>` |
| `Element` | `tagName`, `localName`, `namespaceURI`, `attributes`, `id`, `className`, `type`, `value`, `checked`, `disabled`, `selected`, `selectedIndex`, `innerHTML`, `children`, `style` (`setProperty`, `removeProperty`, `getPropertyValue`, `cssText`, camelCase and `--*` properties), `classList` (`add`, `remove`, `toggle`, `contains`), `dataset`, `on*` handler properties, `getAttribute`, `setAttribute`, `hasAttribute`, `removeAttribute`, `focus`, `blur`, `click`, `getBoundingClientRect` (previous frame's border box), `append`, `prepend`, `replaceChildren`, `matches`, `closest`, `querySelector`, `querySelectorAll` | `outerHTML`, `insertAdjacentHTML`, `scrollIntoView`, `scrollLeft`/`scrollTop`/`scrollWidth`/`scrollHeight`, `clientWidth`/`offsetWidth`, SVG/MathML elements, CSSOM rule lists, pseudo-element computed styles |
| Events | `click`, `dblclick`, `mousedown`, `mouseup`, `mousemove`, `mouseover`, `mouseout`, `mouseenter`, `mouseleave`, `contextmenu`, `wheel`, `keydown`, `keyup`, `textinput`, `input`, `change`, `submit`, `focus`, `blur`, `focusin`, `focusout`, `scroll`, `resize`, `dragstart`, `drag`, `dragend`, `dragover`, `dragdrop`, `dragout`, `animationend`, `transitionend`, `load`, `unload`; `addEventListener` options (`capture`, `once`, `passive`, `signal`), `{ handleEvent }`, `preventDefault` (cancels default RmlUi behavior when cancelable and not passive, in capture, target, and bubble phases without dropping target listeners), `Event` / `CustomEvent` fields (`type`, `target`, `currentTarget`, `relatedTarget`, `eventPhase`, `bubbles`, `cancelable`, `composed`, `defaultPrevented`, `isTrusted`, `timeStamp`, `detail`, `clientX`, `clientY`, `button`, `ctrlKey`, `shiftKey`, `altKey`, `metaKey`, `key`, `code`, `data`, `deltaX`, `deltaY`); `event.target`, `relatedTarget`, and `document.activeElement` normalize internal control parts to their owning element | `keypress`, `pointer*`, `touch*`, `beforeinput`, `composition*`, `cut`, `copy`, `paste` |

For the C++ and C# implementation details, see [UI JavaScript architecture](../../engine/ui-javascript.md).

Preact, React 18 and Vue 3 work, as their browser builds: put the library's file with the page and load it with a `<script src>`. With Vue, give the template in the `template:` option: `{{ }}` written in the page's HTML is read by the engine's own data bindings first.

Alpine.js does not work in UI pages because it requires `MutationObserver` (to observe DOM changes) and `<template>` elements with `.content` fragments (for `x-if` and `x-for`), neither of which the page DOM provides.

During a `click` event on a connected checkbox or radio button, `.checked` reflects the toggled state in JavaScript (and reverts if `preventDefault()` is called; writing `.checked` inside the listener prevents a double flip). Without modifying RmlUi, `hasAttribute('checked')` and the `:checked` CSS state still update after the `click` listeners, a detached `el.click()` flips after listeners, and untrusted `dispatchEvent(new Event('click'))` does not trigger RmlUi's default toggle.
