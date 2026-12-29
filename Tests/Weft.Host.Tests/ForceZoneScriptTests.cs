using System;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using Weft.Ecs;
using Weft.Native.Tests;
using Weft.Physics;
using Weft.Reflection;
using Xunit;
using Flecs = Weft.Native.Flecs.Ecs;
using Lua = Weft.Native.Luau.Lua;

namespace Weft.Host.Tests;

/// <summary>A Luau script setting and reading the <see cref="ForceZone"/> component and saving it in a scene.</summary>
public sealed class ForceZoneScriptTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "weft-forcezone-script-" + Guid.NewGuid().ToString("N")).Replace('\\', '/');

    public ForceZoneScriptTests()
    {
        RuntimeHelpers.RunModuleConstructor(typeof(ForceZone).Module.ModuleHandle);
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
            // scratch folder
        }
    }

    private string User => Path.Combine(_root, "user").Replace('\\', '/');

    private string WriteGame(string script)
    {
        string modDir = Path.Combine(_root, "game", "packages", "core");
        Directory.CreateDirectory(modDir);
        File.WriteAllText(Path.Combine(modDir, "mod.wmod"), "<Mod id=\"core\" version=\"1.0.0\"><Script path=\"main.luau\"/></Mod>", Encoding.UTF8);
        File.WriteAllText(Path.Combine(modDir, "main.luau"), script, Encoding.UTF8);
        return Path.Combine(_root, "game").Replace('\\', '/');
    }

    [Fact]
    public void AScriptSetsAndReadsForceZoneAndTheScenePreservesIt()
    {
        string game = WriteGame("""
            local Collider, ForceZone, Transform = world:component("Collider"), world:component("ForceZone"), world:component("Transform")
            local zone = world:create_entity("wind_tunnel")
            world:set(zone, Transform, { Position = Vector3(1, 2, 3), Rotation = Quat.axisAngle(Vector3(0, 1, 0), 0), Scale = Vector3(1, 1, 1) })
            world:set(zone, Collider, { Shape = 0, Size = Vector3(8, 6, 12), IsTrigger = true })
            world:set(zone, ForceZone, { Acceleration = Vector3(0, 15, 0), Wind = Vector3(4, 0, -2), WindStrength = 2.5, Pull = 6, PullRange = 10, GravityOff = true, LinearDrag = 0.5, AngularDrag = 0.25, Disabled = false })
            local back = world:get(zone, ForceZone)
            fs.write_text("user://report.txt", string.format("%.1f|%.1f|%.1f|%.1f|%s|%.2f", back.Acceleration.Y, back.Wind.X, back.WindStrength, back.Pull, tostring(back.GravityOff), back.AngularDrag))
            """);

        string scene;
        using (ScriptSession session = ScriptSession.StartGame(game, User))
        {
            string report = File.ReadAllText(Path.Combine(User, "report.txt"));
            Assert.Equal("15.0|4.0|2.5|6.0|true|0.25", report);

            Entity zone = session.World.Lookup("wind_tunnel");
            Assert.True(session.World.TryGet(zone, out ForceZone fz));
            Assert.Equal(new Vector3(0, 15, 0), fz.Acceleration);
            Assert.Equal(new Vector3(4, 0, -2), fz.Wind);
            Assert.Equal(2.5f, fz.WindStrength);
            Assert.Equal(6f, fz.Pull);
            Assert.Equal(10f, fz.PullRange);
            Assert.True(fz.GravityOff);
            Assert.Equal(0.5f, fz.LinearDrag);
            Assert.Equal(0.25f, fz.AngularDrag);
            Assert.False(fz.Disabled);

            scene = session.World.SaveScene();
        }

        Assert.Contains("ForceZone", scene, StringComparison.Ordinal);

        using ScriptSession reloaded = ScriptSession.StartGame(game, User, runScripts: false, scene: scene);
        Entity loadedZone = reloaded.World.Lookup("wind_tunnel");
        Assert.True(reloaded.World.TryGet(loadedZone, out ForceZone reloadedFz));
        Assert.Equal(new Vector3(0, 15, 0), reloadedFz.Acceleration);
        Assert.Equal(2.5f, reloadedFz.WindStrength);
        Assert.True(reloadedFz.GravityOff);
    }
}
