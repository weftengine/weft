using System;
using System.Globalization;
using System.Linq;
using System.Text;
using Xunit;

namespace Weft.UI.Tests;

/// <summary>Style declarations mean what they mean in a browser. The expected values are those of the CSS specifications.</summary>
[Collection("gpu")]
public sealed class UiCssTests
{
    private static UiElement Load(ScriptedRig rig, string css, string body)
    {
        rig.Rig.Write("ui/page.html", "<!DOCTYPE html><html><head><style>" + css + "</style></head><body>" + body + "</body></html>");
        UiElement? document = rig.Ui.LoadDocument("res://ui/page.html");
        Assert.NotNull(document);
        document.Show();
        rig.Frame();
        return document;
    }

    private static UiElement LoadLinked(ScriptedRig rig, byte[] sheet, string body)
    {
        rig.Rig.Write("ui/sheet.css", sheet);
        rig.Rig.Write("ui/page.html", "<!DOCTYPE html><link rel=\"stylesheet\" href=\"sheet.css\"><body>" + body + "</body>");
        UiElement? document = rig.Ui.LoadDocument("res://ui/page.html");
        Assert.NotNull(document);
        document.Show();
        rig.Frame();
        return document;
    }

    private static float Width(UiElement document, string id) => document.ById(id)!.Rect().Width;

    private static float Height(UiElement document, string id) => document.ById(id)!.Rect().Height;

    private static void Close(float expected, float actual, float tolerance = 0.6f) =>
        Assert.True(Math.Abs(expected - actual) <= tolerance, string.Create(CultureInfo.InvariantCulture, $"expected {expected}, got {actual}"));

    [Theory]
    [InlineData("border: 1px solid #888", 1)]
    [InlineData("border: solid 2px red", 2)]
    [InlineData("border: #888 2px solid", 2)]
    [InlineData("border: none", 0)]
    [InlineData("border: 0", 0)]
    [InlineData("border: solid", 3)]
    [InlineData("border: thin solid", 1)]
    [InlineData("border: medium solid", 3)]
    [InlineData("border: thick solid", 5)]
    [InlineData("border: 4px hidden red", 0)]
    [InlineData("border: 1px #888", 1)]
    [InlineData("border: 4px solid; border-style: none", 0)]
    [InlineData("border-style: none; border-width: 4px", 0)]
    [InlineData("border-width: 4px; border-style: hidden", 0)]
    [InlineData("border-style: solid", 3)]
    [InlineData("border-style: solid; border-width: 2px", 2)]
    [InlineData("border-style: solid; border-width: 6px", 6)]
    [InlineData("border-width: thick; border-style: solid", 5)]
    [InlineData("border: 4px solid; border: initial", 0)]
    public void ABorderIsAsWideAsInABrowser(string declarations, int border)
    {
        using var rig = new ScriptedRig();

        UiElement document = Load(rig, "#a { box-sizing: content-box; width: 40px; height: 10px; " + declarations + " }", "<div id=a></div>");

        Close(40 + (2 * border), Width(document, "a"));
        Close(10 + (2 * border), Height(document, "a"));
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void ABorderOfOneSideAndAStyleThatIsDrawnSolid()
    {
        using var rig = new ScriptedRig();

        UiElement document = Load(rig, "div { box-sizing: content-box; width: 40px; height: 10px } #a { border-left: 2px dashed blue } #b { border-top: solid }",
            "<div id=a></div><div id=b></div>");

        Close(42, Width(document, "a"));
        Close(10, Height(document, "a"));
        Close(40, Width(document, "b"));
        Close(13, Height(document, "b"));
        Assert.Contains("dashed", Assert.Single(rig.Problems));
    }

    [Fact]
    public void ShorthandsWithVarAreTakenApartAfterTheSubstitution()
    {
        using var rig = new ScriptedRig();

        UiElement document = Load(rig, """
            :root { --w: 2px; --line: 4px solid red; --font: 20px/30px Inter }
            div { box-sizing: content-box; width: 40px; height: 10px }
            #a { border: var(--w) solid var(--c, blue) } #b { border: var(--line) } #c { background: var(--c, red); border-left: var(--line) }
            #d { height: auto; font: var(--font) }
            #e { border: var(--line) !important } #f { border-style: var(--s, solid) }
            """, "<div id=a></div><div id=b></div><div id=c></div><div id=d>x</div><div id=e style=\"border: 1px solid\"></div><div id=f></div>");

        Close(44, Width(document, "a"));
        Close(48, Width(document, "b"));
        Close(44, Width(document, "c"));
        Close(30, Height(document, "d"));
        Close(48, Width(document, "e"));
        Close(46, Width(document, "f"));
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void ACloneKeepsWhatIsImportant()
    {
        using var rig = new ScriptedRig();

        UiElement document = Load(rig, "#p div { width: 10px; height: 5px }", "<div id=p><div id=a style=\"width: 30px !important\"></div></div>");

        Assert.Contains("width: 30px !important", document.ById("p")!.InnerHtml);
    }

    [Fact]
    public void AnOutlineIsNamedAsNotSupported()
    {
        using var rig = new ScriptedRig();

        Load(rig, "#a { outline: none } #b { outline: 1px solid red }", "<div id=a></div>");

        Assert.Contains("outline", Assert.Single(rig.Problems));
    }

    [Theory]
    [InlineData("width: calc(10px + 20px)", 30)]
    [InlineData("width: calc(1in - 6px)", 90)]
    [InlineData("width: 2.54cm", 96)]
    [InlineData("width: 25.4mm", 96)]
    [InlineData("width: 101.6q", 96)]
    [InlineData("width: calc(72pt + 6pc)", 192)]
    [InlineData("width: min(50px, 30px, 40px)", 30)]
    [InlineData("width: max(50px, 30px)", 50)]
    [InlineData("width: clamp(10px, 100px, 60px)", 60)]
    [InlineData("width: calc(2 * (3px + 4px))", 14)]
    [InlineData("width: calc(min(10px, 20px) * 3 - 8px / 2)", 26)]
    [InlineData("width: calc(2em + 1em)", 48)]
    [InlineData("width: calc(10% + 15%)", 50)]
    [InlineData("--n: 5px; width: calc(var(--n) * 4)", 20)]
    [InlineData("--n: calc(1px + 2px); width: var(--n)", 3)]
    public void SumsOfOneUnitAreWorkedOut(string declarations, int width)
    {
        using var rig = new ScriptedRig();

        UiElement document = Load(rig, "#a { height: 10px; " + declarations + " }", "<div id=a></div>");

        Close(width, Width(document, "a"));
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void ASumThatMixesUnitsIsNamedAndOnlyThatDeclarationIsLost()
    {
        using var rig = new ScriptedRig();

        // width now supports mixed % and length math; border-left-width only accepts lengths and must reject mixed units with one warning.
        UiElement document = Load(rig, "#a { box-sizing: content-box; width: 70px; border-left: 4px solid red; border-left-width: calc(100% - 10px); height: 12px }", "<div id=a></div>");

        Close(74, Width(document, "a"));
        Close(12, Height(document, "a"));
        Assert.Contains("mixes units", Assert.Single(rig.Problems));
    }

    [Fact]
    public void ImportantWinsAsInABrowser()
    {
        using var rig = new ScriptedRig();

        UiElement document = Load(rig, """
            div { height: 5px }
            #a { width: 10px !important } #a.big { width: 50px }
            #b { width: 10px !important }
            #c { width: 10px }
            #d { --w: 30px ! IMPORTANT; width: var(--w) }
            #e { padding: 0 !important; box-sizing: content-box; width: 10px }
            #f { width: 11px !important; width: 99px }
            .g { width: 12px !important } #g { width: 99px }
            """,
            """
            <div id=a class=big style="width: 80px"></div><div id=b style="width: 70px !important"></div><div id=c></div>
            <div id=d style="--w: 60px"></div><div id=e style="padding: 8px"></div><div id=f></div><div id=g class=g></div>
            """);

        Close(10, Width(document, "a"));
        Close(70, Width(document, "b"));
        Close(30, Width(document, "d"));
        Close(10, Width(document, "e"));
        Close(11, Width(document, "f"));
        Close(12, Width(document, "g"));

        // A script sets the element's own style.
        Assert.True(document.ById("a")!.SetProperty("width", "90px"));
        Assert.True(document.ById("c")!.SetProperty("width", "90px"));
        rig.Frame();
        Close(10, Width(document, "a"));
        Close(90, Width(document, "c"));
        Assert.True(document.ById("a")!.SetProperty("width", "91px !important"));
        rig.Frame();
        Close(91, Width(document, "a"));
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void InheritInitialAndUnset()
    {
        using var rig = new ScriptedRig();

        UiElement document = Load(rig, """
            div { height: 5px } #p { width: 100px; height: auto; --x: 1px }
            #a, #b, #c { width: 10px } #a { width: inherit } #b { width: initial } #c { width: unset }
            """, "<div id=p><div id=a></div><div id=b></div><div id=c></div></div>");

        Close(100, Width(document, "a"));
        Close(100, Width(document, "b"));
        Close(100, Width(document, "c"));

        // What inherits follows the parent when it changes.
        document.ById("p")!.SetProperty("width", "60px");
        rig.Frame();
        Close(60, Width(document, "a"));
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void HtmlAndRootNameTheRootAndRemFollowsThem()
    {
        using var rig = new ScriptedRig();

        UiElement document = Load(rig, """
            :root { --w: 44px; --x: 7px } html { font-size: 10px; --x: 3px }
            body { font-size: 20px }
            div { height: 5px }
            #a { width: var(--w) } #b { width: 2rem } #c { width: 2em } #d { width: var(--x) }
            """, "<div id=a></div><div id=b></div><div id=c></div><div id=d></div>");

        Close(44, Width(document, "a"));
        Close(20, Width(document, "b"));
        Close(40, Width(document, "c"));
        Close(7, Width(document, "d")); // :root is more specific than html
        Assert.Empty(rig.Problems);
    }

    [Theory]
    [InlineData("", 32)]
    [InlineData("body { font-size: 20px }", 32)]
    [InlineData("html { font-size: 62.5% }", 20)]
    [InlineData(":root { font-size: 1.5em }", 48)]
    [InlineData("html { font-size: 62.5% } body { font-size: 1.6rem }", 20)]
    public void RemCountsInTheFontSizeOfTheRoot(string css, int twoRem)
    {
        using var rig = new ScriptedRig();

        UiElement document = Load(rig, css + " #a { width: 2rem; height: 5px }", "<div id=a></div>");

        Close(twoRem, Width(document, "a"));
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void APseudoElementIsNamedAsNotSupported()
    {
        using var rig = new ScriptedRig();

        Load(rig, "#a::before { content: \"x\" }", "<div id=a></div>");

        Assert.Contains(rig.Problems, problem => problem.Contains("::before", StringComparison.Ordinal));
    }

    [Fact]
    public void IsAndWhere()
    {
        using var rig = new ScriptedRig();

        UiElement document = Load(rig, """
            div { height: 5px }
            :is(#a, .b) { width: 5px }
            :where(#c) { width: 10px } div { width: 20px }
            #p :is(div.d, span) { width: 30px }
            """, "<div id=a></div><div id=b class=b></div><div id=c></div><div id=p><div id=d class=d></div></div>");

        Close(5, Width(document, "a"));
        Close(5, Width(document, "b"));
        Close(20, Width(document, "c"));
        Close(30, Width(document, "d"));
        Assert.Empty(rig.Problems);
    }

    [Theory]
    [InlineData("font: 20px/30px Inter", 30)]
    [InlineData("font: italic bold 20px/2 'Not there', \"Inter\"", 40)]
    [InlineData("font: 20px/1.5 sans-serif", 30)]
    [InlineData("font-family: Missing, monospace; font-size: 10px; line-height: 2", 20)]
    [InlineData("font-size: large; line-height: normal", 21.6f)]
    public void TheFontShorthandAndListsOfFamilies(string declarations, float height)
    {
        using var rig = new ScriptedRig();

        UiElement document = Load(rig, "#a { " + declarations + " }", "<div id=a>x</div>");

        Close(height, Height(document, "a"), 1f);
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void AFontThatIsNotLoadedIsNamedAndTheTextStays()
    {
        using var rig = new ScriptedRig();

        UiElement document = Load(rig, "#a { font: 20px/30px Nowhere }", "<div id=a>x</div>");

        Close(30, Height(document, "a"), 1f);
        Assert.Contains("nowhere", Assert.Single(rig.Problems), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void UnitsAndKeywords()
    {
        using var rig = new ScriptedRig();

        UiElement document = Load(rig, """
            div { height: 5px }
            #a { width: 10vmin } #b { width: 10vmax } #c { width: 10vw; height: 10vh }
            #p { width: 100px; text-align: end } #p span { display: inline-block; width: 20px; height: 5px }
            #i { position: absolute; inset: 5px 10px; height: auto }
            #v { visibility: collapse; width: 5px }
            #w { overflow: clip; list-style: none; user-select: none; -webkit-font-smoothing: antialiased; -moz-osx-font-smoothing: grayscale; font-weight: bolder }
            """, "<div id=a></div><div id=b></div><div id=c></div><div id=p><span id=s></span></div><div id=i></div><div id=v></div><div id=w></div>");

        Close(10, Width(document, "a"));
        Close(20, Width(document, "b"));
        Close(20, Width(document, "c"));
        Close(10, Height(document, "c"));
        Close(80, document.ById("s")!.Rect().X - document.ById("p")!.Rect().X);
        (float x, float y, float width, float height) = document.ById("i")!.Rect();
        Close(10, x);
        Close(5, y);
        Close(180, width);
        Close(90, height);
        Assert.False(document.ById("v")!.IsVisible);
        Assert.Empty(rig.Problems);
    }

    /// <summary>The width of a box that goes from 0 to 100 pixels in a second, after <paramref name="milliseconds"/>.</summary>
    private static float After(ScriptedRig rig, UiElement document, int milliseconds)
    {
        rig.Frame();
        document.ById("a")!.SetAttribute("class", "go");
        rig.Ui.Update(0f);
        for (int left = milliseconds; left > 0; left -= 50)
        {
            rig.Ui.Update(Math.Min(left, 50) / 1000f);
        }

        return Width(document, "a");
    }

    [Theory]
    [InlineData("transition: width 1s linear", 500, 50)]
    [InlineData("transition: width 1000ms", 500, 80.2f)]
    [InlineData("transition: width 1s ease", 250, 40.9f)]
    [InlineData("transition: width 1s ease-in", 500, 31.5f)]
    [InlineData("transition: width 1s ease-out", 500, 68.5f)]
    [InlineData("transition: width 1s ease-in-out", 250, 12.9f)]
    [InlineData("transition: width 1s cubic-bezier(0.42, 0, 1, 1)", 500, 31.5f)]
    [InlineData("transition: width 1s steps(4)", 600, 50)]
    [InlineData("transition: width 1s steps(4, jump-start)", 600, 75)]
    [InlineData("transition: width 1s step-start", 100, 100)]
    [InlineData("transition: all 1s linear 500ms", 1000, 50)]
    [InlineData("transition: width 1s linear-in", 500, 50)]
    [InlineData("transition-property: width; transition-duration: 1s; transition-timing-function: linear", 500, 50)]
    [InlineData("transition-duration: 1000ms; transition-timing-function: linear", 500, 50)]
    [InlineData("transition: width 4s linear; transition-duration: 1s; transition-delay: 250ms", 750, 50)]
    public void TransitionsRunOnTheCurvesOfABrowser(string declarations, int milliseconds, float width)
    {
        using var rig = new ScriptedRig();
        UiElement document = Load(rig, "#a { width: 0px; height: 10px; " + declarations + " } #a.go { width: 100px }", "<div id=a></div>");

        Close(width, After(rig, document, milliseconds), 1.5f);
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void ANegativeDelayIsNamedAsNotSupported()
    {
        using var rig = new ScriptedRig();

        Load(rig, "#a { transition: width 2s linear -1s }", "<div id=a></div>");

        Assert.Contains("negative delay", Assert.Single(rig.Problems));
    }

    [Fact]
    public void AnAnimationFromItsLongNames()
    {
        using var rig = new ScriptedRig();
        UiElement document = Load(rig, """
            @keyframes grow { from { width: 0px } to { width: 100px } }
            #a { width: 0px; height: 10px; animation-name: grow; animation-duration: 1000ms; animation-timing-function: linear; animation-iteration-count: infinite }
            #b { width: 0px; height: 10px; animation: grow 1s linear infinite }
            """, "<div id=a></div><div id=b></div>");

        rig.Ui.Update(0f);
        for (int i = 0; i < 10; i++)
        {
            rig.Ui.Update(0.05f);
        }

        Close(50, Width(document, "a"), 6f);
        Close(Width(document, "b"), Width(document, "a"), 0.6f);
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void WhatIsNotUnderstoodIsNamedWithItsFileAndLineOnce()
    {
        using var rig = new ScriptedRig();

        UiElement document = LoadLinked(rig, Encoding.UTF8.GetBytes("""
            div { height: 5px }
            .x {
              frobnicate: 3;
              width: wide;
              width: 25px
            }
            """), "<div class=x id=a></div><div class=x></div>");

        Close(25, Width(document, "a"));
        Assert.Equal(2, rig.Problems.Count);
        Assert.Contains("sheet.css:3", rig.Problems[0]);
        Assert.Contains("frobnicate: 3", rig.Problems[0]);
        Assert.Contains("sheet.css:4", rig.Problems[1]);
        Assert.Contains("width: wide", rig.Problems[1]);
    }

    [Theory]
    [InlineData("@supports (display: grid) { #a { width: 1px } .deep { } }", "@supports")]
    [InlineData("@layer base { #a { width: 1px } }", "@layer")]
    [InlineData("@container (min-width: 1px) { #a { width: 1px } }", "@container")]
    [InlineData("@import url(other.css);", "@import")]
    public void AnUnknownAtRuleIsSkippedWholeWithOneWarning(string rule, string name)
    {
        using var rig = new ScriptedRig();

        UiElement document = Load(rig, "#a { width: 30px; height: 5px } " + rule + " #b { width: 31px; height: 5px }", "<div id=a></div><div id=b></div>");

        Close(30, Width(document, "a"));
        Close(31, Width(document, "b"));
        Assert.Contains(name, Assert.Single(rig.Problems));
    }

    [Theory]
    [InlineData("(min-width: 100px)", true)]
    [InlineData("(max-width: 100px)", false)]
    [InlineData("screen and (min-width: 100px)", true)]
    [InlineData("print", false)]
    [InlineData("not print", true)]
    [InlineData("(prefers-reduced-motion: reduce)", false)]
    [InlineData("(prefers-reduced-motion: no-preference)", true)]
    [InlineData("print, (min-width: 100px)", true)]
    public void MediaQueries(string query, bool applies)
    {
        using var rig = new ScriptedRig();

        UiElement document = Load(rig, "#a { width: 30px; height: 5px } @media " + query + " { #a { width: 40px } } #b { width: 31px; height: 5px }", "<div id=a></div><div id=b></div>");

        Close(applies ? 40 : 30, Width(document, "a"));
        Close(31, Width(document, "b"));
        Assert.Empty(rig.Problems);
    }

    [Theory]
    [InlineData("\uFEFF#a { width: 30px }")]
    [InlineData("/* } */ #a { /* ; */ width: 30px /* { */ } /* never closed")]
    [InlineData("#a { width: 30px")]
    [InlineData("#a::-webkit-scrollbar { x: \";}{\" } #a { width: 30px; }")]
    [InlineData("#a { background-image: url(data:image/png;base64,AAAA==); width: 30px }")]
    public void CommentsStringsAndAMarkAtTheStart(string sheet)
    {
        using var rig = new ScriptedRig();

        UiElement document = LoadLinked(rig, Encoding.UTF8.GetBytes(sheet), "<div id=a></div>");

        Close(30, Width(document, "a"));
    }

    [Theory]
    [InlineData("color: (")]
    [InlineData("color: )")]
    [InlineData("color: \"open\n")]
    [InlineData("color: rgb(1, 2")]
    [InlineData("x { y: z }")]
    [InlineData("!!!")]
    public void ADamagedDeclarationLosesOnlyItself(string damaged)
    {
        using var rig = new ScriptedRig();

        UiElement document = LoadLinked(rig, Encoding.UTF8.GetBytes("#a { width: 30px;\n " + damaged + ";\n height: 7px }\n#b { width: 31px }"),
            "<div id=a></div><div id=b></div>");

        Close(30, Width(document, "a"));
        Close(7, Height(document, "a"));
        Close(31, Width(document, "b"));
        Assert.NotEmpty(rig.Problems);
    }

    [Theory]
    [InlineData("1e999px")]
    [InlineData("99999999999999px")]
    public void ANumberBeyondAllSizesIsHeldToTheLargest(string width)
    {
        using var rig = new ScriptedRig();

        UiElement document = Load(rig, "#a { width: " + width + "; height: 10px } #b { margin-left: -1e999px; width: 40px; height: 10px }",
            "<div id=a></div><div id=b>far away</div>");
        rig.Ui.RenderContext();

        Close(33554432, Width(document, "a"), 4);
        Close(40, Width(document, "b"));
    }

    [Theory]
    [InlineData(":is(#x, .b) { width: 5px } .b { width: 20px }", 5)]
    [InlineData(":is(#x, .b) { width: 5px } .b.b { width: 20px }", 5)]
    [InlineData("div:is(.b, .c.d) { width: 5px } div.b { width: 20px }", 5)]
    [InlineData("div:where(div) { width: 10px } * { width: 20px }", 10)]
    [InlineData("* { width: 20px } :where(:not(#x)) { width: 10px }", 10)]
    [InlineData(":not(:where(#x)) { width: 10px } div.b { width: 20px }", 20)]
    [InlineData(".b { width: 10px } :not(:where(#x)) { width: 20px }", 10)]
    [InlineData(":not(:is(#x, .y)) { width: 10px } .b.b { width: 20px }", 10)]
    [InlineData(":where(div.b) { width: 10px } * { width: 20px }", 20)]
    public void IsAndWhereCountAsInABrowser(string css, int width)
    {
        using var rig = new ScriptedRig();

        UiElement document = Load(rig, css, "<div id=a class=b></div>");

        Close(width, Width(document, "a"));
    }

    [Theory]
    [InlineData(":where(html) { --w: 33px } #a { width: var(--w) }")]
    [InlineData(":where(:root) { --w: 33px } #a { width: var(--w) }")]
    public void ARootInWhereStillNamesTheRoot(string css)
    {
        using var rig = new ScriptedRig();

        UiElement document = Load(rig, css, "<div id=a></div>");

        Close(33, Width(document, "a"));
    }

    [Theory]
    [InlineData("#a { width: 10px } #a.locked { width: 10px !important }")]
    [InlineData(":root { --w: 10px } #a { width: var(--w) } #a.locked { width: var(--w) !important }")]
    [InlineData("#a { border: 0; width: 10px } #a.locked { border: 0; width: 10px !important }")]
    public void ImportanceThatComesAndGoesChangesWhatWins(string css)
    {
        using var rig = new ScriptedRig();
        UiElement document = Load(rig, css, "<div id=a style='width: 80px'></div>");
        UiElement a = document.ById("a")!;
        Close(80, Width(document, "a"));

        a.SetAttribute("class", "locked");
        rig.Frame();
        Close(10, Width(document, "a"));

        a.SetAttribute("class", "");
        rig.Frame();
        Close(80, Width(document, "a"));
    }

    [Theory]
    [InlineData("#a { border: var(--big) !important }", "border-left: var(--small)", 4)]
    [InlineData("#a { border: var(--big) !important } #a { border-left: var(--small) }", "", 4)]
    [InlineData("#a { border-left: var(--small) !important } #a { border: var(--big) }", "", 1)]
    [InlineData("#a { border: var(--big); border-left: var(--small) }", "", 1)]
    [InlineData("#a { border-left: var(--small); border: var(--big) }", "", 4)]
    [InlineData("#a { border-left: var(--small) } div { border: var(--big) }", "", 1)]
    [InlineData("#a { border: var(--big) }", "border-left: var(--small)", 1)]
    public void OverlappingShorthandsWithVarWinAsTheCascadeSays(string css, string style, int left)
    {
        using var rig = new ScriptedRig();

        UiElement document = Load(rig, ":root { --big: 4px solid red; --small: 1px solid blue } #a { box-sizing: content-box; width: 40px; height: 10px } " + css,
            "<div id=a style='" + style + "'></div>");

        Close(40 + left + 4, Width(document, "a"));
    }

    [Theory]
    [InlineData("inherit")]
    [InlineData("unset")]
    public void InheritTakesTheComputedValue(string keyword)
    {
        using var rig = new ScriptedRig();

        UiElement document = Load(rig, "#g { font-size: 20px } #p { font-size: 150%; width: 2em } #c { font-size: " + keyword
            + "; height: 1em } #d { width: inherit; height: 1em }", "<div id=g><div id=p><div id=c></div><div id=d></div></div></div>");

        Close(30, Height(document, "c"));
        Close(60, Width(document, "d"));
    }

    [Fact]
    public void InheritFollowsTheParent()
    {
        using var rig = new ScriptedRig();
        UiElement document = Load(rig, "#p { font-size: 20px; width: 2em; line-height: 2 } #c { font-size: 10px; width: inherit; line-height: inherit }",
            "<div id=p><div id=c>x</div></div>");
        Close(40, Width(document, "c"));
        Close(20, Height(document, "c"));

        document.ById("p")!.SetProperty("font-size", "30px");
        rig.Frame();
        Close(60, Width(document, "c"));
        Close(20, Height(document, "c"));
    }

    [Theory]
    [InlineData("transition-duration: initial", 100)]
    [InlineData("transition-duration: unset", 100)]
    [InlineData("transition-property: initial", 50)]
    [InlineData("transition-timing-function: initial", 80.2f)]
    [InlineData("transition-delay: initial", 50)]
    public void InitialResetsALongNameOfATransition(string declaration, float width)
    {
        using var rig = new ScriptedRig();
        UiElement document = Load(rig, "#a { width: 0px; height: 10px; transition: width 1s linear } #a.go { width: 100px; " + declaration + " }", "<div id=a></div>");

        Close(width, After(rig, document, 500), 1.5f);
    }

    [Theory]
    [InlineData("animation-iteration-count: initial", 50, 0)]
    [InlineData("animation-duration: initial", 0, 0)]
    [InlineData("animation-name: initial", 0, 0)]
    [InlineData("animation-play-state: initial", 50, 50)]
    public void InitialResetsALongNameOfAnAnimation(string declaration, float early, float late)
    {
        using var rig = new ScriptedRig();
        UiElement document = Load(rig, "@keyframes grow { from { width: 0px } to { width: 100px } } #a { width: 0px; height: 10px; animation: grow 1s linear infinite "
            + (declaration.Contains("play", StringComparison.Ordinal) ? "" : "paused") + " } #a { animation-play-state: running } #a.go { " + declaration + " }",
            "<div id=a></div>");
        document.ById("a")!.SetAttribute("class", "go");
        rig.Ui.Update(0f);
        for (int i = 0; i < 10; i++)
        {
            rig.Ui.Update(0.05f);
        }

        Close(early, Width(document, "a"), 7);
        for (int i = 0; i < 20; i++)
        {
            rig.Ui.Update(0.05f);
        }

        Close(late, Width(document, "a"), 7);
    }

    [Theory]
    [InlineData("#a { width: var(--w) }", "inherit", 70)]
    [InlineData("#a { display: inline-block; height: 5px; width: 10px } #a { width: var(--w) }", "initial", 0)]
    [InlineData("#a { width: var(--none, inherit) }", "1px", 70)]
    public void AKeywordThatComesThroughVarMeansWhatItSays(string css, string value, int width)
    {
        using var rig = new ScriptedRig();

        UiElement document = Load(rig, "body { margin: 0; width: 200px } #p { width: 70px } :root { --w: " + value + " } " + css, "<div id=p><div id=a></div></div>");
        rig.Frame();

        Close(width, Width(document, "a"));
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void InheritUsesTheResolvedValueFromTheNearestParent()
    {
        using var rig = new ScriptedRig();

        UiElement document = Load(rig, "#gp { width: 20px } #p { width: inherit } #c { width: inherit }",
            "<div id=gp><div id=p><div id=c></div></div></div>");

        Close(20, Width(document, "c"));
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void AnEmptyCustomPropertyIsDefinedSoItsFallbackIsNotTaken()
    {
        using var rig = new ScriptedRig();

        UiElement document = Load(rig, ":root { --empty: ; } #a { width: var(--empty, 20px) }",
            "<div id=a></div>");

        Assert.NotEmpty(rig.Problems);
        Assert.NotEqual(20, Width(document, "a"));
    }

    [Fact]
    public void InvalidStylesOnManyLongElementNamesDoNotKeepLoggingUniqueSources()
    {
        using var rig = new ScriptedRig();
        UiElement document = Load(rig, "", "");
        UiElement body = document.ById("body") ?? document;

        for (int i = 0; i < 300; i++)
        {
            UiElement element = document.CreateElement(new string('x', 2048) + i.ToString(CultureInfo.InvariantCulture))!;
            element.SetAttribute("style", "bad: 1");
            Assert.True(body.Append(element));
        }

        Assert.True(rig.Problems.Count < 300);
    }

    [Fact]
    public void AStringIsNotASumOrALength()
    {
        using var rig = new ScriptedRig();

        Load(rig, ":root { --f: 4q; --g: 'calc(1px)' } #a { font-family: var(--f) } #b { font-family: var(--g) }", "<div id=a>a</div><div id=b>b</div>");

        Assert.Contains(rig.Problems, p => p.Contains("'4q' is not loaded", StringComparison.Ordinal));
        Assert.Contains(rig.Problems, p => p.Contains("calc(1px)", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("div/*c*/.b { width: 30px }")]
    [InlineData("div.b/*c*/#a { width: 30px }")]
    [InlineData("#a/*c*/:not(.z) { width: 30px }")]
    [InlineData("body /*c*/ > /**/ .b { width: 30px }")]
    [InlineData("body/**/ .b { width: 30px }")]
    [InlineData("#a { width:/**/30px/**/; border:/**/0 }")]
    [InlineData("@media screen/**/and/**/(min-width: 1px) { #a { width: 30px } }")]
    public void ACommentSeparatesNothingInASelector(string css)
    {
        using var rig = new ScriptedRig();

        UiElement document = Load(rig, css, "<div id=a class=b></div>");

        Close(30, Width(document, "a"));
        Assert.Empty(rig.Problems);
    }

    [Theory]
    [InlineData("#a { w\\69 dth: 30px }")]
    [InlineData("#a { wi\\64th: 30px }")]
    [InlineData("#a { width: 30\\70 x }")]
    [InlineData("#a { width: 30px !\\69 mportant } #a { width: 5px }")]
    [InlineData("#a { width: 30px; display: \\62 lock }")]
    [InlineData("#\\61  { width: 30px }")]
    [InlineData("#a { width: 30px; font-family: \"In\\\r\nter\" }")]
    [InlineData("#a { width: 30px; font-family: \"\\49 nter\" }")]
    [InlineData("#a {\r\n  width: 30px;\r\n  font-family: \"In\\\r\nter\";\r\n}")]
    public void EscapesAreReadAsABrowserReadsThem(string sheet)
    {
        using var rig = new ScriptedRig();

        UiElement document = LoadLinked(rig, Encoding.UTF8.GetBytes(sheet), "<div id=a>x</div>");

        Close(30, Width(document, "a"));
        Assert.Empty(rig.Problems);
    }

    [Theory]
    [InlineData("transition-duration", "1s", "transition", "width 4s linear", 50)]
    [InlineData("transition", "width 4s linear", "transition-duration", "1s", 100)]
    [InlineData("transition-timing-function", "steps(1, start)", "transition", "width 4s linear", 50)]
    public void AShorthandAScriptSetsResetsItsLongNames(string first, string firstValue, string second, string secondValue, float width)
    {
        using var rig = new ScriptedRig();
        UiElement document = Load(rig, "#a { width: 0px; height: 10px } #a.go { width: 100px }", "<div id=a></div>");
        UiElement a = document.ById("a")!;
        Assert.True(a.SetProperty(first, firstValue));
        Assert.True(a.SetProperty(second, secondValue));

        Close(width, After(rig, document, 2000), 1.5f);
    }

    [Fact]
    public void AStyleAttributeWrittenOutCanBeReadAgain()
    {
        using var rig = new ScriptedRig();
        UiElement document = Load(rig, "", "<div id=p><div id=a></div></div><div id=q></div>");
        document.ById("a")!.SetProperty("transition", "width 4s linear");
        document.ById("a")!.SetProperty("background", "red");

        document.ById("q")!.InnerHtml = document.ById("p")!.InnerHtml;
        rig.Frame();

        Assert.Empty(rig.Problems);
    }

    [Theory]
    [InlineData("transition: all 1s linear, width 2s linear", 1000, 50)]
    [InlineData("transition: width 1s linear, width 2s linear", 1000, 50)]
    [InlineData("transition: width 2s linear, all 1s linear", 500, 50)]
    [InlineData("transition: all 1s linear, width 0s", 100, 100)]
    [InlineData("transition-property: all, width; transition-duration: 1s, 2s; transition-timing-function: linear", 1000, 50)]
    [InlineData("transition-property: width, width; transition-duration: 1s, 2s; transition-timing-function: linear", 1000, 50)]
    public void TheLaterTransitionOfAListWins(string declarations, int milliseconds, float width)
    {
        using var rig = new ScriptedRig();
        UiElement document = Load(rig, "#a { width: 0px; height: 10px; " + declarations + " } #a.go { width: 100px }", "<div id=a></div>");

        Close(width, After(rig, document, milliseconds), 1.5f);
    }

    [Theory]
    [InlineData("transition: width -1s linear")]
    [InlineData("transition-duration: -1s")]
    public void ANegativeDurationIsNotADeclaration(string declaration)
    {
        using var rig = new ScriptedRig();
        UiElement document = Load(rig, "#a { width: 0px; height: 10px; transition: width 2s linear; " + declaration + " } #a.go { width: 100px }", "<div id=a></div>");

        Close(50, After(rig, document, 1000), 1.5f);
        Assert.Contains("-1s", Assert.Single(rig.Problems));
    }

    [Theory]
    [InlineData("animation: grow -1s linear")]
    [InlineData("animation-duration: -1s")]
    public void AnAnimationWithANegativeDurationIsNotADeclaration(string declaration)
    {
        using var rig = new ScriptedRig();

        Load(rig, "@keyframes grow { to { width: 100px } } #a { " + declaration + " }", "<div id=a></div>");

        Assert.Contains("-1s", Assert.Single(rig.Problems));
    }

    [Fact]
    public void ASheetMadeToExhaustTheParserDoesNot()
    {
        using var rig = new ScriptedRig();
        var sheet = new StringBuilder();
        sheet.Append("#a { width: 30px }\n:root { --a: 1px }\n");
        for (int i = 1; i < 30; i++)
        {
            sheet.Append(CultureInfo.InvariantCulture, $":root {{ --a{i}: var(--a{i - 1}) var(--a{i - 1}) }}\n");
        }

        sheet.Append(CultureInfo.InvariantCulture, $"#b {{ width: var(--a29) }}\n#c {{ width: {new string('(', 100_000)} }}\n");
        sheet.Append(CultureInfo.InvariantCulture, $"{string.Concat(Enumerable.Repeat("@media screen {", 20_000))}\n");

        UiElement document = LoadLinked(rig, Encoding.UTF8.GetBytes(sheet.ToString()), "<div id=a></div><div id=b></div><div id=c></div>");

        Close(30, Width(document, "a"));
    }

    [Fact]
    public void TheSelectorLimitStopsTheRestOfTheSheet()
    {
        using var rig = new ScriptedRig();
        string selectors = string.Join(',', Enumerable.Range(0, 8_191).Select(i => ".s" + i.ToString(CultureInfo.InvariantCulture))) + ", #a";
        UiElement document = Load(rig, "#a { display: inline-block; width: 10px } " + selectors + " { width: 30px }", "<div id=a></div>");

        Close(10, Width(document, "a"));
    }

    [Fact]
    public void WarningsFromOneSheetAreBoundedAndDoNotSilenceAnother()
    {
        using var rig = new ScriptedRig();
        var css = new StringBuilder();
        css.Append("#a { transition-property: ").Append(new string('x', 60_000)).Append(';');
        for (int i = 0; i < 4_100; i++)
        {
            css.Append("unknown-").Append(i.ToString(CultureInfo.InvariantCulture)).Append(": 1;");
        }
        css.Append('}');

        UiElement first = Load(rig, css.ToString(), "<div id=a></div>");
        Assert.All(rig.Problems, problem => Assert.True(problem.Length < 500));

        rig.Rig.Write("ui/second.html", "<!DOCTYPE html><style>#b { outline: 1px solid red }</style><div id=b></div>");
        UiElement? second = rig.Ui.LoadDocument("res://ui/second.html");
        Assert.NotNull(second);
        second.Show();
        rig.Frame();

        Assert.Contains(rig.Problems, problem => problem.Contains("outline", StringComparison.Ordinal));
    }
}
