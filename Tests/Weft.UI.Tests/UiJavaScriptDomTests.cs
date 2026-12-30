using Weft.Reflection;
using Weft.Core.Logging;
using Weft.Content.FileSystem;
using Weft.Content;
using System;
using System.Diagnostics;
using Weft.Scripting;
using Xunit;

namespace Weft.UI.Tests;

/// <summary>DOM events, live properties, node helpers, fragments, and computed styles in page JavaScript.</summary>
[Collection("gpu")]
public sealed class UiJavaScriptDomTests
{
    private sealed class LimitsBack : IDisposable
    {
        public void Dispose() => UiSystem.SetJavaScriptLimits();
    }

    private const string Head = "<!DOCTYPE html><style>button, div, input, p, select, span, textarea { display: block; height: 10px; margin: 0; padding: 0; }</style>";

    private static UiElement Load(ScriptedRig rig, string page, string name = "ui/dom.html")
    {
        rig.Rig.Write(name, page);
        UiElement? document = rig.Ui.LoadDocument("res://" + name);
        Assert.NotNull(document);
        document.Show();
        rig.Frame();
        return document;
    }

    private static void NoProblems(ScriptedRig rig) => Assert.True(rig.Problems.Count == 0, string.Join('\n', rig.Problems));

    private static string Text(UiElement document, string id) => document.ById(id)!.InnerHtml;

    private static void Click(ScriptedRig rig, UiElement document, string id)
    {
        rig.Click(document.ById(id)!);
        rig.Frame();
    }

    [Fact]
    public void EventAndCustomEventDispatchWithPhasesAndOptions()
    {
        using var rig = new ScriptedRig();
        UiElement document = Load(rig, Head + """
            <body><div id="outer"><div id="inner"></div></div><p id="out"></p>
            <script>
              const log = [], outer = document.getElementById('outer'), inner = document.getElementById('inner');
              outer.addEventListener('ping', e => log.push('cap:' + e.eventPhase + ':' + (e.currentTarget === outer) + ':' + (e.target === inner) + ':' + e.detail), true);
              inner.addEventListener('ping', e => log.push('tgt:' + e.eventPhase + ':' + e.isTrusted + ':' + (e instanceof Event) + ':' + (e instanceof CustomEvent) + ':' + e.detail));
              outer.addEventListener('ping', e => log.push('bub:' + e.eventPhase + ':' + e.bubbles + ':' + e.cancelable + ':' + e.defaultPrevented));
              const ev = new CustomEvent('ping', { bubbles: true, cancelable: true, detail: 42 });
              const ok = inner.dispatchEvent(ev);
              log.push('ret:' + ok);

              const nb = new Event('quiet');
              const nbLog = [];
              outer.addEventListener('quiet', () => nbLog.push('outer'));
              inner.addEventListener('quiet', e => { nbLog.push('inner:' + e.bubbles + ':' + e.cancelable); e.preventDefault(); });
              inner.dispatchEvent(nb);
              log.push('nb:' + nbLog.join(',') + ':' + nb.defaultPrevented);

              const canc = new CustomEvent('ask', { bubbles: true, cancelable: true, detail: null });
              inner.addEventListener('ask', e => { e.preventDefault(); });
              log.push('ask:' + inner.dispatchEvent(canc) + ':' + canc.defaultPrevented + ':' + canc.detail);
              log.push('consts:' + Event.NONE + ',' + Event.CAPTURING_PHASE + ',' + Event.AT_TARGET + ',' + Event.BUBBLING_PHASE);
              log.push('defdetail:' + (new CustomEvent('x').detail === null));
              document.getElementById('out').textContent = log.join('|');
            </script>
            """);
        NoProblems(rig);
        Assert.Equal(
            "cap:1:true:true:42|tgt:2:false:true:true:42|bub:3:true:true:false|ret:true|nb:inner:false:false:false|ask:false:true:null|consts:0,1,2,3|defdetail:true",
            Text(document, "out"));
    }

    [Fact]
    public void PassiveOnceCaptureAndAbortControllerWork()
    {
        using var rig = new ScriptedRig();
        UiElement document = Load(rig, Head + """
            <body><button id="go">go</button><p id="out"></p>
            <script>
              const log = [], go = document.getElementById('go');
              const ac = new AbortController();
              const pre = AbortSignal.abort('already');
              go.addEventListener('custom', () => log.push('pre'), { signal: pre });
              go.addEventListener('custom', e => { e.preventDefault(); log.push('passive:' + e.defaultPrevented); }, { passive: true });
              go.addEventListener('custom', () => log.push('once'), { once: true });
              go.addEventListener('custom', () => log.push('sig'), { signal: ac.signal });
              let abortEvent = '';
              ac.signal.addEventListener('abort', e => { abortEvent = e.type + ':' + ac.signal.aborted + ':' + ac.signal.reason; });
              let threw = '';
              try { new AbortSignal(); } catch (e) { threw = e.name; }
              go.dispatchEvent(new Event('custom', { cancelable: true }));
              ac.abort('stop');
              ac.abort('again');
              let tfa = '';
              try { ac.signal.throwIfAborted(); } catch (e) { tfa = String(e); }
              go.dispatchEvent(new Event('custom', { cancelable: true }));
              log.push('abort:' + abortEvent, 'reason:' + ac.signal.reason, 'tfa:' + tfa, 'ctor:' + threw);
              document.getElementById('out').textContent = log.join('|');
            </script>
            """);
        Assert.Equal(
            "passive:false|once|sig|passive:false|abort:abort:true:stop|reason:stop|tfa:stop|ctor:TypeError",
            Text(document, "out"));
        Assert.Contains(rig.Problems, p => p.Contains("passive", StringComparison.Ordinal));
    }

    [Fact]
    public void EventHandlerPropertiesExistForNewEvents()
    {
        using var rig = new ScriptedRig();
        UiElement document = Load(rig, Head + """
            <body><div id="box"></div><p id="out"></p>
            <script>
              const box = document.getElementById('box');
              const names = ['onmouseenter', 'onmouseleave', 'oncontextmenu', 'onwheel', 'oninput', 'onchange', 'onfocusin', 'onfocusout'];
              document.getElementById('out').textContent = names.map(n => (n in box) && box[n] === null).join(',');
            </script>
            """);
        NoProblems(rig);
        Assert.Equal("true,true,true,true,true,true,true,true", Text(document, "out"));
    }

    [Fact]
    public void FocusInAndFocusOutBubbleWithRelatedTarget()
    {
        using var rig = new ScriptedRig();
        UiElement document = Load(rig, """
            <!DOCTYPE html><style>button, input, p { display: block; height: 10px; margin: 0; padding: 0; } #wrap { display: block; margin: 0; padding: 0; }</style>
            <body><button id="run">run</button><div id="wrap"><input id="a" type="text"/><input id="b" type="text"/></div><p id="out"></p>
            <script>
              const log = [], wrap = document.getElementById('wrap'), a = document.getElementById('a'), b = document.getElementById('b');
              wrap.addEventListener('focusin', e => log.push('in:' + e.target.id + ':' + (e.relatedTarget ? e.relatedTarget.id : 'none')));
              wrap.addEventListener('focusout', e => log.push('out:' + e.target.id + ':' + (e.relatedTarget ? e.relatedTarget.id : 'none')));
              document.getElementById('run').addEventListener('click', () => {
                a.focus();
                b.focus();
                b.blur();
                document.getElementById('out').textContent = log.join('|');
              });
            </script>
            """);
        Click(rig, document, "run");
        NoProblems(rig);
        Assert.Contains("in:a:", Text(document, "out"), StringComparison.Ordinal);
        Assert.Contains("out:a:", Text(document, "out"), StringComparison.Ordinal);
        Assert.Contains("in:b:", Text(document, "out"), StringComparison.Ordinal);
        Assert.Contains("out:b:", Text(document, "out"), StringComparison.Ordinal);
    }

    [Fact]
    public void PreventDefaultOnCheckboxClickStopsToggleAndStillBubbles()
    {
        using var rig = new ScriptedRig(200, 200);
        UiElement document = Load(rig, Head + """
            <body><div id="wrap"><input id="cb" type="checkbox"/></div><button id="read">read</button><p id="out"></p>
            <script>
              const log = [], wrap = document.getElementById('wrap'), cb = document.getElementById('cb');
              cb.addEventListener('click', e => { e.preventDefault(); log.push('cb:' + e.defaultPrevented); });
              wrap.addEventListener('click', e => { log.push('wrap:' + e.defaultPrevented); });
              cb.addEventListener('change', () => log.push('change'));
              document.getElementById('read').addEventListener('click', () => {
                document.getElementById('out').textContent = log.join('|') + '|checked:' + cb.checked;
              });
            </script>
            """);
        Click(rig, document, "cb");
        Click(rig, document, "read");
        NoProblems(rig);
        Assert.Equal("cb:true|wrap:true|checked:false", Text(document, "out"));
    }

    [Fact]
    public void LiveFormPropertiesAndInputChangeWork()
    {
        using var rig = new ScriptedRig(200, 200);
        UiElement document = Load(rig, Head + """
            <body>
              <input id="cb" type="checkbox"/>
              <input id="tx" type="text" value="hi"/>
              <select id="sel"><option id="o1" value="a">A</option><option id="o2" value="b">B</option><option id="o3">C</option></select>
              <button id="run">run</button>
              <p id="out"></p>
            <script>
              const log = [];
              const cb = document.getElementById('cb'), tx = document.getElementById('tx');
              const sel = document.getElementById('sel'), o1 = document.getElementById('o1'), o2 = document.getElementById('o2'), o3 = document.getElementById('o3');
              for (const el of [cb, tx, sel]) {
                el.addEventListener('input', () => log.push('input:' + el.id + ':' + (el === cb ? cb.checked : el.value)));
                el.addEventListener('change', () => log.push('change:' + el.id + ':' + (el === cb ? cb.checked : el.value)));
              }
              document.getElementById('run').addEventListener('click', () => {
                cb.checked = true;
                log.push('cb:' + cb.checked);
                cb.setAttribute('checked', '');
                cb.removeAttribute('checked');
                cb.setAttribute('checked', '');
                tx.value = 'world';
                log.push('tx:' + tx.value);
                tx.setAttribute('value', 'again');
                tx.value = 'world';
                log.push('o3val:' + o3.value);
                sel.selectedIndex = 1;
                log.push('sel1:' + sel.selectedIndex + ':' + sel.value + ':' + o1.selected + ':' + o2.selected);
                o1.selected = true;
                log.push('sel0:' + sel.selectedIndex + ':' + sel.value + ':' + o1.selected + ':' + o2.selected);
                o2.setAttribute('selected', '');
                o2.removeAttribute('selected');
                log.push('nonopt:' + (tx.selected === undefined) + ':' + (tx.selectedIndex === undefined));
                document.getElementById('out').textContent = log.join('|');
              });
            </script>
            """);
        Click(rig, document, "run");
        NoProblems(rig);
        Assert.Equal("cb:true|tx:world|o3val:C|sel1:1:b:false:true|sel0:0:a:true:false|nonopt:true:true", Text(document, "out"));

        Click(rig, document, "cb");
        Click(rig, document, "run");
        Assert.Contains("input:cb:false", Text(document, "out"), StringComparison.Ordinal);
        Assert.Contains("change:cb:false", Text(document, "out"), StringComparison.Ordinal);
        NoProblems(rig);
    }

    [Fact]
    public void DatasetMapsAttributesInBothDirections()
    {
        using var rig = new ScriptedRig();
        UiElement document = Load(rig, Head + """
            <body><div id="box" data-user-id="7" data-plain="ok"></div><p id="out"></p>
            <script>
              const box = document.getElementById('box');
              const r = [];
              r.push(box.dataset === box.dataset, box.dataset.userId, box.dataset.plain, 'userId' in box.dataset);
              box.dataset.firstName = 'Ada';
              r.push(box.getAttribute('data-first-name'), Object.keys(box.dataset).sort().join(','));
              delete box.dataset.plain;
              r.push(box.hasAttribute('data-plain'), box.dataset.plain === undefined);
              let bad = '';
              try { box.dataset['a-b'] = 'x'; } catch (e) { bad = e.name; }
              r.push(bad);
              document.getElementById('out').textContent = r.join('|');
            </script>
            """);
        NoProblems(rig);
        Assert.Equal("true|7|ok|true|Ada|firstName,plain,userId|false|true|SyntaxError", Text(document, "out"));
    }

    [Fact]
    public void ClosestMatchesAndNodeMutationMethodsWork()
    {
        using var rig = new ScriptedRig();
        UiElement document = Load(rig, Head + """
            <body><div id="root" class="wrap"><section id="mid"><span id="leaf" class="item">x</span></section></div><div id="list"></div><p id="out"></p>
            <script>
              const root = document.getElementById('root'), mid = document.getElementById('mid'), leaf = document.getElementById('leaf');
              const r = [];
              r.push(leaf.matches('.item'), leaf.matches('.wrap'), leaf.closest('.item') === leaf, leaf.closest('.wrap') === root, leaf.closest('.missing') === null);

              const list = document.getElementById('list');
              const a = document.createElement('span'); a.textContent = 'a';
              const b = document.createElement('span'); b.textContent = 'b';
              const c = document.createElement('span'); c.textContent = 'c';
              list.append(a, '1');
              list.prepend('0', b);
              a.before('pre');
              a.after('post');
              r.push(list.textContent);
              b.replaceWith(c);
              r.push(list.textContent, b.parentNode === null);
              list.replaceChildren(b, 'end');
              r.push(list.textContent, c.parentNode === null);
              list.replaceChildren();
              r.push(list.childNodes.length);
              document.getElementById('out').textContent = r.join('|');
            </script>
            """);
        NoProblems(rig);
        Assert.Equal("true|false|true|true|true|0bpreapost1|0cpreapost1|true|bend|true|0", Text(document, "out"));
    }

    [Fact]
    public void DocumentFragmentAndCloneNodeWork()
    {
        using var rig = new ScriptedRig();
        UiElement document = Load(rig, Head + """
            <body><div id="host"></div><p id="out"></p>
            <script>
              const host = document.getElementById('host');
              const frag = document.createDocumentFragment();
              const p1 = document.createElement('p'); p1.id = 'p1'; p1.textContent = 'one';
              const p2 = document.createElement('p'); p2.id = 'p2'; p2.textContent = 'two';
              frag.append(p1, p2);
              const r = [frag.nodeType, frag.nodeName, frag.isConnected, frag.childNodes.length];
              host.appendChild(frag);
              r.push(frag.childNodes.length, host.childNodes.length, host.textContent, p1.isConnected);

              const box = document.createElement('div');
              box.id = 'src'; box.className = 'card'; box.dataset.tag = 'v1'; box.style.color = 'red';
              box.appendChild(document.createTextNode('hi'));
              box.addEventListener('click', () => r.push('copied-listener'));
              const shallow = box.cloneNode(false);
              const deep = box.cloneNode(true);
              deep.dispatchEvent(new Event('click'));
              r.push(shallow.childNodes.length, shallow.className, shallow.dataset.tag, deep.childNodes.length, deep.textContent, deep.style.color !== '' && deep.style.color === box.style.color);
              document.getElementById('out').textContent = r.join('|');
            </script>
            """);
        NoProblems(rig);
        Assert.Equal("11|#document-fragment|false|2|0|2|onetwo|true|0|card|v1|1|hi|true", Text(document, "out"));
    }

    [Fact]
    public void InnerHtmlAndTextContentKeepHeldChildrenAndSubtreesUsable()
    {
        using var rig = new ScriptedRig();
        UiElement document = Load(rig, Head + """
            <body>
              <div id="box"><div id="mid"><span id="grand">g</span></div><p id="direct">d</p></div>
              <div id="txt"><span id="old">o</span></div>
              <p id="out"></p>
            <script>
              const box = document.getElementById('box');
              const direct = document.getElementById('direct');
              const grand = document.getElementById('grand');
              box.innerHTML = '<span>fresh</span>';
              const txt = document.getElementById('txt');
              const old = document.getElementById('old');
              txt.textContent = 'replaced';
              direct.appendChild(document.createTextNode('!'));
              document.getElementById('out').textContent = [
                direct.isConnected, direct.parentNode === null, direct.textContent,
                grand.isConnected, grand.textContent,
                old.isConnected, old.parentNode === null, old.textContent,
                box.innerHTML === '<span>fresh</span>', txt.textContent
              ].join('|');
            </script>
            """);
        NoProblems(rig);
        Assert.Equal("false|true|d!|false|g|false|true|o|true|replaced", Text(document, "out"));
    }

    [Fact]
    public void GetComputedStyleReturnsReadOnlyResolvedValues()
    {
        using var rig = new ScriptedRig();
        UiElement document = Load(rig, """
            <!DOCTYPE html><style>#target, #read { display: block; height: 20px; margin: 0; padding: 0; } #target { width: 120px; height: 30px; background-color: rgb(10, 20, 30); opacity: 0.5; }</style>
            <body><div id="target"></div><button id="read">read</button><p id="out"></p>
            <script>
              'use strict';
              document.getElementById('read').addEventListener('click', () => {
                const el = document.getElementById('target');
                const cs = getComputedStyle(el);
                let readOnlyErr = '', setPropErr = '', pseudoErr = '';
                try { cs.width = '50px'; } catch (e) { readOnlyErr = e.name; }
                try { cs.setProperty('width', '50px'); } catch (e) { setPropErr = e.name; }
                try { getComputedStyle(el, '::before'); } catch (e) { pseudoErr = e.name; }
                document.getElementById('out').textContent = [
                  cs.display, cs.width, cs.height, cs.backgroundColor, cs.getPropertyValue('opacity'),
                  readOnlyErr, setPropErr, pseudoErr
                ].join('|');
              });
            </script>
            """);
        Click(rig, document, "read");
        NoProblems(rig);
        Assert.Equal("block|120px|30px|rgb(10, 20, 30)|0.5|TypeError|TypeError|TypeError", Text(document, "out"));
    }

    [Fact]
    public void HostileDispatchRecursionSelfRemovalAndReDispatchAreContained()
    {
        using var rig = new ScriptedRig();
        UiElement document = Load(rig, Head + """
            <body><div id="box"><button id="b">b</button></div><p id="out"></p>
            <script>
              const box = document.getElementById('box'), b = document.getElementById('b');
              const r = [];

              // 1. Re-dispatching the exact event currently being dispatched throws.
              b.addEventListener('self', e => {
                try { b.dispatchEvent(e); r.push('reenter-ok'); }
                catch (err) { r.push('reenter-threw'); }
                b.remove();
                r.push('connected:' + b.isConnected);
              });
              b.dispatchEvent(new Event('self', { bubbles: true }));

              // 2. Recursive dispatch of new events hits the depth cap and is reported without crashing.
              b.addEventListener('loop', () => { b.dispatchEvent(new Event('loop')); });
              b.dispatchEvent(new Event('loop'));
              r.push('after-loop');

              // 3. Fragment empties cleanly when appended.
              const frag = document.createDocumentFragment();
              const x = document.createElement('span'); frag.appendChild(x);
              box.appendChild(frag);
              r.push('frag:' + frag.childNodes.length + ':' + (x.parentNode === box));

              document.getElementById('out').textContent = r.join('|');
            </script>
            """);
        Assert.Contains(rig.Problems, p => p.Contains("events dispatch too deep", StringComparison.Ordinal));
        Assert.Equal("reenter-threw|connected:false|after-loop|frag:0:true", Text(document, "out"));
    }

    [Fact]
    public void CloningOrMovingAModsElementDoesNotGrantTheGamesRights()
    {
        int gameAllowed = 0, modDenied = 0;
        using var rig = new ScriptedRig(200, 200, canAccessFile: (owner, path, _) =>
        {
            if (!path.Contains("secret", StringComparison.Ordinal))
            {
                return true;
            }

            if (owner.IsMod)
            {
                modDenied++;
                return false;
            }

            gameAllowed++;
            return true;
        });
        rig.Rig.Write("ui/secret.png", Png.Encode(16, 16, new byte[16 * 16 * 4]));
        UiElement document = Load(rig, """
            <!DOCTYPE html><style>button, div, p { display: block; margin: 0; padding: 0; } button, p { height: 10px; }</style>
            <body>
              <button id="clone">clone</button>
              <button id="move">move</button>
              <p id="out"></p>
              <div id="host"></div>
              <div id="dest"></div>
              <script>
                document.getElementById('clone').addEventListener('click', () => {
                  const src = document.getElementById('host').firstChild;
                  const dest = document.getElementById('dest');
                  dest.appendChild(src.cloneNode(true));
                  document.getElementById('out').textContent = String(dest.childNodes.length);
                });
                document.getElementById('move').addEventListener('click', () => {
                  const src = document.getElementById('host').firstChild;
                  const dest = document.getElementById('dest');
                  const frag = document.createDocumentFragment();
                  frag.appendChild(src);
                  dest.appendChild(frag);
                  document.getElementById('out').textContent = String(dest.childNodes.length);
                });
              </script>
            </body>
            """);
        rig.Vm.SetGlobal("shared_doc", document);
        ScriptOwner mod = rig.Vm.CreateOwner("some_mod", isMod: true);
        rig.Vm.Execute(mod, "=mod", """shared_doc:by_id("host").inner_html = [[<img id="mimg" src="secret.png">]]""");
        rig.Frame();
        int before = modDenied;
        Assert.True(before >= 1);

        Click(rig, document, "clone");
        Assert.Equal("1", Text(document, "out"));
        Assert.Equal(0, gameAllowed);
        Assert.True(modDenied > before, $"expected cloned mod image to be denied again (before={before}, after={modDenied})");

        int beforeMove = modDenied;
        Click(rig, document, "move");
        Assert.Equal("2", Text(document, "out"));
        Assert.Equal(0, gameAllowed);
        Assert.True(modDenied >= beforeMove);
    }

    [Fact]
    public void LoadingAndMutatingFormControlsWithoutUserInputEmitsNoInputOrChange()
    {
        using var rig = new ScriptedRig(200, 200);
        UiElement document = Load(rig, """
            <!DOCTYPE html><style>input, select, textarea, p { display: block; height: 10px; margin: 0; padding: 0; }</style>
            <body>
              <select id="sel"><option value="a">A</option><option value="b" selected>B</option></select>
              <input id="tx" type="text" maxlength="3" value="abcdef"/>
              <textarea id="ta">hello</textarea>
              <input id="rng" type="range" min="0" max="10" value="20"/>
              <input id="r1" type="radio" name="g" value="1" checked/>
              <input id="r2" type="radio" name="g" value="2"/>
              <p id="out"></p>
              <script>
                const events = [];
                const sel = document.getElementById('sel'), tx = document.getElementById('tx'), ta = document.getElementById('ta');
                const rng = document.getElementById('rng'), r1 = document.getElementById('r1'), r2 = document.getElementById('r2');
                for (const el of [sel, tx, ta, rng, r1, r2]) {
                  el.addEventListener('input', () => events.push('input:' + el.id));
                  el.addEventListener('change', () => events.push('change:' + el.id));
                }
                const opt = document.createElement('option');
                opt.value = 'c'; opt.textContent = 'C'; opt.setAttribute('selected', '');
                sel.appendChild(opt);
                sel.removeChild(sel.firstChild);
                const r3 = document.createElement('input');
                r3.setAttribute('type', 'radio'); r3.setAttribute('name', 'g'); r3.setAttribute('checked', '');
                document.body.appendChild(r3);
                rng.setAttribute('min', '5');
                rng.setAttribute('max', '6');
                tx.setAttribute('value', '123456');
                setTimeout(() => { document.getElementById('out').textContent = events.join('|'); }, 0);
              </script>
            </body>
            """);
        rig.Frame();
        rig.Frame();
        NoProblems(rig);
        Assert.Equal("", Text(document, "out"));
    }

    [Fact]
    public void InsertBeforeSurvivesBlurHandlerRemovingReferenceNode()
    {
        using var rig = new ScriptedRig();
        UiElement document = Load(rig, Head + """
            <body>
              <button id="run">run</button>
              <p id="out"></p>
              <div id="parent"><input id="a" type="text"/><span id="target">t</span></div>
              <script>
                document.getElementById('run').addEventListener('click', () => {
                  const parent = document.getElementById('parent');
                  const a = document.getElementById('a');
                  const target = document.getElementById('target');
                  a.focus();
                  a.addEventListener('blur', () => { target.remove(); game.post('destroyTarget'); });
                  parent.insertBefore(a, target);
                  document.getElementById('out').textContent =
                    (a.parentNode === parent) + '|' + (target.parentNode === null) + '|' + parent.childNodes.length;
                });
              </script>
            </body>
            """);
        rig.Vm.SetGlobal("page", document);
        rig.Run("""page:on_post('destroyTarget', function() local t = page:by_id('target'); if t then t:destroy_element() end end)""");
        Click(rig, document, "run");
        NoProblems(rig);
        Assert.Equal("true|true|1", Text(document, "out"));
    }

    [Theory]
    [InlineData("parent.appendChild(a)")]
    [InlineData("parent.insertBefore(a, parent.firstChild)")]
    public void ABlurHandlerCannotMakeATreeThatContainsItself(string insert)
    {
        using var rig = new ScriptedRig();
        UiElement document = Load(rig, Head + $$"""
            <body>
              <button id="run">run</button>
              <p id="out"></p>
              <div id="box"><div id="a"><input id="field" type="text"/></div></div>
              <div id="parent"><span>s</span></div>
              <script>
                document.getElementById('run').addEventListener('click', () => {
                  const parent = document.getElementById('parent');
                  const a = document.getElementById('a');
                  const field = document.getElementById('field');
                  field.focus();
                  field.addEventListener('blur', () => { a.appendChild(parent); }, { once: true });
                  let refused = false;
                  try { {{insert}}; } catch (e) { refused = true; }
                  document.getElementById('out').textContent = refused + '|' + a.contains(parent) + '|' + parent.contains(a);
                });
              </script>
            </body>
            """);
        Click(rig, document, "run");
        rig.Frame();
        NoProblems(rig);
        Assert.Equal("true|true|false", Text(document, "out"));
    }

    [Fact]
    public void StyleAcceptsSymbolKeysWithoutPendingException()
    {
        using var rig = new ScriptedRig();
        UiElement document = Load(rig, Head + """
            <body><p id="out"></p>
            <script>
              const s = document.body.style;
              const sym = Symbol('custom');
              const tag = s[Symbol.toStringTag];
              const str = Object.prototype.toString.call(s);
              s[sym] = 'ignored';
              document.getElementById('out').textContent = [
                tag === undefined, str, s[sym] === undefined
              ].join('|');
            </script>
            """);
        NoProblems(rig);
        Assert.Equal("true|[object Object]|true", Text(document, "out"));
    }

    [Fact]
    public void AbortingManyListenersOnOneElementFinishesQuickly()
    {
        using var rig = new ScriptedRig();

        // The usual limit of one run is too short for a slow machine: the bound here is the one below, which a search that grows with the square would miss.
        // A page takes its limit when it is made, so it is raised before the page is loaded.
        UiSystem.SetJavaScriptLimits(time: TimeSpan.FromSeconds(5), frameTime: TimeSpan.FromSeconds(5));
        using var limits = new LimitsBack();
        UiElement document = Load(rig, Head + """
            <body><button id="add">add</button><button id="go">go</button><p id="out"></p>
            <script>
              const ac = new AbortController();
              const go = document.getElementById('go');
              let fired = 0;
              document.getElementById('add').addEventListener('click', () => {
                for (let i = 0; i < 2000; i++) {
                  go.addEventListener('custom', () => { fired++; }, { signal: ac.signal });
                }
              });
              go.addEventListener('click', () => {
                ac.abort();
                go.dispatchEvent(new Event('custom'));
                document.getElementById('out').textContent = String(fired);
              });
            </script>
            """);
        for (int i = 0; i < 15; i++)
        {
            Click(rig, document, "add");
        }

        var watch = Stopwatch.StartNew();
        Click(rig, document, "go");
        TimeSpan took = watch.Elapsed;

        Assert.True(took < TimeSpan.FromSeconds(2), $"abort took {took.TotalMilliseconds} ms");
        Assert.Equal("0", Text(document, "out"));
        NoProblems(rig);
    }

    [Fact]
    public void ReplaceChildrenOnLargeContainerRespectsTimeLimit()
    {
        using var rig = new ScriptedRig();
        UiElement document = Load(rig, """
            <!DOCTYPE html><style>button, span { display: block; height: 10px; margin: 0; padding: 0; } #host { display: block; height: 10px; overflow: hidden; }</style>
            <body><button id="add">add</button><button id="clear">clear</button><div id="host"></div>
            <script>
              const host = document.getElementById('host');
              const markup = '<span></span>'.repeat(1000);
              document.getElementById('add').addEventListener('click', () => {
                const chunk = document.createElement('div');
                chunk.innerHTML = markup;
                while (chunk.lastChild) host.appendChild(chunk.lastChild);
              });
              document.getElementById('clear').addEventListener('click', () => {
                host.replaceChildren();
              });
            </script>
            """);
        for (int i = 0; i < 40; i++)
        {
            Click(rig, document, "add");
        }

        var watch = Stopwatch.StartNew();
        Click(rig, document, "clear");
        TimeSpan took = watch.Elapsed;

        Assert.True(took < TimeSpan.FromSeconds(2), $"replaceChildren took {took.TotalMilliseconds} ms");
        Assert.Contains(rig.Problems, p => p.Contains("it ran for more than 50 ms", StringComparison.Ordinal));
    }

    [Fact]
    public void RangeSliderClickNormalizesEventTargetToInput()
    {
        using var rig = new ScriptedRig(200, 200);
        UiElement document = Load(rig, """
            <!DOCTYPE html><style>input { display: block; width: 120px; height: 20px; margin: 0; padding: 0; } p { display: block; height: 10px; }</style>
            <body><input id="rng" type="range" min="0" max="10" value="5"/><p id="out"></p>
            <script>
              const rng = document.getElementById('rng');
              rng.addEventListener('click', e => {
                document.getElementById('out').textContent = (e.target === rng) + '|' + e.target.tagName;
              });
            </script>
            """);
        Click(rig, document, "rng");
        NoProblems(rig);
        Assert.Equal("true|INPUT", Text(document, "out"));
    }

    [Fact]
    public void PreventDefaultWorksInCaptureAndPreservesTargetListeners()
    {
        using var rig = new ScriptedRig(200, 200);
        UiElement document = Load(rig, Head + """
            <body>
              <div id="outer"><button id="btn">btn</button></div>
              <div id="wrap"><input id="cb" type="checkbox"/></div>
              <button id="read">read</button>
              <p id="out"></p>
              <script>
                const log = [];
                const outer = document.getElementById('outer'), btn = document.getElementById('btn');
                btn.addEventListener('click', e => { e.preventDefault(); log.push('cap1'); }, true);
                btn.addEventListener('click', e => { e.preventDefault(); log.push('bub'); }, false);
                outer.addEventListener('click', () => { log.push('outer'); }, false);

                const wrap = document.getElementById('wrap'), cb = document.getElementById('cb');
                wrap.addEventListener('click', e => { e.preventDefault(); log.push('wrap-cap'); }, true);
                wrap.addEventListener('click', () => { log.push('wrap-bub'); }, false);

                document.getElementById('read').addEventListener('click', () => {
                  document.getElementById('out').textContent = log.join('|') + '|checked:' + cb.checked;
                });
              </script>
            </body>
            """);
        Click(rig, document, "btn");
        Click(rig, document, "cb");
        Click(rig, document, "read");
        NoProblems(rig);
        string result = Text(document, "out");
        int cap = result.IndexOf("cap1", StringComparison.Ordinal);
        int bub = result.IndexOf("bub", StringComparison.Ordinal);
        int outer = result.IndexOf("outer", StringComparison.Ordinal);
        Assert.True(cap >= 0 && cap < outer, result);
        Assert.True(bub >= 0 && bub < outer, result);
        Assert.Contains("wrap-cap|wrap-bub|checked:false", result, StringComparison.Ordinal);
    }

    [Fact]
    public void ElementTypeAndDocumentContainsWork()
    {
        using var rig = new ScriptedRig();
        UiElement document = Load(rig, Head + """
            <body>
              <input id="tx"/>
              <input id="cb" type="CHECKBOX"/>
              <select id="sel"><option value="1">1</option></select>
              <textarea id="ta"></textarea>
              <button id="bt">ok</button>
              <div id="dv"></div>
              <p id="out"></p>
              <script>
                const tx = document.getElementById('tx');
                const cb = document.getElementById('cb');
                const sel = document.getElementById('sel');
                const ta = document.getElementById('ta');
                const bt = document.getElementById('bt');
                const dv = document.getElementById('dv');
                const detached = document.createElement('span');
                const before = cb.type;
                cb.type = 'text';
                document.getElementById('out').textContent = [
                  tx.type, before, cb.type, sel.type, ta.type, bt.type, dv.type === undefined,
                  document.contains(document), document.contains(document.body), document.contains(cb),
                  document.contains(detached), document.contains(null)
                ].join('|');
              </script>
            </body>
            """);
        NoProblems(rig);
        Assert.Equal("text|checkbox|text|select-one|textarea|submit|true|true|true|true|false|false", Text(document, "out"));
    }

    [Fact]
    public void SelectOptionsReflectsOptionsAndSelection()
    {
        using var rig = new ScriptedRig();
        UiElement document = Load(rig, Head + """
            <body>
              <select id="sel"><option id="o1" value="a">A</option><option id="o2" value="b">B</option></select>
              <div id="not-sel"></div>
              <p id="out"></p>
              <script>
                const sel = document.getElementById('sel');
                const notSel = document.getElementById('not-sel');
                const r = [notSel.options === undefined, sel.options.length, sel.options[0].value, sel.options[1].value];
                sel.options[1].selected = true;
                r.push(sel.selectedIndex, sel.value);
                const o3 = document.createElement('option');
                o3.id = 'o3';
                o3.value = 'c';
                o3.textContent = 'C';
                sel.appendChild(o3);
                r.push(sel.options.length, sel.options[2] === o3);
                sel.removeChild(sel.options[0]);
                r.push(sel.options.length, Array.prototype.map.call(sel.options, o => o.value).join(','));
                document.getElementById('out').textContent = r.join('|');
              </script>
            </body>
            """);
        NoProblems(rig);
        Assert.Equal("true|2|a|b|1|b|3|true|2|b,c", Text(document, "out"));
        Assert.NotNull(document.ById("o3"));
    }

    [Fact]
    public void ElementTraversalPropertiesSkipTextAndComments()
    {
        using var rig = new ScriptedRig();
        UiElement document = Load(rig, Head + """
            <body>
              <div id="box">before<span id="a">A</span>middle<span id="b">B</span>after</div>
              <p id="out"></p>
              <script>
                const box = document.getElementById('box');
                const a = document.getElementById('a');
                const b = document.getElementById('b');
                box.insertBefore(document.createComment('note'), a);
                box.insertBefore(document.createComment('mid'), b);
                const frag = document.createDocumentFragment();
                const fa = document.createElement('span');
                const fb = document.createElement('span');
                frag.append(document.createTextNode('t'), document.createComment('c'), fa, 'x', fb);
                document.getElementById('out').textContent = [
                  document.body.parentElement === null,
                  document.createElement('div').parentElement === null,
                  a.parentElement === box,
                  box.firstChild.parentElement === box,
                  box.firstElementChild === a,
                  box.lastElementChild === b,
                  box.childElementCount,
                  a.nextElementSibling === b,
                  b.previousElementSibling === a,
                  a.previousElementSibling === null,
                  b.nextElementSibling === null,
                  frag.parentElement === null,
                  frag.firstElementChild === fa,
                  frag.lastElementChild === fb,
                  frag.childElementCount
                ].join('|');
              </script>
            </body>
            """);
        NoProblems(rig);
        Assert.Equal("true|true|true|true|true|true|2|true|true|true|true|true|true|true|2", Text(document, "out"));
    }

    [Fact]
    public void DocumentCreateEventAndInitEventWork()
    {
        using var rig = new ScriptedRig();
        UiElement document = Load(rig, Head + """
            <body>
              <div id="wrap"><div id="target"></div></div>
              <p id="out"></p>
              <script>
                const wrap = document.getElementById('wrap');
                const target = document.getElementById('target');
                const ev = document.createEvent('Event');
                const custom = document.createEvent('CustomEvent');
                let seen = '';
                wrap.addEventListener('ping', e => {
                  e.initEvent('mutated', false, false);
                  seen = e.type + ':' + e.bubbles + ':' + e.cancelable + ':' + e.isTrusted;
                  e.preventDefault();
                });
                ev.initEvent('ping', true, true);
                const ok = target.dispatchEvent(ev);
                let bad = '';
                try { document.createEvent('UnknownEvent'); } catch (e) { bad = e.name; }
                document.getElementById('out').textContent = [
                  ev instanceof Event,
                  typeof ev.timeStamp === 'number',
                  custom instanceof CustomEvent,
                  custom.detail === null,
                  seen,
                  ok,
                  ev.defaultPrevented,
                  bad
                ].join('|');
              </script>
            </body>
            """);
        NoProblems(rig);
        Assert.Equal("true|true|true|true|ping:true:true:false|false|true|TypeError", Text(document, "out"));
    }

    [Fact]
    public void DomInterfaceConstructorsAndInstanceOfWork()
    {
        using var rig = new ScriptedRig();
        UiElement document = Load(rig, Head + """
            <body>
              <div id="d"></div>
              <input id="i" type="text"/>
              <select id="s"><option id="o" value="a">A</option></select>
              <p id="out"></p>
              <script>
                const d = document.getElementById('d');
                const i = document.getElementById('i');
                const s = document.getElementById('s');
                const o = document.getElementById('o');
                const t = document.createTextNode('hi');
                const c = document.createComment('note');
                const f = document.createDocumentFragment();
                let threw = '';
                try { new HTMLElement(); } catch (e) { threw = e.name; }
                document.getElementById('out').textContent = [
                  document instanceof Document,
                  document instanceof Node,
                  document instanceof Element,
                  document.body instanceof HTMLBodyElement,
                  document.body instanceof HTMLElement,
                  d instanceof HTMLDivElement,
                  d instanceof HTMLElement,
                  d instanceof Element,
                  d instanceof Node,
                  d instanceof SVGElement,
                  d instanceof SVGSVGElement,
                  d instanceof MathMLElement,
                  d instanceof ShadowRoot,
                  i instanceof HTMLInputElement,
                  s instanceof HTMLSelectElement,
                  o instanceof HTMLOptionElement,
                  t instanceof Text,
                  t instanceof Comment,
                  t instanceof CharacterData,
                  t instanceof Node,
                  t instanceof Element,
                  c instanceof Comment,
                  c instanceof Text,
                  c instanceof CharacterData,
                  c instanceof Node,
                  f instanceof DocumentFragment,
                  f instanceof Node,
                  f instanceof ShadowRoot,
                  Node.ELEMENT_NODE,
                  Node.TEXT_NODE,
                  Node.COMMENT_NODE,
                  Node.DOCUMENT_NODE,
                  Node.DOCUMENT_FRAGMENT_NODE,
                  threw
                ].join('|');
              </script>
            </body>
            """);
        NoProblems(rig);
        Assert.Equal(
            "true|true|false|true|true|true|true|true|true|false|false|false|false|true|true|true|true|false|true|true|false|true|false|true|true|true|true|false|1|3|8|9|11|TypeError",
            Text(document, "out"));
    }

    [Fact]
    public void DocumentAndWindowExposeEventHandlerProperties()
    {
        using var rig = new ScriptedRig();
        UiElement document = Load(rig, Head + """
            <body>
              <button id="go">go</button>
              <p id="out"></p>
              <script>
                const log = [];
                const docHas = ('oninput' in document) && document.oninput === null;
                const winHas = ('oninput' in window) && window.oninput === null;
                window.onclick = e => log.push('win:' + e.type);
                document.onclick = e => log.push('doc:' + e.type);
                const go = document.getElementById('go');
                go.dispatchEvent(new Event('click', { bubbles: true }));
                const kept = typeof document.onclick === 'function' && typeof window.onclick === 'function';
                document.onclick = null;
                go.dispatchEvent(new Event('click', { bubbles: true }));
                const windowKept = typeof window.onclick === 'function';
                window.onclick = null;
                document.getElementById('out').textContent = [docHas, winHas, kept, document.onclick === null, windowKept, window.onclick === null, log.join(',')].join('|');
              </script>
            </body>
            """);
        NoProblems(rig);
        Assert.Equal("true|true|true|true|true|true|doc:click,win:click,win:click", Text(document, "out"));
    }

    [Fact]
    public void CheckboxAndRadioFlipBeforeClickListenersAndHandlePreventOrWrite()
    {
        using var rig = new ScriptedRig(240, 240);
        UiElement document = Load(rig, Head + """
            <body>
              <input id="cb1" type="checkbox"/>
              <input id="cb2" type="checkbox"/>
              <input id="cb3" type="checkbox"/>
              <input id="cb4" type="checkbox"/>
              <input id="r1" type="radio" name="g" checked/>
              <input id="r2" type="radio" name="g"/>
              <input id="r3" type="radio" name="g"/>
              <p id="out"></p>
              <script>
                const log = [];
                const cb1 = document.getElementById('cb1');
                const cb2 = document.getElementById('cb2');
                const cb3 = document.getElementById('cb3');
                const cb4 = document.getElementById('cb4');
                const r1 = document.getElementById('r1');
                const r2 = document.getElementById('r2');
                const r3 = document.getElementById('r3');

                cb1.addEventListener('click', () => log.push('cb1:' + cb1.checked));
                cb2.addEventListener('click', e => { log.push('cb2in:' + cb2.checked); e.preventDefault(); });
                cb3.addEventListener('click', () => { log.push('cb3in:' + cb3.checked); cb3.checked = cb3.checked; });
                cb4.addEventListener('click', () => { log.push('cb4in:' + cb4.checked); cb4.checked = false; });
                r2.addEventListener('click', () => log.push('r2in:' + r2.checked + ':' + r1.checked));
                r3.addEventListener('click', e => { log.push('r3in:' + r3.checked + ':' + r2.checked); e.preventDefault(); });

                cb1.click();
                cb2.click();
                cb3.click();
                cb4.click();
                r2.click();
                r3.click();

                log.push(
                  'after:' + cb1.checked + ',' + cb2.checked + ',' + cb3.checked + ',' + cb4.checked,
                  'radios:' + r1.checked + ',' + r2.checked + ',' + r3.checked
                );
                document.getElementById('out').textContent = log.join('|');
              </script>
            </body>
            """);
        NoProblems(rig);
        Assert.Equal(
            "cb1:true|cb2in:true|cb3in:true|cb4in:true|r2in:true:false|r3in:true:false|after:true,false,true,false|radios:false,true,false",
            Text(document, "out"));
    }

    [Fact]
    public void CheckboxClickRemovingElementOrClosingPageIsSafe()
    {
        using var rig = new ScriptedRig(240, 240);
        UiElement document = Load(rig, Head + """
            <body>
              <input id="cb" type="checkbox"/>
              <input id="closer" type="checkbox"/>
              <p id="out"></p>
              <script>
                const cb = document.getElementById('cb');
                cb.addEventListener('click', () => {
                  const seen = cb.checked;
                  cb.remove();
                  document.getElementById('out').textContent = String(seen);
                });
                cb.click();
                document.getElementById('closer').addEventListener('click', () => game.post('close'));
              </script>
            </body>
            """);
        rig.Vm.SetGlobal("page", document);
        rig.Run("page:on_post('close', function() page:close() end)");
        Assert.Equal("true", Text(document, "out"));
        Click(rig, document, "closer");
        Assert.False(document.IsAlive);
        NoProblems(rig);
    }

    [Fact]
    public void DocumentNodePropertiesAndContainsDocumentWork()
    {
        using var rig = new ScriptedRig();
        UiElement document = Load(rig, Head + """
            <body>
              <div id="box"></div>
              <p id="out"></p>
              <script>
                const box = document.getElementById('box');
                document.textContent = 'ignored';
                document.getElementById('out').textContent = [
                  document.parentNode === null,
                  document.parentElement === null,
                  document.ownerDocument === null,
                  document.firstChild === document.body,
                  document.lastChild === document.body,
                  document.nextSibling === null,
                  document.previousSibling === null,
                  document.nodeValue === null,
                  document.textContent === null,
                  document.data === undefined,
                  document.isConnected,
                  document.body.parentNode === document,
                  document.body.contains(document),
                  box.contains(document),
                  document.contains(document),
                  document.contains(box)
                ].join('|');
              </script>
            </body>
            """);
        NoProblems(rig);
        Assert.Equal("true|true|true|true|true|true|true|true|true|true|true|true|false|false|true|true", Text(document, "out"));
    }
}
