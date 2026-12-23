using System;
using System.IO;
using System.Linq;
using System.Text;
using Weft.Content;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Ecs;
using Weft.Native.Tests;
using Weft.Physics;
using Weft.Reflection;
using Xunit;
using Flecs = Weft.Native.Flecs.Ecs;
using Jolt = Weft.Native.Jolt.Jolt;
using Lua = Weft.Native.Luau.Lua;

namespace Weft.Host.Tests;

/// <summary>Joint components in a running game: a prefab whose door is joined to its own post, a scene entity joined to a member of an instance by address, what the scene saves, and a behaviour that reads a joint's state.</summary>
public sealed class JointSessionTests : IDisposable
{
    private const float Frame = 1f / 64;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "weft-joints-" + Guid.NewGuid().ToString("N")).Replace('\\', '/');

    public JointSessionTests()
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
            // a scratch folder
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

    private string Game()
    {
        Write("mod.wmod", "<Mod id=\"core\" version=\"1.0.0\"><Script path=\"main.luau\"/></Mod>");
        Write("main.luau", "local x = 1");
        Write("prefabs/gate.wprf", """
            <?xml version="1.0" encoding="utf-8"?>
            <Prefab version="1" uid="uid://6s9t4w7y2a3bc" nextId="4">
              <Entity id="1" name="Gate">
                <Transform Position="0 0 0" Rotation="0 0 0 1" Scale="1 1 1"/>
                <Entity id="2" name="Post">
                  <Transform Position="0 1 0" Rotation="0 0 0 1" Scale="1 1 1"/>
                  <Collider Size="0.2 3 0.2"/>
                </Entity>
                <Entity id="3" name="Door">
                  <Transform Position="0.5 1 0" Rotation="0 0 0 1" Scale="1 1 1"/>
                  <Collider Size="1 2 0.1"/>
                  <Rigidbody Mass="20"/>
                  <Joint Kind="2" Anchor="-0.5 0 0" Axis="0 1 0" Connected="2" UpperLimit="90"/>
                </Entity>
              </Entity>
            </Prefab>
            """);
        var files = new VirtualFileSystem();
        files.Mount("res://", new DirectorySource(Package, writable: true));
        ImportReport report = new AssetImporter(files, ScriptSession.Importers).Run();
        Assert.True(report.Success, string.Join("; ", report.Failed));
        return Path.Combine(_root, "game").Replace('\\', '/');
    }

    // The weight hangs from the post of the first gate: "2/2" is entity 2 (the post) of the instance that is entity 2 of the scene.
    private const string Scene = """
        <?xml version="1.0" encoding="utf-8"?>
        <Scene version="2">
          <Entity id="1" name="weight">
            <Transform Position="0 5 0" Rotation="0 0 0 1" Scale="1 1 1"/>
            <Collider Size="0.5 0.5 0.5"/>
            <Rigidbody Mass="5"/>
            <Joint Kind="1" Anchor="0 0.25 0" Connected="2/2"/>
          </Entity>
          <Entity id="2" name="gate1" prefab="mod://core/prefabs/gate.wprf|uid://6s9t4w7y2a3bc"/>
          <Entity id="3" name="gate2" prefab="mod://core/prefabs/gate.wprf|uid://6s9t4w7y2a3bc"><Transform Position="10 0 0"/></Entity>
        </Scene>
        """;

    private static Entity Member(World world, string instance, string name) => world.Children(world.Lookup(instance)).Single(e => world.GetName(e) == name);

    [Fact]
    public void JointsInsidePrefabInstancesAndPointingIntoThemAreMadeSeparatelyForEachInstance()
    {
        string game = Game();
        using ScriptSession session = ScriptSession.StartGame(game, User, scene: Scene);

        for (int i = 0; i < 64; i++)
        {
            session.Progress(Frame);
            session.EndFrame();
        }

        World world = session.World;
        Assert.Equal(3, session.Physics.JointCount); // each gate's door, and the weight
        Entity post1 = Member(world, "gate1", "Post");
        Entity post2 = Member(world, "gate2", "Post");
        Assert.Equal(post1, world.Get<Joint>(Member(world, "gate1", "Door")).Connected); // inside the prefab: its own entity 2, of each instance
        Assert.Equal(post2, world.Get<Joint>(Member(world, "gate2", "Door")).Connected);
        Assert.Equal(post1, world.Get<Joint>(world.Lookup("weight")).Connected); // from the scene: by address
        Assert.True(session.Physics.TryGetJointState(Member(world, "gate2", "Door"), out JointState state));
        Assert.Equal(JointKind.Hinge, state.Kind);

        // Saved, the reference into the instance is written as an address, and loads again to the same entity.
        string saved = session.World.SaveScene();
        Assert.Contains("Connected=\"", saved, StringComparison.Ordinal);
        session.Dispose(); // one UI system a process
        using ScriptSession again = ScriptSession.StartGame(game, User, scene: saved);
        World other = again.World;
        for (int i = 0; i < 4; i++)
        {
            again.Progress(Frame);
            again.EndFrame();
        }

        Assert.Equal(3, again.Physics.JointCount);
        Assert.Equal(Member(other, "gate1", "Post"), other.Get<Joint>(other.Lookup("weight")).Connected);
        Assert.Equal(Member(other, "gate2", "Post"), other.Get<Joint>(Member(other, "gate2", "Door")).Connected);
        Assert.Equal(90f, other.Get<Joint>(Member(other, "gate2", "Door")).UpperLimit);
    }
}
