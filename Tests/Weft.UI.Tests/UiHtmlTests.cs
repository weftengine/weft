using System;
using System.Linq;
using System.Text;
using Xunit;

namespace Weft.UI.Tests;

/// <summary>Documents written as HTML pages.</summary>
[Collection("gpu")]
public sealed class UiHtmlTests
{
    private static UiElement Load(ScriptedRig rig, string page, string name = "ui/page.html")
    {
        rig.Rig.Write(name, page);
        UiElement? document = rig.Ui.LoadDocument("res://" + name);
        Assert.NotNull(document);
        document.Show();
        rig.Frame();
        return document;
    }

    [Fact]
    public void APageIsReadAsABrowserReadsIt()
    {
        using var rig = new ScriptedRig();

        // No closing tags, names in capitals, an attribute without quotes or value, a '<' and an '&' that are only text.
        UiElement document = Load(rig, """
            <!DOCTYPE html>
            <TITLE>Menu</TITLE>
            <Div ID=list><p>one<p>two</div>
            <div id="text">a < b &amp; c &lt;d&gt; &copy;</div>
            <input id="box" disabled>
            <br>
            <div id="after">after</div>
            """);

        Assert.Equal(2, document.ById("list")!.ChildCount);
        Assert.Equal("p", document.ById("list")!.Child(1)!.Tag);
        Assert.Equal("a &lt; b &amp; c &lt;d&gt; ©", document.ById("text")!.InnerHtml);
        Assert.Equal("", document.ById("box")!.GetAttribute("disabled"));
        Assert.Equal("after", document.ById("after")!.InnerHtml);
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void WhatABrowserShowsAsABlockOrNotAtAllIsSoHere()
    {
        using var rig = new ScriptedRig();

        UiElement document = Load(rig, """
            <!DOCTYPE html>
            <summary id="block">x</summary>
            <dialog id="closed">x</dialog>
            <dialog id="open" open>x</dialog>
            <div id="hidden" hidden>x</div>
            """);

        Assert.True(document.ById("block")!.Rect().Width > 100f);
        Assert.False(document.ById("closed")!.IsVisible);
        Assert.True(document.ById("open")!.IsVisible);
        Assert.False(document.ById("hidden")!.IsVisible);
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void StylesOfThePageAndOfAStyleSheetApply()
    {
        using var rig = new ScriptedRig();
        rig.Rig.Write("ui/wide.css", "#b { width: 70px; }");

        UiElement document = Load(rig, """
            <!doctype html>
            <html><head><style>#a { width: 40px; height: 10px }</style></head>
            <body><div id="a"></div><div id="b"></div>
            <link rel="stylesheet" href="wide.css"></body></html>
            """);

        Assert.Equal(40f, document.ById("a")!.Rect().Width);
        Assert.Equal(70f, document.ById("b")!.Rect().Width);
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void ScriptsRunWhenABrowserRunsThemAndBeforeTheLoadEvent()
    {
        using var rig = new ScriptedRig();
        rig.Rig.Write("ui/more.luau", "print('more', document:by_id('b') ~= nil)");
        rig.Rig.Write("ui/late.luau", "print('late', document:by_id('b') ~= nil)");

        // In the <head> before the body is there; in the body, and with defer, once the page is built.
        UiElement document = Load(rig, """
            <!DOCTYPE html>
            <head>
              <script type="text/luau">
                print('head', document:by_id('b') ~= nil)
                function loaded() print('loaded') end
                function greet() print('hello') end
              </script>
              <script src="late.luau" type="text/luau" defer></script>
              <script src="more.luau" type="text/luau"></script>
            </head>
            <body onload="loaded()">
              <script type="text/luau">print('body', 1 < 2, document:by_id('b') ~= nil)</script>
              <div id="b" style="width: 50px; height: 50px" onclick="greet()"></div>
            </body>
            """);
        rig.Click(document.ById("b")!);

        Assert.Equal(["head\tfalse", "more\tfalse", "body\ttrue\ttrue", "late\ttrue", "loaded", "hello"], rig.Output);
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void AScriptInTheHeadMakesTheDataModelThatTheBodyUses()
    {
        using var rig = new ScriptedRig();

        UiElement document = Load(rig, """
            <!DOCTYPE html>
            <head><script type="text/luau">ui:open_data_model('own', { word = 'here' })</script></head>
            <body data-model="own"><div id="t">{{word}}</div></body>
            """);

        Assert.Equal("here", document.ById("t")!.InnerHtml);
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void WhatIsPutIntoAnElementRunsNoScript()
    {
        using var rig = new ScriptedRig();
        UiElement document = Load(rig, "<!DOCTYPE html><div id='host'></div>");

        document.ById("host")!.InnerHtml = "<script type='text/luau'>print('ran')</script><style>div{width:1px}</style><p>x</p>";
        rig.Frame();

        Assert.Empty(rig.Output);
        Assert.Equal(1, document.ById("host")!.ChildCount);
        Assert.Contains(rig.Problems, p => p.Contains("<script>", StringComparison.Ordinal));
    }

    [Fact]
    public void AScriptOfAnotherLanguageIsNotRun()
    {
        using var rig = new ScriptedRig();

        Load(rig, "<!DOCTYPE html><script type='text/lua'>print('lua')</script><script type='module'>print('module')</script><div>x</div>");

        Assert.Empty(rig.Output);
        Assert.Contains(rig.Problems, p => p.Contains("text/luau", StringComparison.Ordinal));
        Assert.Contains(rig.Problems, p => p.Contains("modules are not supported", StringComparison.Ordinal));
    }

    [Fact]
    public void AnErrorInAScriptSaysItsLineOfThePage()
    {
        using var rig = new ScriptedRig();

        Load(rig, "<!DOCTYPE html>\r\n<body>\r\n<div>x</div>\r\n<p>\r\n<script type=\"text/luau\">\r\nerror('boom')\r\n</script>\r\n</body>");

        Assert.Contains(rig.Problems, p => p.Contains("page.html", StringComparison.Ordinal) && p.Contains(":6:", StringComparison.Ordinal) && p.Contains("boom", StringComparison.Ordinal));
    }

    [Fact]
    public void DataBindingsAndRowsOfATableWork()
    {
        using var rig = new ScriptedRig();
        rig.Run("""
            local items = { 'a', 'b', 'c' }
            local model
            model = ui:open_data_model('m', { n = 2, items = items, shown = true,
                change = function() items[1], items[2], items[3] = 'd', 'e', nil model:dirty('items') end })
            """);

        UiElement document = Load(rig, """
            <!DOCTYPE html>
            <body data-model="m">
              <div id="change" style="width: 50px; height: 10px" data-event-click="change()"></div>
              <div id="text">{{n}} {{ n < 3 }}</div>
              <table><tbody id="rows"><tr data-for="item : items"><td>{{item}}<br>row</td></tr></tbody></table>
              <div id="brace">{{ not closed</div>
            </body>
            """);
        rig.Click(document.ById("change")!);
        rig.Frame();

        Assert.Equal("2 1", document.ById("text")!.InnerHtml);
        UiElement[] rows = [.. Enumerable.Range(0, document.ById("rows")!.ChildCount).Select(i => document.ById("rows")!.Child(i)!)];
        Assert.Equal(["d<br />row", "e<br />row"], rows.Where(r => r.InnerHtml.Length > 0 && r.GetAttribute("data-for") is null).Select(r => r.Child(0)!.InnerHtml));
        Assert.Equal("{{ not closed", document.ById("brace")!.InnerHtml);
        Assert.Contains(rig.Problems, p => p.Contains("data", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void WhatIsPutInAnElementOfAPageIsHtmlToo()
    {
        using var rig = new ScriptedRig();
        UiElement document = Load(rig, "<!DOCTYPE html><div id='host'></div><table><tbody><tr id='row'></tr></tbody></table><div id='copy'></div>");

        document.ById("host")!.InnerHtml = "<p title='a \"b\"'>one<p>two<span></span><br>";
        document.ById("row")!.InnerHtml = "<td>cell</td><td></td>";

        UiElement host = document.ById("host")!;
        Assert.Equal(2, host.ChildCount);
        Assert.Equal("a \"b\"", host.Child(0)!.GetAttribute("title"));
        Assert.Equal(2, document.ById("row")!.ChildCount);

        // What is written out reads back the same.
        string written = host.InnerHtml;
        document.ById("copy")!.InnerHtml = written;
        Assert.Equal(written, document.ById("copy")!.InnerHtml);
        Assert.Contains("<span></span>", written, StringComparison.Ordinal);
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void ControlsAreFilledFromThePage()
    {
        using var rig = new ScriptedRig();

        UiElement document = Load(rig, """
            <!DOCTYPE html>
            <select id="s"><optgroup label="g"><option value="1">One</option><option value="2" selected>Two</option></optgroup></select>
            <textarea id="t">
            a < b</textarea>
            """);

        Assert.Equal("2", document.ById("s")!.GetAttribute("value"));
        Assert.Equal("a < b", document.ById("t")!.GetAttribute("value"));
        Assert.Empty(rig.Problems);
    }

    [Theory]
    [InlineData("<link rel=stylesheet href='none.css?x&&y'>")]
    [InlineData("<link rel=stylesheet href='none.css?&'>")]
    public void AnAddressWithAnEmptyParameterDoesNoHarm(string link)
    {
        using var rig = new ScriptedRig();

        Load(rig, "<!DOCTYPE html>" + link + "<div>x</div>");
    }

    [Theory]
    [InlineData("<div>", 1000, "nest too deep")]
    [InlineData("<b id=x{0}>", 500, "formatting tags")]
    [InlineData("<p><b class=x{0}></p>", 3000, "")]
    public void APageMadeToTakeTheMachineIsRefused(string repeated, int count, string why)
    {
        using var rig = new ScriptedRig();
        var page = new StringBuilder("<!DOCTYPE html><body>");
        for (int i = 0; i < count; i++)
        {
            page.AppendFormat(System.Globalization.CultureInfo.InvariantCulture, repeated, i);
        }

        rig.Rig.Write("ui/bad.html", page.ToString());

        Assert.Null(rig.Ui.LoadDocument("res://ui/bad.html"));
        Assert.Contains(rig.Problems, p => p.Contains("bad.html", StringComparison.Ordinal) && p.Contains(why, StringComparison.Ordinal));
    }

    [Fact]
    public void ATagWithThousandsOfAttributesAndAPageOfMegabytesAreRefused()
    {
        using var rig = new ScriptedRig();

        Assert.Null(rig.Ui.LoadDocumentText("<!DOCTYPE html><div " + string.Concat(Enumerable.Range(0, 2000).Select(i => $"a{i} ")) + ">"));
        Assert.Null(rig.Ui.LoadDocumentText("<!DOCTYPE html>" + new string('x', 1024 * 1024)));
        Assert.Contains(rig.Problems, p => p.Contains("attributes", StringComparison.Ordinal));
        Assert.Contains(rig.Problems, p => p.Contains("larger than 1 MiB", StringComparison.Ordinal));
    }

    [Fact]
    public void APageThatIsSmallButMakesGigabytesOrMinutesOfWorkIsRefused()
    {
        using var rig = new ScriptedRig();

        // The open <b> is made again in every paragraph, its long attribute with it.
        Assert.Null(rig.Ui.LoadDocumentText("<!DOCTYPE html><p><b a='" + new string('x', 1_000_000) + "'>" + string.Concat(Enumerable.Repeat("<p>a", 1300))));
        Assert.Contains(rig.Problems, p => p.Contains("far more elements", StringComparison.Ordinal));

        // Every <body> tag adds its attributes to the one element there is.
        var bodies = new StringBuilder("<!DOCTYPE html>");
        for (int i = 0; i < 400; i++)
        {
            bodies.Append("<body ").AppendJoin(' ', Enumerable.Range(0, 300).Select(a => $"a{(i * 300) + a}")).Append('>');
        }

        Assert.Null(rig.Ui.LoadDocumentText(bodies.ToString()));
        Assert.Contains(rig.Problems, p => p.Contains("too many attributes", StringComparison.Ordinal));

        // More than the limit only before its line ends are made shorter.
        Assert.Null(rig.Ui.LoadDocumentText("<!DOCTYPE html>" + string.Concat(Enumerable.Repeat("x\r\n", 400_000))));
        Assert.Contains(rig.Problems, p => p.Contains("larger than 1 MiB", StringComparison.Ordinal));
    }

    [Fact]
    public void TheHtmlOfAnElementIsRefusedByTheSameLimits()
    {
        using var rig = new ScriptedRig();
        UiElement host = Load(rig, "<!DOCTYPE html><div id='host'></div>").ById("host")!;

        // The limit is passed only when the text at the very end is read.
        host.InnerHtml = string.Concat(Enumerable.Repeat("<div>", 150)) + "<p>" + string.Concat(Enumerable.Range(0, 106).Select(i => $"<b id={i}>")) + "</p>"
            + string.Concat(Enumerable.Repeat("<div>", 104)) + "x";

        Assert.Equal(0, host.ChildCount);
        Assert.Contains(rig.Problems, p => p.Contains("nest too deep", StringComparison.Ordinal));
    }

    [Fact]
    public void TheLineOfAScriptIsRightAfterDamagedStylesAndInATable()
    {
        using var rig = new ScriptedRig();

        Load(rig, "<!DOCTYPE html>\n<style>a\0{}</style>\n<table>\n<script type='text/luau'>error('one')</script>\n<tr><td><script type='text/luau'>error('two')</script></table>\n<div>x</div>");

        Assert.Contains(rig.Problems, p => p.Contains(":4:", StringComparison.Ordinal) && p.Contains("one", StringComparison.Ordinal));
        Assert.Contains(rig.Problems, p => p.Contains(":5:", StringComparison.Ordinal) && p.Contains("two", StringComparison.Ordinal));
    }

    [Fact]
    public void AScriptInsideAnSvgIsNotRun()
    {
        using var rig = new ScriptedRig();

        Load(rig, "<!DOCTYPE html><svg><foreignObject><script type='text/luau'>print('ran')</script></foreignObject></svg><div>x</div>");

        Assert.Empty(rig.Output);
    }

    [Fact]
    public void WhatAPageBeginsWithIsNoChange()
    {
        using var rig = new ScriptedRig();

        UiElement document = Load(rig, """
            <!DOCTYPE html>
            <head><script type="text/luau">function changed(e) print('changed') e.target.parent.inner_html = '<p>new</p>' end</script></head>
            <body><div id="host">
              <select onchange="changed(event)"><option value="1" selected>one</option><option value="2" selected>two</option></select>
              <textarea maxlength="1" onchange="changed(event)">too long</textarea>
              <div id="last">last</div>
            </div></body>
            """);

        Assert.Empty(rig.Output);
        Assert.Equal(3, document.ById("host")!.ChildCount);
        Assert.NotNull(document.ById("last"));
    }

    [Fact]
    public void AScriptThatClosesThePageIsItsLast()
    {
        using var rig = new ScriptedRig();
        rig.Rig.Write("ui/page.html", "<!DOCTYPE html><body><script type='text/luau'>print('first') document:close()</script><script type='text/luau'>print('second')</script></body>");

        rig.Ui.LoadDocument("res://ui/page.html");
        rig.Frame();

        Assert.Equal(["first"], rig.Output);
    }

    [Fact]
    public void ATextAreaKeepsItsText()
    {
        using var rig = new ScriptedRig();
        rig.Run("ui:open_data_model('m', { items = { 'a', 'b' } })");

        UiElement document = Load(rig, """
            <!DOCTYPE html>
            <body data-model="m">
              <div id="host"><textarea>hello</textarea></div><div id="copy"></div>
              <textarea id="value" value="from the attribute"></textarea>
              <textarea id="inner">before</textarea>
            </body>
            """);
        document.ById("copy")!.InnerHtml = document.ById("host")!.InnerHtml;
        document.ById("inner")!.InnerHtml = "a &lt; b";

        Assert.Equal("hello", document.ById("copy")!.Child(0)!.GetAttribute("value"));
        Assert.Equal("from the attribute", document.ById("value")!.GetAttribute("value"));
        Assert.Equal("a < b", document.ById("inner")!.GetAttribute("value"));
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void TabsCanBeMadeFromData()
    {
        using var rig = new ScriptedRig();
        rig.Run("ui:open_data_model('m', { items = { 'a', 'b' } })");

        UiElement document = Load(rig, """
            <!DOCTYPE html>
            <body data-model="m">
              <tabset id="set"><tab data-for="t : items">tab {{t}}</tab><panel data-for="p : items">panel {{p}}</panel></tabset>
            </body>
            """);
        rig.Frame();

        string html = document.InnerHtml;
        Assert.Contains("tab a", html, StringComparison.Ordinal);
        Assert.Contains("panel b", html, StringComparison.Ordinal);
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void DamagedPagesDoNoHarm()
    {
        using var rig = new ScriptedRig();
        const string page = "<!DOCTYPE html><head><style>p{color:red}</style></head><body data-model='nothing'><table><tr><td data-for='i : x'>{{i}}</td></table><select><option>a</select><tabset><tab>t</tab><panel>p</panel></tabset><textarea>x</textarea><svg><circle/></svg><template><p></template><!-- c --></body>";
        var random = new Random(1);
        string[] pieces = ["<", ">", "</", "{{", "}}", "\"", "'", "&", "<!--", "<table>", "<select>", "<template>", "<b>", "</p>", "data-for='a : b'", "\0", "=", "<textarea>", "<plaintext>", "<svg>", "<tabset>"];
        for (int round = 0; round < 1500; round++)
        {
            var text = new StringBuilder(page);
            for (int change = random.Next(1, 8); change > 0; change--)
            {
                int at = random.Next(15, text.Length);
                if (random.Next(2) == 0)
                {
                    text.Remove(at, Math.Min(random.Next(1, 12), text.Length - at));
                }
                else
                {
                    text.Insert(at, pieces[random.Next(pieces.Length)]);
                }
            }

            if (rig.Ui.LoadDocumentText(text.ToString()) is { } document)
            {
                rig.Frame();
                document.Close();
            }
        }

        rig.Frame();
    }

    [Fact]
    public void TextOfAnySizeTakesLittleMemory()
    {
        using var rig = new ScriptedRig();
        long before = Environment.WorkingSet;

        // 40000px took 38 GB: every letter of the font was drawn that large, used or not.
        UiElement document = Load(rig, """
            <!DOCTYPE html><style>span { font-family: inter }</style>
            <span id="huge" style="font-size: 40000px">Hi</span><br>
            <span id="most" style="font-size: 800px">Hi</span><br>
            <span id="more" style="font-size: 1e30px">Hi</span><br>
            <span id="half" style="font-size: 400px">Hi</span>
            """);
        rig.Ui.RenderContext();

        float most = document.ById("most")!.Rect().Width;
        Assert.InRange(most, 400, 2400);
        Assert.Equal(most, document.ById("huge")!.Rect().Width);
        Assert.Equal(most, document.ById("more")!.Rect().Width);
        Assert.InRange(document.ById("half")!.Rect().Width, most * 0.49f, most * 0.51f);
        Assert.InRange(Environment.WorkingSet - before, long.MinValue, 400L << 20);
    }

    /// <summary>The glyphs are released when they are over the limit. What is outside of the documents then (the copy that follows a drag, an element that was taken out) still draws with its font afterwards.</summary>
    [Fact]
    public void ManyLargeSizesOfTextShareALimitAndTextIsRightAgainAfterwards()
    {
        using var rig = new ScriptedRig();
        UiElement large = Load(rig, """
            <!DOCTYPE html><style>* { font-family: inter }</style>
            <div id="dragged" style="drag: clone; width: 60px; height: 40px; font-size: 21px; font-effect: glow(2px red)">Drag</div>
            <div id="host"><p id="out" style="font-size: 22px; font-effect: outline(2px red)">Out</p></div>
            <span id="small" style="font-size: 20px">Hi</span><br><span id="large" style="font-size: 300px"></span>
            """, "ui/large.html");
        rig.Ui.MouseMove(10, 10);
        rig.Frame();
        rig.Ui.MouseButton(0, true);
        rig.Ui.MouseMove(30, 20);
        rig.Frame();
        rig.Ui.RenderContext();
        UiElement taken = large.ById("out")!;
        Assert.True(large.ById("host")!.Remove(taken));

        long before = Environment.WorkingSet;
        string spans = string.Concat(Enumerable.Range(200, 600).Select(size => $"<div style=\"font-size: {size}px\">ABCDEFGHIJKLMNOPQRSTUVWXYZ</div>"));
        UiElement many = Load(rig, "<!DOCTYPE html><style>div { font-family: inter }</style>" + spans, "ui/many.html");
        rig.Ui.RenderContext();
        Assert.InRange(Environment.WorkingSet - before, long.MinValue, 1200L << 20);

        // Small text has room of its own while the large sizes are over the limit. Once they are gone a new large size is drawn as asked.
        large.ById("large")!.InnerHtml = "Hi";
        rig.Frame();
        float small = large.ById("small")!.Rect().Width;
        Assert.InRange(small, 10, 40);
        Assert.InRange(large.ById("large")!.Rect().Width, 0, small * 14);
        many.Close();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (large.ById("large")!.Rect().Width < small * 14 && clock.Elapsed.TotalSeconds < 20)
        {
            rig.Frame();
            rig.Ui.RenderContext();
            System.Threading.Thread.Sleep(10);
        }

        Assert.InRange(large.ById("large")!.Rect().Width, small * 14, small * 16);
        Assert.True(large.ById("host")!.Append(taken));
        rig.Ui.RenderContext();
        rig.Frame();
        rig.Ui.RenderContext();
        Assert.InRange(taken.Rect().Height, 10, 60);
    }

    [Theory]
    [InlineData("glow(20000px 20000px 0px 0px red)", 16)]
    [InlineData("glow(32px 100px 0px 0px red)", 600)]
    [InlineData("outline(20000px red)", 96)]
    [InlineData("blur(20000px red)", 300)]
    [InlineData("MANY", 16)]
    public void AnEffectOnTextDoesNotStopTheGame(string effect, int size)
    {
        using var rig = new ScriptedRig();
        if (effect == "MANY")
        {
            effect = string.Join(", ", Enumerable.Repeat("shadow(1px 1px red)", 5000));
        }

        long before = Environment.WorkingSet;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Load(rig, $"<!DOCTYPE html><div style=\"font-family: inter; font-size: {size}px; font-effect: {effect}\">ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789</div>");
        rig.Ui.RenderContext();

        Assert.InRange(clock.Elapsed.TotalSeconds, 0, 10); // it was minutes
        Assert.InRange(Environment.WorkingSet - before, long.MinValue, 500L << 20);
    }
}
