using System;
using System.IO;
using Weft.Native.Tests;
using Weft.Reflection;
using Weft.Scripting;
using Xunit;
using Flecs = Weft.Native.Flecs.Ecs;
using Lua = Weft.Native.Luau.Lua;

namespace Weft.Host.Tests;

/// <summary>Font families (<c>.wfnt</c>) as a game's scripts load them: <c>ui:load_font_family</c> over the files of a package. The font is one the UI embeds, written into the game's folder.</summary>
public sealed class FontFamilyScriptTests : IDisposable
{
    private const string Family = "<FontFamily version=\"1\" uid=\"uid://4k2m9x7q1w3zh\" name=\"Core Sans\"><Face file=\"mod://core/fonts/regular.ttf\"/><Face file=\"mod://core/fonts/bold.ttf\" weight=\"bold\"/><Fallback ref=\"mod://core/fonts/more.wfnt\"/></FontFamily>";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "weft-font-asset-" + Guid.NewGuid().ToString("N")).Replace('\\', '/');

    public FontFamilyScriptTests()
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

    private static byte[] Inter(string face)
    {
        using Stream stream = typeof(Weft.UI.UiSystem).Assembly.GetManifestResourceStream($"Weft.UI.Fonts.Inter-{face}.ttf") ?? throw new InvalidOperationException("the default font is not embedded");
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    private string Write(string relative, byte[] bytes)
    {
        string path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private string Write(string relative, string text) => Write(relative, System.Text.Encoding.UTF8.GetBytes(text));

    private string Game(string script)
    {
        Write("game/packages/core/mod.wmod", "<Mod id=\"core\" version=\"1.0.0\"><Script path=\"main.luau\"/></Mod>");
        Write("game/packages/core/fonts/regular.ttf", Inter("Regular"));
        Write("game/packages/core/fonts/bold.ttf", Inter("Bold"));
        Write("game/packages/core/fonts/italic.ttf", Inter("Italic"));
        Write("game/packages/core/fonts/core.wfnt", Family);
        Write("game/packages/core/fonts/more.wfnt", "<FontFamily version=\"1\" name=\"More\"><Face file=\"mod://core/fonts/italic.ttf\" style=\"italic\"/></FontFamily>");
        Write("game/packages/core/main.luau", script);
        return Path.Combine(_root, "game").Replace('\\', '/');
    }

    private string User => Path.Combine(_root, "user").Replace('\\', '/');

    [Fact]
    public void AScriptOfTheGameLoadsAFontFamilyOfAPackageByPathAndByUid()
    {
        string game = Game("""
            local byPath = ui:load_font_family("mod://core/fonts/core.wfnt")
            local ok, err = pcall(function() return ui:load_font_family("mod://core/fonts/gone.wfnt") end)
            local doc = ui:load_document_text("<rml><body><span id='t' style='font-family: Core Sans; font-size: 20px'>Hello, world</span></body></rml>")
            doc:show()
            ui:update(0.016)
            fs.write_text("user://report.txt", string.format("%s|%s|%s", byPath, tostring(ok), tostring(doc:by_id("t"):rect() ~= nil)))
            """);

        using ScriptSession session = ScriptSession.StartGame(game, User);

        string[] report = File.ReadAllText(Path.Combine(User, "report.txt")).Split('|');
        Assert.Equal("Core Sans", report[0]);
        Assert.Equal("false", report[1]);
    }

    [Fact]
    public void ALoadReturnsTheNameAndTheUidFindsTheSameFile()
    {
        string game = Game("local x = 1");

        using ScriptSession session = ScriptSession.StartGame(game, User);

        Assert.Equal("Core Sans", session.Ui.LoadFontFamily("mod://core/fonts/core.wfnt"));
        Assert.Equal("Core Sans", session.Ui.LoadFontFamily("mod://core/fonts/core.wfnt|uid://4k2m9x7q1w3zh"));
    }

    [Fact]
    public void ABrokenFamilyIsAScriptErrorWithItsMessage()
    {
        string game = Game("local x = 1");
        Write("game/packages/core/fonts/bad.wfnt", "<FontFamily name=\"Bad\"><Face file=\"mod://core/fonts/regular.ttf\"/><Fallback ref=\"mod://core/fonts/bad.wfnt\"/></FontFamily>");

        using ScriptSession session = ScriptSession.StartGame(game, User);

        Assert.Contains("circle", Assert.Throws<ValueException>(() => session.Ui.LoadFontFamily("mod://core/fonts/bad.wfnt")).Message, StringComparison.Ordinal);
        Assert.Contains("is not a font family", Assert.Throws<ValueException>(() => session.Ui.LoadFontFamily("mod://core/mod.wmod")).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheDefinitionsGiveTheUiItsLoadFontFamily()
    {
        _ = Game("local x = 1");
        using ScriptSession session = ScriptSession.StartGame(Path.Combine(_root, "game").Replace('\\', '/'), User);

        string text = DefinitionWriter.Write();

        Assert.Contains("function load_font_family(self, reference: string): string", text, StringComparison.Ordinal);
    }
}
