using System;
using System.Globalization;
using System.Linq;
using Xunit;

namespace Weft.UI.Tests;

/// <summary>Tests for calc(), min(), max(), and clamp() mixing percentages with lengths at layout time. Expected numbers follow CSS Values 4 and CSS Box/Flex/Table layout specs.</summary>
[Collection("gpu")]
public sealed class UiCssCalcTests
{
    private static UiElement Load(ScriptedRig rig, string css, string body)
    {
        rig.Rig.Write("ui/page.html", "<!DOCTYPE html><html><head><style>body { margin: 0 } " + css + "</style></head><body>" + body + "</body></html>");
        UiElement? document = rig.Ui.LoadDocument("res://ui/page.html");
        Assert.NotNull(document);
        document.Show();
        rig.Frame();
        return document;
    }

    private static float X(UiElement document, string id) => document.ById(id)!.Rect().X;

    private static float Y(UiElement document, string id) => document.ById(id)!.Rect().Y;

    private static float Width(UiElement document, string id) => document.ById(id)!.Rect().Width;

    private static float Height(UiElement document, string id) => document.ById(id)!.Rect().Height;

    private static void Close(float expected, float actual, float tolerance = 0.6f) =>
        Assert.True(Math.Abs(expected - actual) <= tolerance, string.Create(CultureInfo.InvariantCulture, $"expected {expected}, got {actual}"));

    private static void ClickAt(ScriptedRig rig, int x, int y)
    {
        rig.Ui.MouseMove(x, y);
        rig.Ui.MouseButton(0, true);
        rig.Ui.MouseButton(0, false);
    }

    [Theory]
    // Parent content box is 400 x 200.
    [InlineData("width: calc(100% - 20px)", 380)]                 // 400 - 20 = 380
    [InlineData("width: calc(50% + 25px)", 225)]                  // 200 + 25 = 225
    [InlineData("width: min(50%, 150px)", 150)]                   // min(200, 150) = 150
    [InlineData("width: min(50%, 300px)", 200)]                   // min(200, 300) = 200
    [InlineData("width: max(50%, 300px)", 300)]                   // max(200, 300) = 300
    [InlineData("width: max(50%, 120px)", 200)]                   // max(200, 120) = 200
    [InlineData("width: clamp(100px, 50%, 160px)", 160)]          // max(100, min(200, 160)) = 160
    [InlineData("width: clamp(250px, 50%, 350px)", 250)]          // max(250, min(200, 350)) = 250
    [InlineData("width: clamp(180px, 50%, 120px)", 180)]          // CSS Values 4 §10.2: clamp(MIN, VAL, MAX) = max(MIN, min(VAL, MAX)), so MIN wins when MIN > MAX
    [InlineData("width: calc(2 * (25% + 15px))", 230)]            // 2 * (100 + 15) = 230
    [InlineData("width: calc(50% * 1.5 - 10px / 2)", 295)]        // 300 - 5 = 295
    [InlineData("width: calc(min(100%, 300px) / 2 - 10px)", 140)] // 300 / 2 - 10 = 140
    [InlineData("width: clamp(50px, calc(50% - 60px), 250px)", 140)] // max(50, min(140, 250)) = 140
    [InlineData("width: calc(100% + -40px)", 360)]                // 400 + (-40) = 360
    [InlineData("width: calc(100% - 10em)", 300)]                 // font-size 10px => 10em = 100px => 400 - 100 = 300
    public void WidthSupportsMixedPercentagesAndLengths(string declaration, float expected)
    {
        using var rig = new ScriptedRig();

        UiElement document = Load(rig, "#p { width: 400px; height: 200px } #a { height: 20px; font-size: 10px; " + declaration + " }",
            "<div id=p><div id=a></div></div>");

        Close(expected, Width(document, "a"));
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void HeightAndMinMaxConstraintsResolveAgainstContainingBlock()
    {
        using var rig = new ScriptedRig();

        // Parent is 400 x 200.
        // #a: height = 50% + 20 = 120.
        // #b: width = 100% (400), max-width = 50% + 20 = 220 => clamped to 220.
        // #c: width = 10%, min-width = 25% + 10 = 110 => raised to 110.
        // #d: height = 20%, min-height = 50% - 10 = 90 => raised to 90.
        // #e: height = 100%, max-height = 50% - 20 = 80 => clamped to 80.
        // #f: min-width = 10% - 100 = -60 => clamped to 0 per CSS Box Sizing, so width 30px stays 30px.
        // #g: indefinite parent height => height: calc(50% + 20px) behaves as auto (content height 15px).
        UiElement document = Load(rig, """
            #p { width: 400px; height: 200px }
            #a { width: 40px; height: calc(50% + 20px) }
            #b { height: 10px; width: 100%; max-width: calc(50% + 20px) }
            #c { height: 10px; width: 10%; min-width: calc(25% + 10px) }
            #d { width: 40px; height: 20%; min-height: calc(50% - 10px) }
            #e { width: 40px; height: 100%; max-height: calc(50% - 20px) }
            #f { height: 10px; width: 30px; min-width: calc(10% - 100px) }
            #auto_p { width: 400px }
            #g { width: 40px; height: calc(50% + 20px) }
            #g_in { width: 40px; height: 15px }
            """, "<div id=p><div id=a></div><div id=b></div><div id=c></div><div id=d></div><div id=e></div><div id=f></div></div><div id=auto_p><div id=g><div id=g_in></div></div></div>");

        Close(120, Height(document, "a"));
        Close(220, Width(document, "b"));
        Close(110, Width(document, "c"));
        Close(90, Height(document, "d"));
        Close(80, Height(document, "e"));
        Close(30, Width(document, "f"));
        Close(15, Height(document, "g"));
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void MarginPaddingAndBoxSizingUseContainingBlockWidth()
    {
        using var rig = new ScriptedRig();

        // Parent is 400 x 200.
        // #a: margin-left = 10% + 10 = 50; width = 100% - 100 = 300.
        // #b: box-sizing: content-box; width = 100px; padding-left = 10% + 5 = 45; padding-top = 5% + 4 = 24 (CSS resolves padding % against containing block width 400).
        // #c: padding-left = calc(5% - 100px) = -80 => clamped to 0 per CSS Box Model.
        // #d: negative margin-left = calc(10% - 50px) = -10.
        UiElement document = Load(rig, """
            #p { width: 400px; height: 200px }
            #a { height: 10px; margin-left: calc(10% + 10px); width: calc(100% - 100px) }
            #b { box-sizing: content-box; width: 100px; height: 20px; padding-left: calc(10% + 5px); padding-top: calc(5% + 4px) }
            #c { box-sizing: content-box; width: 60px; height: 10px; padding-left: calc(5% - 100px) }
            #d { width: 50px; height: 10px; margin-left: calc(10% - 50px) }
            """, "<div id=p><div id=a></div><div id=b></div><div id=c></div><div id=d></div></div>");

        Close(50, X(document, "a"));
        Close(300, Width(document, "a"));
        Close(145, Width(document, "b"));
        Close(44, Height(document, "b"));
        Close(60, Width(document, "c"));
        Close(-10, X(document, "d"));
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void AbsoluteAndRelativeOffsetsResolveAgainstContainingBlock()
    {
        using var rig = new ScriptedRig();

        // #p is 400 x 200.
        // #a (absolute): left = 25% - 20 = 80, top = 50% - 10 = 90.
        // #b (absolute): left = 10% + 10 = 50, right = 10% + 10 = 50 => width = 400 - 100 = 300; top = 10% + 5 = 25, bottom = 10% + 5 = 25 => height = 200 - 50 = 150.
        // #c (relative): left = 25% - 30 = 70, top = 10% + 5 = 25.
        UiElement document = Load(rig, """
            #p { position: relative; width: 400px; height: 200px }
            #a { position: absolute; left: calc(25% - 20px); top: calc(50% - 10px); width: 30px; height: 20px }
            #b { position: absolute; inset: calc(10% + 5px) calc(10% + 10px); width: auto; height: auto }
            #c { position: relative; left: calc(25% - 30px); top: calc(10% + 5px); width: 20px; height: 10px }
            """, "<div id=p><div id=a></div><div id=b></div><div id=c></div></div>");

        Close(80, X(document, "a"));
        Close(90, Y(document, "a"));
        Close(50, X(document, "b"));
        Close(25, Y(document, "b"));
        Close(300, Width(document, "b"));
        Close(150, Height(document, "b"));
        Close(70, X(document, "c"));
        Close(25, Y(document, "c"));
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void FlexBasisGapAndFlexShorthandWorkWithMixedCalc()
    {
        using var rig = new ScriptedRig();

        // Row flex container 400 x 100.
        // column-gap: calc(5% + 4px) = 20 + 4 = 24.
        // Item #a: flex-basis = calc(25% + 10px) = 110, no grow/shrink.
        // Item #b: flex: calc(50% - 20px) => flex-grow 1, flex-shrink 1, flex-basis = 180; with #a = 110 and gap = 24, remaining space = 400 - 110 - 24 - 180 = 86 => #b width = 180 + 86 = 266.
        // Column flex container 100 x 200.
        // row-gap: calc(10% - 5px) = 15.
        // #c: flex-basis = calc(25% + 10px) = 60, no grow/shrink.
        // #d: height 30 => starts at y = 60 + 15 = 75.
        UiElement document = Load(rig, """
            #row { display: flex; flex-direction: row; width: 400px; height: 100px; column-gap: calc(5% + 4px) }
            #a { flex: 0 0 calc(25% + 10px); height: 20px }
            #b { flex: calc(50% - 20px); height: 20px }
            #col { display: flex; flex-direction: column; width: 100px; height: 200px; row-gap: calc(10% - 5px) }
            #c { flex: 0 0 calc(25% + 10px) }
            #d { flex: 0 0 30px }
            """, "<div id=row><div id=a></div><div id=b></div></div><div id=col><div id=c></div><div id=d></div></div>");

        Close(110, Width(document, "a"));
        Close(134, X(document, "b"));
        Close(266, Width(document, "b"));
        Close(60, Height(document, "c"));
        Close(175, Y(document, "d")); // 100 (row height) + 60 (#c) + 15 (gap)
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void FontSizeResolvesAgainstParentFontSizeAndRootInitialSize()
    {
        using var rig = new ScriptedRig();

        // :root font-size: calc(100% + 4px) against CSS initial 16px = 20px, so 1rem = 20px.
        // #p font-size: 40px.
        // #a font-size: calc(50% + 6px) => 0.5 * 40 + 6 = 26px; width: 2em => 52px.
        // #b font-size: calc(1em + 1rem) => 40 + 20 = 60px; width: 1em => 60px.
        // #c line-height: calc(100% + 8px) with font-size 20px => 28px.
        UiElement document = Load(rig, """
            :root { font-size: calc(100% + 4px) }
            #p { font-size: 40px }
            #a { font-size: calc(50% + 6px); width: 2em; height: 10px }
            #b { font-size: calc(1em + 1rem); width: 1em; height: 10px }
            #c { font-size: 20px; line-height: calc(100% + 8px); width: 40px }
            """, "<div id=p><div id=a></div><div id=b></div><div id=c>x</div></div>");

        Close(52, Width(document, "a"));
        Close(60, Width(document, "b"));
        Close(28, Height(document, "c"), 1f);
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void TableColumnWidthsAndGapSupportMixedCalc()
    {
        using var rig = new ScriptedRig();

        // Table width 400px, column-gap: calc(5% + 0px) = 20px.
        // Column 1 has explicit width calc(25% + 10px) = 110px; column 2 gets remaining 400 - 110 - 20 = 270px.
        UiElement document = Load(rig, """
            #t { display: table; width: 400px; height: 40px; column-gap: calc(5% + 0px) }
            #r { display: table-row }
            #c1 { display: table-cell; width: calc(25% + 10px); height: 20px }
            #c2 { display: table-cell; height: 20px }
            """, "<div id=t><div id=r><div id=c1></div><div id=c2></div></div></div>");

        Close(110, Width(document, "c1"));
        Close(270, Width(document, "c2"));
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void TransformTranslationsAndBackgroundSizeAcceptMixedCalc()
    {
        using var rig = new ScriptedRig();

        // Verify transform translate*(), transform-origin, and background-size parse and round-trip without warnings,
        // and translateZ() rejects percentage mixing.
        UiElement document = Load(rig, """
            #a {
              width: 100px; height: 80px;
              transform: translate(calc(50% + 10px), calc(25% - 5px)) translateX(min(50%, 30px)) translateY(clamp(0px, 50%, 20px));
              transform-origin: calc(50% - 10px) calc(50% + 10px);
              background-size: calc(50% + 10px) auto;
            }
            #b { width: 100px; height: 80px; background: red 0 0 / calc(50% + 5px) calc(100% - 10px) no-repeat }
            """, "<div id=p><div id=a></div><div id=b></div></div>");

        Assert.Empty(rig.Problems);
        Close(100, Width(document, "a"));
        Close(80, Height(document, "a"));
        Close(100, Width(document, "b"));
        Assert.True(document.ById("a")!.SetProperty("width", "calc(50% + 10px)"));
        Assert.Contains("calc(50% + 10px)", document.ById("p")!.InnerHtml, StringComparison.Ordinal);

        // translateZ() is length-only and must warn on mixed %.
        Load(rig, "#z { width: 20px; height: 20px; transform: translateZ(calc(50% + 10px)) }", "<div id=z></div>");
        Assert.NotEmpty(rig.Problems);
    }

    [Fact]
    public void VarWorksInsideMixedCalc()
    {
        using var rig = new ScriptedRig();

        // Parent 400 x 100. 50% + 30px = 200 + 30 = 230.
        UiElement document = Load(rig, ":root { --gap: 30px; --share: 50% } #p { width: 400px; height: 100px } #a { height: 10px; width: calc(var(--share) + var(--gap)) }",
            "<div id=p><div id=a></div></div>");

        Close(230, Width(document, "a"));
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void UnsupportedMixedPropertiesWarnOnceAndLeavePreviousValue()
    {
        using var rig = new ScriptedRig();

        // border-left-width only accepts lengths; border-radius only accepts lengths; background-position does not accept calc().
        UiElement document = Load(rig, """
            #a { box-sizing: content-box; width: 40px; height: 10px; border-left: 3px solid red; border-left-width: calc(100% - 10px) }
            #b { width: 40px; height: 10px; border-radius: calc(50% - 5px) }
            #c { width: 40px; height: 10px; background-position: calc(50% - 10px) 0 }
            """, "<div id=a></div><div id=b></div><div id=c></div>");

        Close(43, Width(document, "a"));
        Assert.Contains(rig.Problems, p => p.Contains("border-left-width", StringComparison.Ordinal) || p.Contains("mixes units", StringComparison.Ordinal));
        Assert.Contains(rig.Problems, p => p.Contains("border-radius", StringComparison.Ordinal) || p.Contains("50% - 5px", StringComparison.Ordinal));
        Assert.Contains(rig.Problems, p => p.Contains("background-position", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("calc(100% / 0)")]
    [InlineData("calc(100% / (2 - 2))")]
    [InlineData("calc(50% * 50%)")]
    [InlineData("calc(100% / 2px)")]
    [InlineData("calc(50% + 10)")]
    [InlineData("calc(100% + 10deg)")]
    [InlineData("min(50%, 10)")]
    [InlineData("calc(100%-20px)")]
    [InlineData("clamp(10px, 50%)")]
    [InlineData("calc(10px, 20px)")]
    [InlineData("calc()")]
    [InlineData("calc(1e308 * 1e308)")]
    public void BadExpressionsAreRejectedWithoutLosingOtherDeclarations(string bad)
    {
        using var rig = new ScriptedRig();

        UiElement document = Load(rig, "#p { width: 400px; height: 100px } #a { width: 70px; width: " + bad + "; height: 12px }",
            "<div id=p><div id=a></div></div>");

        Close(70, Width(document, "a"));
        Close(12, Height(document, "a"));
        Assert.NotEmpty(rig.Problems);
    }

    [Fact]
    public void LimitsClampHugeValuesAndRejectDeepOrOverComplexExpressions()
    {
        using var rig = new ScriptedRig();
        string deep = "calc(" + string.Concat(Enumerable.Repeat("(", 40)) + "50% - 10px" + string.Concat(Enumerable.Repeat(")", 40)) + ")";
        string manyTerms = "calc(50%" + string.Concat(Enumerable.Repeat(" + 1px", 300)) + ")";
        string manyArgs = "min(" + string.Join(", ", Enumerable.Repeat("10px", 80)) + ")";
        string hugeString = "calc(" + string.Join(" + ", Enumerable.Repeat("10000000px", 900)) + ")";

        UiElement document = Load(rig, $$"""
            #p { width: 400px; height: 100px }
            #huge { height: 10px; width: calc(1e20px + 50%) }
            #deep { height: 10px; width: 65px; width: {{deep}} }
            #terms { height: 10px; width: 65px; width: {{manyTerms}} }
            #args { height: 10px; width: 65px; width: {{manyArgs}} }
            #long { height: 10px; width: 65px; width: {{hugeString}} }
            """, "<div id=p><div id=huge></div><div id=deep></div><div id=terms></div><div id=args></div><div id=long></div></div>");

        // Largest supported length in weft::css::Limit and weft::calc::kMaxValue is 33554432px (2^25).
        Close(33554432, Width(document, "huge"), 4);
        Close(65, Width(document, "deep"));
        Close(65, Width(document, "terms"));
        Close(65, Width(document, "args"));
        Close(65, Width(document, "long"));
        Assert.NotEmpty(rig.Problems);
    }

    [Theory]
    [InlineData("decorator: radial-gradient(at calc(50% + 10px) 50%, red, blue)")]
    [InlineData("decorator: conic-gradient(at calc(50% + 10px) 50%, red, blue)")]
    [InlineData("decorator: ninepatch(outer, inner, calc(50% + 10px))")]
    public void DecoratorPropertiesRejectMixedCalcWithoutUnsupportedUnitErrors(string declaration)
    {
        using var rig = new ScriptedRig();

        UiElement document = Load(rig, "#a { width: 100px; height: 60px; " + declaration + " }", "<div id=a></div>");

        Close(100, Width(document, "a"));
        Close(60, Height(document, "a"));
        Assert.Contains(rig.Problems, p => p.Contains("mixes units", StringComparison.Ordinal));
        Assert.DoesNotContain(rig.Problems, p => p.Contains("unsupported unit", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void NegativeCalcWidthAndHeightClampToZeroInsteadOfAuto()
    {
        using var rig = new ScriptedRig();

        // Parent is 200 x 200.
        // #a: 10% - 100px = -80px => 0px (must not fall back to auto).
        // #b: 1% - 3px = -1px (same value as internal auto sentinel) => 0px.
        // #c: border-box with padding 5px and negative width/height => content clamped to 0, border box = 10 x 10.
        UiElement document = Load(rig, """
            #p { width: 200px; height: 200px }
            #a { width: calc(10% - 100px); height: calc(10% - 100px) }
            #b { width: calc(1% - 3px); height: calc(1% - 3px) }
            #c { box-sizing: border-box; padding: 5px; width: calc(10% - 100px); height: calc(10% - 100px) }
            .in { width: 25px; height: 25px }
            """, "<div id=p><div id=a><div class=in></div></div><div id=b><div class=in></div></div><div id=c></div></div>");

        Close(0, Width(document, "a"));
        Close(0, Height(document, "a"));
        Close(0, Width(document, "b"));
        Close(0, Height(document, "b"));
        Close(10, Width(document, "c"));
        Close(10, Height(document, "c"));
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void JavaScriptGetComputedStyleResolvesCalcLengths()
    {
        using var rig = new ScriptedRig(400, 300);

        // Parent #p is 200 x 200.
        UiElement document = Load(rig, """
            #p { position: relative; width: 200px; height: 200px }
            #a {
              position: absolute;
              left: calc(25% - 10px);
              width: calc(50% + 10px);
              height: calc(25% + 10px);
              min-width: calc(10% + 5px);
              max-width: calc(50% + 20px);
              padding-left: calc(5% + 2px);
              margin-left: calc(10% - 5px);
              flex-basis: calc(25% + 10px);
              column-gap: calc(5% + 2px);
              row-gap: calc(5% + 3px);
            }
            #b { width: calc(10% - 100px); max-width: calc(10% - 100px); height: 10px }
            #run { position: absolute; left: 0; top: 220px; width: 40px; height: 20px }
            #out { position: absolute; left: 50px; top: 220px; width: 300px; height: 20px }
            """, """
            <div id=p><div id=a></div><div id=b></div></div>
            <button id=run>run</button>
            <div id=out></div>
            <script>
              document.getElementById('run').addEventListener('click', () => {
                const a = getComputedStyle(document.getElementById('a'));
                const b = getComputedStyle(document.getElementById('b'));
                document.getElementById('out').textContent = [
                  a.width, a.height, a.minWidth, a.maxWidth, a.paddingLeft,
                  a.marginLeft, a.left, a.flexBasis, a.columnGap, a.rowGap,
                  b.width, b.maxWidth
                ].join(';');
              });
            </script>
            """);

        rig.Click(document.ById("run")!);
        rig.Frame();

        Assert.Equal("110px;60px;25px;120px;12px;15px;40px;60px;12px;13px;0px;0px", document.ById("out")!.InnerHtml);
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void PhysicalUnitsKeepDpRatioWhenMixedWithPx()
    {
        using var rig = new ScriptedRig(800, 200);
        rig.Ui.Density = 2f;

        // At dp_ratio = 2.0: 1in = 96 * 2 = 192px, while px stays unscaled.
        // Parent is 400px, so 50% = 200px; 1in + 10px + 50% = 402px regardless of operand order.
        UiElement document = Load(rig, """
            #p { width: 400px; height: 100px }
            #a { height: 10px; width: calc(1in + 10px + 50%) }
            #b { height: 10px; width: calc(50% + 1in + 10px) }
            #c { height: 10px; width: calc(1in + 0px) }
            #d { height: 10px; width: 1in }
            """, "<div id=p><div id=a></div><div id=b></div><div id=c></div><div id=d></div></div>");

        Close(402, Width(document, "a"));
        Close(402, Width(document, "b"));
        Close(192, Width(document, "c"));
        Close(192, Width(document, "d"));
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void TransformCalcEmUpdatesWhenFontSizeChanges()
    {
        using var rig = new ScriptedRig(400, 200);

        // #a is 40 x 40 at (0, 0).
        // At font-size 16px: translateX(50% + 2em) = 20 + 32 = 52px => x in [52, 92].
        // At font-size 32px: translateX(50% + 2em) = 20 + 64 = 84px => x in [84, 124].
        UiElement document = Load(rig, """
            #a { position: absolute; left: 0; top: 0; width: 40px; height: 40px; font-size: 16px; transform: translateX(calc(50% + 2em)) }
            #out { position: absolute; left: 0; top: 150px; width: 100px; height: 20px }
            """, """
            <div id=a></div>
            <div id=out></div>
            <script>
              document.addEventListener('click', e => {
                document.getElementById('out').textContent = (e.target && e.target.id) ? e.target.id : 'none';
              });
            </script>
            """);

        rig.Ui.RenderContext();
        ClickAt(rig, 60, 20);
        Assert.Equal("a", document.ById("out")!.InnerHtml);
        ClickAt(rig, 100, 20);
        Assert.Equal("none", document.ById("out")!.InnerHtml);

        Assert.True(document.ById("a")!.SetProperty("font-size", "32px"));
        rig.Frame();
        rig.Ui.RenderContext();

        ClickAt(rig, 100, 20);
        Assert.Equal("a", document.ById("out")!.InnerHtml);
        ClickAt(rig, 60, 20);
        Assert.Equal("none", document.ById("out")!.InnerHtml);
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void TransformTransitionDoesNotMutateSharedStylesheetTransform()
    {
        using var rig = new ScriptedRig(800, 200);

        // #a (width 100px) initially translates by 50% + 10px = 60px.
        // Starting a transition on #a must clone its Transform instead of mutating .box's shared rule in place.
        // A newly appended #b (width 400px) with class .box must therefore translate by 200 + 10 = 210px (x in [210, 610]), not 60px (x in [60, 460]).
        UiElement document = Load(rig, """
            .box { position: absolute; left: 0; height: 40px; transform: translateX(calc(50% + 10px)); transition: transform 1s linear }
            .box.go { transform: translateX(100px) }
            #a { top: 0; width: 100px }
            #out { position: absolute; left: 0; top: 150px; width: 100px; height: 20px }
            """, """
            <div id=wrap><div id=a class=box></div></div>
            <div id=out></div>
            <script>
              document.addEventListener('click', e => {
                document.getElementById('out').textContent = (e.target && e.target.id) ? e.target.id : 'none';
              });
            </script>
            """);

        rig.Ui.RenderContext();
        document.ById("a")!.SetAttribute("class", "box go");
        rig.Ui.Update(0.05f);

        UiElement b = document.CreateElement("div")!;
        b.SetAttribute("id", "b");
        b.SetAttribute("class", "box");
        b.SetAttribute("style", "top: 60px; width: 400px");
        Assert.True(document.ById("wrap")!.Append(b));
        rig.Frame();
        rig.Ui.RenderContext();

        ClickAt(rig, 500, 80);
        Assert.Equal("b", document.ById("out")!.InnerHtml);
        ClickAt(rig, 150, 80);
        Assert.Equal("none", document.ById("out")!.InnerHtml);
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void InheritedCalcWithDifferentEmValuesUpdatesWhenParentChanges()
    {
        using var rig = new ScriptedRig(400, 200);

        // #wrap is 200px wide.
        // .p1 computes width = calc(50% + 40px) => used 140px; #c1 inherits calc(50% + 40px) against #p1 (140px) => 70 + 40 = 110px.
        // .p2 computes width = calc(50% + 60px) => used 160px; #c2 inherits calc(50% + 60px) against #p2 (160px) => 80 + 60 = 140px.
        UiElement document = Load(rig, """
            #wrap { width: 200px; height: 100px }
            .p1 { font-size: 20px; width: calc(50% + 2em) }
            .p2 { font-size: 30px; width: calc(50% + 2em) }
            .c { height: 10px; width: inherit }
            """, "<div id=wrap><div id=p1 class=p1><div id=c1 class=c></div></div><div id=p2 class=p2><div id=c2 class=c></div></div></div>");

        Close(140, Width(document, "p1"));
        Close(110, Width(document, "c1"));
        Close(160, Width(document, "p2"));
        Close(140, Width(document, "c2"));

        document.ById("p1")!.SetAttribute("class", "p2");
        rig.Frame();
        Close(160, Width(document, "p1"));
        Close(140, Width(document, "c1"));
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void NegativeCalcMaxWidthAndMaxHeightClampConsistently()
    {
        using var rig = new ScriptedRig();

        // Folded calc(-10px), em-resolved calc(1em - 100px), inherited resolved calc, and % calc(10% - 100px) must all clamp to 0.
        UiElement document = Load(rig, """
            #p { width: 200px; height: 200px }
            #folded { width: 100px; height: 100px; max-width: calc(10px - 20px); max-height: calc(-10px) }
            #folded_inh { width: 100px; height: 100px; max-width: inherit; max-height: inherit }
            #em_p { font-size: 16px; width: 100px; height: 100px; max-width: calc(1em - 100px); max-height: calc(1em - 100px) }
            #inh { width: 100px; height: 100px; max-width: inherit; max-height: inherit }
            #pct { width: 100px; height: 100px; max-width: calc(10% - 100px); max-height: calc(10% - 100px) }
            """, """
            <div id=p>
              <div id=folded><div id=folded_inh></div></div>
              <div id=em_p><div id=inh></div></div>
              <div id=pct></div>
            </div>
            """);

        Close(0, Width(document, "folded"));
        Close(0, Height(document, "folded"));
        Close(0, Width(document, "folded_inh"));
        Close(0, Height(document, "folded_inh"));
        Close(0, Width(document, "em_p"));
        Close(0, Height(document, "em_p"));
        Close(0, Width(document, "inh"));
        Close(0, Height(document, "inh"));
        Close(0, Width(document, "pct"));
        Close(0, Height(document, "pct"));
        Assert.Empty(rig.Problems);
    }
}
