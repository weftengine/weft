using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using Weft.Content.Import;
using Weft.Content.FileSystem;
using Weft.Content.Terrain;
using Weft.Core.Assets;
using Weft.Core.Logging;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Native.Tests;
using Weft.Physics;
using Weft.Reflection;
using Weft.Rendering;
using Xunit;
using Flecs = Weft.Native.Flecs.Ecs;
using Jolt = Weft.Native.Jolt.Jolt;
using Lua = Weft.Native.Luau.Lua;
using Recast = Weft.Native.Recast.Recast;

namespace Weft.Host.Tests;

/// <summary>Terrain in a running game: its static body (a ball rolls on it, falls through its holes, follows a hot reload), the ground a navigation bake walks on, and the <c>terrain</c> global of scripts.</summary>
public sealed class TerrainSessionTests : IDisposable
{
    private const float Frame = 1f / 64;
    private const string Hill = "mod://core/terrain/hill.wter";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "weft-terrain-session-" + Guid.NewGuid().ToString("N")).Replace('\\', '/');

    public TerrainSessionTests()
    {
        NativeRequirements.Require(typeof(Lua).Assembly, "luau");
        NativeRequirements.Require(typeof(Flecs).Assembly, "flecs");
        NativeRequirements.Require(typeof(Jolt).Assembly, "jolt");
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

    private string Package => Path.Combine(_root, "game", "packages", "core");

    private string User => Path.Combine(_root, "user").Replace('\\', '/');

    private void Write(string relative, string text)
    {
        string path = Path.Combine(Package, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text, new UTF8Encoding(false));
    }

    private void WriteBytes(string relative, byte[] bytes)
    {
        string path = Path.Combine(Package, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
    }

    private string Game(string script = "local x = 1")
    {
        Write("mod.wmod", "<Mod id=\"core\" version=\"1.0.0\"><Script path=\"main.luau\"/></Mod>");
        Write("main.luau", script);
        return Path.Combine(_root, "game").Replace('\\', '/');
    }

    // The ground: heights from a function of the distance in metres along x and z from the -x/-z corner.
    private TerrainAsset MakeTerrain(int samples, float size, Func<float, float, float> metres, string extra = "", string[]? splat = null, string[]? layers = null)
    {
        string layerXml = string.Concat((layers ?? []).Select(l => $"<Layer material=\"mod://core/materials/{l}.wmat\" tiling=\"2\"/>"));
        string text = $"""<Terrain version="1" uid="uid://5n7p2r4t6v8wx" size="{size.ToString(CultureInfo.InvariantCulture)}" samples="{samples}"><Heights file="hill.heights.png"/>{(splat is null ? "" : "<Splat file=\"hill.splat.png\"/>")}{extra}{layerXml}</Terrain>""";
        Write("terrain/hill.wter", text);
        TerrainAsset asset = TerrainAsset.Parse(text, "hill.wter");
        ushort[] heights = new ushort[samples * samples];
        float cell = size / (samples - 1);
        for (int z = 0; z < samples; z++)
        {
            for (int x = 0; x < samples; x++)
            {
                heights[(z * samples) + x] = TerrainData.ToRaw(asset, metres(x * cell, z * cell));
            }
        }

        WriteBytes("terrain/hill.heights.png", Png16.Encode(samples, samples, heights));
        return asset;
    }

    private static string SceneOf(string terrainPosition, string entities) => $"""
        <?xml version="1.0" encoding="utf-8"?>
        <Scene version="2">
          <Entity id="1" name="ground">
            <Transform Position="{terrainPosition}" Rotation="0 0 0 1" Scale="1 1 1"/>
            <Terrain Asset="{Hill}"/>
          </Entity>
          {entities}
        </Scene>
        """;

    private const string Ball = """
        <Entity id="2" name="ball">
          <Transform Position="{0}" Rotation="0 0 0 1" Scale="1 1 1"/>
          <Collider Shape="1" Radius="0.5"/>
          <Rigidbody Mass="1"/>
        </Entity>
        """;

    private static string BallAt(string position) => Ball.Replace("{0}", position, StringComparison.Ordinal);

    private static void Frames(ScriptSession session, int count)
    {
        for (int i = 0; i < count; i++)
        {
            session.Progress(Frame);
            session.EndFrame();
        }
    }

    private static Double3 PositionOf(ScriptSession session, string name) => session.World.Get<Transform>(session.World.Lookup(name)).Position;

    // ---- The body ----

    [Fact]
    public void ABallRollsDownASlopeOfTheTerrainAndStaysOnIt()
    {
        // 0.4 m of rise for each metre along x, from -20 m at the -x edge: the terrain's corner is at (-128, 0, -128), so the ground under the origin is 31.2 m up.
        MakeTerrain(257, 256f, (x, _) => -20f + (0.4f * x));
        string game = Game();
        using ScriptSession session = ScriptSession.StartGame(game, User, scene: SceneOf("-128 0 -128", BallAt("0 33 0")));

        Frames(session, 30);
        Assert.Equal(1, session.Physics.BodyCount - 1);   // the ground, and the ball
        Frames(session, 180);

        Double3 at = PositionOf(session, "ball");
        Assert.True(at.X < -2.0, $"the ball should have rolled down toward -x, it is at {at}");
        double ground = -20 + (0.4 * (at.X + 128));
        Assert.InRange(at.Y, ground, ground + 1.2);   // on the ground, not under it and not floating: a radius of 0.5 along the normal
        Assert.InRange(Math.Abs(at.Z), 0, 0.5);
    }

    [Fact]
    public void ABallFallsThroughAHoleAndRestsOnTheGroundAroundIt()
    {
        MakeTerrain(129, 64f, (_, _) => 0f, extra: "<Holes file=\"hill.holes.png\"/>");
        byte[] holes = new byte[64 * 64];
        Array.Fill(holes, (byte)255);
        for (int z = 28; z < 36; z++)
        {
            for (int x = 28; x < 36; x++)
            {
                holes[(z * 64) + x] = 0;
            }
        }

        WriteBytes("terrain/hill.holes.png", Weft.Content.Png.EncodeGrey(64, 64, holes));
        string game = Game();
        string balls = BallAt("0 3 0").Replace("id=\"2\" name=\"ball\"", "id=\"2\" name=\"over\"", StringComparison.Ordinal)
            + BallAt("-22 3 -22").Replace("id=\"2\" name=\"ball\"", "id=\"3\" name=\"beside\"", StringComparison.Ordinal);
        using ScriptSession session = ScriptSession.StartGame(game, User, scene: SceneOf("-32 0 -32", balls));

        Frames(session, 160);

        Assert.True(PositionOf(session, "over").Y < -3, $"the ball over the hole is at {PositionOf(session, "over")}");
        Assert.InRange(PositionOf(session, "beside").Y, 0.3, 0.7);
    }

    [Fact]
    public void ARayHitsTheGroundAndAnEditedTerrainIsMadeAgainWhenItsMapsChange()
    {
        MakeTerrain(129, 64f, (_, _) => 0f);
        string game = Game();
        using ScriptSession session = ScriptSession.StartGame(game, User, scene: SceneOf("-32 0 -32", ""));
        Frames(session, 3);

        (bool hit, Entity entity, Double3 point, Vector3 normal, _) = session.Physics.Raycast(new Double3(0, 40, 0), -Vector3.UnitY, 100f);
        Assert.True(hit);
        Assert.Equal(session.World.Lookup("ground"), entity);
        Assert.Equal(0.0, point.Y, 0.01);
        Assert.Equal(1f, normal.Y, 1e-3f);
        uint id = session.Terrain.Load(Hill);
        uint revision = session.Terrain.RevisionOf(id);

        // The heightmap is made again, 10 metres up.
        TerrainAsset asset = TerrainAsset.Parse(File.ReadAllText(Path.Combine(Package, "terrain", "hill.wter")), "hill.wter");
        WriteBytes("terrain/hill.heights.png", Png16.Encode(129, 129, TerrainData.Flat(asset, 10f).Heights));
        Assert.True(session.Terrain.Reload("mod://core/terrain/hill.heights.png"));
        Frames(session, 3);

        Assert.Equal(id, session.Terrain.Load(Hill));
        Assert.True(session.Terrain.RevisionOf(id) > revision);
        Assert.Equal(1, session.Physics.BodyCount);
        (bool hitAgain, _, Double3 higher, _, _) = session.Physics.Raycast(new Double3(0, 40, 0), -Vector3.UnitY, 100f);
        Assert.True(hitAgain);
        Assert.Equal(10.0, higher.Y, 0.01);
    }

    [Fact]
    public void ATerrainThatIsDisabledOrWhoseComponentGoesHasNoBody()
    {
        MakeTerrain(129, 64f, (_, _) => 0f);
        string game = Game();
        using ScriptSession session = ScriptSession.StartGame(game, User, scene: SceneOf("-32 0 -32", ""));
        Entity ground = session.World.Lookup("ground");
        Frames(session, 3);
        Assert.Equal(1, session.Physics.BodyCount);

        Terrain terrain = session.World.Get<Terrain>(ground);
        terrain.Disabled = true;
        session.World.Set(ground, terrain);
        Frames(session, 2);
        Assert.Equal(0, session.Physics.BodyCount);

        terrain.Disabled = false;
        session.World.Set(ground, terrain);
        Frames(session, 2);
        Assert.Equal(1, session.Physics.BodyCount);

        session.World.Remove<Terrain>(ground);
        Frames(session, 2);
        Assert.Equal(0, session.Physics.BodyCount);
    }

    // Under a dynamic body there can be no other body. What is under one moves with it, so each frame it was read again (up to 268 MB of heights) and said again.
    [Fact]
    public void ATerrainThatCannotHaveABodyIsSaidOnceAndTriedAgainWhenItCan()
    {
        MakeTerrain(129, 64f, (_, _) => 0f);
        string game = Game();
        using ScriptSession session = ScriptSession.StartGame(game, User, scene: SceneOf("-32 0 -32", BallAt("0 90 0")));
        Entity ground = session.World.Lookup("ground");
        Entity ball = session.World.Lookup("ball");
        Frames(session, 2);
        Assert.Equal(2, session.Physics.BodyCount);

        var log = new RecentLogSink();
        Log.AddSink(log);
        try
        {
            session.World.SetParent(ground, ball);
            Frames(session, 20);
            Assert.False(session.Physics.HasBody(ground));
            Assert.Single(log.Snapshot(), line => line.Contains($"the terrain on entity {ground.Id} has no body", StringComparison.Ordinal));

            session.World.SetParent(ground, default);
            Frames(session, 2);
            Assert.True(session.Physics.HasBody(ground));
        }
        finally
        {
            Log.RemoveSink(log);
        }
    }

    [Fact]
    public void AFrameWithNothingNewMakesNoGarbage()
    {
        using var world = new World();
        using var physics = new PhysicsWorld(world);
        var files = new VirtualFileSystem();
        var content = new ContentLoader(files);
        using var library = new TerrainLibrary(files, content);
        using var terrain = new TerrainPhysics(world, physics, library);
        terrain.Apply();

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
        {
            terrain.Apply();
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void AMovedTerrainTakesItsBodyWithIt()
    {
        MakeTerrain(129, 64f, (_, _) => 0f);
        string game = Game();
        using ScriptSession session = ScriptSession.StartGame(game, User, scene: SceneOf("-32 0 -32", ""));
        Entity ground = session.World.Lookup("ground");
        Frames(session, 3);

        session.World.Set(ground, new Transform(new Double3(-32, 5, -32), Quaternion.Identity, Vector3.One));
        Frames(session, 3);

        (bool hit, _, Double3 point, _, _) = session.Physics.Raycast(new Double3(0, 40, 0), -Vector3.UnitY, 100f);
        Assert.True(hit);
        Assert.Equal(5.0, point.Y, 0.01);
        (bool outside, _, _, _, _) = session.Physics.Raycast(new Double3(40, 40, 0), -Vector3.UnitY, 100f);
        Assert.False(outside);   // off the edge: no ground
    }

    [Fact]
    public void ATerrainWhoseMapIsMissingHasNoBodyAndTheGameGoesOn()
    {
        MakeTerrain(129, 64f, (_, _) => 0f);
        File.Delete(Path.Combine(Package, "terrain", "hill.heights.png"));
        string game = Game();
        using ScriptSession session = ScriptSession.StartGame(game, User, scene: SceneOf("-32 0 -32", ""));

        Frames(session, 3);

        Assert.Equal(0, session.Physics.BodyCount);
    }

    [Fact]
    public void ACopyOfTheSceneForABakeHasTheGroundToo()
    {
        MakeTerrain(129, 64f, (_, _) => 0f);
        string game = Game();
        using ScriptSession session = ScriptSession.StartGame(game, User, scene: SceneOf("-32 0 -32", ""));

        using SceneCollision copy = session.CopyCollision();

        (bool hit, _, Double3 point, _, _) = copy.Physics.Raycast(new Double3(0, 40, 0), -Vector3.UnitY, 100f);
        Assert.True(hit);
        Assert.Equal(0.0, point.Y, 0.01);
    }

    // ---- Navigation ----

    // Flat at 0 until 20 m, a slope of 0.3 (17 degrees: walkable) up to 6 m, a shelf, a wall of slope 2 (63 degrees) up to 14 m, and a plateau. It runs the whole width of the terrain, so there is no way round the steep part.
    private static float Profile(float x) =>
        x < 20f ? 0f :
        x < 40f ? 0.3f * (x - 20f) :
        x < 44f ? 6f :
        x < 48f ? 6f + (2f * (x - 44f)) :
        14f;

    private const string Volume = """
        <Entity id="3" name="nav">
          <Transform Position="0 4 0" Rotation="0 0 0 1" Scale="1 1 1"/>
          <NavMeshVolume Size="62 32 62" BakeOnStart="true"/>
        </Entity>
        """;

    [Fact]
    public void ANavigationBakeWalksTheSlopesOfTheTerrainButNotItsSteepWall()
    {
        MakeTerrain(129, 64f, (x, _) => Profile(x));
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
                -- On the flat, on the gentle slope (at local x 30 the ground is 3 m up) and on the shelf.
                local flat = navigation:nearest_point(Vector3(-20, 0.2, 0))
                local slope = navigation:nearest_point(Vector3(-2, 3.2, 0))
                local shelf = navigation:nearest_point(Vector3(10, 6.2, 0))
                table.insert(lines, string.format("flat %s", tostring(flat ~= nil and math.abs(flat.y) < 0.5)))
                table.insert(lines, string.format("slope %s", tostring(slope ~= nil and math.abs(slope.y - 3) < 0.6)))
                table.insert(lines, string.format("shelf %s", tostring(shelf ~= nil and math.abs(shelf.y - 6) < 0.6)))
                table.insert(lines, string.format("up %s", tostring(navigation:is_reachable(Vector3(-25, 0, 0), Vector3(10, 6, 0)))))
                table.insert(lines, string.format("wall %s", tostring(navigation:is_reachable(Vector3(-25, 0, 0), Vector3(25, 14, 0)))))
                fs.write_text("user://report.txt", table.concat(lines, "\n"))
              end)
              if not ok then fs.write_text("user://report.txt", "ERR " .. tostring(err)) end
            end)
            """);
        using ScriptSession session = ScriptSession.StartGame(game, User, scene: SceneOf("-32 0 -32", Volume));
        string reportPath = Path.Combine(User, "report.txt");
        var clock = System.Diagnostics.Stopwatch.StartNew();   // a wall-clock limit: the bake runs on worker threads
        for (int i = 0; clock.Elapsed < TimeSpan.FromSeconds(120) && !File.Exists(reportPath); i++)
        {
            session.Progress(Frame);
            session.EndFrame();
            if (i % 8 == 7)
            {
                System.Threading.Thread.Sleep(2);
            }
        }

        Assert.True(File.Exists(reportPath), "the script did not finish");
        Assert.Equal(
            [
                "flat true",
                "slope true",
                "shelf true",
                "up true",
                "wall false",   // the 63 degree wall is not walkable, and the terrain has no gap beside it
            ],
            File.ReadAllText(reportPath).Replace("\r\n", "\n").Split('\n'));
    }

    // ---- Scripts ----

    [Fact]
    public void AScriptAsksTheTerrainForHeightsNormalsAndLayers()
    {
        // A ramp of 0.25 along x from 0 m; the left half of the splat map is layer 0 (grass), the right half layer 1 (rock).
        MakeTerrain(129, 64f, (x, _) => 0.25f * x, splat: ["x"], layers: ["grass", "rock"]);
        byte[] splat = new byte[2 * 1 * 4];
        splat[0] = 255;   // pixel 0: layer 0
        splat[5] = 255;   // pixel 1: layer 1
        WriteBytes("terrain/hill.splat.png", Weft.Content.Png.Encode(2, 1, splat));
        string game = Game("""
            local lines = {}
            local function say(...) table.insert(lines, string.format(...)) end
            local ground = world:lookup("ground")
            say("height %.2f %.2f", terrain:height_at(-32 + 20, 5), terrain:height_at(-32 + 20.4, 5))
            say("edge %.2f %.2f", terrain:height_at(-32, -32 + 5), terrain:height_at(32, 0))
            say("outside %s %s", tostring(terrain:height_at(40, 0)), tostring(terrain:height_at(0, -40)))
            local n = terrain:normal_at(0, 0)
            say("normal %.3f %.3f %s", n.x, n.y, tostring(math.abs(n.z) < 0.001))
            say("normal_nil %s", tostring(terrain:normal_at(100, 0)))
            local layer, weight, material = terrain:layer_at(-32 + 5, 0)
            say("left %d %.2f %s", layer, weight, material)
            layer, weight, material = terrain:layer_at(-32 + 60, 0)
            say("right %d %.2f %s", layer, weight, material)
            local a, b, c = terrain:layer_at(500, 0)
            say("none %s %s %s", tostring(a), tostring(b), tostring(c))
            say("entity %.2f %s", terrain:height_at(-32 + 20, 5, ground), tostring(terrain:height_at(-32 + 20, 5, world:create_entity())))
            fs.write_text("user://report.txt", table.concat(lines, "\n"))
            """);

        using ScriptSession session = ScriptSession.StartGame(game, User, scene: SceneOf("-32 0 -32", ""));

        string[] report = File.ReadAllText(Path.Combine(User, "report.txt")).Replace("\r\n", "\n").Split('\n');
        Assert.Equal(
            [
                "height 5.00 5.10",
                "edge 0.00 16.00",
                "outside nil nil",
                "normal -0.243 0.970 true",
                "normal_nil nil",
                "left 0 1.00 mod://core/materials/grass.wmat",
                "right 1 1.00 mod://core/materials/rock.wmat",
                "none nil nil nil",
                "entity 5.00 nil",
            ],
            report);
    }

    [Fact]
    public void TheTerrainOfAnEntityIsPlacedByItsPositionAlone()
    {
        MakeTerrain(129, 64f, (x, _) => 0.25f * x);
        string game = Game("""
            local ground = world:lookup("ground")
            fs.write_text("user://report.txt", string.format("%.2f %s", terrain:height_at(110, 10), tostring(terrain:height_at(0, 0))))
            """);
        string scene = SceneOf("100 50 0", "").Replace("Rotation=\"0 0 0 1\" Scale=\"1 1 1\"", "Rotation=\"0 0.7071068 0 0.7071068\" Scale=\"3 3 3\"", StringComparison.Ordinal);

        using ScriptSession session = ScriptSession.StartGame(game, User, scene: scene);

        // Rotation and scale are ignored: 10 m along +x from the corner is 2.5 m up from the entity's y of 50.
        Assert.Equal("52.50 nil", File.ReadAllText(Path.Combine(User, "report.txt")));
    }

    [Fact]
    public void ASceneSavesAndLoadsTheTerrainAssetAsAPath()
    {
        MakeTerrain(129, 64f, (_, _) => 0f);
        string game = Game();
        using ScriptSession session = ScriptSession.StartGame(game, User, scene: SceneOf("-32 0 -32", ""));
        Frames(session, 2);

        string saved = session.World.SaveScene();

        Assert.Contains("Asset=\"mod://core/terrain/hill.wter", saved, StringComparison.Ordinal);
        Assert.NotEqual(0u, session.World.Get<Terrain>(session.World.Lookup("ground")).Asset);
        Assert.EndsWith("terrain/hill.wter", session.Terrain.PathOf(session.World.Get<Terrain>(session.World.Lookup("ground")).Asset), StringComparison.Ordinal);
    }
}
