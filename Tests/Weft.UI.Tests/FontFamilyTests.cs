using System;
using System.Collections.Generic;
using System.IO;
using Weft.Reflection;
using Xunit;

namespace Weft.UI.Tests;

/// <summary>Font families (<c>.wfnt</c>) loaded into the UI: the faces a document can use, the fallbacks, and what is refused. The fonts are the ones the UI embeds and a small pixel font the native tests use.</summary>
[Collection("gpu")]
public sealed class FontFamilyTests
{
    private static byte[] Inter(string face)
    {
        using Stream stream = typeof(UiSystem).Assembly.GetManifestResourceStream($"Weft.UI.Fonts.Inter-{face}.ttf") ?? throw new InvalidOperationException("the default font is not embedded");
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    private static byte[] Pixel() => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "fonts", "ProggyClean.ttf"));

    private static void Fonts(UiRig rig)
    {
        rig.Write("fonts/game-regular.ttf", Inter("Regular"));
        rig.Write("fonts/game-bold.ttf", Inter("Bold"));
        rig.Write("fonts/game-italic.otf", Inter("Italic")); // the extension is the document's rule; RmlUi reads the bytes
        rig.Write("fonts/pixel.ttf", Pixel());
    }

    private const string Game = """
        <FontFamily version="1" name="Game Sans">
          <Face file="res://fonts/game-regular.ttf"/>
          <Face file="res://fonts/game-bold.ttf" weight="bold"/>
          <Face file="res://fonts/game-italic.otf" style="italic"/>
        </FontFamily>
        """;

    private static float Width(UiRig rig, string style, string text = "Hello, world")
    {
        UiElement document = rig.Show($"<!DOCTYPE html><body><span id=\"t\" style=\"font-size: 20px; {style}\">{text}</span></body>");
        float width = document.ById("t")!.Rect().Width;
        document.Close();
        return width;
    }

    [Fact]
    public void AFamilyGivesDocumentsItsFacesUnderItsName()
    {
        using var rig = new UiRig(400, 200);
        Fonts(rig);
        rig.Write("fonts/game.wfnt", Game);

        string name = rig.Ui.LoadFontFamily("res://fonts/game.wfnt");

        Assert.Equal("Game Sans", name);
        float interRegular = Width(rig, "font-family: Inter");
        float interBold = Width(rig, "font-family: Inter; font-weight: bold");
        float interItalic = Width(rig, "font-family: Inter; font-style: italic");
        Assert.Equal(interRegular, Width(rig, "font-family: 'Game Sans'"));
        Assert.Equal(interBold, Width(rig, "font-family: 'Game Sans'; font-weight: bold"));
        Assert.Equal(interItalic, Width(rig, "font-family: 'Game Sans'; font-style: italic"));
        Assert.True(interBold > interRegular);
    }

    [Fact]
    public void ALoadedFamilyIsNotLoadedAgainAndAPathWithAStaleUidIsFine()
    {
        using var rig = new UiRig(400, 200);
        Fonts(rig);
        rig.Write("fonts/game.wfnt", Game);

        Assert.Equal("Game Sans", rig.Ui.LoadFontFamily("res://fonts/game.wfnt"));
        Assert.Equal("Game Sans", rig.Ui.LoadFontFamily("res://fonts/game.wfnt"));
        Assert.Equal("Game Sans", rig.Ui.LoadFontFamily("res://fonts/game.wfnt|uid://4k2m9x7q1w3ze"));

        Assert.Equal(Width(rig, "font-family: Inter"), Width(rig, "font-family: 'Game Sans'"));
    }

    [Fact]
    public void AFamilyThatGainsAFaceAddsOnlyThatFace()
    {
        using var rig = new UiRig(400, 200);
        Fonts(rig);
        rig.Write("fonts/game.wfnt", "<FontFamily name=\"Grow\"><Face file=\"res://fonts/game-regular.ttf\"/></FontFamily>");
        rig.Ui.LoadFontFamily("res://fonts/game.wfnt");
        rig.Write("fonts/game.wfnt", "<FontFamily name=\"Grow\"><Face file=\"res://fonts/game-regular.ttf\"/><Face file=\"res://fonts/game-bold.ttf\" weight=\"bold\"/></FontFamily>");

        rig.Ui.LoadFontFamily("res://fonts/game.wfnt");

        Assert.Equal(Width(rig, "font-family: Inter; font-weight: bold"), Width(rig, "font-family: Grow; font-weight: bold"));
    }

    [Fact]
    public void AFallbackFontSuppliesTheCharactersTheFacesLack()
    {
        using var rig = new UiRig(400, 200);
        Fonts(rig);
        const string arrows = "&#x2192;&#x2192;&#x2192;";
        rig.Write("fonts/plain.wfnt", "<FontFamily name=\"Plain\"><Face file=\"res://fonts/pixel.ttf\"/></FontFamily>");
        rig.Write("fonts/fallback.wfnt", "<FontFamily name=\"Fallback\"><Face file=\"res://fonts/pixel.ttf\"/><Fallback ref=\"res://fonts/game.wfnt\"/><Fallback ref=\"res://fonts/game-bold.ttf\"/></FontFamily>");
        rig.Write("fonts/game.wfnt", Game);

        float inter = Width(rig, "font-family: Inter", arrows);
        rig.Ui.LoadFontFamily("res://fonts/plain.wfnt");
        float without = Width(rig, "font-family: Plain", arrows);
        string name = rig.Ui.LoadFontFamily("res://fonts/fallback.wfnt");
        float with = Width(rig, "font-family: Fallback", arrows);

        Assert.Equal("Fallback", name);
        Assert.True(inter > 0);
        Assert.True(with > without, $"the arrows are {without} wide without a fallback and {with} with one");
        Assert.Equal(inter, with);
    }

    [Fact]
    public void WhatCannotBeLoadedIsAnErrorThatNamesIt()
    {
        using var rig = new UiRig(400, 200);
        Fonts(rig);
        rig.Write("fonts/junk.ttf", "this is not a font");
        rig.Write("fonts/notes.txt", "x");
        rig.Write("fonts/junk.wfnt", "<FontFamily name=\"Junk\"><Face file=\"res://fonts/junk.ttf\"/></FontFamily>");
        rig.Write("fonts/missing.wfnt", "<FontFamily name=\"Missing\"><Face file=\"res://fonts/nothing.ttf\"/></FontFamily>");
        rig.Write("fonts/broken.wfnt", "<FontFamily name=\"Broken\"/>");
        rig.Write("fonts/a.wfnt", "<FontFamily name=\"A\"><Face file=\"res://fonts/game-regular.ttf\"/><Fallback ref=\"res://fonts/b.wfnt\"/></FontFamily>");
        rig.Write("fonts/b.wfnt", "<FontFamily name=\"B\"><Face file=\"res://fonts/game-bold.ttf\"/><Fallback ref=\"res://fonts/a.wfnt\"/></FontFamily>");

        Assert.Contains("junk.ttf", Assert.Throws<ValueException>(() => rig.Ui.LoadFontFamily("res://fonts/junk.wfnt")).Message, StringComparison.Ordinal);
        Assert.Contains("nothing.ttf", Assert.Throws<ValueException>(() => rig.Ui.LoadFontFamily("res://fonts/missing.wfnt")).Message, StringComparison.Ordinal);
        Assert.Contains("broken.wfnt", Assert.Throws<ValueException>(() => rig.Ui.LoadFontFamily("res://fonts/broken.wfnt")).Message, StringComparison.Ordinal);
        Assert.Contains("circle", Assert.Throws<ValueException>(() => rig.Ui.LoadFontFamily("res://fonts/a.wfnt")).Message, StringComparison.Ordinal);
        Assert.Contains("does not exist", Assert.Throws<ValueException>(() => rig.Ui.LoadFontFamily("res://fonts/absent.wfnt")).Message, StringComparison.Ordinal);
        Assert.Contains("not a font family", Assert.Throws<ValueException>(() => rig.Ui.LoadFontFamily("res://fonts/notes.txt")).Message, StringComparison.Ordinal);
        Assert.Contains("not an asset reference", Assert.Throws<ValueException>(() => rig.Ui.LoadFontFamily("a|b|c")).Message, StringComparison.Ordinal);
        Assert.Throws<ValueException>(() => rig.Ui.LoadFontFamily(""));
    }

    [Fact]
    public void AFaceOfAFamilyThatHasThatWeightAndStyleAlreadyIsSkippedAndTheOldOneStays()
    {
        using var rig = new UiRig(400, 200);
        Fonts(rig);
        rig.Write("fonts/inter.wfnt", "<FontFamily name=\"Inter\"><Face file=\"res://fonts/pixel.ttf\"/></FontFamily>");

        float before = Width(rig, "font-family: Inter");
        Assert.Equal("Inter", rig.Ui.LoadFontFamily("res://fonts/inter.wfnt")); // the regular face of Inter is the UI's already: the pixel font does not replace it

        Assert.Equal(before, Width(rig, "font-family: Inter"));
    }

    [Fact]
    public void TheFamilyIsAScriptMethodOfTheUi()
    {
        using var rig = new ScriptedRig(400, 200);
        Fonts(rig.Rig);
        rig.Rig.Write("fonts/game.wfnt", Game);

        IReadOnlyList<Value> result = rig.Run("return ui:load_font_family('res://fonts/game.wfnt')");
        Exception? error = Record.Exception(() => rig.Run("ui:load_font_family('res://nothing.wfnt')"));

        Assert.Equal("Game Sans", result[0].ToStringValue());
        Assert.NotNull(error);
        Assert.Contains("does not exist", error.Message, StringComparison.Ordinal);
    }
}
