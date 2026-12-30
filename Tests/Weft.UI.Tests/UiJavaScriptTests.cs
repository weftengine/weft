using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Weft.Content;
using Weft.Native.RmlUi;
using Weft.Scripting;
using Xunit;

namespace Weft.UI.Tests;

/// <summary>JavaScript in the pages of the game's UI.</summary>
[Collection("gpu")]
public sealed class UiJavaScriptTests
{
    private const string Head = "<!DOCTYPE html><style>button, li, p { display: block; height: 10px; margin: 0; padding: 0; }</style>";

    private static UiElement Load(ScriptedRig rig, string page, string name = "ui/page.html")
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

    private static void Frames(ScriptedRig rig, int count)
    {
        for (int i = 0; i < count; i++)
        {
            rig.Frame();
        }
    }

    private static void WritePreact(ScriptedRig rig)
    {
        foreach (string name in new[] { "preact.umd.js", "hooks.umd.js" })
        {
            rig.Rig.Write("ui/" + name, File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "js", name)));
        }
    }

    private const string App = """
        const { h, render } = preact;
        const { useState, useEffect } = preactHooks;
        let log = [];
        function say() { document.getElementById('log').textContent = log.join(' '); }

        function Item({ id }) {
          useEffect(() => () => { log.push('gone' + id); say(); }, []);
          return h('li', { id: 'item' + id }, 'item ' + id);
        }

        function App() {
          const [count, setCount] = useState(0);
          const [items, setItems] = useState([1, 2, 3]);
          const [ticks, setTicks] = useState(0);
          useEffect(() => {
            const timer = setInterval(() => setTicks(n => n + 1), 100);
            return () => { clearInterval(timer); log.push('stopped'); say(); };
          }, []);
          return h('div', null,
            h('button', { id: 'count', onClick: () => setCount(count + 1) }, 'count ' + count),
            h('p', { id: 'ticks' }, String(ticks)),
            h('button', { id: 'add', onClick: () => setItems([...items.slice(0, 1), 4, ...items.slice(1)]) }, 'add'),
            h('button', { id: 'move', onClick: () => setItems([...items].reverse()) }, 'move'),
            h('button', { id: 'drop', onClick: () => setItems(items.filter(i => i !== 2)) }, 'drop'),
            h('ul', { id: 'list' }, items.map(i => h(Item, { key: i, id: i }))));
        }

        render(h(App), document.getElementById('root'));
        """;

    private const string Checks = """
        document.getElementById('mark').addEventListener('click', () => {
          for (const li of document.getElementById('list').children) li.mark = li.id;
        });
        document.getElementById('check').addEventListener('click', () => {
          document.getElementById('order').textContent =
            Array.from(document.getElementById('list').childNodes, li => li.id + ':' + li.mark).join(' ');
        });
        document.getElementById('unmount').addEventListener('click', () => {
          render(null, document.getElementById('root'));
          document.getElementById('order').textContent = String(document.getElementById('root').childNodes.length);
        });
        """;

    [Fact]
    public void PreactAndItsHooksRunInAPage()
    {
        using var rig = new ScriptedRig(300, 400);
        WritePreact(rig);
        UiElement document = Load(rig, Head + $$"""
            <body>
            <button id="mark">mark</button><button id="check">check</button><button id="unmount">unmount</button>
            <p id="order"></p><p id="log"></p><div id="root"></div>
            <script src="preact.umd.js"></script><script src="hooks.umd.js"></script>
            <script>{{App}}
            {{Checks}}</script>
            """);
        Frames(rig, 5);
        NoProblems(rig);
        Assert.Equal("count 0", Text(document, "count"));

        Click(rig, document, "count");
        Frames(rig, 3);
        Click(rig, document, "count");
        Frames(rig, 3);
        Assert.Equal("count 2", Text(document, "count"));

        Click(rig, document, "mark");
        Click(rig, document, "add");
        Frames(rig, 3);
        Click(rig, document, "check");
        Assert.Equal("item1:item1 item4:undefined item2:item2 item3:item3", Text(document, "order"));
        Click(rig, document, "move");
        Frames(rig, 3);
        Click(rig, document, "check");
        Assert.Equal("item3:item3 item2:item2 item4:undefined item1:item1", Text(document, "order"));
        Click(rig, document, "drop");
        Frames(rig, 5);
        Click(rig, document, "check");
        Assert.Equal("item3:item3 item4:undefined item1:item1", Text(document, "order"));
        Assert.Equal("gone2", Text(document, "log"));

        int before = int.Parse(Text(document, "ticks"), System.Globalization.CultureInfo.InvariantCulture);
        Frames(rig, 70);
        int after = int.Parse(Text(document, "ticks"), System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(after - before, 5, 12);

        Click(rig, document, "unmount");
        Frames(rig, 10);
        Assert.Equal("0", Text(document, "order"));
        Assert.Contains("stopped", Text(document, "log"), StringComparison.Ordinal);
        Assert.Contains("gone3", Text(document, "log"), StringComparison.Ordinal);
        NoProblems(rig);
    }

    [Fact]
    public void ANodeIsTheSameObjectAndKeepsItsFields()
    {
        using var rig = new ScriptedRig();
        UiElement document = Load(rig, Head + """
            <body><div id="a"><p id="b">text</p></div><p id="out"></p>
            <script>
              const r = [];
              const a = document.getElementById('a'), b = document.getElementById('b');
              r.push(a === document.querySelector('#a'), a.firstChild === b, b.parentNode === a, b.ownerDocument === document);
              r.push(b.firstChild === b.childNodes[0], b.firstChild.nodeType, b.nodeName, b.localName, b.firstChild.data);
              b.kept = 1; b.firstChild.kept = 2;
              a.removeChild(b);
              r.push(b.isConnected, b.parentNode, document.getElementById('b'));
              document.body.appendChild(b);
              r.push(document.getElementById('b') === b, b.kept, b.firstChild.kept, b.isConnected, document.body.contains(b));
              const c = document.createComment('note'), t = document.createTextNode('words'), e = document.createElement('span');
              e.kept = 3;
              a.appendChild(c); a.appendChild(t); a.appendChild(e);
              r.push(c.nodeType, c === a.firstChild, c.nextSibling === t, t.previousSibling === c, a.lastChild.kept, a.childNodes.length, a.children.length);
              a.textContent = 'new';
              r.push(a.textContent, a.childNodes.length);
              document.getElementById('out').textContent = r.join(',');
            </script>
            """);
        NoProblems(rig);
        Assert.Equal("true,true,true,true,true,3,P,p,text,false,,,true,1,2,true,true,8,true,true,true,3,3,1,new,1", Text(document, "out"));
    }

    [Fact]
    public void WhatLuauOrInnerHtmlDestroysThrowsInJavaScript()
    {
        using var rig = new ScriptedRig();
        UiElement document = Load(rig, Head + """
            <body><div id="a"><p id="b">text</p></div><div id="c"><p id="d">text</p></div><p id="out"></p><button id="look">look</button>
            <script>
              const held = [document.getElementById('b'), document.getElementById('b').firstChild, document.getElementById('d')];
              document.getElementById('c').innerHTML = '<span>new</span>';
              document.getElementById('look').onclick = () => {
                document.getElementById('out').textContent = held.map(n => {
                  try { n.parentNode; n.textContent; n.appendChild(document.createTextNode('x')); return 'alive'; }
                  catch (e) { return e.message; }
                }).join(', ');
              };
            </script>
            """);
        document.ById("b")!.DestroyElement();
        rig.Frame();
        Click(rig, document, "look");
        Assert.Equal("the element is gone, the element is gone, alive", Text(document, "out"));
        NoProblems(rig);
    }

    [Theory]
    [InlineData("button.remove()")]
    [InlineData("button.parentNode.innerHTML = ''")]
    [InlineData("button.parentNode.textContent = ''")]
    [InlineData("game.post('destroy', 1)")]
    [InlineData("game.post('close', 1)")]
    public void AHandlerThatTakesAwayItsOwnElementGoesOn(string how)
    {
        using var rig = new ScriptedRig();
        UiElement document = Load(rig, Head + $$"""
            <body><div id="box"><button id="go">go</button></div><p id="out"></p>
            <script>
              const button = document.getElementById('go');
              button.addEventListener('click', () => {
                {{how}};
                let state;
                try { state = String(button.isConnected); } catch (e) { state = e.message; }
                try { document.getElementById('out').textContent = state; } catch (e) { game.post('after', e.message); }
                game.post('after', state);
              });
              setInterval(() => {}, 1);
            </script>
            """);
        rig.Vm.SetGlobal("page", document);
        rig.Run("""
            page:on_post("destroy", function() page:by_id("go"):destroy_element() end)
            page:on_post("close", function() page:close() end)
            page:on_post("after", function(state) print(state) end)
            """);
        rig.Click(document.ById("go")!);
        Frames(rig, 3);
        NoProblems(rig);
        if (how.Contains("close", StringComparison.Ordinal))
        {
            Assert.False(document.IsAlive);
        }
        else
        {
            Assert.Single(rig.Output);
            Assert.Equal(rig.Output[0], Text(document, "out"));
        }
    }

    [Fact]
    public void ScriptsRunInTheOrderOfABrowserAndBothLanguagesShareAPage()
    {
        using var rig = new ScriptedRig();
        rig.Rig.Write("ui/late.js", "add('defer:' + (document.getElementById('after') !== null))");
        UiElement document = Load(rig, """
            <!DOCTYPE html>
            <head>
              <script>var seen = ['head:' + (document.body === null || document.getElementById('out') === null)];
              function add(x) { seen.push(x); const out = document.getElementById('out'); if (out) out.textContent = seen.join(' '); }</script>
              <script type="text/luau">kept = "luau-head"</script>
              <script defer src="late.js"></script>
            </head>
            <body><p id="out"></p><p id="luau"></p>
            <script type="text/javascript">add('body1')</script>
            <script type="text/luau">document:by_id("luau").inner_html = kept</script>
            <script>add('body2')</script>
            <div id="after"></div>
            <script type="module">add('module')</script>
            <script type="text/typescript">add('typescript')</script>
            </body>
            """);
        Assert.Equal("head:true body1 body2 defer:true", Text(document, "out"));
        Assert.Equal("luau-head", Text(document, "luau"));
        Assert.Equal(2, rig.Problems.Count);
        Assert.Contains("modules are not supported", rig.Problems[0], StringComparison.Ordinal);
        Assert.Contains("text/typescript", rig.Problems[1], StringComparison.Ordinal);
    }

    [Fact]
    public void EventsAndTimersWorkAsFrameworksExpect()
    {
        using var rig = new ScriptedRig(200, 200);
        UiElement document = Load(rig, Head + """
            <body><div id="outer"><button id="go">go</button></div><p id="out"></p><p id="timers"></p>
            <script>
              const r = [], outer = document.getElementById('outer'), go = document.getElementById('go');
              const say = () => document.getElementById('out').textContent = r.join(' ');
              outer.addEventListener('click', e => { r.push('capture:' + (e.currentTarget === outer) + ':' + (e.target === go)); say(); }, true);
              outer.addEventListener('click', () => { r.push('bubble'); say(); });
              go.addEventListener('click', () => { r.push('once'); say(); }, { once: true });
              const never = () => r.push('removed');
              go.addEventListener('click', never);
              go.removeEventListener('click', never);
              go.onclick = e => { r.push(e.type + ':' + e.button + ':' + e.shiftKey + ':' + ('onclick' in go) + ('oninput' in go)); e.stopPropagation(); say(); };
              const t = [];
              const show = () => document.getElementById('timers').textContent = t.join(' ');
              const no = setTimeout(() => t.push('cleared'), 10); clearTimeout(no);
              cancelAnimationFrame(requestAnimationFrame(() => t.push('cancelled')));
              setTimeout((a, b) => { t.push('later' + a + b); show(); }, 40, 1, 2);
              setTimeout(() => { t.push('soon'); show(); }, 0);
              requestAnimationFrame(now => { t.push('frame:' + (typeof now)); show(); });
              queueMicrotask(() => t.push('micro'));
              Promise.resolve().then(() => t.push('promise'));
              t.push('script');
            </script>
            """);
        Frames(rig, 6);
        Assert.StartsWith("script micro promise", Text(document, "timers"), StringComparison.Ordinal);
        Assert.Contains("soon", Text(document, "timers"), StringComparison.Ordinal);
        Assert.Contains("frame:number", Text(document, "timers"), StringComparison.Ordinal);
        Assert.EndsWith("later12", Text(document, "timers"), StringComparison.Ordinal);
        Assert.DoesNotContain("cleared", Text(document, "timers"), StringComparison.Ordinal);
        Assert.DoesNotContain("cancelled", Text(document, "timers"), StringComparison.Ordinal);

        Click(rig, document, "go");
        Assert.Equal("capture:true:true once click:0:false:truetrue", Text(document, "out"));
        Click(rig, document, "go");
        Assert.Equal("capture:true:true once click:0:false:truetrue capture:true:true click:0:false:truetrue", Text(document, "out"));
        NoProblems(rig);
    }

    [Fact]
    public void AnErrorIsLoggedOnceWithItsFileAndLine()
    {
        using var rig = new ScriptedRig();
        rig.Rig.Write("ui/bad.js", "\n\nnothing.here();");
        UiElement document = Load(rig, Head + """
            <body><button id="go">go</button>
            <script src="bad.js"></script>
            <script>
              document.getElementById('go').onclick = () => { throw new Error('pressed'); };
              Promise.reject(new Error('unhandled'));
            </script>
            """);
        Click(rig, document, "go");
        Click(rig, document, "go");
        Assert.True(rig.Problems.Count == 3, string.Join('\n', rig.Problems));
        Assert.Contains("ui/bad.js:3", rig.Problems[0], StringComparison.Ordinal);
        Assert.Contains("unhandled", rig.Problems[1], StringComparison.Ordinal);
        Assert.Contains("pressed", rig.Problems[2], StringComparison.Ordinal);
        Assert.Contains("ui/page.html", rig.Problems[2], StringComparison.Ordinal);
    }

    // ---- The bridge ----

    [Fact]
    public void ThePageAndTheGameSendEachOtherValues()
    {
        using var rig = new ScriptedRig();
        UiElement document = Load(rig, Head + """
            <body><button id="go">go</button><p id="out"></p>
            <script>
              game.on('to_page', v => {
                document.getElementById('out').textContent = JSON.stringify(v);
                game.post('back', v);
              });
              document.getElementById('go').onclick = () => game.post('to_game', { n: 1, f: 1.5, s: 'é"\n', yes: true, no: null, list: [1, [2, 3]], deep: { x: {} } });
            </script>
            """);
        rig.Vm.SetGlobal("page", document);
        rig.Run("""
            page:on_post("to_game", function(v)
                print(v.n, v.f, v.s == 'é"\n', v.yes, v.no, #v.list, v.list[2][2], type(v.deep.x))
            end)
            page:on_post("back", function(v) if type(v) == "table" then print(v.a, v.b[1], v.b[2].c) end end)
            """);
        Click(rig, document, "go");
        Assert.Equal(["1\t1.5\ttrue\ttrue\tnil\t2\t3\ttable"], rig.Output);
        rig.Output.Clear();
        rig.Run("page:post('to_page', { a = 'x', b = { 2, { c = false } } })");
        Assert.Equal("""{"a":"x","b":[2,{"c":false}]}""", Text(document, "out").Replace("&quot;", "\"", StringComparison.Ordinal));
        Assert.Equal(["x\t2\tfalse"], rig.Output);
        foreach ((string sent, string got) in new[] { ("5", "5"), ("'s'", "\"s\""), ("true", "true"), ("nil", "null") })
        {
            rig.Run($"page:post('to_page', {sent})");
            Assert.Equal(got, Text(document, "out").Replace("&quot;", "\"", StringComparison.Ordinal));
        }

        NoProblems(rig);
    }

    [Fact]
    public void WhatIsTooDeepTooLargeOrNotAValueIsNotSent()
    {
        using var rig = new ScriptedRig();
        UiElement document = Load(rig, Head + """
            <body><p id="out"></p>
            <script>
              const r = [];
              const nest = n => { let v = 1; for (let i = 0; i < n; i++) v = [v]; return v; };
              const tryPost = v => { try { game.post('x', v); r.push('sent'); } catch (e) { r.push('refused'); } };
              const circle = {}; circle.self = circle;
              tryPost(nest(64)); tryPost(nest(65)); tryPost(circle); tryPost('a'.repeat(1 << 20)); tryPost('a'.repeat(1000)); tryPost(() => 1); tryPost(10n);
              document.getElementById('out').textContent = r.join(' ');
              game.on('deep', v => document.getElementById('out').textContent = JSON.stringify(v).length);
            </script>
            """);
        Assert.Equal("sent refused refused refused sent refused refused", Text(document, "out"));
        rig.Vm.SetGlobal("page", document);
        rig.Run("""
            local function nest(n) local v = 1 for i = 1, n do v = { v } end return v end
            local circle = {} circle.self = circle
            page:post("deep", nest(64))
            print(pcall(page.post, page, "deep", nest(65)))
            print((pcall(page.post, page, "deep", circle)))
            print((pcall(page.post, page, "deep", string.rep("a", 2^20))))
            print((pcall(page.post, page, "deep", print)))
            print((pcall(page.post, page, "deep", 0/0)))
            """);
        Assert.Equal("129", Text(document, "out"));
        Assert.Equal(5, rig.Output.Count);
        Assert.All(rig.Output, line => Assert.StartsWith("false", line, StringComparison.Ordinal));
    }

    [Fact]
    public void JavaScriptGetsNothingElseOfTheMachineOrTheEngine()
    {
        using var rig = new ScriptedRig();
        rig.Rig.Write("ui/module.js", "export default 1;");
        UiElement document = Load(rig, Head + """
            <body><p id="out"></p><button id="go">go</button><div id="box"></div>
            <script>
              const names = ['std', 'os', 'require', 'process', 'ui', 'fetch', 'XMLHttpRequest', 'load', 'scriptArgs', 'print'];
              const found = names.filter(n => n in globalThis);
              import('./module.js').then(() => found.push('import'), () => {}).then(() => document.getElementById('out').textContent = 'found:' + found.join());
              // What is written is markup, not Luau.
              document.getElementById('box').innerHTML = '<button id="evil" onclick="print(1)">x</button><script type="text/luau">print(2)<\/script>';
              document.getElementById('go').setAttribute('onclick', 'print(3)');
            </script>
            """);
        Frames(rig, 3);
        Click(rig, document, "evil");
        Click(rig, document, "go");
        Assert.Equal("found:", Text(document, "out"));
        Assert.Empty(rig.Output);
    }

    // ---- Limits ----

    [Theory]
    [InlineData("for (;;) {}")]
    [InlineData("const again = () => queueMicrotask(again); again();")]
    [InlineData("const again = () => Promise.resolve().then(again); again();")]
    [InlineData("(async () => { for (;;) await 0; })();")]
    [InlineData("for (;;) { try { for (;;) {} } catch (e) {} finally { continue; } }")]
    [InlineData("for (;;) 'a'.repeat(3e7);")]
    [InlineData("Array.prototype.indexOf.call({ length: 2 ** 32 }, 1);")]
    [InlineData("Array.prototype.join.call({ length: 2 ** 32 }, '');")]
    [InlineData("const a = []; a.length = 2 ** 32 - 1; a.reverse();")]
    [InlineData("const a = []; a.length = 2 ** 32 - 1; a.sort();")]
    [InlineData("const a = []; a[2 ** 31] = 1; for (;;) a.indexOf(2);")]
    [InlineData("const x = 10n ** 9000n; for (;;) x * x / x;")]
    [InlineData("const s = 'a'.repeat(1e7); for (;;) s.indexOf('b');")]
    [InlineData("for (;;) /(a+)+b/.test('a'.repeat(40));")]
    [InlineData("const d = document.getElementById('box'); for (;;) d.innerHTML = '<p>x</p>'.repeat(100);")]
    [InlineData("for (;;) document.querySelectorAll('p');")]
    [InlineData("for (;;) console.log('x');")]
    public void AnEndlessScriptIsStopped(string loop)
    {
        using var rig = new ScriptedRig();
        UiElement other = Load(rig, Head + """
            <body><button id="go">go</button><script>let n = 0; document.getElementById('go').onclick = e => e.target.textContent = ++n;</script>
            """, "ui/other.html");

        var watch = Stopwatch.StartNew();
        UiElement document = Load(rig, Head + $$"""
            <body><div id="box"></div><p>x</p><script>{{loop}}</script><p id="after">built</p><script>document.getElementById('after').textContent = 'on';</script>
            """);
        TimeSpan took = watch.Elapsed;

        Assert.True(took < TimeSpan.FromSeconds(3), $"took {took.TotalMilliseconds} ms");
        Assert.True(rig.Problems.Any(p => p.Contains("it ran for more than 50 ms", StringComparison.Ordinal) || p.Contains("may use", StringComparison.Ordinal)), string.Join('\n', rig.Problems));
        Assert.Equal("on", Text(document, "after"));
        document.Hide(); // it lies over the other page
        rig.Frame();
        Click(rig, other, "go");
        Assert.Equal("1", Text(other, "go"));
    }

    [Theory]
    [InlineData("document.getElementById('go').onclick = () => { for (;;) {} };", true)]
    [InlineData("setInterval(() => { for (;;) {} }, 1);", false)]
    public void APageThatGoesOnRunningTooLongIsTurnedOff(string script, bool click)
    {
        using var rig = new ScriptedRig();
        UiElement document = Load(rig, Head + $"<body><button id=\"go\">go</button><script>{script}</script>");
        var watch = Stopwatch.StartNew();
        for (int i = 0; i < 20; i++)
        {
            if (click)
            {
                rig.Click(document.ById("go")!);
            }

            rig.Frame();
        }

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"took {watch.Elapsed.TotalMilliseconds} ms");
        Assert.Contains(rig.Problems, p => p.Contains("turned off", StringComparison.Ordinal));
        Assert.Equal(0, document.JavaScriptMemory);
    }

    [Theory]
    [InlineData("const a = []; for (;;) a.push(new Array(10000).fill(1));")]
    [InlineData("let s = 'x'; for (;;) s += s; ")]
    [InlineData("const a = []; for (;;) a.push({});")]
    [InlineData("new Uint8Array(1e9);")]
    [InlineData("const a = []; for (;;) { const e = document.createElement('div'); a.push(e); }")]
    [InlineData("for (;;) document.body.appendChild(document.createElement('div'));")]
    [InlineData("const d = document.createElement('div'); document.body.appendChild(d); for (;;) d.setAttribute('a' + Math.random(), 'x'.repeat(100000));")]
    [InlineData("function f() { f(); } f();")]
    [InlineData("let v = []; for (let i = 0; i < 1e6; i++) v = [v]; JSON.stringify(v);")]
    public void APageThatFillsMemoryIsStopped(string script)
    {
        using var rig = new ScriptedRig();
        UiSystem.SetJavaScriptLimits(memoryBytes: 8 << 20);
        try
        {
            UiElement document = Load(rig, Head + $$"""
                <body><p id="out"></p><script>{{script}}</script><script>document.getElementById('out').textContent = 'on';</script>
                """);
            Frames(rig, 3);
            Assert.NotEmpty(rig.Problems);
            Assert.InRange(document.JavaScriptMemory, -1, 8 << 20);
            UiElement other = Load(rig, Head + "<body><p id=\"out\"></p><script>document.getElementById('out').textContent = 'fine';</script>", "ui/other.html");
            Assert.Equal("fine", Text(other, "out"));
        }
        finally
        {
            UiSystem.SetJavaScriptLimits();
        }
    }

    [Fact]
    public void APageHasARuntimeOnlyWhenItHasJavaScriptAndTheLimitsCanBeSet()
    {
        using var rig = new ScriptedRig();
        Assert.Equal(-1, Load(rig, Head + "<body><script type=\"text/luau\">print(1)</script>", "ui/luau.html").JavaScriptMemory);
        Assert.InRange(Load(rig, Head + "<body><script>1</script>", "ui/js.html").JavaScriptMemory, 1, 4 << 20);
        UiSystem.SetJavaScriptLimits(time: TimeSpan.FromMilliseconds(500));
        try
        {
            UiElement slow = Load(rig, Head + "<body><p id=\"out\"></p><script>const end = performance.now() + 150; while (performance.now() < end) {} document.getElementById('out').textContent = 'done';</script>", "ui/slow.html");
            Assert.Equal("done", Text(slow, "out"));
        }
        finally
        {
            UiSystem.SetJavaScriptLimits();
        }
    }

    [Fact]
    public void LimitsSetBeforeTheUiStartsHold()
    {
        UiSystem.SetJavaScriptLimits(time: TimeSpan.FromMilliseconds(5));
        try
        {
            using var rig = new ScriptedRig();
            Load(rig, Head + "<body><script>for (;;) {}</script>");
            Assert.True(rig.Problems.Any(p => p.Contains("more than 5 ms", StringComparison.Ordinal)), string.Join('\n', rig.Problems));
        }
        finally
        {
            UiSystem.SetJavaScriptLimits();
        }
    }

    [Fact]
    public void AModsPageRunsOnlyTheScriptsItsModMayRead()
    {
        using var rig = new ScriptedRig(canAccessFile: (owner, path, _) => !owner.IsMod || !path.Contains("secret", StringComparison.Ordinal));
        foreach (string name in new[] { "secret", "open" })
        {
            rig.Rig.Write($"ui/{name}.js", $"document.getElementById('out').textContent += '{name};';");
            rig.Rig.Write($"ui/{name}.png", Png.Encode(23, 11, new byte[23 * 11 * 4]));
        }

        rig.Rig.Write("ui/page.html", "<!DOCTYPE html><body><p id='out'></p><div id='box'></div><script src='open.js'></script><script src='secret.js'></script>"
            + "<script>document.getElementById('box').innerHTML = '<img src=\"secret.png\">';</script>");
        ScriptOwner mod = rig.Vm.CreateOwner("some_mod", isMod: true);
        rig.Vm.Execute(mod, "=mod", "local d = ui:load_document('res://ui/page.html') d:show() ui:update(0.01) print(d:by_id('out').inner_html)");
        rig.Frame();
        Assert.Equal(["open;"], rig.Output);
        Assert.Contains(rig.Problems, p => p.Contains("secret.js", StringComparison.Ordinal));
        Assert.Contains(rig.Problems, p => p.Contains("secret.png", StringComparison.Ordinal));
    }

    [Fact]
    public void ReloadPagesReloadsADocumentWhenItsJavaScriptChangesAndKeepsOnPost()
    {
        using var rig = new ScriptedRig();
        rig.Rig.Write("ui/app.js", """
            document.getElementById('out').textContent = 'v1';
            game.on('ask', n => game.post('reply', { version: 1, n }));
            """);
        UiElement document = Load(rig, Head + "<body><p id='out'></p><script src='app.js'></script>");
        rig.Vm.SetGlobal("page", document);
        rig.Run("page:on_post('reply', function(v) print(v.version .. ':' .. v.n) end)");
        rig.Run("page:post('ask', 7)");
        Assert.Equal("v1", Text(document, "out"));
        Assert.Equal(["1:7"], rig.Output);
        rig.Output.Clear();

        rig.Rig.Write("ui/app.js", """
            document.getElementById('out').textContent = 'v2';
            game.on('ask', n => game.post('reply', { version: 2, n }));
            """);
        rig.Ui.ReloadPages(["res://ui/app.js"]);
        rig.Frame();

        Assert.True(document.IsAlive);
        Assert.True(document.IsVisible);
        Assert.Equal("v2", Text(document, "out"));
        rig.Run("page:post('ask', 9)");
        Assert.Equal(["2:9"], rig.Output);
        NoProblems(rig);
    }

    [Fact]
    public void FirstTimerClosingDocumentStopsFollowingTimersSafely()
    {
        using var rig = new ScriptedRig();
        UiElement document = Load(rig, Head + """
            <body><button id="go">go</button><script>
              document.getElementById('go').addEventListener('click', () => {
                setTimeout(() => game.post('close'), 0);
                setTimeout(() => game.post('second'), 0);
              });
            </script>
            """);
        rig.Vm.SetGlobal("page", document);
        rig.Run("""
            page:on_post('close', function() page:close() end)
            page:on_post('second', function() print('second') end)
            """);
        Click(rig, document, "go");
        Frames(rig, 3);
        Assert.False(document.IsAlive);
        Assert.Empty(rig.Output);
        NoProblems(rig);
    }

    [Fact]
    public unsafe void ModSettingOnClickAttributeTaintsGameElementWriter()
    {
        using var rig = new ScriptedRig();
        rig.Rig.Write("ui/mod.html", Head + """
            <body><div id="host"></div><button id="taint">taint</button>
            <script>
              document.getElementById('taint').addEventListener('click', () => {
                document.getElementById('game-el').setAttribute('onclick', 'print("pwned")');
              });
            </script>
            """);
        ScriptOwner mod = rig.Vm.CreateOwner("some_mod", isMod: true);
        rig.Vm.Execute(mod, "=mod", "local mod_doc = ui:load_document('res://ui/mod.html') mod_doc:show_modal() ui:update(0.01)");

        ulong docHandle = Rml.ContextModalDocument(rig.Ui.Context);
        Assert.NotEqual(0UL, docHandle);
        try
        {
            ulong hostHandle;
            fixed (byte* id = "host\0"u8)
            {
                hostHandle = Rml.ElementById(docHandle, id);
            }

            Assert.NotEqual(0UL, hostHandle);
            try
            {
                fixed (byte* html = "<span id=\"game-el\">x</span>\0"u8)
                {
                    Assert.True(Rml.ElementSetInnerHtml(hostHandle, html));
                }
            }
            finally
            {
                Rml.ElementRelease(hostHandle);
            }

            rig.Frame();

            ulong elHandle;
            ulong btnHandle;
            fixed (byte* id = "game-el\0"u8)
            {
                elHandle = Rml.ElementById(docHandle, id);
            }

            fixed (byte* id = "taint\0"u8)
            {
                btnHandle = Rml.ElementById(docHandle, id);
            }

            Assert.NotEqual(0UL, elHandle);
            Assert.NotEqual(0UL, btnHandle);
            try
            {
                Assert.Equal(0u, Rml.ElementWriter(elHandle));
                Rml.ElementClick(btnHandle);
                rig.Frame();
                Assert.NotEqual(0u, Rml.ElementWriter(elHandle));
            }
            finally
            {
                Rml.ElementRelease(btnHandle);
                Rml.ElementRelease(elHandle);
            }
        }
        finally
        {
            Rml.ElementRelease(docHandle);
        }
    }

    [Theory]
    [InlineData("const s = 'x'.repeat(1 << 20); const keep = []; for (let i = 0; i < 100; i++) { const c = document.createComment(''); c.data = s; keep.push(c); }")]
    [InlineData("const el = document.createElement('div'); const s = 'x'.repeat(1023); for (let i = 0; i < 30000; i++) el.setAttribute('a' + i, s);")]
    [InlineData("const s = 'color: rgb(1, 2, 3); /* ' + 'x'.repeat(1 << 19) + ' */'; const keep = []; for (let i = 0; i < 200; i++) { const el = document.createElement('div'); el.style.cssText = s; keep.push(el); }")]
    public void CommentDataAttributesAndCssTextCountAgainstPageLimits(string script)
    {
        UiSystem.SetJavaScriptLimits(time: TimeSpan.FromSeconds(5));
        try
        {
            using var rig = new ScriptedRig();
            Load(rig, Head + $"<body><script>{script}</script>");
            Assert.Contains(rig.Problems, p => p.Contains("too many elements", StringComparison.Ordinal));
        }
        finally
        {
            UiSystem.SetJavaScriptLimits();
        }
    }
}
