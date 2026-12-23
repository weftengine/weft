using System;
using System.IO;
using System.Text;
using Weft.Core.Graphics;
using Weft.Native.Tests;
using Xunit;
using Flecs = Weft.Native.Flecs.Ecs;
using Jolt = Weft.Native.Jolt.Jolt;
using Lua = Weft.Native.Luau.Lua;

namespace Weft.Host.Tests;

/// <summary>The shape queries of the <c>physics</c> global in a running game: a scene with colliders, and a script that asks each query with the table descriptions and the options.</summary>
public sealed class PhysicsQueryScriptTests : IDisposable
{
    private const float Frame = 1f / 64;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "weft-physics-queries-" + Guid.NewGuid().ToString("N")).Replace('\\', '/');

    public PhysicsQueryScriptTests()
    {
        NativeRequirements.Require(typeof(Lua).Assembly, "luau");
        NativeRequirements.Require(typeof(Flecs).Assembly, "flecs");
        NativeRequirements.Require(typeof(Jolt).Assembly, "jolt");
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

    private string User => Path.Combine(_root, "user").Replace('\\', '/');

    private string Game(string script)
    {
        Write("game/packages/core/mod.wmod", "<Mod id=\"core\" version=\"1.0.0\"><Script path=\"main.luau\"/></Mod>");
        Write("game/packages/core/main.luau", script);
        return Path.Combine(_root, "game").Replace('\\', '/');
    }

    private void Write(string relative, string text)
    {
        string path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Encoding.UTF8.GetBytes(text));
    }

    // A floor (its top at y = 0), a wall (its face at x = 4.5), a pane of glass in front of it on layer 2 (x = 3), a trigger zone on the other side, and a player: a standing capsule.
    private const string Scene = """
        <?xml version="1.0" encoding="utf-8"?>
        <Scene version="2">
          <Entity id="1" name="floor">
            <Transform Position="0 -0.5 0" Rotation="0 0 0 1" Scale="1 1 1"/>
            <Collider Size="40 1 40"/>
          </Entity>
          <Entity id="2" name="wall">
            <Transform Position="5 1 0" Rotation="0 0 0 1" Scale="1 1 1"/>
            <Collider Size="1 2 4"/>
          </Entity>
          <Entity id="3" name="glass">
            <Transform Position="3 1 0" Rotation="0 0 0 1" Scale="1 1 1"/>
            <Collider Size="0.1 2 4" Layer="2"/>
          </Entity>
          <Entity id="4" name="zone">
            <Transform Position="-5 1 0" Rotation="0 0 0 1" Scale="1 1 1"/>
            <Collider Size="4 2 4" IsTrigger="true"/>
          </Entity>
          <Entity id="5" name="player">
            <Transform Position="0 1 0" Rotation="0 0 0 1" Scale="1 1 1"/>
            <Collider Shape="2" Radius="0.4" Height="1.8"/>
          </Entity>
        </Scene>
        """;

    private static void RunUntil(ScriptSession session, Func<bool> done)
    {
        for (int i = 0; i < 2000 && !done(); i++)
        {
            session.Progress(Frame);
            session.EndFrame();
        }

        Assert.True(done(), "the script did not finish");
    }

    [Fact]
    public void EveryQueryAnswersAScriptThatDescribesShapesAndOptionsAsTables()
    {
        string game = Game("""
            task.spawn(function()
              task.wait()
              local ok, err = pcall(function()
                local lines = {}
                local function say(...) table.insert(lines, string.format(...)) end
                local player = world:lookup("player")
                local wall = world:lookup("wall")
                local glass = world:lookup("glass")
                local zone = world:lookup("zone")
                local here = Vector3(0, 1, 0)

                -- A ground check: a capsule cast down from the player's feet, passing through the player itself.
                local ground = physics:cast({ kind = "capsule", radius = 0.3, height = 1.8 }, here, Vector3(0, -1, 0), 1, { ignore = { player } })
                say("ground %s %.2f", tostring(ground ~= nil and ground.entity == world:lookup("floor")), ground and ground.distance or -1)

                -- A laser through the glass: both hits, or only the wall when the mask leaves the glass's layer out.
                local laser = physics:raycast_all(here, Vector3(1, 0, 0), 20, { ignore = { player } })
                say("laser %d %s %s %.2f", #laser, tostring(laser[1].entity == glass), tostring(laser[2].entity == wall), laser[2].distance)
                local past = physics:raycast_all(here, Vector3(1, 0, 0), 20, { ignore = { player }, mask = 1 })
                say("past %d %s", #past, tostring(past[1].entity == wall))

                -- The player's own shape, swept at the glass.
                local sweep = physics:cast({ entity = player }, here, Vector3(1, 0, 0), 20)
                say("own %s %.2f", tostring(sweep.entity == glass), sweep.distance)
                local every = physics:cast_all({ kind = "box", size = Vector3(0.5, 0.5, 0.5) }, here, Vector3(1, 0, 0), 20, { ignore = { player } })
                say("all %d %s %s", #every, tostring(every[1].entity == glass), tostring(every[2].entity == wall))

                -- What is in this box.
                local inbox = physics:overlap({ kind = "box", size = Vector3(2, 2, 2) }, Vector3(3, 1.2, 0))
                say("inbox %d %s %s", #inbox, tostring(inbox[1].entity == glass), tostring(inbox[1].penetration > 0))
                local near = physics:overlap({ kind = "sphere", radius = 1 }, Vector3(3, 1.2, 0), nil, { mask = 1 })
                say("masked %d", #near)

                local closest = physics:closest_point(wall, here)
                say("closest %.2f %.2f %s", closest.point.x, closest.distance, tostring(closest.inside))
                say("zone %d %d", #physics:entities_at(Vector3(-5, 1, 0)), #physics:entities_at(Vector3(-5, 1, 0), { triggers = true }))
                say("in %s", tostring(physics:entities_at(Vector3(-5, 1, 0), { triggers = true })[1] == zone))

                physics.debug_queries = true
                physics:raycast_all(here, Vector3(1, 0, 0), 20)
                fs.write_text("user://report.txt", table.concat(lines, "\n"))
            end)
              if not ok then fs.write_text("user://report.txt", "ERR " .. tostring(err)) end
            end)
            """);

        using ScriptSession session = ScriptSession.StartGame(game, User, scene: Scene);
        string reportPath = Path.Combine(User, "report.txt");
        RunUntil(session, () => File.Exists(reportPath));

        string[] report = File.ReadAllText(reportPath).Replace("\r\n", "\n").Split('\n');
        Assert.Equal(
            [
                "ground true 0.10", // the capsule's feet were 0.1 above the floor
                "laser 2 true true 4.50",
                "past 1 true",
                "own true 2.55", // the glass's face is at x = 2.95, and the capsule's radius is 0.4
                "all 2 true true",
                "inbox 1 true true",
                "masked 0",
                "closest 4.50 4.50 false",
                "zone 0 1",
                "in true",
            ],
            report);

        // The query the script made after turning debug_queries on is drawn once, by the host that renders the world.
        var draw = new DebugDraw();
        Assert.True(session.Physics.DebugQueries);
        session.Physics.DrawQueryDebug(draw);
        Assert.True(draw.LineCount > 0);
    }
}
