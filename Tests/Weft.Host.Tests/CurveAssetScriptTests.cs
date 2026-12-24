using System;
using System.IO;
using Weft.Core.Numerics;
using Weft.Native.Tests;
using Weft.Reflection;
using Weft.Scripting;
using Xunit;
using Flecs = Weft.Native.Flecs.Ecs;
using Lua = Weft.Native.Luau.Lua;

namespace Weft.Host.Tests;

/// <summary>Curve assets (<c>.wcur</c>) as a game's scripts load them: <c>assets:load_curve</c> over the files of a package, and a tween that eases with the curve it returns.</summary>
public sealed class CurveAssetScriptTests : IDisposable
{
    private const string Pulse = "mod://core/curves/pulse.wcur";

    private const string PulseText = "<Curve version=\"1\" uid=\"uid://4k2m9x7q1w3zg\" postWrap=\"loop\"><Key time=\"0\" value=\"0\" out=\"2\" interpolation=\"cubic\"/><Key time=\"0.5\" value=\"1\" interpolation=\"cubic\"/><Key time=\"1\" value=\"0\"/></Curve>";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "weft-curve-asset-" + Guid.NewGuid().ToString("N")).Replace('\\', '/');

    public CurveAssetScriptTests()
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
        Write("game/packages/core/curves/pulse.wcur", PulseText);
        Write("game/packages/core/main.luau", script);
        return Path.Combine(_root, "game").Replace('\\', '/');
    }

    private string User => Path.Combine(_root, "user").Replace('\\', '/');

    [Fact]
    public void AScriptOfTheGameLoadsACurveOfAPackageByPathAndByUidAndEvaluatesIt()
    {
        string game = Game($$"""
            local byPath = assets:load_curve("{{Pulse}}")
            local byUid = assets:load_curve("uid://4k2m9x7q1w3zg")
            fs.write_text("user://report.txt", string.format("%.3f %.3f %.3f %d %s", byPath:evaluate(0.25), byPath:evaluate(1.75), byUid:evaluate(0.5), byPath.key_count, tostring(byPath == byUid)))
            """);

        using ScriptSession session = ScriptSession.StartGame(game, User);

        Assert.Equal("0.625 0.500 1.000 3 false", File.ReadAllText(Path.Combine(User, "report.txt"))); // 1.75 loops to 0.75; two loads are two objects
    }

    [Fact]
    public void ACurveFromAnAssetEasesATweenOfTheGame()
    {
        string game = Game($$"""
            local ease = assets:load_curve("{{Pulse}}")
            tween.value(0, 100, 1, function(v) fs.write_text("user://seen.txt", string.format("%.3f", v)) end, { ease = ease })
            """);

        using ScriptSession session = ScriptSession.StartGame(game, User);
        for (int i = 0; i < 15; i++)
        {
            session.Progress(1f / 60);
            session.EndFrame();
        }

        Assert.Equal("62.500", File.ReadAllText(Path.Combine(User, "seen.txt"))); // a quarter of the way in time: the pulse is 0.625 there
        for (int i = 0; i < 15; i++)
        {
            session.Progress(1f / 60);
        }

        Assert.Equal("100.000", File.ReadAllText(Path.Combine(User, "seen.txt"))); // the pulse is 1 at the middle
        for (int i = 0; i < 31; i++)
        {
            session.Progress(1f / 60);
        }

        Assert.Equal("100.000", File.ReadAllText(Path.Combine(User, "seen.txt"))); // and the tween ends on its target, though the curve ends at 0
    }

    [Fact]
    public void LoadCurveGivesTheCurveAndRefusesWhatIsNotOne()
    {
        string game = Game("local x = 1");

        using ScriptSession session = ScriptSession.StartGame(game, User);
        Curve curve = session.Assets.LoadCurve(Pulse);

        Assert.Equal(3, curve.Keys.Count);
        Assert.Equal(CurveWrap.Loop, curve.PostWrap);
        Assert.Equal(0.625, curve.Evaluate(0.25), 12);

        Write("game/packages/core/curves/bad.wcur", "<Curve><Key time=\"1\" value=\"0\"/><Key time=\"0\" value=\"1\"/></Curve>");
        Assert.Contains("strictly increase", Assert.Throws<ValueException>(() => session.Assets.LoadCurve("mod://core/curves/bad.wcur")).Message, StringComparison.Ordinal);
        Assert.Contains("bad.wcur", Assert.Throws<ValueException>(() => session.Assets.LoadCurve("mod://core/curves/bad.wcur")).Message, StringComparison.Ordinal);
        Assert.Contains("does not exist", Assert.Throws<ValueException>(() => session.Assets.LoadCurve("mod://core/curves/gone.wcur")).Message, StringComparison.Ordinal);
        Assert.Contains("is not a curve asset", Assert.Throws<ValueException>(() => session.Assets.LoadCurve("mod://core/mod.wmod")).Message, StringComparison.Ordinal);
        Assert.Throws<ValueException>(() => session.Assets.LoadCurve("a|b|c"));
    }

    [Fact]
    public void ACurveThatWasEditedIsSeenAtTheNextLoad()
    {
        string game = Game("local x = 1");

        using ScriptSession session = ScriptSession.StartGame(game, User);
        Assert.Equal(0.625, session.Assets.LoadCurve(Pulse).Evaluate(0.25), 12);

        Write("game/packages/core/curves/pulse.wcur", PulseText.Replace("value=\"1\"", "value=\"3\"", StringComparison.Ordinal));

        Assert.Equal(3, session.Assets.LoadCurve(Pulse).Evaluate(0.5));
    }

    [Fact]
    public void TheDefinitionsDeclareWhatLoadsAnAsset()
    {
        _ = Game("local x = 1");
        using ScriptSession session = ScriptSession.StartGame(Path.Combine(_root, "game").Replace('\\', '/'), User);

        string text = DefinitionWriter.Write();

        Assert.Contains("function load_curve(self, reference: string): Curve", text, StringComparison.Ordinal);
        Assert.Contains("function load_strings(self, reference: string)", text, StringComparison.Ordinal);
        Assert.Contains("function load_font_family(self, reference: string): string", text, StringComparison.Ordinal);
        Assert.Contains("function load_physics_shape(self, reference: string): PhysicsShape", text, StringComparison.Ordinal);
        Assert.Contains("function load_physics_material(self, reference: string): PhysicsMaterial", text, StringComparison.Ordinal);
        Assert.Contains("function get_surface(self, entity: ", text, StringComparison.Ordinal);
        Assert.Contains("material: PhysicsMaterial?", text, StringComparison.Ordinal);
    }
}
