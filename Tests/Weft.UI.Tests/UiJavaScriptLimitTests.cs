using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using Weft.Reflection;
using Weft.Scripting;
using Xunit;

namespace Weft.UI.Tests;

/// <summary>What the pages of mods must not be able to do: hold a frame, or all of them.</summary>
[Collection("gpu")]
public sealed class UiJavaScriptLimitTests
{
    private static UiElement Load(ScriptedRig rig, string page, string name = "ui/page.html")
    {
        rig.Rig.Write(name, "<!DOCTYPE html>" + page);
        UiElement? document = rig.Ui.LoadDocument("res://" + name);
        Assert.NotNull(document);
        document.Show();
        rig.Frame();
        return document;
    }

    private static int Number(UiElement document, string id) => int.Parse(document.ById(id)!.InnerHtml, CultureInfo.InvariantCulture);

    // Each of these once ran for seconds, or for hours, in one step of the engine or in a few that it did not interrupt. A page runs it for ever and is
    // stopped: the time it takes is the limit and what one more step adds to it.
    [Theory]
    [InlineData("const x = (1n << 65000n) - 1n", "x.toString(3)")]
    [InlineData("const x = (1n << 32000n) - 1n", "x * x / x")]
    [InlineData("const x = 1n << 65000n", "BigInt(x.toString())")]
    [InlineData("const s = 'a'.repeat(2e7), p = 'a'.repeat(5e6) + 'b'", "s.indexOf(p); s.includes(p); s.split(p); s.replaceAll(p, '')")]
    [InlineData("const s = 'a'.repeat(2e7), p = 'b' + 'a'.repeat(5e6)", "s.lastIndexOf(p)")]
    [InlineData("const s = 'a' + '\\u0301\\u0300'.repeat(1e5)", "s.normalize('NFD'); s.localeCompare('a')")]
    [InlineData("const s = ' '.repeat(2e7), t = ' '.repeat(2e7)", "eval('s === t; s < t; s == t;'.repeat(5000))")]
    [InlineData("const s = ' '.repeat(2e7)", "eval('s.trim(); +s; s - s; s == 1; 1n == s;'.repeat(5000))")]
    [InlineData("let o = {}; for (let i = 0; i < 5e4; i++) o = Object.create(o)", "eval('o.x; o[1]; \"y\" in o;'.repeat(5000))")]
    [InlineData("const a = new Array(1e6).fill('a'.repeat(1000) + 'b')", "a.sort()")]
    [InlineData("const a = new Array(1e5).fill('a'.repeat(1e4) + 'b'), v = 'a'.repeat(1e4) + 'c'", "eval('a.indexOf(v); a.includes(v);'.repeat(2000))")]
    [InlineData("const s = 'x = {}' + '?.a'.repeat(1e5)", "eval(s)")]
    [InlineData("const s = 'var x, y;' + ('if (x) {' + 'y = 0;'.repeat(20) + '}').repeat(6000)", "Function(s)")]
    [InlineData("const s = '(function(' + Array.from({ length: 30000 }, (_, i) => 'a' + i) + '){\"use strict\"})'", "eval(s)")]
    [InlineData("const s = Array.from({ length: 30000 }, (_, i) => 'var a' + i).join(';')", "eval(s)")]
    [InlineData("const s = 'a'.repeat(1e7)", "s.toUpperCase(); s.padStart(2e7, 'ab'); s.replaceAll('a', 'bb'); [...s.matchAll(/a/g)]")]
    [InlineData("const r = 'a|'.repeat(1e6) + 'a'", "new RegExp(r)")]
    [InlineData("const a = new Array(1e6).fill(1), u = new Uint8Array(2e7)", "eval('a.reverse(); u.reverse(); u.indexOf(1);'.repeat(2000))")]
    public void NoStepOfTheLanguageRunsOnPastTheTimeLimit(string setup, string step)
    {
        using var rig = new ScriptedRig();
        UiSystem.SetJavaScriptLimits(time: TimeSpan.FromMilliseconds(200));
        try
        {
            var watch = Stopwatch.StartNew();
            Load(rig, $"<body><script>{setup};\nfor (;;) {{ {step} }}</script>");
            // One step over the limit took 0.76 s on a busy CI machine; without the check these took seconds or hours.
            Assert.True(watch.Elapsed < TimeSpan.FromMilliseconds(1500), $"took {watch.Elapsed.TotalMilliseconds} ms\n" + string.Join('\n', rig.Problems));
            Assert.NotEmpty(rig.Problems);
        }
        finally
        {
            UiSystem.SetJavaScriptLimits();
        }
    }

    private const string Busy = "function busy(ms) { const end = performance.now() + ms; while (performance.now() < end) {} }\n";

    [Fact]
    public void ThePagesOfOneOwnerShareATimeOfEachFrameAndTakeTurns()
    {
        using var rig = new ScriptedRig();
        const string Page = "<body><p id=\"n\">0</p><script>" + Busy + """
            let n = 0;
            for (let i = 0; i < 2; i++) setInterval(() => { busy(5); document.getElementById('n').textContent = ++n; }, 1);
            </script>
            """;
        UiElement first = Load(rig, Page, "ui/first.html");
        UiElement second = Load(rig, Page, "ui/second.html");
        int before = Number(first, "n") + Number(second, "n");
        var watch = Stopwatch.StartNew();
        for (int i = 0; i < 40; i++)
        {
            rig.Frame();
        }

        // 8 ms a frame: of the four timers of 5 ms, under two run in each.
        int ran = Number(first, "n") + Number(second, "n") - before;
        Assert.InRange(ran, 30, 72);
        Assert.True(watch.Elapsed < TimeSpan.FromMilliseconds(40 * 20), $"took {watch.Elapsed.TotalMilliseconds} ms");
        Assert.True(Number(first, "n") >= 8 && Number(second, "n") >= 8, $"{Number(first, "n")} and {Number(second, "n")}");
        Assert.Single(rig.Problems, p => p.Contains("took more than 8 ms of the frame", StringComparison.Ordinal));
    }

    [Fact]
    public void MessagesPastTheShareOfAFrameWaitAndKeepTheirOrder()
    {
        using var rig = new ScriptedRig();
        UiElement document = Load(rig, "<body><p id=\"out\"></p><script>" + Busy + "game.on('n', n => { busy(20); document.getElementById('out').textContent += n; });</script>");
        for (int i = 1; i <= 5; i++)
        {
            Assert.True(document.Post("n", Value.Int(i)));
        }

        Assert.Equal("1", document.ById("out")!.InnerHtml);
        for (int i = 0; i < 40; i++)
        {
            rig.Frame();
        }

        Assert.Equal("12345", document.ById("out")!.InnerHtml);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnlyAModIsTurnedOffWhenItsPagesGoOnTakingMoreThanTheirShare(bool isMod)
    {
        using var rig = new ScriptedRig();
        UiSystem.SetJavaScriptLimits(frameTime: TimeSpan.FromMilliseconds(0.5));
        try
        {
            rig.Rig.Write("ui/page.html", "<!DOCTYPE html><body><p id=\"n\">0</p><script>" + Busy +
                "let n = 0; setInterval(() => { busy(2); document.getElementById('n').textContent = ++n; }, 1);</script>");
            ScriptOwner owner = isMod ? rig.Vm.CreateOwner("some_mod", isMod: true) : rig.Vm.BaseOwner;
            rig.Vm.Execute(owner, "=test", "ui:load_document('res://ui/page.html'):show()");
            for (int i = 0; i < 1500; i++)
            {
                rig.Frame();
            }

            Assert.Equal(isMod, rig.Problems.Any(p => p.Contains("turned off", StringComparison.Ordinal)));
        }
        finally
        {
            UiSystem.SetJavaScriptLimits();
        }
    }
}
