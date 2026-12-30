using System;
using System.Numerics;
using Weft.Content;
using Weft.Graphics.Tests;
using Xunit;
using static Weft.UI.Tests.UiRenderingTests;

namespace Weft.UI.Tests;

/// <summary>Colors and backgrounds of CSS, read back from what is drawn.</summary>
public sealed class UiCssDrawingTests(GpuFixture gpu) : GpuTest(gpu)
{
    private static readonly string[] s_names = ["min(1).png", "max(a).png", "a/max(a).png", "a)b.png", "a(1).png"];

    private byte[] Draw(string css, string body, Action<UiRig>? files = null)
    {
        using var rig = new Rig(Device);
        files?.Invoke(rig.Files);
        rig.Files.Write("ui/page.html", "<!DOCTYPE html><html><head><style>body { margin: 0 } " + css + "</style></head><body>" + body + "</body></html>");
        UiElement document = rig.Ui.LoadDocument("res://ui/page.html")!;
        document.Show();
        rig.Ui.Update(0.016f);
        return rig.Frame();
    }

    [Theory]
    [InlineData("rebeccapurple", 102, 51, 153)]
    [InlineData("CornflowerBlue", 100, 149, 237)]
    [InlineData("darkslategrey", 47, 79, 79)]
    [InlineData("#F00", 255, 0, 0)]
    [InlineData("#f00f", 255, 0, 0)]
    [InlineData("#0a141E", 10, 20, 30)]
    [InlineData("#ff000080", 128, 0, 0)]
    [InlineData("rgb(10 20 30)", 10, 20, 30)]
    [InlineData("RGB(10, 20, 30)", 10, 20, 30)]
    [InlineData("rgb(100% 0% 0% / 50%)", 128, 0, 0)]
    [InlineData("rgba(255, 0, 0, .5)", 128, 0, 0)]
    [InlineData("rgb(255 none 0)", 255, 0, 0)]
    [InlineData("hsl(120 100% 25%)", 0, 128, 0)]
    [InlineData("hsl(0.5turn, 100%, 50%)", 0, 255, 255)]
    [InlineData("hsla(240deg 100% 50% / 1)", 0, 0, 255)]
    [InlineData("hwb(0 0% 0%)", 255, 0, 0)]
    [InlineData("hwb(90 50% 50%)", 128, 128, 128)]
    [InlineData("lab(100 0 0)", 255, 255, 255)]
    [InlineData("lab(54.29 80.8 69.89)", 255, 0, 0)]
    [InlineData("lch(54.29 106.84 40.85)", 255, 0, 0)]
    [InlineData("oklab(0.62796 0.22486 0.12585)", 255, 0, 0)]
    [InlineData("oklch(62.796% 0.25768 29.234)", 255, 0, 0)]
    [InlineData("color-mix(in srgb, red, blue)", 128, 0, 128)]
    [InlineData("color-mix(in srgb, red 25%, blue)", 64, 0, 191)]
    [InlineData("color-mix(in srgb, red 20%, blue 20%)", 51, 0, 51)]
    [InlineData("color-mix(in oklab, white, black)", 99, 99, 99)]
    [InlineData("transparent", 0, 0, 0)]
    public void AColorIsTheOneOfABrowser(string color, int r, int g, int b)
    {
        byte[] image = Draw("#a { width: 40px; height: 40px; background-color: " + color + " }", "<div id=a></div>");

        Near(At(image, 20, 20), r, g, b);
    }

    [Fact]
    public void CurrentColorIsTheColorOfTheText()
    {
        byte[] image = Draw("""
            body { color: #00ff00 }
            div { width: 40px; height: 20px }
            #a { background-color: currentcolor } #b { border: 4px solid } #c { color: red; border: 4px solid currentcolor }
            #d { color: blue; border: 4px solid green; border-color: currentcolor }
            """, "<div id=a></div><div id=b></div><div id=c></div><div id=d></div>");

        Near(At(image, 20, 10), 0, 255, 0);
        Near(At(image, 1, 30), 0, 255, 0);
        Near(At(image, 1, 50), 255, 0, 0);
        Near(At(image, 1, 70), 0, 0, 255);
    }

    [Fact]
    public void CurrentColorFromAVariableTracksLaterColorChanges()
    {
        using var rig = new Rig(Device);
        rig.Files.Write("ui/page.html", "<!DOCTYPE html><html><head><style>:root { --c: currentcolor } #a { width: 40px; height: 40px; color: red; background-color: var(--c); border: 4px solid var(--c) }</style></head><body style='margin:0'><div id=a></div></body></html>");
        UiElement document = rig.Ui.LoadDocument("res://ui/page.html")!;
        document.Show();
        rig.Ui.Update(0.016f);
        Near(At(rig.Frame(), 20, 20), 255, 0, 0);

        Assert.True(document.ById("a")!.SetProperty("color", "blue"));
        rig.Ui.Update(0.016f);
        byte[] image = rig.Frame();

        Near(At(image, 20, 20), 0, 0, 255);
        Near(At(image, 1, 20), 0, 0, 255);
    }

    private static void Picture(UiRig files)
    {
        byte[] red = new byte[4 * 4 * 4];
        for (int i = 0; i < red.Length; i += 4)
        {
            red[i] = 255;
            red[i + 3] = 255;
        }

        files.Write("ui/red.png", Png.Encode(4, 4, red));
    }

    [Theory]
    [InlineData("background: url(red.png) no-repeat", 2, 2, 10, 2)]
    [InlineData("background: url('red.png') no-repeat 20px 10px / 10px 10px", 25, 15, 15, 15)]
    [InlineData("background: blue url(red.png) no-repeat right bottom / 10px", 95, 55, 80, 55)]
    [InlineData("background-image: url(red.png); background-repeat: repeat-x; background-position: 0 20px; background-size: 10px 10px", 95, 25, 95, 5)]
    [InlineData("background-image: url(red.png); background-repeat: no-repeat; background-position: center; background-size: contain", 50, 30, 5, 30)]
    public void ABackgroundImageIsPlacedSizedAndRepeated(string declarations, int redX, int redY, int otherX, int otherY)
    {
        byte[] image = Draw("#a { width: 100px; height: 60px; " + declarations + " }", "<div id=a></div>", Picture);

        Near(At(image, redX, redY), 255, 0, 0);
        Assert.NotEqual(255, At(image, otherX, otherY).R);
    }

    [Fact]
    public void AnAddressInAStyleSheetCountsFromTheSheet()
    {
        byte[] image = Draw("", "<link rel=\"stylesheet\" href=\"css/a.css\"><div id=a></div>", files =>
        {
            Picture(files);
            files.Write("ui/css/a.css", "#a { width: 40px; height: 40px; background: url(../red.png) }");
        });

        Near(At(image, 20, 20), 255, 0, 0);
    }

    [Theory]
    [InlineData(":root { --c: currentcolor } #a { color: red; background-color: var(--c) }")]
    [InlineData("#a { color: red; background-color: var(--none, currentcolor) }")]
    [InlineData(":root { --b: 20px solid } #a { color: red; border: var(--b) }")]
    [InlineData(":root { --b: 20px solid currentcolor } #a { color: red; border: var(--b) }")]
    [InlineData(":root { --c: currentcolor } #a { color: red; border: 20px solid var(--c) }")]
    [InlineData(":root { --c: inherit } body { color: red } #a { background-color: currentcolor; color: var(--c) }")]
    [InlineData(":root { --c: inherit } body { background-color: red } #a { background-color: var(--c) }")]
    public void CurrentColorThroughVarIsTheColorOfTheText(string css)
    {
        using var rig = new Rig(Device);
        rig.Files.Write("ui/page.html", "<!DOCTYPE html><html><head><style>body { margin: 0 } #a { width: 40px; height: 40px; box-sizing: border-box } " + css
            + " #a.blue { color: blue }</style></head><body><div id=a></div></body></html>");
        UiElement document = rig.Ui.LoadDocument("res://ui/page.html")!;
        document.Show();
        rig.Ui.Update(0.016f);
        Near(At(rig.Frame(), 5, 5), 255, 0, 0);

        if (css.Contains("body {", StringComparison.Ordinal))
        {
            return;
        }

        document.ById("a")!.SetAttribute("class", "blue");
        rig.Ui.Update(0.016f);
        Near(At(rig.Frame(), 5, 5), 0, 0, 255);
    }

    [Theory]
    [InlineData("#a { decorator: image(min(1).png) }")]
    [InlineData("#a { decorator: image(a/max(a).png) }")]
    [InlineData("#a { background-image: url(min(1).png) }")]
    [InlineData("#a { background-image: url(a\\)b.png) }")]
    [InlineData("#a { background: url(a(1).png) \\72 ed }")]
    [InlineData("@spritesheet s { src: max(a).png; all: 0px 0px 4px 4px } #a { decorator: image(all) }")]
    public void AFileNameIsNotASum(string css)
    {
        byte[] image = Draw("#a { width: 40px; height: 40px } " + css, "<div id=a></div>", files =>
        {
            Picture(files);
            byte[] red = System.IO.File.ReadAllBytes(System.IO.Path.Combine(files.Folder, "ui", "red.png"));
            foreach (string name in s_names)
            {
                files.Write("ui/" + name, red);
            }
        });

        Near(At(image, 20, 20), 255, 0, 0);
    }

    [Fact]
    public void ABackgroundImageReplacesAnInlineDecoratorWhenItsUrlIsEscaped()
    {
        using var rig = new Rig(Device);
        rig.Files.Write("ui/page.html", "<!DOCTYPE html><html><head><style>body { margin: 0 } #a { width: 40px; height: 40px; decorator: image(blue.png) }</style></head><body><div id=a></div></body></html>");
        Picture(rig.Files);
        byte[] blue = new byte[4 * 4 * 4];
        for (int i = 0; i < blue.Length; i += 4) { blue[i + 2] = 255; blue[i + 3] = 255; }
        rig.Files.Write("ui/blue.png", Png.Encode(4, 4, blue));
        UiElement document = rig.Ui.LoadDocument("res://ui/page.html")!;
        document.Show();
        rig.Ui.Update(0.016f);
        UiElement element = document.ById("a")!;
        Assert.True(element.SetProperty("background", "u\\72 l(red.png)"));
        rig.Ui.Update(0.016f);

        Near(At(rig.Frame(), 20, 20), 255, 0, 0);
    }

    [Fact]
    public void CoverFillsTheBox()
    {
        byte[] image = Draw("#a { width: 100px; height: 60px; background: url(red.png) center / cover no-repeat }", "<div id=a></div>", Picture);

        Near(At(image, 1, 1), 255, 0, 0);
        Near(At(image, 98, 58), 255, 0, 0);
        Near(At(image, 101, 30), 0, 0, 0);
    }

    [Fact]
    public void LayersGradientsNoneAndTheDecorator()
    {
        byte[] image = Draw("""
            div { width: 100px; height: 20px }
            #a { background: url(red.png) no-repeat left top / 20px 20px, linear-gradient(to right, #0000ff, #0000ff) }
            #b { background: url(red.png) } #b.off { background: none }
            #c { decorator: linear-gradient(to right, #00ff00, #00ff00); background-color: red }
            #d { background-image: linear-gradient(to right, #00ff00, #00ff00) } #d.off { background-image: none }
            """, "<div id=a></div><div id=b class=off></div><div id=c></div><div id=d class=off></div>", Picture);

        Near(At(image, 10, 10), 255, 0, 0);
        Near(At(image, 60, 10), 0, 0, 255);
        Near(At(image, 10, 30), 0, 0, 0);
        Near(At(image, 10, 50), 0, 255, 0);
        Near(At(image, 10, 70), 0, 0, 0);
    }

    [Fact]
    public void OpacityAppliesToEachThingDrawn()
    {
        byte[] image = Draw("""
            div { width: 40px; height: 20px } #p, #q { opacity: 0.5; background: white } #a { background: red } #b { background: red; opacity: 1 }
            """, "<div id=p><div id=a></div></div><div id=q><div id=b></div></div>");

        // A browser draws the element as one picture and shows it half: (128, 0, 0) for both. Here the parent's white shows through the child, and a
        // child that sets opacity replaces its parent's.
        Near(At(image, 20, 10), 191, 64, 64, 3);
        Near(At(image, 20, 30), 255, 0, 0);
    }

    [Fact]
    public void WhatAHalfOpaqueElementContainsIsHalfOpaque()
    {
        byte[] image = Draw("#p { opacity: 0.5 } #a { width: 40px; height: 40px; background: white }", "<div id=p><div id=a></div></div>");

        Near(At(image, 20, 20), 128, 128, 128);
    }
}
