using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using Weft.Content.Packs;
using Weft.Native.Tests;
using Weft.Reflection;
using Xunit;
using Flecs = Weft.Native.Flecs.Ecs;
using Lua = Weft.Native.Luau.Lua;

namespace Weft.Host.Tests;

/// <summary>A session that ended, or did not start, leaves nothing behind: an engine object that is not destroyed is kept by the table of all of them for the life of the process, with the files it reads.</summary>
public sealed class SessionEndTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "weft-end-" + Guid.NewGuid().ToString("N")).Replace('\\', '/');

    public SessionEndTests()
    {
        NativeRequirements.Require(typeof(Lua).Assembly, "luau");
        NativeRequirements.Require(typeof(Flecs).Assembly, "flecs");
        Write("game/packages/base/mod.wmod", "<Mod id=\"base\" version=\"1.0.0\"><Script path=\"scripts/main.luau\"/></Mod>");
        Script("return nil");
        Directory.CreateDirectory(_root + "/user");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private void Write(string file, string text)
    {
        string path = Path.Combine(_root, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private void Script(string source) => Write("game/packages/base/scripts/main.luau", source);

    private ScriptSession Game(bool runScripts, bool watch = false) => ScriptSession.StartGame(_root + "/game", _root + "/user", watch: watch, runScripts: runScripts);

    private ScriptSession Single() => ScriptSession.Start(_root + "/game/packages/base/scripts/main.luau");

    [Theory]
    [InlineData("game")]
    [InlineData("watched")]
    [InlineData("edited")]
    [InlineData("single")]
    public void ASessionThatEndsDestroysAllItMade(string kind)
    {
        int before = EngineObject.LiveCount;
        WeakReference files = Run(kind);
        Assert.Equal(before, EngineObject.LiveCount);

        for (int i = 0; i < 10 && files.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        Assert.False(files.IsAlive);
    }

    [MethodImpl(MethodImplOptions.NoInlining)] // so that no local of it keeps the session
    private WeakReference Run(string kind)
    {
        using ScriptSession session = kind == "single" ? Single() : Game(kind != "edited", kind == "watched");
        session.Progress(1f / 60);
        session.EndFrame();
        List<object> parts = [.. typeof(ScriptSession).GetProperties().Where(p => p.PropertyType.IsAssignableTo(typeof(EngineObject))).Select(p => p.GetValue(session)!)];
        session.Dispose();
        Assert.Empty(parts.Cast<EngineObject>().Where(part => !part.IsDestroyed).Select(part => part.GetType().Name));
        return new WeakReference(session.World.Files);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASessionThatDoesNotStartDestroysAllItMade(bool oneScript)
    {
        Script("error('not today')");
        int before = EngineObject.LiveCount;
        Assert.ThrowsAny<Exception>(() => oneScript ? Single() : Game(runScripts: true));
        Assert.Equal(before, EngineObject.LiveCount);
    }

    [Fact]
    public void AStartThatStopsAtAWrongPackClosesTheOnesBeforeIt()
    {
        string good = _root + "/game/data/a.wpak";
        Directory.CreateDirectory(_root + "/game/data");
        using (var writer = new PackWriter(good))
        {
            writer.Add("a.txt", [1, 2, 3]);
            writer.Finish();
        }

        using (ScriptSession session = Game(runScripts: true))
        {
            Assert.Throws<IOException>(() => File.Open(good, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose()); // the session has it open
        }

        Write("game/data/b.wpak", "not a pack");
        int before = EngineObject.LiveCount;
        Assert.ThrowsAny<Exception>(() => Game(runScripts: true));
        File.Open(good, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose();
        Assert.Equal(before, EngineObject.LiveCount);
    }
}
