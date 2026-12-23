using System;
using System.IO;
using System.Text;
using Weft.Native.Tests;
using Xunit;
using Flecs = Weft.Native.Flecs.Ecs;
using Lua = Weft.Native.Luau.Lua;
using Recast = Weft.Native.Recast.Recast;

namespace Weft.Host.Tests;

/// <summary>The <c>navigation</c> global in a running game: a scene with a floor and a volume that bakes when it starts, and a script that asks it for paths, points and rays once the mesh is ready.</summary>
public sealed class NavigationScriptTests : IDisposable
{
    private const float Frame = 1f / 64;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "weft-nav-script-" + Guid.NewGuid().ToString("N")).Replace('\\', '/');

    public NavigationScriptTests()
    {
        NativeRequirements.Require(typeof(Lua).Assembly, "luau");
        NativeRequirements.Require(typeof(Flecs).Assembly, "flecs");
        NativeRequirements.Require(typeof(Recast).Assembly, "recast");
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

    // A 40 by 40 floor with a wall across it (from z -7 to 3: it can be walked round at its north end), and a volume of 24 by 8 by 24 that bakes when the game starts.
    private const string Scene = """
        <?xml version="1.0" encoding="utf-8"?>
        <Scene version="2">
          <Entity id="1" name="floor">
            <Transform Position="0 -0.5 0" Rotation="0 0 0 1" Scale="1 1 1"/>
            <Collider Size="40 1 40"/>
          </Entity>
          <Entity id="2" name="wall">
            <Transform Position="0 1 -2" Rotation="0 0 0 1" Scale="1 1 1"/>
            <Collider Size="1 2 10"/>
          </Entity>
          <Entity id="3" name="nav">
            <Transform Position="0 3 0" Rotation="0 0 0 1" Scale="1 1 1"/>
            <NavMeshVolume Size="24 8 24" BakeOnStart="true"/>
          </Entity>
        </Scene>
        """;

    private static void RunUntil(ScriptSession session, Func<bool> done)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();   // a wall-clock limit, not a frame count: a slow machine bakes slowly
        for (int i = 0; clock.Elapsed < TimeSpan.FromSeconds(120) && !done(); i++)
        {
            session.Progress(Frame);
            session.EndFrame();
            if (i % 8 == 7)
            {
                System.Threading.Thread.Sleep(2); // the bake runs on worker threads
            }
        }

        Assert.True(done(), "the script did not finish");
    }

    [Fact]
    public void AScriptAsksTheVolumeThatBakedWhenTheGameStartedForPathsPointsAndRays()
    {
        string game = Game("""
            task.spawn(function()
              local ok, err = pcall(function()
                local nav = world:lookup("nav")
                local waited = 0
                while not navigation:is_ready(nav) do
                    task.wait(0.05)
                    waited += 1
                    if waited > 2000 then
                        fs.write_text("user://report.txt", "timeout")
                        return
                    end
                end

                local lines = {}
                local path, partial = navigation:find_path(Vector3(-8, 0, 0), Vector3(8, 0, 0))
                local length = 0
                for i = 2, #path do
                    length += math.sqrt((path[i].x - path[i - 1].x) ^ 2 + (path[i].z - path[i - 1].z) ^ 2)
                end
                table.insert(lines, string.format("path %s %s %s", tostring(#path >= 3), tostring(length > 17), tostring(partial)))

                local near = navigation:nearest_point(Vector3(3, 1, 3))
                table.insert(lines, string.format("near %s", tostring(near ~= nil and math.abs(near.y) < 0.5)))
                table.insert(lines, string.format("far %s", tostring(navigation:nearest_point(Vector3(3, 40, 3)))))

                local hit = navigation:raycast(Vector3(-8, 0, 0), Vector3(8, 0, 0))
                table.insert(lines, string.format("ray %s", tostring(hit)))
                local clear = navigation:raycast(Vector3(-8, 0, 5), Vector3(8, 0, 5))
                table.insert(lines, string.format("clear %s", tostring(clear)))

                table.insert(lines, string.format("reach %s %s", tostring(navigation:is_reachable(Vector3(-8, 0, 0), Vector3(8, 0, 0))), tostring(navigation:is_reachable(Vector3(-8, 0, 0), Vector3(80, 0, 0)))))

                navigation:seed(7)
                local a = navigation:random_point()
                local b = navigation:random_point(Vector3(-6, 0, 6), 3)
                navigation:seed(7)
                local a2 = navigation:random_point()
                local b2 = navigation:random_point(Vector3(-6, 0, 6), 3)
                table.insert(lines, string.format("random %s %s %s", tostring(a == a2), tostring(b == b2), tostring(a ~= nil and b ~= nil and math.sqrt((b.x + 6) ^ 2 + (b.z - 6) ^ 2) <= 3.5)))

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
                "path true true false", // round the wall's end, so longer than the 16 metres straight across
                "near true",
                "far nil",
                "ray true",
                "clear false",
                "reach true false",
                "random true true true",
            ],
            report);
    }

    [Fact]
    public void ABakeAskedForByAScriptRunsInTheBackgroundAndTheBakedSignalSaysItIsDone()
    {
        // No BakeOnStart: the volume has no mesh until the script asks for one.
        string game = Game("""
            task.spawn(function()
                local nav = world:lookup("nav")
                local before = navigation:is_ready(nav)
                local done = false
                navigation.baked:connect(function(volume)
                    done = true
                end)
                navigation:bake(nav)
                local waited = 0
                while not done and waited < 2000 do
                    task.wait(0.05)
                    waited += 1
                end
                fs.write_text("user://report.txt", string.format("%s %s %s", tostring(before), tostring(done), tostring(navigation:is_ready(nav))))
            end)
            """);

        using ScriptSession session = ScriptSession.StartGame(game, User, scene: Scene.Replace(" BakeOnStart=\"true\"", "", StringComparison.Ordinal));
        string reportPath = Path.Combine(User, "report.txt");
        RunUntil(session, () => File.Exists(reportPath));
        Assert.Equal("false true true", File.ReadAllText(reportPath));
    }

    [Fact]
    public void AnAgentInASceneWalksToTheDestinationAScriptGivesItAndTheArrivedSignalSaysSo()
    {
        string scene = Scene
            .Replace("<NavMeshVolume Size=\"24 8 24\" BakeOnStart=\"true\"/>", "<NavMeshVolume Size=\"24 8 24\" BakeOnStart=\"true\" Dynamic=\"true\"/>", StringComparison.Ordinal)
            .Replace("</Scene>", """
              <Entity id="4" name="walker">
                <Transform Position="-8 0 0" Rotation="0 0 0 1" Scale="1 1 1"/>
                <NavAgent MaxSpeed="6"/>
              </Entity>
              <Entity id="5" name="crate">
                <Transform Position="8 1 3" Rotation="0 0 0 1" Scale="1 1 1"/>
                <NavObstacle Shape="1" Size="1 2 1"/>
              </Entity>
            </Scene>
            """, StringComparison.Ordinal);
        string game = Game("""
            task.spawn(function()
              local ok, err = pcall(function()
                local nav = world:lookup("nav")
                local walker = world:lookup("walker")
                local arrivals = 0
                navigation.arrived:connect(function(entity)
                    if entity == walker then arrivals += 1 end
                end)
                local waited = 0
                while not navigation:is_ready(nav) and waited < 2000 do
                    task.wait(0.05)
                    waited += 1
                end
                local accepted = navigation:set_destination(walker, Vector3(8, 0, 0))
                waited = 0
                while arrivals == 0 and waited < 4000 do
                    task.wait(0.05)
                    waited += 1
                end
                local at = world:get(walker, world:component("Transform")).Position
                fs.write_text("user://report.txt", string.format("%s %d %s %s", tostring(accepted), arrivals, tostring(math.abs(at.x - 8) < 0.5), tostring(navigation:has_arrived(walker))))
              end)
              if not ok then fs.write_text("user://report.txt", "ERR " .. tostring(err)) end
            end)
            """);

        using ScriptSession session = ScriptSession.StartGame(game, User, scene: scene);
        string reportPath = Path.Combine(User, "report.txt");
        RunUntil(session, () => File.Exists(reportPath));
        Assert.Equal("true 1 true true", File.ReadAllText(reportPath));
    }

    [Fact]
    public void ASceneThatSavesAVolumeKeepsItsFields()
    {
        string game = Game("local x = 1");
        using ScriptSession session = ScriptSession.StartGame(game, User, scene: Scene);
        string saved = session.World.SaveScene();
        Assert.Contains("NavMeshVolume", saved, StringComparison.Ordinal);
        Assert.Contains("BakeOnStart", saved, StringComparison.Ordinal);
        Assert.DoesNotContain("JSON", saved, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ASceneThatSavesAnAgentAndAnObstacleKeepsTheirFields()
    {
        string game = Game("local x = 1");
        string scene = Scene.Replace("</Scene>", """
              <Entity id="4" name="walker">
                <Transform Position="-8 0 0" Rotation="0 0 0 1" Scale="1 1 1"/>
                <NavAgent MaxSpeed="6" Avoidance="2" FaceMovement="true"/>
              </Entity>
              <Entity id="5" name="crate">
                <Transform Position="8 1 3" Rotation="0 0 0 1" Scale="1 1 1"/>
                <NavObstacle Shape="1" Size="1 2 1"/>
              </Entity>
            </Scene>
            """, StringComparison.Ordinal);
        using ScriptSession session = ScriptSession.StartGame(game, User, scene: scene);
        string saved = session.World.SaveScene();
        Assert.Contains("MaxSpeed=\"6\"", saved, StringComparison.Ordinal);
        Assert.Contains("Avoidance=\"2\"", saved, StringComparison.Ordinal);
        Assert.Contains("FaceMovement=\"true\"", saved, StringComparison.Ordinal);
        Assert.Contains("Shape=\"1\"", saved, StringComparison.Ordinal);
    }
}
