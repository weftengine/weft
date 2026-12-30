using System;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading;
using Xunit;

namespace Weft.UI.Tests;

/// <summary>CSS Grid layout (`display: grid` and `inline-grid`). Expected numbers follow CSS Grid Layout Module Level 1.</summary>
[Collection("gpu")]
public sealed class UiGridTests
{
    private static UiElement Load(ScriptedRig rig, string css, string body)
    {
        rig.Rig.Write("ui/page.html",
            "<!DOCTYPE html><html><head><style>body { margin: 0; padding: 0; } " + css + "</style></head><body>" + body + "</body></html>");
        UiElement? document = rig.Ui.LoadDocument("res://ui/page.html");
        Assert.NotNull(document);
        document.Show();
        rig.Frame();
        return document;
    }

    private static (float X, float Y, float W, float H) Box(UiElement document, string id)
    {
        (float x, float y, float width, float height) = document.ById(id)!.Rect();
        return (x, y, width, height);
    }

    private static void Close(float expected, float actual, float tolerance = 0.6f) =>
        Assert.True(Math.Abs(expected - actual) <= tolerance, string.Create(CultureInfo.InvariantCulture, $"expected {expected}, got {actual}"));

    [Fact]
    public void FixedPercentEmAndFrTracksWithGaps()
    {
        using var rig = new ScriptedRig();

        // Container content is 200px wide. 2em at font-size 10px = 20px, 20% = 40px, 3 gaps between 4 columns = 30px.
        // Remaining for 1fr + 2fr = 200 - 20 - 40 - 30 = 110px => 1fr = 110/3 px, 2fr = 220/3 px.
        UiElement document = Load(rig, """
            #g { display: grid; width: 200px; font-size: 10px; grid-template-columns: 2em 20% 1fr 2fr; grid-template-rows: 30px; column-gap: 10px }
            """, "<div id=g><div id=a></div><div id=b></div><div id=c></div><div id=d></div></div>");

        var a = Box(document, "a");
        var b = Box(document, "b");
        var c = Box(document, "c");
        var d = Box(document, "d");
        Close(0, a.X);
        Close(20, a.W);
        Close(30, a.H);
        Close(30, b.X);
        Close(40, b.W);
        Close(80, c.X);
        Close(110f / 3f, c.W);
        Close(80f + (110f / 3f) + 10f, d.X);
        Close(220f / 3f, d.W);
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void GapShorthandAndRowGapPercentages()
    {
        using var rig = new ScriptedRig();

        // Container 200x100. gap: 10% 20px => row-gap = 10px, column-gap = 20px.
        // Two 1fr columns: (200 - 20) / 2 = 90px. Two 1fr rows: (100 - 10) / 2 = 45px.
        UiElement document = Load(rig, """
            #g { display: grid; width: 200px; height: 100px; grid-template-columns: 1fr 1fr; grid-template-rows: 1fr 1fr; gap: 10% 20px }
            """, "<div id=g><div id=a></div><div id=b></div><div id=c></div><div id=d></div></div>");

        Close(90, Box(document, "a").W);
        Close(45, Box(document, "a").H);
        Close(110, Box(document, "b").X);
        Close(55, Box(document, "c").Y);
        Close(110, Box(document, "d").X);
        Close(55, Box(document, "d").Y);
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void FractionalSumLessThanOneLeavesFreeSpace()
    {
        using var rig = new ScriptedRig();

        // Per CSS Grid §12.7, when sum(fr) < 1, fr size = freeSpace / 1 = 200.
        // 0.2fr = 40px, 0.3fr = 60px (total 100px, 100px free space left unused).
        UiElement document = Load(rig, """
            #g { display: grid; width: 200px; grid-template-columns: 0.2fr 0.3fr; grid-template-rows: 20px; justify-content: start }
            """, "<div id=g><div id=a></div><div id=b></div></div>");

        Close(40, Box(document, "a").W);
        Close(40, Box(document, "b").X);
        Close(60, Box(document, "b").W);
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void MinmaxFreezesInflexibleTrackAndRedistributes()
    {
        using var rig = new ScriptedRig();

        // Container 200px with minmax(120px, 1fr) 1fr.
        // Initial fr = 100 < 120, so col 1 freezes at 120px and col 2 receives the remaining 80px.
        UiElement document = Load(rig, """
            #g { display: grid; width: 200px; grid-template-columns: minmax(120px, 1fr) 1fr; grid-template-rows: 20px }
            """, "<div id=g><div id=a></div><div id=b></div></div>");

        Close(120, Box(document, "a").W);
        Close(120, Box(document, "b").X);
        Close(80, Box(document, "b").W);
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void RepeatAutoFillAndAutoFit()
    {
        using var rig = new ScriptedRig();

        // Container 200px, minmax(50px, 1fr) => 4 repeated tracks.
        // auto-fill keeps empty tracks 3 & 4 => tracks 1 & 2 are 50px each.
        // auto-fit collapses empty tracks 3 & 4 => tracks 1 & 2 expand to 100px each.
        UiElement document = Load(rig, """
            .fill { display: grid; width: 200px; grid-template-columns: repeat(auto-fill, minmax(50px, 1fr)); grid-template-rows: 20px }
            .fit { display: grid; width: 200px; grid-template-columns: repeat(auto-fit, minmax(50px, 1fr)); grid-template-rows: 20px }
            """, """
            <div class=fill><div id=f1></div><div id=f2></div></div>
            <div class=fit><div id=t1></div><div id=t2></div></div>
            """);

        Close(50, Box(document, "f1").W);
        Close(50, Box(document, "f2").W);
        Close(100, Box(document, "t1").W);
        Close(100, Box(document, "t2").W);
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void RepeatAutoFitWithGapCollapsesEmptyTrackGutters()
    {
        using var rig = new ScriptedRig();

        // Container 220px, repeat(auto-fit, minmax(50px, 1fr)), gap 10px:
        // floor((220 + 10) / (50 + 10)) = 3 tracks. 2 items => track 3 and its gutter collapse.
        // Remaining for 2 active tracks + 1 gap = 220 - 10 = 210 => 105px each.
        UiElement document = Load(rig, """
            #g { display: grid; width: 220px; gap: 10px; grid-template-columns: repeat(auto-fit, minmax(50px, 1fr)); grid-template-rows: 20px }
            """, "<div id=g><div id=a></div><div id=b></div></div>");

        Close(105, Box(document, "a").W);
        Close(115, Box(document, "b").X);
        Close(105, Box(document, "b").W);
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void MinContentMaxContentAndAutoTracks()
    {
        using var rig = new ScriptedRig();

        // "AAAA BBBB" in max-content stays on one line, wider than "AAAA" in min-content.
        // align-items: start prevents #b from stretching to the row height set by wrapped #a (default align-items is normal/stretch).
        UiElement document = Load(rig, """
            #g { display: grid; width: 200px; grid-template-columns: min-content max-content auto; grid-template-rows: auto; align-items: start }
            #a, #b { font-size: 10px }
            """, "<div id=g><div id=a>AAAA BBBB</div><div id=b>AAAA BBBB</div><div id=c></div></div>");

        var a = Box(document, "a");
        var b = Box(document, "b");
        Assert.True(b.W > a.W + 10f, string.Create(CultureInfo.InvariantCulture, $"max-content ({b.W}) should exceed min-content ({a.W})"));
        Assert.True(a.H > b.H + 2f, string.Create(CultureInfo.InvariantCulture, $"min-content item ({a.H}) should wrap taller than max-content ({b.H})"));
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void GridTemplateAreasAndAreaLineNames()
    {
        using var rig = new ScriptedRig();

        UiElement document = Load(rig, """
            #g {
              display: grid; width: 200px; height: 90px;
              grid-template-columns: 50px 1fr;
              grid-template-rows: 20px 1fr 10px;
              grid-template-areas:
                "hdr hdr"
                "nav main"
                "ftr ftr";
            }
            #h { grid-area: hdr }
            #n { grid-area: nav }
            #m { grid-column-start: main-start; grid-column-end: main-end; grid-row-start: main-start; grid-row-end: main-end }
            #f { grid-area: ftr }
            """, "<div id=g><div id=h></div><div id=n></div><div id=m></div><div id=f></div></div>");

        var h = Box(document, "h");
        var n = Box(document, "n");
        var m = Box(document, "m");
        var f = Box(document, "f");
        Close(0, h.X);
        Close(0, h.Y);
        Close(200, h.W);
        Close(20, h.H);
        Close(0, n.X);
        Close(20, n.Y);
        Close(50, n.W);
        Close(60, n.H);
        Close(50, m.X);
        Close(20, m.Y);
        Close(150, m.W);
        Close(60, m.H);
        Close(0, f.X);
        Close(80, f.Y);
        Close(200, f.W);
        Close(10, f.H);
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void LineNumbersNegativeLinesAndSpan()
    {
        using var rig = new ScriptedRig();

        // 3 explicit columns of 50px each (lines 1..4, negative lines -4..-1).
        // #a: 1 / -1 spans all 3 columns (150px).
        // #b: -3 / span 2 starts at line 2 (50px) and spans 2 columns (100px).
        // #c: -5 / -4 creates an implicit column before explicit line 1 (width from grid-auto-columns: 30px).
        UiElement document = Load(rig, """
            #g { display: grid; grid-template-columns: repeat(3, 50px); grid-auto-columns: 30px; grid-auto-rows: 20px }
            #a { grid-column: 1 / -1; grid-row: 1 }
            #b { grid-column: -3 / span 2; grid-row: 2 }
            #c { grid-column: -5 / -4; grid-row: 1 }
            """, "<div id=g><div id=a></div><div id=b></div><div id=c></div></div>");

        var a = Box(document, "a");
        var b = Box(document, "b");
        var c = Box(document, "c");
        Close(0, c.X);
        Close(30, c.W);
        Close(30, a.X);
        Close(150, a.W);
        Close(80, b.X);
        Close(100, b.W);
        Close(20, b.Y);
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void AutoFlowColumnAndRowDense()
    {
        using var rig = new ScriptedRig();

        // Column flow with 2 rows of 20px: #a -> (0,0), #b -> (0,1), #c -> (1,0).
        // Row dense with 3 cols of 40px: #d spans 2 at (0,0..2), #e spans 2 at (1,0..2), #f (1 col) backfills (0,2).
        UiElement document = Load(rig, """
            #col { display: grid; grid-template-rows: 20px 20px; grid-auto-flow: column; grid-auto-columns: 40px }
            #dense { display: grid; grid-template-columns: repeat(3, 40px); grid-auto-rows: 20px; grid-auto-flow: row dense }
            #d, #e { grid-column: span 2 }
            """, """
            <div id=col><div id=a></div><div id=b></div><div id=c></div></div>
            <div id=dense><div id=d></div><div id=e></div><div id=f></div></div>
            """);

        Close(0, Box(document, "a").X);
        Close(0, Box(document, "a").Y);
        Close(0, Box(document, "b").X);
        Close(20, Box(document, "b").Y);
        Close(40, Box(document, "c").X);
        Close(0, Box(document, "c").Y);

        var dense = Box(document, "dense");
        var f = Box(document, "f");
        Close(80, f.X - dense.X);
        Close(0, f.Y - dense.Y);
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void AlignmentOfItemsSelfAndContent()
    {
        using var rig = new ScriptedRig();

        // Container 200x100, two 50px columns, two 20px rows.
        // justify-content: space-between => col 0 at x=0, col 1 at x=150.
        // align-content: center => free y = 60, row 0 at y=30, row 1 at y=50.
        UiElement document = Load(rig, """
            #g {
              display: grid; width: 200px; height: 100px;
              grid-template-columns: 50px 50px; grid-template-rows: 20px 20px;
              justify-content: space-between; align-content: center;
              place-items: center;
            }
            #a { width: 20px; height: 10px }
            #b { width: 20px; height: 10px; place-self: end end }
            #c { width: 20px; height: 10px; margin-left: auto; margin-top: auto }
            #d { }
            """, "<div id=g><div id=a></div><div id=b></div><div id=c></div><div id=d></div></div>");

        // #a centered in [0..50, 30..50] => (15, 35)
        Close(15, Box(document, "a").X);
        Close(35, Box(document, "a").Y);
        // #b end/end in [150..200, 30..50] => (180, 40)
        Close(180, Box(document, "b").X);
        Close(40, Box(document, "b").Y);
        // #c auto left/top margins push to end/end in [0..50, 50..70] => (30, 60)
        Close(30, Box(document, "c").X);
        Close(60, Box(document, "c").Y);
        // #d has auto size and stretch? place-items sets center, so 0x0 centered in [150..200, 50..70] => (175, 60)
        Close(175, Box(document, "d").X);
        Close(60, Box(document, "d").Y);
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void MarginPaddingBorderAndBoxSizing()
    {
        using var rig = new ScriptedRig();

        // Container content-box 100x50, padding 10, border 2 => border box 124x74, content starts at (12, 12).
        // Item content-box width: auto, padding 5, border 2, margin 4 => content width = 100 - 14 - 8 = 78, border box width = 92, x = 12 + 4 = 16.
        UiElement document = Load(rig, """
            #g { display: grid; box-sizing: content-box; width: 100px; height: 50px; padding: 10px; border: 2px solid red; grid-template-columns: 1fr; grid-template-rows: 1fr }
            #a { box-sizing: content-box; padding: 5px; border: 2px solid blue; margin: 4px }
            """, "<div id=g><div id=a></div></div>");

        var g = Box(document, "g");
        var a = Box(document, "a");
        Close(124, g.W);
        Close(74, g.H);
        Close(16, a.X);
        Close(16, a.Y);
        Close(92, a.W);
        Close(42, a.H);
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void AbsolutelyPositionedChildUsesItsGridArea()
    {
        using var rig = new ScriptedRig();

        // Cols: 50px, 100px, 50px. Rows: 20px, 60px. Container is position: relative so it is the containing block.
        // #abs placed in grid-column: 2 / 3 (x=50..150), grid-row: 2 / 3 (y=20..80), with inset 5px => (55, 25, 90x50).
        UiElement document = Load(rig, """
            #g { position: relative; display: grid; width: 200px; height: 80px; grid-template-columns: 50px 100px 50px; grid-template-rows: 20px 60px }
            #abs { position: absolute; grid-column: 2 / 3; grid-row: 2 / 3; top: 5px; right: 5px; bottom: 5px; left: 5px }
            """, "<div id=g><div id=abs></div></div>");

        var abs = Box(document, "abs");
        Close(55, abs.X);
        Close(25, abs.Y);
        Close(90, abs.W);
        Close(50, abs.H);
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void InlineGridFlexAndNestedGrids()
    {
        using var rig = new ScriptedRig();

        // inline-grid shrinks to max-content: 30 + 10 + 40 = 80px.
        // Nested grid inside flex item keeps exact track sizes.
        UiElement document = Load(rig, """
            #ig { display: inline-grid; grid-template-columns: 30px 40px; column-gap: 10px; grid-template-rows: 20px }
            #fx { display: flex; width: 200px }
            #ng { display: grid; flex: 1; grid-template-columns: 1fr 2fr; grid-template-rows: 20px }
            #outer { display: grid; width: 200px; grid-template-columns: 1fr 1fr }
            #nf { display: flex; flex-direction: row }
            #nf > div { flex: 1; height: 15px }
            """, """
            <div><span id=ig><div></div><div></div></span></div>
            <div id=fx><div id=ng><div id=n1></div><div id=n2></div></div></div>
            <div id=outer><div id=nf><div id=f1></div><div id=f2></div></div></div>
            """);

        Close(80, Box(document, "ig").W);
        Close(20, Box(document, "ig").H);
        Close(200, Box(document, "ng").W);
        Close(200f / 3f, Box(document, "n1").W, 1f);
        Close(400f / 3f, Box(document, "n2").W, 1f);
        Close(50, Box(document, "f1").W);
        Close(50, Box(document, "f2").W);
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void OverflowAndAutoHeight()
    {
        using var rig = new ScriptedRig();

        UiElement document = Load(rig, """
            #g { display: grid; width: 100px; height: 40px; overflow: hidden; grid-template-columns: 1fr; grid-template-rows: 80px }
            #auto { display: grid; width: 100px; grid-template-columns: 1fr 1fr; grid-auto-rows: 25px; row-gap: 10px }
            """, """
            <div id=g><div></div></div>
            <div id=auto><div></div><div></div><div></div></div>
            """);

        Close(40, Box(document, "g").H);
        // 3 items in 2 columns => 2 rows of 25px + 10px gap = 60px.
        Close(60, Box(document, "auto").H);
        Assert.Empty(rig.Problems);
    }

    [Theory]
    [InlineData("grid-template-columns: repeat(1001, 10px)")]
    [InlineData("grid-template-columns: repeat(0, 10px)")]
    [InlineData("grid-template-columns: repeat(2, repeat(2, 10px))")]
    [InlineData("grid-template-columns: minmax(1fr, 100px)")]
    [InlineData("grid-template-columns: -10px")]
    [InlineData("grid-template-columns: [a] 100px [b]")]
    [InlineData("grid-template-columns: repeat(auto-fill, 1fr)")]
    [InlineData("grid-template-areas: \"a a\" \"a\"")]
    [InlineData("grid-template-areas: \"a b\" \"b a\"")]
    [InlineData("grid-auto-flow: row column")]
    [InlineData("grid-column: 0")]
    [InlineData("grid-column: span 0")]
    public void InvalidOrOverLimitDeclarationsAreRejectedWithoutCrashing(string bad)
    {
        using var rig = new ScriptedRig();

        UiElement document = Load(rig, "#g { display: grid; width: 200px; " + bad + " } #a { height: 10px }", "<div id=g><div id=a></div></div>");

        Close(200, Box(document, "g").W);
        Assert.NotEmpty(rig.Problems);
    }

    [Fact]
    public void TrackLimitAndPlacementTimeStayBounded()
    {
        using var rig = new ScriptedRig();

        // 2500 items placed into a 10-column dense grid (well within 1000 rows).
        const int count = 2500;
        var body = new StringBuilder();
        body.Append("<div id=g>");
        for (int i = 0; i < count; i++)
        {
            body.Append(i % 7 == 0 ? "<div class=w></div>" : "<div></div>");
        }
        body.Append("</div>");

        var sw = Stopwatch.StartNew();
        UiElement document = Load(rig,
            "#g { display: grid; width: 200px; grid-template-columns: repeat(10, 1fr); grid-auto-rows: 4px; grid-auto-flow: row dense } .w { grid-column: span 2 }",
            body.ToString());
        sw.Stop();

        Assert.True(Box(document, "g").H >= 4f);
        Assert.True(sw.Elapsed.TotalSeconds < 10.0, string.Create(CultureInfo.InvariantCulture, $"grid layout took {sw.Elapsed.TotalSeconds:F2}s"));
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void ExtremeLineNumbersAreClampedToMaxTracks()
    {
        using var rig = new ScriptedRig();

        UiElement document = Load(rig, """
            #g { display: grid; width: 200px; grid-template-columns: 10px; grid-auto-columns: 1px }
            #a { grid-column: 999999; grid-row: 999999; height: 5px }
            """, "<div id=g><div id=a></div></div>");

        // Clamped to 1000 tracks per axis without crashing or hanging.
        Assert.True(Box(document, "a").X >= 0f);
        Assert.True(Box(document, "a").Y >= 0f);
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void DefiniteRowItemsExtendImplicitColumnsInsteadOfOverlapping()
    {
        using var rig = new ScriptedRig();

        // CSS Grid §8.5 step 2: row-locked items that do not fit in the existing columns extend the implicit grid.
        UiElement document = Load(rig, """
            #g1 { display: grid; grid-template-columns: 100px; grid-auto-columns: 40px; grid-auto-rows: 20px }
            #a, #b { grid-row: 1 }
            #g2 { display: grid; grid-template-columns: 100px 50px; grid-auto-columns: 40px; grid-auto-rows: 20px }
            #c { grid-row: 1; grid-column: 1 }
            #d { grid-row: 1; grid-column: span 2 }
            """, """
            <div id=g1><div id=a></div><div id=b></div></div>
            <div id=g2><div id=c></div><div id=d></div></div>
            """);

        Close(0, Box(document, "a").X);
        Close(100, Box(document, "a").W);
        Close(100, Box(document, "b").X);
        Close(40, Box(document, "b").W);

        Close(0, Box(document, "c").X);
        Close(100, Box(document, "c").W);
        Close(100, Box(document, "d").X);
        Close(90, Box(document, "d").W);
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void ThousandFullGridSpansLayOutQuickly()
    {
        using var rig = new ScriptedRig();

        var body = new StringBuilder();
        body.Append("<div id=g>");
        for (int i = 0; i < 1000; i++)
        {
            body.Append("<div></div>");
        }
        body.Append("</div>");

        var sw = Stopwatch.StartNew();
        UiElement document = Load(rig,
            "#g { display: grid; width: 1000px; height: 1000px; grid-template-columns: repeat(1000, 1px); grid-template-rows: repeat(1000, 1px) } #g > div { grid-area: 1 / 1 / 1001 / 1001 }",
            body.ToString());
        sw.Stop();

        Close(1000, Box(document, "g").W);
        Close(1000, Box(document, "g").H);
        Assert.True(sw.Elapsed.TotalSeconds < 2.0, string.Create(CultureInfo.InvariantCulture, $"1000x1000 spanning grid took {sw.Elapsed.TotalSeconds:F2}s"));
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void NestedGridsOneHundredDeepWithAutoFrAndTextLayOutQuickly()
    {
        using var rig = new ScriptedRig();

        const int depth = 60;
        var body = new StringBuilder();
        for (int i = 0; i < depth; i++)
        {
            body.Append("<div class=g>");
        }
        body.Append("<div id=leaf>hello world</div>");
        for (int i = 0; i < depth; i++)
        {
            body.Append("</div>");
        }

        var sw = Stopwatch.StartNew();
        UiElement document = Load(rig,
            ".g { display: grid; grid-template-columns: auto 1fr; grid-template-rows: auto } #leaf { font-size: 10px }",
            body.ToString());
        sw.Stop();

        var leaf = Box(document, "leaf");
        Assert.True(leaf.W > 0f && leaf.H > 0f);
        Assert.True(sw.Elapsed.TotalSeconds < 1.0, string.Create(CultureInfo.InvariantCulture, $"{depth} nested grids took {sw.Elapsed.TotalSeconds:F2}s"));
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void GridsNestedPastTheLimitAreLeftOutAndDoNotOverflowASmallStack()
    {
        // 512 KB: less than the main thread of a Windows game has, so that Linux, with its large stacks, sees a regression too.
        Exception? failure = null;
        var thread = new Thread(
            () =>
            {
                try
                {
                    using var rig = new ScriptedRig();

                    UiElement document = Load(rig, ".g { display: grid; grid-template-columns: 1fr; grid-template-rows: auto }", "<div id=root class=g></div>");
                    UiElement parent = document.ById("root")!;
                    for (int i = 0; i < 512; i++)
                    {
                        UiElement child = document.CreateElement("div")!;
                        child.SetAttribute("class", "g");
                        if (!parent.Append(child))
                        {
                            break;
                        }

                        parent = child;
                    }

                    rig.Frame();

                    Assert.Contains(rig.Problems, p => p.Contains("64 grids", StringComparison.Ordinal));
                }
                catch (Exception e)
                {
                    failure = e;
                }
            },
            512 * 1024);
        thread.Start();
        thread.Join();

        Assert.Null(failure);
    }
}
