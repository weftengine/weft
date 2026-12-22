using System;
using System.IO;
using System.Numerics;
using System.Text;
using Weft.Native.Tests;
using Weft.Rendering;
using Xunit;
using Flecs = Weft.Native.Flecs.Ecs;
using Lua = Weft.Native.Luau.Lua;

namespace Weft.Host.Tests;

/// <summary>The <see cref="GiVolume"/> component as a game uses it: set and read by a script, saved in a scene and loaded again, with a scene that leaves its fields out getting the defaults.</summary>
public sealed class GiVolumeScriptTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "weft-gi-script-" + Guid.NewGuid().ToString("N")).Replace('\\', '/');

    public GiVolumeScriptTests()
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
        File.WriteAllBytes(path, Encoding.UTF8.GetBytes(text));
        return path;
    }

    private string Game(string script)
    {
        Write("game/packages/core/mod.wmod", "<Mod id=\"core\" version=\"1.0.0\"><Script path=\"main.luau\"/></Mod>");
        Write("game/packages/core/main.luau", script);
        return Path.Combine(_root, "game").Replace('\\', '/');
    }

    private string User => Path.Combine(_root, "user").Replace('\\', '/');

    [Fact]
    public void AScriptSetsAndReadsAVolumeAndTheSceneKeepsItsFields()
    {
        string game = Game("""
            local Transform, GiVolume = world:component("Transform"), world:component("GiVolume")
            local room = world:create_entity("room")
            world:set(room, Transform, { Position = Vector3(1, 2, 3), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
            world:set(room, GiVolume, { Size = Vector3(30, 14, 14), ProbeSpacing = 1.5, RaysPerProbe = 64, Hysteresis = 0.9, NormalBias = 0.3, ViewBias = 0.4, Priority = 2, Disabled = false })
            local back = world:get(room, GiVolume)
            fs.write_text("user://report.txt", string.format("%g|%g|%g|%d|%g|%g|%g|%d|%s", back.Size.X, back.Size.Y, back.Size.Z, back.RaysPerProbe, back.ProbeSpacing, back.Hysteresis, back.NormalBias, back.Priority, tostring(back.Disabled)))
            """);

        string scene;
        using (ScriptSession session = ScriptSession.StartGame(game, User))
        {
            string[] report = File.ReadAllText(Path.Combine(User, "report.txt")).Split('|');
            Assert.Equal(["30", "14", "14", "64", "1.5", "0.9", "0.3", "2", "false"], report);
            scene = session.World.SaveScene();
        }

        Assert.Contains("GiVolume", scene, StringComparison.Ordinal);
        Assert.Contains("ProbeSpacing", scene, StringComparison.Ordinal);
        Assert.DoesNotContain("JSON", scene, StringComparison.OrdinalIgnoreCase);

        // Another run loads the same scene and saves it as it was.
        using ScriptSession again = ScriptSession.StartGame(game, User, runScripts: false, scene: scene);
        Assert.Equal(scene, again.World.SaveScene());
    }

    [Fact]
    public void AVolumeThatLeavesItsFieldsOutIsTheDefaultOneAndNotADisabledOne()
    {
        string game = Game("""
            local GiVolume = world:component("GiVolume")
            local room = world:create_entity("room")
            world:set(room, GiVolume, {})
            local back = world:get(room, GiVolume)
            fs.write_text("user://report.txt", string.format("%g|%g|%g|%g|%d|%s", back.Size.X, back.Size.Y, back.Size.Z, back.ProbeSpacing, back.RaysPerProbe, tostring(back.Disabled)))
            """);

        using ScriptSession session = ScriptSession.StartGame(game, User);
        string[] report = File.ReadAllText(Path.Combine(User, "report.txt")).Split('|');
        // Zero is the usual value of every field (the file of a scene leaves out what it does not say).
        Assert.Equal(["0", "0", "0", "0", "0", "false"], report);

        // What the editor puts in a volume that is just added: the usual one.
        GiVolume usual = GiVolume.Default;
        Assert.Equal(new Vector3(10f, 5f, 10f), usual.Size);
        Assert.Equal(1.5f, usual.ProbeSpacing);
        Assert.Equal(128, usual.RaysPerProbe);
        Assert.False(usual.Disabled);
    }
}
