using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using Weft.Native.RmlUi;
using Weft.Reflection;
using Xunit;

namespace Weft.UI.Tests;

/// <summary>
/// A seeded fuzz test for page JavaScript: each seed loads a page with form controls and runs a random, reproducible script of DOM, listener, timer, form, style and
/// <c>game.post</c> operations interleaved with clicks, typing, focus/blur, updates, rendering and closing the page at a random moment. Script errors are accepted;
/// crashes, hangs and engine exceptions are not. Set <c>WEFT_FUZZ_SEEDS</c> to choose how many seeds run, or <c>WEFT_FUZZ_SEED</c> to replay one seed.
/// </summary>
[Collection("gpu")]
public sealed class UiJavaScriptFuzzTests
{
    private const int AllSeeds = 600;
    private const int DefaultSeeds = 24;
    private const long MaxMemoryBytes = 16L << 20;
    private static readonly TimeSpan s_seedTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Seeds that have found a bug: add to this list, never remove from it.</summary>
    private static readonly int[] s_regressions = [184];

    private static readonly string[] s_controlIds =
    [
        "wrap", "btn0", "btn1", "cb0", "cb1", "frm0", "r0", "r1", "r2", "sel0", "o0", "o1", "o2", "tx0", "ta0", "rng0", "host", "s0", "p0", "alt",
    ];

    private static readonly ArKey[] s_keys =
    [
        ArKey.A, ArKey.Return, ArKey.Escape, ArKey.Back, ArKey.Tab, ArKey.Space, ArKey.Delete, ArKey.Left, ArKey.Right, ArKey.Up, ArKey.Down, ArKey.Home, ArKey.End,
    ];

    private static readonly string[] s_typed = ["a", "hello", "12", " ", "é", "<x>", "z"];

    private const string PageHtml = """
        <!DOCTYPE html>
        <style>
          body { display: block; width: 240px; height: 240px; margin: 0; padding: 0; }
          button, div, form, input, label, li, p, section, select, span, textarea, ul {
            display: block;
            margin: 0;
            padding: 0;
          }
          button, input, p, select, textarea { height: 18px; width: 100px; }
          #rng0 { width: 120px; height: 18px; }
          .a { color: red; }
          .b { background-color: rgb(10, 20, 30); }
          .card { opacity: 0.7; }
          .hide { visibility: hidden; }
        </style>
        <body>
          <div id="wrap">
            <button id="btn0">btn0</button>
            <button id="btn1">btn1</button>
            <input id="cb0" type="checkbox"/>
            <input id="cb1" type="checkbox" checked/>
            <form id="frm0">
              <input id="r0" type="radio" name="g" value="0" checked/>
              <input id="r1" type="radio" name="g" value="1"/>
              <input id="r2" type="radio" name="g" value="2"/>
            </form>
            <select id="sel0">
              <option id="o0" value="a">A</option>
              <option id="o1" value="b">B</option>
              <option id="o2">C</option>
            </select>
            <input id="tx0" type="text" value="hi"/>
            <textarea id="ta0">note</textarea>
            <input id="rng0" type="range" min="0" max="10" value="5"/>
          </div>
          <div id="host"><span id="s0">s0</span><p id="p0">p0</p></div>
          <div id="alt"></div>
          <script src="fuzz.js"></script>
        </body>
        """;

    private const string FuzzScript = """
        (function () {
          let state = 1;
          let cbOps = 0;
          let timersMade = 0;
          let closeOnPost = false;
          let depth = 0;
          let lastEvent = null;

          const MAX_NODES = 48;
          const MAX_CHILDREN = 16;
          const MAX_CB_OPS = 24;
          const MAX_TIMERS = 24;
          const MAX_CONTROLLERS = 8;
          const MAX_DEPTH = 3;

          const TAGS = ['div', 'span', 'p', 'button', 'section', 'ul', 'li', 'label', 'form', 'input', 'textarea', 'select', 'option', 'a', 'img'];
          const IDS = ['wrap', 'btn0', 'btn1', 'cb0', 'cb1', 'frm0', 'r0', 'r1', 'r2', 'sel0', 'o0', 'o1', 'o2', 'tx0', 'ta0', 'rng0', 'host', 's0', 'p0', 'alt'];
          const TEXTS = ['', 'a', 'hi', 'world', '0', '<span>x</span>', 'é', 'item'];
          const HTMLS = [
            '',
            '<span>a</span>',
            '<p>b</p><div><span>c</span></div>',
            '<input type="checkbox"/><input type="radio" name="g"/>',
            '<select><option value="1">one</option><option value="2">two</option></select>',
            '<button onclick="print(1)">x</button>',
            'text',
            '<!--c--><span>t</span>',
            '<textarea>hi</textarea><input type="range" min="0" max="10" value="4"/>',
          ];
          const ATTRS = ['id', 'class', 'value', 'checked', 'selected', 'disabled', 'type', 'name', 'min', 'max', 'data-x', 'data-foo-bar', 'title', 'style', 'onclick'];
          const TYPES = ['text', 'checkbox', 'radio', 'range', 'password', 'button', 'submit'];
          const CLASSES = ['a', 'b', 'c', 'on', 'card', 'hide'];
          const STYLE_PROPS = ['width', 'height', 'display', 'color', 'backgroundColor', 'opacity', 'marginLeft', 'paddingTop', 'visibility', '--custom'];
          const STYLE_VALS = ['', '10px', '24px', 'block', 'inline', 'none', 'red', 'rgb(1, 2, 3)', '0.5', 'hidden', 'visible', '2px'];
          const DATA_KEYS = ['x', 'fooBar', 'tag', 'a-b'];
          const EVENTS = [
            'click', 'mousedown', 'mouseup', 'mousemove', 'mouseover', 'mouseout', 'mouseenter', 'mouseleave',
            'contextmenu', 'wheel', 'keydown', 'keyup', 'textinput', 'input', 'change', 'focus', 'blur', 'focusin', 'focusout', 'custom',
          ];
          const ON_PROPS = ['onclick', 'oninput', 'onchange', 'onfocus', 'onblur', 'onfocusin', 'onfocusout', 'onmouseenter', 'onmouseleave', 'oncontextmenu', 'onkeydown'];
          const SELECTORS = ['div', 'span', 'input', 'button', 'select', 'option', '.a', '.card', '#host', '#cb0', 'p, span'];

          const nodes = [];
          const timerIds = [];
          const controllers = [];

          function rng() {
            state = (Math.imul(state, 1664525) + 1013904223) >>> 0;
            return state;
          }
          function n(max) { return max > 0 ? (rng() % max) : 0; }
          function chance(pct) { return n(100) < pct; }
          function pick(arr) { return arr.length ? arr[n(arr.length)] : null; }

          function track(node) {
            if (!node || typeof node !== 'object') return node;
            if (nodes.length < MAX_NODES) {
              nodes.push(node);
            } else {
              nodes[n(nodes.length)] = node;
            }
            return node;
          }

          function seedPool() {
            for (const id of IDS) {
              const el = document.getElementById(id);
              if (el) track(el);
            }
          }

          function pickNode() {
            return nodes.length ? nodes[n(nodes.length)] : document.body;
          }

          function pickParent() {
            const p = pickNode();
            if (!p || p.nodeType === 3 || p.nodeType === 8) return document.getElementById('host') || document.body;
            if (p === document.body && chance(80)) return document.getElementById('host') || document.getElementById('alt') || p;
            return p;
          }

          function ensureRoom(parent) {
            if (parent && parent.childNodes && parent.childNodes.length >= MAX_CHILDREN) {
              if (parent !== document.body) {
                parent.replaceChildren();
              } else {
                const host = document.getElementById('host');
                if (host && host.childNodes.length > 0) host.replaceChildren();
              }
            }
          }

          function makeListener(targetEl, type, capture) {
            const usePrevent = chance(55);
            const useStop = chance(35);
            const removeSelf = chance(30);
            const fn = function (e) {
              if (e) {
                lastEvent = e;
                if (usePrevent && chance(70)) {
                  try { e.preventDefault(); } catch (err) {}
                }
                if (useStop && chance(40)) {
                  try {
                    if (chance(50)) e.stopPropagation();
                    else e.stopImmediatePropagation();
                  } catch (err) {}
                }
                if (removeSelf && chance(35)) {
                  try {
                    if (e.currentTarget && e.currentTarget !== document.body && e.currentTarget.remove) {
                      e.currentTarget.remove();
                    } else if (e.target && e.target !== document.body && e.target.remove) {
                      e.target.remove();
                    }
                  } catch (err) {}
                }
              }
              if (chance(10)) {
                try { targetEl.removeEventListener(type, fn, capture); } catch (err) {}
              }
              if (cbOps < MAX_CB_OPS && depth < MAX_DEPTH) {
                cbOps++;
                depth++;
                try {
                  if (closeOnPost && chance(25)) {
                    game.post('close', 1);
                  } else {
                    doOp(true);
                  }
                } catch (err) {
                } finally {
                  depth--;
                }
              }
              if (chance(3)) {
                throw new Error('fuzz listener');
              }
            };
            return fn;
          }

          function makeOptions() {
            const mode = n(4);
            if (mode === 0) return false;
            if (mode === 1) return true;
            const opts = { capture: chance(50), once: chance(50), passive: chance(30) };
            if (chance(40)) {
              if (controllers.length && chance(70)) {
                opts.signal = pick(controllers).signal;
              } else {
                opts.signal = AbortSignal.abort('already');
              }
            }
            return opts;
          }

          function makeVarArgs() {
            const count = n(4);
            const args = [];
            for (let i = 0; i < count; i++) {
              args.push(chance(40) ? pick(TEXTS) : pickNode());
            }
            return args;
          }

          function makeTimerFn() {
            return function () {
              if (cbOps >= MAX_CB_OPS || depth >= MAX_DEPTH) return;
              cbOps++;
              depth++;
              try {
                if (closeOnPost && chance(35)) {
                  game.post('close', 1);
                } else {
                  const ops = 1 + n(3);
                  for (let i = 0; i < ops && cbOps < MAX_CB_OPS; i++) {
                    cbOps++;
                    try { doOp(true); } catch (err) {}
                  }
                }
              } finally {
                depth--;
              }
            };
          }

          function doOp(fromCallback) {
            const a = pickNode();
            const b = pickNode();
            if (!a) return;
            switch (n(28)) {
              case 0: {
                const el = track(document.createElement(pick(TAGS)));
                if (chance(75)) {
                  const p = pickParent();
                  ensureRoom(p);
                  p.appendChild(el);
                }
                break;
              }
              case 1: {
                const kind = n(3);
                const made = kind === 0
                  ? document.createTextNode(pick(TEXTS))
                  : kind === 1
                    ? document.createComment(pick(TEXTS))
                    : document.createDocumentFragment();
                track(made);
                if (chance(60)) {
                  const p = pickParent();
                  ensureRoom(p);
                  p.appendChild(made);
                }
                break;
              }
              case 2: {
                const p = pickParent();
                ensureRoom(p);
                const mode = n(3);
                if (mode === 0) p.appendChild(a);
                else if (mode === 1) p.insertBefore(a, b);
                else p.insertBefore(a, null);
                break;
              }
              case 3: {
                const mode = n(3);
                if (mode === 0) {
                  if (a !== document.body || chance(5)) a.remove();
                } else if (mode === 1) {
                  a.removeChild(b);
                } else {
                  const c = pickNode();
                  a.replaceChild(b, c);
                }
                break;
              }
              case 4: {
                const args = makeVarArgs();
                const mode = n(6);
                if (mode === 0) { ensureRoom(a); a.append.apply(a, args); }
                else if (mode === 1) { ensureRoom(a); a.prepend.apply(a, args); }
                else if (mode === 2) a.before.apply(a, args);
                else if (mode === 3) a.after.apply(a, args);
                else if (mode === 4) a.replaceWith.apply(a, args);
                else a.replaceChildren.apply(a, args);
                break;
              }
              case 5: {
                const copy = track(a.cloneNode(chance(55)));
                if (chance(65)) {
                  const p = pickParent();
                  ensureRoom(p);
                  p.appendChild(copy);
                }
                break;
              }
              case 6: {
                if (a !== document.body || chance(10)) {
                  a.innerHTML = pick(HTMLS);
                  if (a.firstChild) track(a.firstChild);
                }
                break;
              }
              case 7: {
                if (chance(60)) a.textContent = pick(TEXTS);
                else a.data = pick(TEXTS);
                break;
              }
              case 8: {
                const attr = pick(ATTRS);
                const mode = n(5);
                if (mode === 0) {
                  const val = attr === 'type' ? pick(TYPES) : attr === 'style' ? (pick(STYLE_PROPS) + ':' + pick(STYLE_VALS)) : pick(TEXTS);
                  a.setAttribute(attr, val);
                } else if (mode === 1) a.getAttribute(attr);
                else if (mode === 2) a.hasAttribute(attr);
                else if (mode === 3) a.removeAttribute(attr);
                else void a.attributes;
                break;
              }
              case 9: {
                const cls = pick(CLASSES);
                const mode = n(6);
                if (mode === 0) a.classList.add(cls);
                else if (mode === 1) a.classList.remove(cls);
                else if (mode === 2) a.classList.toggle(cls);
                else if (mode === 3) a.classList.toggle(cls, chance(50));
                else if (mode === 4) a.className = cls + (chance(50) ? ' ' + pick(CLASSES) : '');
                else void a.classList.contains(cls);
                break;
              }
              case 10: {
                const prop = pick(STYLE_PROPS);
                const val = pick(STYLE_VALS);
                const mode = n(6);
                if (mode === 0) a.style[prop] = val;
                else if (mode === 1) a.style.setProperty(prop, val);
                else if (mode === 2) a.style.removeProperty(prop);
                else if (mode === 3) void a.style.getPropertyValue(prop);
                else if (mode === 4) a.style.cssText = 'display: block; color: rgb(2, 3, 4);';
                else {
                  const cs = getComputedStyle(a);
                  void cs.display;
                  void cs.width;
                  void cs.getPropertyValue('opacity');
                  if (chance(20)) cs.width = '10px';
                }
                break;
              }
              case 11: {
                const key = pick(DATA_KEYS);
                const mode = n(3);
                if (mode === 0) a.dataset[key] = pick(TEXTS);
                else if (mode === 1) void Object.keys(a.dataset);
                else delete a.dataset[key];
                break;
              }
              case 12: {
                const mode = n(7);
                if (mode === 0) a.checked = !a.checked;
                else if (mode === 1) a.disabled = !a.disabled;
                else if (mode === 2) a.value = pick(TEXTS);
                else if (mode === 3) a.selected = chance(50);
                else if (mode === 4) a.selectedIndex = n(5) - 1;
                else if (mode === 5) {
                  const opts = a.options;
                  if (opts && opts.length) track(opts[n(opts.length)]);
                } else a.type = pick(TYPES);
                break;
              }
              case 13: {
                if (depth < MAX_DEPTH) {
                  depth++;
                  try {
                    const mode = n(3);
                    if (mode === 0) a.focus();
                    else if (mode === 1) a.blur();
                    else a.click();
                  } finally {
                    depth--;
                  }
                }
                break;
              }
              case 14: {
                const type = pick(EVENTS);
                const opts = makeOptions();
                const capture = opts === true || (typeof opts === 'object' && !!opts.capture);
                a.addEventListener(type, makeListener(a, type, capture), opts);
                break;
              }
              case 15: {
                const prop = pick(ON_PROPS);
                const t = n(5);
                const target = t === 0 ? document : t === 1 ? window : a;
                target[prop] = chance(75) ? makeListener(a, prop.slice(2), false) : null;
                break;
              }
              case 16: {
                if (controllers.length && chance(70)) {
                  pick(controllers).abort('fuzz');
                } else {
                  a.removeEventListener(pick(EVENTS), function () {}, chance(50));
                }
                break;
              }
              case 17: {
                if (depth < MAX_DEPTH) {
                  depth++;
                  try {
                    let ev;
                    const mode = n(4);
                    if (mode === 0 && lastEvent) {
                      ev = lastEvent;
                    } else if (mode === 1) {
                      ev = new CustomEvent(pick(EVENTS), { bubbles: chance(60), cancelable: chance(60), detail: n(100) });
                    } else if (mode === 2) {
                      ev = document.createEvent(chance(50) ? 'Event' : 'CustomEvent');
                      ev.initEvent(pick(EVENTS), chance(60), chance(60));
                    } else {
                      ev = new Event(pick(EVENTS), { bubbles: chance(60), cancelable: chance(60) });
                    }
                    a.dispatchEvent(ev);
                  } finally {
                    depth--;
                  }
                }
                break;
              }
              case 18: {
                if (chance(30) && timerIds.length) {
                  const id = timerIds.splice(n(timerIds.length), 1)[0];
                  const m = n(3);
                  if (m === 0) clearTimeout(id);
                  else if (m === 1) clearInterval(id);
                  else cancelAnimationFrame(id);
                } else if (timersMade < MAX_TIMERS) {
                  timersMade++;
                  const fn = makeTimerFn();
                  const m = n(3);
                  const id = m === 0 ? setTimeout(fn, n(25)) : m === 1 ? setInterval(fn, 5 + n(25)) : requestAnimationFrame(fn);
                  timerIds.push(id);
                }
                break;
              }
              case 19: {
                if (!fromCallback && cbOps < MAX_CB_OPS) {
                  const fn = makeTimerFn();
                  if (chance(50)) queueMicrotask(fn);
                  else Promise.resolve().then(fn);
                } else if (chance(10)) {
                  Promise.reject(new Error('fuzz rej'));
                }
                break;
              }
              case 20: {
                if (closeOnPost && chance(25)) {
                  game.post('close', 1);
                } else if (chance(10)) {
                  game.post('destroy', 1);
                } else {
                  game.post('ping', { step: n(100), s: pick(TEXTS) });
                }
                break;
              }
              case 21: {
                void a.parentNode;
                void a.parentElement;
                void a.firstChild;
                void a.lastChild;
                void a.nextSibling;
                void a.previousSibling;
                void a.firstElementChild;
                void a.lastElementChild;
                void a.nextElementSibling;
                void a.previousElementSibling;
                void a.childNodes;
                void a.children;
                void a.childElementCount;
                void a.isConnected;
                void a.ownerDocument;
                void a.contains(b);
                const sel = pick(SELECTORS);
                void a.matches(sel);
                const found = a.closest(sel) || a.querySelector(sel);
                if (found) track(found);
                void a.querySelectorAll(sel);
                void a.getBoundingClientRect();
                void document.activeElement;
                break;
              }
              case 22: {
                void a.nodeType;
                void a.nodeName;
                void a.tagName;
                void a.localName;
                void a.nodeValue;
                void a.namespaceURI;
                break;
              }
              case 23: {
                const cb = document.createElement('input');
                cb.setAttribute('type', chance(50) ? 'checkbox' : 'radio');
                cb.setAttribute('name', 'g');
                cb.checked = chance(50);
                track(cb);
                cb.addEventListener('click', makeListener(cb, 'click', chance(40)));
                const p = pickParent();
                ensureRoom(p);
                p.appendChild(cb);
                if (chance(50) && depth < MAX_DEPTH) {
                  depth++;
                  try { cb.click(); } finally { depth--; }
                }
                break;
              }
              case 24: {
                const sel = document.getElementById('sel0');
                if (sel) {
                  const opt = track(document.createElement('option'));
                  opt.value = 'v' + n(99);
                  opt.textContent = 'opt' + n(9);
                  if (sel.options && sel.options.length < 8) sel.appendChild(opt);
                  if (chance(50)) opt.selected = true;
                  else sel.selectedIndex = n(4);
                  if (chance(30) && sel.options && sel.options.length > 2) {
                    sel.removeChild(sel.options[0]);
                  }
                }
                break;
              }
              case 25: {
                if (controllers.length < MAX_CONTROLLERS) {
                  const ac = new AbortController();
                  controllers.push(ac);
                  ac.signal.addEventListener('abort', () => {
                    if (cbOps < MAX_CB_OPS && depth < MAX_DEPTH) {
                      cbOps++;
                      depth++;
                      try { doOp(true); } catch (err) {} finally { depth--; }
                    }
                  }, { once: true });
                  const type = pick(EVENTS);
                  a.addEventListener(type, makeListener(a, type, false), { signal: ac.signal });
                } else {
                  const ac = controllers.splice(n(controllers.length), 1)[0];
                  ac.abort('rotated');
                }
                break;
              }
              case 26: {
                document.textContent = 'ignored';
                void document.contains(a);
                void a.contains(document);
                if (depth < MAX_DEPTH) {
                  depth++;
                  try {
                    if (chance(50)) document.dispatchEvent(new Event(pick(EVENTS), { bubbles: true, cancelable: true }));
                    else window.dispatchEvent(new Event(pick(EVENTS), { bubbles: true, cancelable: true }));
                  } finally {
                    depth--;
                  }
                }
                break;
              }
              default: {
                const host = document.getElementById('host') || document.getElementById('alt');
                if (host) {
                  const kept = host.firstChild;
                  if (kept) track(kept);
                  if (chance(50)) host.innerHTML = pick(HTMLS);
                  else host.replaceChildren(pick(TEXTS), document.createElement('span'));
                  if (kept) {
                    try { void kept.isConnected; kept.appendChild(document.createTextNode('!')); } catch (err) {}
                  }
                }
                break;
              }
            }
          }

          game.on('init', function (seed) {
            state = Math.imul((seed | 0) + 1, 2654435761) >>> 0;
            if (state === 0) state = 1;
            cbOps = 0;
            seedPool();
            const ops = 6 + n(8);
            for (let i = 0; i < ops; i++) {
              try { doOp(false); } catch (err) {}
            }
          });

          game.on('allowClose', function () {
            closeOnPost = true;
          });

          game.on('step', function () {
            cbOps = 0;
            const ops = 4 + n(6);
            for (let i = 0; i < ops; i++) {
              try { doOp(false); } catch (err) {}
            }
          });
        })();
        """;

    /// <summary>The seeds of this run, from <c>WEFT_FUZZ_SEEDS</c> (count, default <see cref="DefaultSeeds"/>) or <c>WEFT_FUZZ_SEED</c> (a single seed).</summary>
    public static IEnumerable<object[]> Seeds() => Choose(
        Environment.GetEnvironmentVariable("WEFT_FUZZ_SEEDS"),
        Environment.GetEnvironmentVariable("WEFT_FUZZ_SEED")).Select(static seed => new object[] { seed });

    private static IEnumerable<int> Choose(string? count, string? only)
    {
        if (!string.IsNullOrEmpty(only))
        {
            return [int.Parse(only, NumberStyles.None, CultureInfo.InvariantCulture)];
        }

        int seeds = string.IsNullOrEmpty(count) ? DefaultSeeds : int.Parse(count, NumberStyles.None, CultureInfo.InvariantCulture);
        if (seeds < 1)
        {
            throw new InvalidOperationException($"WEFT_FUZZ_SEEDS is {seeds}: it must be at least 1.");
        }

        IEnumerable<int> chosen = seeds <= AllSeeds
            ? Enumerable.Range(0, seeds).Select(i => i * AllSeeds / seeds)
            : Enumerable.Range(0, seeds);
        return chosen.Concat(s_regressions).Distinct().Order();
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public void RandomDomEventTimerAndCloseSequencesNeverCrashHangOrThrow(int seed)
    {
        var watch = Stopwatch.StartNew();
        UiSystem.SetJavaScriptLimits(memoryBytes: MaxMemoryBytes, time: TimeSpan.FromMilliseconds(50));
        try
        {
            RunSeed(seed, watch);
        }
        catch (Exception ex) when (ex.GetType().FullName?.StartsWith("Xunit.", StringComparison.Ordinal) != true)
        {
            Assert.Fail($"Seed {seed} threw an engine exception: {ex}");
        }
        finally
        {
            UiSystem.SetJavaScriptLimits();
        }
    }

    private static void RunSeed(int seed, Stopwatch watch)
    {
        var random = new Random(seed);
        using var rig = new ScriptedRig(240, 240);
        rig.Rig.Write("ui/fuzz.js", FuzzScript);
        rig.Rig.Write("ui/page.html", PageHtml);

        UiElement? document = rig.Ui.LoadDocument("res://ui/page.html");
        if (document is null)
        {
            Assert.Fail($"Seed {seed}: failed to load page");
            return;
        }
        rig.Vm.SetGlobal("page", document);
        rig.Run("""
            page:on_post("ping", function() end)
            page:on_post("destroy", function()
                local e = page:by_id("host")
                if e then e:destroy_element() end
            end)
            page:on_post("close", function() page:close() end)
            """);

        document.Show();
        rig.Frame();

        int steps = 12 + random.Next(18);
        int closeMode = random.Next(4); // 0: close directly mid-run, 1: allow JS game.post('close'), 2: close right after input/render, 3: close at end
        int closeStep = closeMode == 3 ? steps : random.Next(0, steps);
        bool sentAllowClose = false;

        if (document.IsAlive)
        {
            _ = document.Post("init", Value.Int(seed));
        }

        for (int step = 0; step < steps; step++)
        {
            Assert.True(watch.Elapsed < s_seedTimeout, $"Seed {seed} took {watch.Elapsed.TotalMilliseconds:F0} ms (step {step})");
            Assert.True(document.JavaScriptMemory <= MaxMemoryBytes, $"Seed {seed} exceeded JS memory limit: {document.JavaScriptMemory}");

            if (step == closeStep && document.IsAlive)
            {
                if (closeMode == 0)
                {
                    document.Close();
                }
                else if (closeMode == 1 && !sentAllowClose)
                {
                    sentAllowClose = true;
                    _ = document.Post("allowClose", Value.Bool(true));
                }
            }

            if (document.IsAlive)
            {
                _ = document.Post("step", Value.Int(step));
                PerformHostActions(rig, document, random);
            }

            if (closeMode == 2 && step == closeStep && document.IsAlive)
            {
                document.Close();
            }

            _ = rig.Ui.Update(random.Next(3) == 0 ? 0.032f : 0.016f);
            rig.Ui.RenderContext();
        }

        if (document.IsAlive)
        {
            document.Close();
        }

        for (int i = 0; i < 3; i++)
        {
            rig.Frame();
            rig.Ui.RenderContext();
        }

        Assert.True(watch.Elapsed < s_seedTimeout, $"Seed {seed} took {watch.Elapsed.TotalMilliseconds:F0} ms");
    }

    private static void PerformHostActions(ScriptedRig rig, UiElement document, Random random)
    {
        int actions = 2 + random.Next(4);
        for (int i = 0; i < actions && document.IsAlive; i++)
        {
            switch (random.Next(9))
            {
                case 0:
                {
                    UiElement? target = PickElement(document, random);
                    if (target is not null)
                    {
                        rig.Click(target);
                    }

                    break;
                }
                case 1:
                {
                    int x = random.Next(0, 240);
                    int y = random.Next(0, 240);
                    int mods = RandomModifiers(random);
                    int button = random.Next(3);
                    _ = rig.Ui.MouseMove(x, y, mods);
                    _ = rig.Ui.MouseButton(button, true, mods);
                    _ = rig.Ui.MouseButton(button, false, mods);
                    break;
                }
                case 2:
                {
                    UiElement? target = PickElement(document, random);
                    if (target is not null)
                    {
                        _ = target.Focus();
                    }

                    break;
                }
                case 3:
                {
                    UiElement? target = PickElement(document, random);
                    target?.Blur();
                    break;
                }
                case 4:
                {
                    UiElement? target = PickElement(document, random);
                    target?.Click();
                    break;
                }
                case 5:
                {
                    _ = rig.Ui.Text(s_typed[random.Next(s_typed.Length)]);
                    break;
                }
                case 6:
                {
                    ArKey key = s_keys[random.Next(s_keys.Length)];
                    int mods = RandomModifiers(random);
                    _ = rig.Ui.Key(key, true, mods);
                    _ = rig.Ui.Key(key, false, mods);
                    break;
                }
                case 7:
                {
                    _ = rig.Ui.MouseWheel(random.Next(-2, 3), random.Next(-2, 3), RandomModifiers(random));
                    break;
                }
                default:
                {
                    _ = rig.Ui.MouseLeave();
                    break;
                }
            }
        }
    }

    private static UiElement? PickElement(UiElement document, Random random) => document.ById(s_controlIds[random.Next(s_controlIds.Length)]);

    private static int RandomModifiers(Random random) => random.Next(5) switch
    {
        1 => (int)ArKeyModifier.Ctrl,
        2 => (int)ArKeyModifier.Shift,
        3 => (int)ArKeyModifier.Alt,
        _ => 0,
    };
}
