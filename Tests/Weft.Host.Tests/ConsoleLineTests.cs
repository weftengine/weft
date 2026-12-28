using System;
using System.IO;
using Weft.Native.Luau;
using Weft.Native.Tests;
using Weft.Scripting;
using Xunit;
using Flecs = Weft.Native.Flecs.Ecs;

namespace Weft.Host.Tests;

/// <summary>Lines of Luau that are run in a game from a console (<see cref="ScriptSession.RunConsoleLine"/>).</summary>
public sealed class ConsoleLineTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "weft-console-" + Guid.NewGuid().ToString("N")).Replace('\\', '/');
    private readonly ScriptSession _session;

    public ConsoleLineTests()
    {
        NativeRequirements.Require(typeof(Lua).Assembly, "luau");
        NativeRequirements.Require(typeof(Flecs).Assembly, "flecs");
        Directory.CreateDirectory(_root + "/game/packages/base/scripts");
        Directory.CreateDirectory(_root + "/user");
        File.WriteAllText(_root + "/game/packages/base/mod.wmod", "<Mod id=\"base\" version=\"1.0.0\"><Script path=\"scripts/main.luau\"/></Mod>");
        File.WriteAllText(_root + "/game/packages/base/scripts/main.luau", "return nil");
        _session = ScriptSession.StartGame(_root + "/game", _root + "/user");
    }

    public void Dispose()
    {
        _session.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    [Theory]
    [InlineData("1 + 2", "3")]
    [InlineData("1, 'two', nil", "1  two  nil")]
    [InlineData("{ 1, 'two', { 3 } }", "{ 1, \"two\", table")]
    [InlineData("{ speed = 2.5 }", "{ speed = 2.5 }")]
    [InlineData("vector.create(1, 2, 3)", "1, 2, 3")]
    public void AnExpressionGivesItsValue(string line, string expected) => Assert.StartsWith(expected, _session.RunConsoleLine(line), StringComparison.Ordinal);

    [Theory]
    [InlineData("local x = 4", "")]
    [InlineData("local x = 4; return x * 2", "8")]
    [InlineData("for i = 1, 3 do local _ = i end", "")]
    [InlineData("", "")]
    [InlineData("1 -- one", "1")]
    public void AStatementIsRunAndGivesWhatItReturns(string line, string expected) => Assert.Equal(expected, _session.RunConsoleLine(line));

    [Fact]
    public void AGlobalIsThereForTheNextLine()
    {
        Assert.Equal("", _session.RunConsoleLine("fox = 7"));
        Assert.Equal("8", _session.RunConsoleLine("fox + 1"));
    }

    [Fact]
    public void ItSeesTheWorldOfTheGame()
    {
        Weft.Reflection.Entity fox = _session.World.CreateEntity("Fox");
        Assert.Equal("true", _session.RunConsoleLine("world:lookup('Fox') ~= nil"));
        Assert.True(_session.World.IsAlive(fox));
    }

    [Theory]
    [InlineData("1 +")]
    [InlineData("error('no')")]
    [InlineData("nothing.here")]
    [InlineData("while true do end")]
    public void ALineThatFailsIsAnErrorAndTheNextOneRuns(string line)
    {
        ScriptException problem = Assert.Throws<ScriptException>(() => _session.RunConsoleLine(line));
        Assert.DoesNotContain("results", problem.Message, StringComparison.Ordinal);
        Assert.Equal("2", _session.RunConsoleLine("1 + 1"));
    }

    [Fact]
    public void ALongTableIsCut()
    {
        string text = _session.RunConsoleLine("table.create(40, 1)");
        Assert.EndsWith("and 8 more }", text, StringComparison.Ordinal);
    }
}
