using System;
using System.Globalization;
using System.Linq;
using Xunit;

namespace Weft.UI.Tests;

[Collection("gpu")]
public sealed class UiCssMathSafetyTests
{
    [Theory]
    [InlineData("calc((12px + 8px) * 2 / 4)", 10)]
    [InlineData("min(30px, max(12px, 4px * 5))", 20)]
    [InlineData("clamp(8px, calc(3px * 6), 16px)", 16)]
    public void NestedConstantMathUsesCssArithmetic(string expression, int expected)
    {
        using var rig = new ScriptedRig();
        rig.Rig.Write("ui/page.html", "<!DOCTYPE html><body><div id=a style=\"width:" + expression + ";height:8px\"></div></body>");
        UiElement? document = rig.Ui.LoadDocument("res://ui/page.html");
        Assert.NotNull(document);
        document.Show();
        rig.Frame();

        // CSS multiplication and division apply to numbers, and min/max/clamp choose the stated pixel length.
        Assert.InRange(Math.Abs(expected - document.ById("a")!.Rect().Width), 0, 0.6f);
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void InvalidOrOverDeepMathIsDiscardedWithoutAffectingOtherDeclarations()
    {
        using var rig = new ScriptedRig();
        string deep = "calc(" + string.Concat(Enumerable.Repeat("(", 40)) + "1px" + string.Concat(Enumerable.Repeat(")", 40)) + ")";
        rig.Rig.Write("ui/page.html", "<!DOCTYPE html><body><div id=a style=\"width:70px;width:calc(10px / 0);height:12px\"></div><div id=b style=\"width:" + deep + ";height:12px\"></div><div id=c style=\"width:calc(1e300px + 1px);height:12px\"></div></body>");
        UiElement? document = rig.Ui.LoadDocument("res://ui/page.html");
        Assert.NotNull(document);
        document.Show();
        rig.Frame();

        // A failed declaration is ignored, leaving the preceding width or the normal auto width; other declarations still apply.
        Assert.InRange(Math.Abs(70 - document.ById("a")!.Rect().Width), 0, 0.6f);
        Assert.InRange(Math.Abs(12 - document.ById("a")!.Rect().Height), 0, 0.6f);
        Assert.InRange(Math.Abs(12 - document.ById("b")!.Rect().Height), 0, 0.6f);
        Assert.InRange(Math.Abs(12 - document.ById("c")!.Rect().Height), 0, 0.6f);
        Assert.NotEmpty(rig.Problems);
    }
}
