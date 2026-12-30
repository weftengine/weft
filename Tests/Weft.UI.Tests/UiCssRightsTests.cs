using System;
using System.Linq;
using Weft.Content;
using Weft.Scripting;
using Xunit;

namespace Weft.UI.Tests;

/// <summary>
/// A style can name a file through custom properties, inheritance and data views. Whoever wrote a part of the text that names it must be allowed to
/// read it: here a mod may not read <c>secret</c> files, and the game may.
/// </summary>
[Collection("gpu")]
public sealed class UiCssRightsTests
{
    private const string Secret = "url(res://ui/secret.png)";

    private static ScriptedRig Rig()
    {
        var rig = new ScriptedRig(canAccessFile: (owner, path, _) => !owner.IsMod || !path.Contains("secret", StringComparison.Ordinal));
        rig.Rig.Write("ui/secret.png", Png.Encode(23, 11, new byte[23 * 11 * 4]));
        rig.Rig.Write("ui/open.png", Png.Encode(7, 7, new byte[7 * 7 * 4]));
        return rig;
    }

    private static void Frames(ScriptedRig rig, float seconds = 0.016f)
    {
        for (int i = 0; i < 3; i++)
        {
            rig.Ui.Update(seconds);
            rig.Ui.RenderContext();
        }
    }

    private static UiElement GameDocument(ScriptedRig rig, string css, string body, string bodyAttributes = "")
    {
        UiElement document = rig.Run($$"""
            local d = ui:load_document_text([==[<!DOCTYPE html><head><style>div, progress, img { display: block; width: 20px; height: 20px } {{css}}</style></head><body {{bodyAttributes}}>{{body}}</body>]==])
            d:show()
            return d
            """)[0].ToObject<UiElement>();
        rig.Vm.SetGlobal("game", document);
        return document;
    }

    private static void AsAMod(ScriptedRig rig, string script) => rig.Vm.Execute(rig.Vm.CreateOwner("some_mod", isMod: true), "=mod", script);

    private static void TheModWasRefused(ScriptedRig rig) =>
        Assert.Contains(rig.Problems, p => p.Contains("ui/secret.png is not a file", StringComparison.Ordinal));

    [Theory]
    [InlineData("Background-Image", Secret)]
    [InlineData("BACKGROUND", Secret)]
    [InlineData("DECORATOR", "image(res://ui/secret.png)")]
    [InlineData("Mask-Image", "image(res://ui/secret.png)")]
    [InlineData("FILL-IMAGE", "res://ui/secret.png")]
    public void AModsPropertyIsTheModsInAnySpelling(string property, string value)
    {
        using ScriptedRig rig = Rig();
        GameDocument(rig, "", "<div id=a></div><progress id=b value='0.5'></progress>");
        Frames(rig);

        AsAMod(rig, $"game:by_id('{(property == "FILL-IMAGE" ? "b" : "a")}'):set_property('{property}', '{value}')");
        Frames(rig);

        TheModWasRefused(rig);
    }

    [Theory]
    [InlineData("#a { background-image: var(--bg) }", "a", "--bg")]
    [InlineData("#a { background: var(--bg) }", "a", "--bg")]
    [InlineData("#a { background: var(--bg) no-repeat }", "p", "--bg")]
    [InlineData(":root { --bg: url(res://ui/open.png) } #p { --mid: var(--bg) } #a { background-image: var(--mid) }", "p", "--bg")]
    public void WhatASheetOfTheGameTakesFromAModIsTheMods(string css, string target, string property)
    {
        using ScriptedRig rig = Rig();
        GameDocument(rig, css, "<div id=p><div id=a></div></div>");
        Frames(rig);

        string value = property == "decorator" ? "image(res://ui/secret.png)" : Secret;
        AsAMod(rig, $"game:by_id('{target}'):set_property('{property}', '{value}')");
        Frames(rig);

        TheModWasRefused(rig);
    }

    [Theory]
    [InlineData("<div id=p><div id=a style='background-image: var(--bg)'></div></div>", Secret)]
    [InlineData("<div id=p><div id=a style='decorator: var(--bg)'></div></div>", "image(res://ui/secret.png)")]
    [InlineData("<div id=p><div id=a style='mask-image: var(--bg)'></div></div>", "image(res://ui/secret.png)")]
    [InlineData("<div id=p><progress id=a value='0.5' style='fill-image: var(--bg)'></progress></div>", "res://ui/secret.png")]
    public void ACustomPropertyOfAnAncestorKeepsItsWriter(string body, string value)
    {
        using ScriptedRig rig = Rig();
        GameDocument(rig, "", body);
        Frames(rig);

        AsAMod(rig, $"game:by_id('p'):set_property('--bg', '{value}')");
        Frames(rig);

        TheModWasRefused(rig);
    }

    [Theory]
    [InlineData("<div data-style-background-image='image'></div>", Secret)]
    [InlineData("<div data-style-background='image'></div>", Secret)]
    [InlineData("<div data-style-decorator='image'></div>", "image(res://ui/secret.png)")]
    [InlineData("<progress value='0.5' data-style-fill-image='image'></progress>", "res://ui/secret.png")]
    [InlineData("<div data-attr-style='image'></div>", "decorator: image(res://ui/secret.png)")]
    [InlineData("<div data-attr-style='image'></div>", "background-image: url(res://ui/secret.png)")]
    [InlineData("<img data-attr-src='image'/>", "res://ui/secret.png")]
    public void WhatADataViewOfAModsModelWritesIsTheMods(string body, string value)
    {
        using ScriptedRig rig = Rig();
        AsAMod(rig, $"ui:open_data_model('theirs', {{ image = '{value}' }})");

        GameDocument(rig, "", body, "data-model='theirs'");
        Frames(rig);

        TheModWasRefused(rig);
    }

    // What an animation or a transition puts together on the way has no sheet and no script of its own.
    [Theory]
    [InlineData("@keyframes k { from { decorator: image(var(--bg)) } to { decorator: image(var(--bg)) } } #a.go { animation: 10s linear infinite k }")]
    [InlineData("#a { decorator: image(res://ui/open.png); transition: decorator 10s linear } #a.go { decorator: image(var(--bg)) }")]
    public void AnAnimationKeepsTheWriterOfWhatItShows(string css)
    {
        using ScriptedRig rig = Rig();
        GameDocument(rig, ":root { --bg: res://ui/open.png } " + css, "<div id=p><div id=a></div></div>");
        Frames(rig);

        AsAMod(rig, "game:by_id('p'):set_property('--bg', 'res://ui/secret.png') game:by_id('a'):set_attribute('class', 'go')");
        // A step of the UI is at most 0.1 s: past the end of the 10 s transition.
        for (int step = 0; step < 40; step++)
        {
            Frames(rig, 0.1f);
        }

        TheModWasRefused(rig);
    }

    [Fact]
    public void AFontThatASheetOfAModNamesIsCheckedForTheMod()
    {
        using ScriptedRig rig = Rig();
        rig.Rig.Write("ui/secret.ttf", "not a font");

        AsAMod(rig, """
            ui:load_document_text("<!DOCTYPE html><head><style>@font-face { font-family: Theirs; src: url(res://ui/secret.ttf) }</style></head><body></body>")
            """);
        Frames(rig);

        Assert.Contains(rig.Problems, p => p.Contains("secret.ttf", StringComparison.Ordinal) && p.Contains("not a file", StringComparison.Ordinal));
    }

    // A div shows no fill-image of its own: what reads the file is the progress bar that takes it from the div.
    [Theory]
    [InlineData("#a { fill-image: inherit }", "res://ui/secret.png", true)]
    [InlineData("#a { color: red }", "res://ui/secret.png", false)]
    public void WhatIsInheritedFromAModIsTheMods(string css, string value, bool refused)
    {
        using ScriptedRig rig = Rig();
        GameDocument(rig, css, "<div id=p><progress id=a value='0.5'></progress></div>");
        Frames(rig);

        AsAMod(rig, $"game:by_id('p'):set_property('fill-image', '{value}')");
        Frames(rig);

        if (refused)
        {
            TheModWasRefused(rig);
        }
        else
        {
            Assert.Empty(rig.Problems);
        }
    }

    [Theory]
    [InlineData("#a { background-image: var(--bg) }", "--bg", Secret)]
    [InlineData("#a { background-image: inherit }", "background-image", Secret)]
    public void WhatTheGameNamesItselfIsShown(string css, string property, string value)
    {
        using ScriptedRig rig = Rig();
        GameDocument(rig, css, "<div id=p><div id=a></div></div>");
        rig.Run($"game:by_id('p'):set_property('{property}', '{value}')");
        // A mod that changes something else does not take the game's images away.
        AsAMod(rig, "game:by_id('a'):set_property('width', '21px')");
        Frames(rig);

        Assert.DoesNotContain(rig.Problems, p => p.Contains("is not a file", StringComparison.Ordinal));
    }
}
