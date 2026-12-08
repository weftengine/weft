using System;
using System.Globalization;
using System.IO;
using System.Text;
using Weft.Content.Environments;
using Weft.Native.Tests;
using Weft.Rendering;
using Xunit;
using Flecs = Weft.Native.Flecs.Ecs;
using Lua = Weft.Native.Luau.Lua;

namespace Weft.Host.Tests;

/// <summary>Environment maps as a game uses them: <c>environments:load</c> over the files of a package, a <see cref="SkyEnvironment"/> set by a script, and the scene that keeps the map's path.</summary>
public sealed class SkyEnvironmentScriptTests : IDisposable
{
    private const string Map = "mod://core/sky/studio.hdr";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "weft-sky-script-" + Guid.NewGuid().ToString("N")).Replace('\\', '/');

    public SkyEnvironmentScriptTests()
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

    private string Write(string relative, byte[] bytes)
    {
        string path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private string Write(string relative, string text) => Write(relative, Encoding.UTF8.GetBytes(text));

    // A flat (not run-length encoded) 64x32 Radiance picture of one gray, 0.5: mantissa 128 with exponent 128.
    private static byte[] Gray()
    {
        byte[] header = Encoding.ASCII.GetBytes("#?RADIANCE\nFORMAT=32-bit_rle_rgbe\n\n-Y 32 +X 64\n");
        var bytes = new byte[header.Length + (64 * 32 * 4)];
        header.CopyTo(bytes, 0);
        bytes.AsSpan(header.Length).Fill(128);
        return bytes;
    }

    private string Game(string script)
    {
        Write("game/packages/core/mod.wmod", "<Mod id=\"core\" version=\"1.0.0\"><Script path=\"main.luau\"/></Mod>");
        Write("game/packages/core/sky/studio.hdr", Gray());
        Write("game/packages/core/main.luau", script);
        return Path.Combine(_root, "game").Replace('\\', '/');
    }

    private string User => Path.Combine(_root, "user").Replace('\\', '/');

    [Fact]
    public void AScriptMakesASkyOfAMapAndTheSceneKeepsTheMapsPath()
    {
        string game = Game($$"""
            local Light, Transform, SkyEnvironment = world:component("Light"), world:component("Transform"), world:component("SkyEnvironment")
            local sun = world:create_entity("sun")
            world:set(sun, Transform, { Position = Vector3(0, 0, 0), Rotation = Quat.axisAngle(Vector3(1, 0, 0), math.rad(-45)), Scale = Vector3(1, 1, 1) })
            world:set(sun, Light, { Color = Vector3(1, 1, 1), Intensity = 130000, Range = 0, InnerCone = 0, OuterCone = 0, Kind = 0 })
            local map = environments:load("{{Map}}")
            local missing = pcall(function() return environments:load("mod://core/sky/gone.hdr") end)
            local sky = world:create_entity("sky")
            world:set(sky, SkyEnvironment, { Source = 1, Map = map, BrightnessStops = 2, Rotation = 0.5, GroundAlbedo = Vector3(0.1, 0.2, 0.3) })
            local back = world:get(sky, SkyEnvironment)
            fs.write_text("user://report.txt", string.format("%d|%s|%d|%d", map, tostring(missing), back.Map, back.Source))
            """);

        string scene;
        using (ScriptSession session = ScriptSession.StartGame(game, User))
        {
            string[] report = File.ReadAllText(Path.Combine(User, "report.txt")).Split('|');
            uint id = uint.Parse(report[0], CultureInfo.InvariantCulture);
            Assert.NotEqual(0u, id);
            Assert.Equal("false", report[1]);
            Assert.Equal(report[0], report[2]);
            Assert.Equal("1", report[3]);

            EnvironmentData data = Assert.IsType<EnvironmentData>(session.Environments.Find(id));
            Assert.Equal(16, data.Size);
            Assert.Equal(0.5f, data.Texel(0, 0, 3, 3).X, 3);
            scene = session.World.SaveScene();
        }

        Assert.Contains("SkyEnvironment", scene, StringComparison.Ordinal);
        Assert.Contains(Map, scene, StringComparison.Ordinal);

        // Another run numbers its maps afresh: the scene finds the file again by its path.
        using ScriptSession again = ScriptSession.StartGame(game, User, runScripts: false, scene: scene);
        uint found = again.Environments.IdOf(Map);
        Assert.NotEqual(0u, found);
        Assert.Equal(Map, again.Environments.PathOf(found));
        Assert.Equal(scene, again.World.SaveScene());
    }

    [Fact]
    public void AMapThatDoesNotDecodeGivesNoSkyRatherThanAnError()
    {
        string game = Game("local x = 1");
        Write("game/packages/core/sky/short.hdr", Gray().AsSpan(0, 200).ToArray());

        using ScriptSession session = ScriptSession.StartGame(game, User);
        uint id = session.Environments.Load("mod://core/sky/short.hdr");

        Assert.Null(session.Environments.Find(id));
        Assert.Null(session.Environments.Find(id));
        Assert.Null(session.Environments.Find(0));
        Assert.True(session.Environments.Remove(id));
        Assert.Equal(0u, session.Environments.IdOf("mod://core/sky/short.hdr"));
    }
}
