using System;
using System.IO;
using Weft.Native.Tests;
using Weft.Reflection;
using Weft.Scripting;
using Xunit;
using Flecs = Weft.Native.Flecs.Ecs;
using Lua = Weft.Native.Luau.Lua;

namespace Weft.Host.Tests;

/// <summary>String tables (<c>.wloc</c>) as a game's scripts load them: <c>assets:load_strings</c> over the files of a package.</summary>
public sealed class StringTableScriptTests : IDisposable
{
    private const string French = "mod://core/text/fr.wloc";

    private const string FrenchText = "<Strings version=\"1\" uid=\"uid://4k2m9x7q1w3zh\" lang=\"fr\"><String id=\"menu.play\">Jouer</String><Plural id=\"coins\"><Form category=\"one\">{n} pièce</Form><Form category=\"other\">{n} pièces</Form></Plural></Strings>";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "weft-strings-asset-" + Guid.NewGuid().ToString("N")).Replace('\\', '/');

    public StringTableScriptTests()
    {
        NativeRequirements.Require(typeof(Lua).Assembly, "luau");
        NativeRequirements.Require(typeof(Flecs).Assembly, "flecs");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // a scratch folder: the next run's names differ
        }
    }

    private string Write(string relative, string text)
    {
        string path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private string Game(string script)
    {
        Write("game/packages/core/mod.wmod", "<Mod id=\"core\" version=\"1.0.0\"><Script path=\"main.luau\"/></Mod>");
        Write("game/packages/core/text/fr.wloc", FrenchText);
        Write("game/packages/core/main.luau", script);
        return Path.Combine(_root, "game").Replace('\\', '/');
    }

    private string User => Path.Combine(_root, "user").Replace('\\', '/');

    [Fact]
    public void AScriptOfTheGameLoadsAStringTableOfAPackageByPathAndByUid()
    {
        string game = Game($$"""
            local byPath = assets:load_strings("{{French}}")
            local byUid = assets:load_strings("uid://4k2m9x7q1w3zh")
            fs.write_text("user://report.txt", string.format("%s|%s|%s|%s", byPath["menu.play"], byUid["menu.play"], byPath["coins"], tostring(byPath["nothing"])))
            """);

        using ScriptSession session = ScriptSession.StartGame(game, User);

        Assert.Equal("Jouer|Jouer|{n} pièces|nil", File.ReadAllText(Path.Combine(User, "report.txt")));
    }

    [Fact]
    public void LoadStringsGivesTheTextsAndRefusesWhatIsNotATable()
    {
        string game = Game("local x = 1");

        using ScriptSession session = ScriptSession.StartGame(game, User);
        ScriptTable table = session.Assets.LoadStrings(French);

        Assert.Equal("Jouer", table.GetAt([DataPathSegment.Field("menu.play")]).ToStringValue());
        Assert.Equal("{n} pièces", table.GetAt([DataPathSegment.Field("coins")]).ToStringValue());

        Write("game/packages/core/text/bad.wloc", "<Strings lang=\"fr\"><String id=\"a\">{oops</String></Strings>");
        Assert.Contains("never closed", Assert.Throws<ValueException>(() => session.Assets.LoadStrings("mod://core/text/bad.wloc")).Message, StringComparison.Ordinal);
        Assert.Contains("bad.wloc", Assert.Throws<ValueException>(() => session.Assets.LoadStrings("mod://core/text/bad.wloc")).Message, StringComparison.Ordinal);
        Assert.Contains("does not exist", Assert.Throws<ValueException>(() => session.Assets.LoadStrings("mod://core/text/gone.wloc")).Message, StringComparison.Ordinal);
        Assert.Contains("is not a string table", Assert.Throws<ValueException>(() => session.Assets.LoadStrings("mod://core/mod.wmod")).Message, StringComparison.Ordinal);
        Assert.Throws<ValueException>(() => session.Assets.LoadStrings("a|b|c"));
    }

    [Fact]
    public void ATableThatWasEditedIsSeenAtTheNextLoad()
    {
        string game = Game("local x = 1");

        using ScriptSession session = ScriptSession.StartGame(game, User);
        ScriptTable before = session.Assets.LoadStrings(French);
        Assert.Equal("Jouer", before.GetAt([DataPathSegment.Field("menu.play")]).ToStringValue());

        Write("game/packages/core/text/fr.wloc", FrenchText.Replace("Jouer", "Lancer", StringComparison.Ordinal));

        ScriptTable after = session.Assets.LoadStrings(French);
        Assert.Equal("Lancer", after.GetAt([DataPathSegment.Field("menu.play")]).ToStringValue());
    }

    [Fact]
    public void TheDefinitionsGiveTheAssetLibraryItsLoadStrings()
    {
        _ = Game("local x = 1");
        using ScriptSession session = ScriptSession.StartGame(Path.Combine(_root, "game").Replace('\\', '/'), User);

        string text = DefinitionWriter.Write();

        Assert.Contains("function load_strings(self, reference: string)", text, StringComparison.Ordinal);
    }
}
