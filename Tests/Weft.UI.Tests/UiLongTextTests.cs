using System;
using System.Diagnostics;
using Xunit;

namespace Weft.UI.Tests;

[Collection("gpu")]
public sealed class UiLongTextTests
{
    private static readonly TimeSpan LayoutBudget = TimeSpan.FromMilliseconds(500);

    private static UiElement Load(ScriptedRig rig, string css, string body)
    {
        rig.Rig.Write("ui/page.html", "<!DOCTYPE html><html><head><style>" + css + "</style></head><body>" + body + "</body></html>");
        UiElement? document = rig.Ui.LoadDocument("res://ui/page.html");
        Assert.NotNull(document);
        document.Show();
        return document;
    }

    [Fact]
    public void BreakAllKeepsUtf8TextAndLaysOutLongWordsQuickly()
    {
        using var rig = new ScriptedRig();
        // "abé🙂cd" is 6 code points (1, 1, 2, 4, 1, 1 bytes). At 1px width with break-all each wraps to its own 20px line: 6 * 20 = 120px.
        const string shortText = "abé🙂cd";
        string longWord = new string('W', 20_000);
        var timer = Stopwatch.StartNew();
        UiElement document = Load(rig,
            "#short { width: 1px; font-size: 16px; line-height: 20px; word-break: break-all } #long { width: 24px; font-size: 16px; line-height: 20px; word-break: break-all }",
            "<div id=short>" + shortText + "</div><div id=long>" + longWord + "</div>");

        rig.Frame();
        timer.Stop();
        Assert.InRange(document.ById("short")!.Rect().Height, 119, 121);
        Assert.True(document.ById("long")!.Rect().Height > 20_000, "expected the 20,000-letter word to wrap onto many lines");
        Assert.True(timer.Elapsed < LayoutBudget, $"20,000-letter break-all layout took {timer.Elapsed.TotalMilliseconds:F1} ms");
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void BreakWordLaysOutLongWordQuickly()
    {
        using var rig = new ScriptedRig();
        // Same 6 code points as BreakAll: on an empty line break-word breaks a single word at code point boundaries (6 * 20 = 120px).
        const string shortText = "abé🙂cd";
        string longWord = new string('W', 20_000);
        var timer = Stopwatch.StartNew();
        UiElement document = Load(rig,
            "#short { width: 1px; font-size: 16px; line-height: 20px; word-break: break-word } #long { width: 24px; font-size: 16px; line-height: 20px; word-break: break-word }",
            "<div id=short>" + shortText + "</div><div id=long>" + longWord + "</div>");

        rig.Frame();
        timer.Stop();
        Assert.InRange(document.ById("short")!.Rect().Height, 119, 121);
        Assert.True(document.ById("long")!.Rect().Height > 20_000, "expected the 20,000-letter break-word block to wrap onto many lines");
        Assert.True(timer.Elapsed < LayoutBudget, $"20,000-letter break-word layout took {timer.Elapsed.TotalMilliseconds:F1} ms");
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void NarrowTextAreaLaysOutLongWordQuickly()
    {
        using var rig = new ScriptedRig();
        string longWord = new string('W', 20_000);
        var timer = Stopwatch.StartNew();
        // Zero padding/border and 36px width leave 24px content width beside the 12px vertical scrollbar (23px after the 1px caret).
        UiElement document = Load(rig,
            "#t { padding: 0; border: 0; width: 36px; height: 60px; font-size: 16px; line-height: 20px }",
            "<textarea id=t>" + longWord + "</textarea>");

        rig.Frame();
        timer.Stop();
        Assert.InRange(document.ById("t")!.Rect().Height, 59, 61);
        Assert.True(timer.Elapsed < LayoutBudget, $"20,000-letter narrow textarea layout took {timer.Elapsed.TotalMilliseconds:F1} ms");
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void WideBoxLaysOutTwoHundredThousandLettersQuickly()
    {
        using var rig = new ScriptedRig();
        string longWord = new string('W', 200_000);
        var timer = Stopwatch.StartNew();
        UiElement document = Load(rig,
            "#wide { width: 1200px; font-size: 16px; line-height: 20px; word-break: break-all }",
            "<div id=wide>" + longWord + "</div>");

        rig.Frame();
        timer.Stop();
        Assert.True(document.ById("wide")!.Rect().Height > 20_000, "expected the 200,000-letter word to wrap onto many lines");
        Assert.True(timer.Elapsed < LayoutBudget, $"200,000-letter wide-box layout took {timer.Elapsed.TotalMilliseconds:F1} ms");
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void EllipsisKeepsUtf8TextAndRendersLongLineQuickly()
    {
        using var rig = new ScriptedRig();
        string longLine = new string('W', 20_000);
        var timer = Stopwatch.StartNew();
        // white-space: nowrap keeps both elements on a single 20px line; RenderContext() exercises GenerateGeometry.
        UiElement document = Load(rig,
            "#short { width: 80px; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; font-size: 16px; line-height: 20px } #long { width: 80px; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; font-size: 16px; line-height: 20px }",
            "<div id=short>abé🙂cd</div><div id=long>" + longLine + "</div>");

        rig.Frame();
        rig.Ui.RenderContext();
        timer.Stop();
        Assert.InRange(document.ById("short")!.Rect().Height, 19, 21);
        Assert.InRange(document.ById("long")!.Rect().Height, 19, 21);
        Assert.True(timer.Elapsed < LayoutBudget, $"20,000-letter ellipsis layout and render took {timer.Elapsed.TotalMilliseconds:F1} ms");
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void MultiByteWrappingAndRepeatedAmpersandsStayExactAndFast()
    {
        using var rig = new ScriptedRig();
        string ampersands = new string('&', 20_000);
        var timer = Stopwatch.StartNew();
        // "aé中🙂b": 5 UTF-8 code points (1, 2, 3, 4, 1 bytes) -> 5 * 20 = 100px at both 1px and 0px width.
        // "&amp;&lt;&gt;é": 4 rendered characters ('&', '<', '>', 'é') -> 4 * 20 = 80px at 1px width.
        // "aé 中🙂" with break-word: 'a', 'é', '中', '🙂' -> 4 * 20 = 80px at 1px width.
        UiElement document = Load(rig,
            "div { font-size: 16px; line-height: 20px; word-break: break-all } #w1 { width: 1px } #w0 { width: 0px } #esc { width: 1px } #bw { width: 1px; word-break: break-word } #amp { width: 24px }",
            "<div id=w1>aé中🙂b</div><div id=w0>aé中🙂b</div><div id=esc>&amp;&lt;&gt;é</div><div id=bw>aé 中🙂</div><div id=amp>" + ampersands + "</div>");

        rig.Frame();
        timer.Stop();
        Assert.InRange(document.ById("w1")!.Rect().Height, 99, 101);
        Assert.InRange(document.ById("w0")!.Rect().Height, 99, 101);
        Assert.InRange(document.ById("esc")!.Rect().Height, 79, 81);
        Assert.InRange(document.ById("bw")!.Rect().Height, 79, 81);
        Assert.True(timer.Elapsed < LayoutBudget, $"multi-byte and repeated-ampersand layout took {timer.Elapsed.TotalMilliseconds:F1} ms");
        Assert.Empty(rig.Problems);
    }

    [Fact]
    public void AClickInALongLineFindsItsPlaceQuickly()
    {
        using var rig = new ScriptedRig();
        UiElement document = Load(rig, "#long, #short { display: block; width: 200px; font-size: 16px; padding: 0; border: 0; height: 20px }",
            "<input id=short type=text value=abcdef><input id=long type=text value=" + new string('i', 20_000) + ">");
        rig.Frame();

        // At the left edge the cursor goes before the first letter, and far past the text after the last.
        ClickAt(rig, document.ById("short")!, 1);
        rig.Ui.Text("X");
        ClickAt(rig, document.ById("short")!, 190);
        rig.Ui.Text("Y");
        rig.Frame();
        Assert.Equal("XabcdefY", document.ById("short")!.GetAttribute("value"));

        var timer = Stopwatch.StartNew();
        ClickAt(rig, document.ById("long")!, 190);
        ClickAt(rig, document.ById("long")!, 100);
        rig.Frame();
        timer.Stop();
        Assert.True(timer.Elapsed < LayoutBudget, $"two clicks in 20,000 letters took {timer.Elapsed.TotalMilliseconds:F1} ms");
        Assert.Empty(rig.Problems);
    }

    private static void ClickAt(ScriptedRig rig, UiElement element, int across)
    {
        (float x, float y, float _, float height) = element.Rect();
        rig.Ui.MouseMove((int)x + across, (int)(y + (height / 2)));
        rig.Ui.MouseButton(0, true);
        rig.Ui.MouseButton(0, false);
    }

}
