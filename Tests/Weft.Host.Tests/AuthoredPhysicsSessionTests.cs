using System;
using System.IO;
using System.Numerics;
using System.Text;
using Weft.Content;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Native.Tests;
using Weft.Physics;
using Weft.Reflection;
using Xunit;
using Flecs = Weft.Native.Flecs.Ecs;
using Jolt = Weft.Native.Jolt.Jolt;
using Lua = Weft.Native.Luau.Lua;
using Vhacd = Weft.Native.Vhacd.Vhacd;

namespace Weft.Host.Tests;

/// <summary>Rigidbody and Collider components in a running game: a scene with colliders, a prefab instance that overrides one, a model's collision shape, a physics material, and what the scene saves.</summary>
public sealed class AuthoredPhysicsSessionTests : IDisposable
{
    private const float Frame = 1f / 64;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "weft-authored-physics-" + Guid.NewGuid().ToString("N")).Replace('\\', '/');

    public AuthoredPhysicsSessionTests()
    {
        NativeRequirements.Require(typeof(Lua).Assembly, "luau");
        NativeRequirements.Require(typeof(Flecs).Assembly, "flecs");
        NativeRequirements.Require(typeof(Jolt).Assembly, "jolt");
        NativeRequirements.Require(typeof(Vhacd).Assembly, "vhacd");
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

    private void Write(string relative, byte[] bytes)
    {
        string path = Path.Combine(Package, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
    }

    private void Write(string relative, string text) => Write(relative, Encoding.UTF8.GetBytes(text));

    /// <summary>A game with the L model (decomposed), a physics material, a crate prefab and a script; the package is imported as a project.</summary>
    private string Game(string collision = "<Collision kind=\"decomposed\" maxHulls=\"8\" resolution=\"100000\"/>")
    {
        Write("mod.wmod", "<Mod id=\"core\" version=\"1.0.0\"><Script path=\"main.luau\"/></Mod>");
        Write("main.luau", "local x = 1");
        Write("models/l.glb", ModelPhysicsShapeTests.LGlb());
        Write("models/l.glb.wimp", $"<Import>{collision}</Import>");
        Write("physics/ice.wphy", "<PhysicsMaterial version=\"1\" uid=\"uid://4k2m9x7q1w3zg\" friction=\"0.05\" restitution=\"0.1\" density=\"500\" surface=\"ice\"/>");
        Write("prefabs/crate.wprf", """
            <?xml version="1.0" encoding="utf-8"?>
            <Prefab version="1" uid="uid://5r8t3v6x9z2ab" nextId="2">
              <Entity id="1" name="Crate">
                <Transform Position="0 0 0" Rotation="0 0 0 1" Scale="1 1 1"/>
                <Collider Size="1 1 1"/>
                <Rigidbody LinearDamping="0.05" AngularDamping="0.05"/>
              </Entity>
            </Prefab>
            """);

        var files = new VirtualFileSystem();
        files.Mount("res://", new DirectorySource(Package, writable: true));
        ImportReport report = new AssetImporter(files, ScriptSession.Importers).Run();
        Assert.True(report.Success, string.Join("; ", report.Failed));
        return Path.Combine(_root, "game").Replace('\\', '/');
    }

    private const string Scene = """
        <?xml version="1.0" encoding="utf-8"?>
        <Scene version="2">
          <Entity id="1" name="ground">
            <Transform Position="0 -1 0" Rotation="0 0 0 1" Scale="1 1 1"/>
            <Collider Size="100 2 100" Material="mod://core/physics/ice.wphy"/>
          </Entity>
          <Entity id="2" name="crate" prefab="mod://core/prefabs/crate.wprf|uid://5r8t3v6x9z2ab">
            <Transform Position="0 3 0"/>
            <Rigidbody Mass="7"/>
          </Entity>
          <Entity id="3" name="piece">
            <Transform Position="6 4 0" Rotation="0 0 0 1" Scale="1 1 1"/>
            <Collider Shape="4" Model="mod://core/models/l.glb" Material="mod://core/physics/ice.wphy"/>
            <Rigidbody/>
          </Entity>
        </Scene>
        """;

    private static void Frames(ScriptSession session, int count)
    {
        for (int i = 0; i < count; i++)
        {
            session.Progress(Frame);
            session.EndFrame();
        }
    }

    [Fact]
    public void ASceneWithCollidersRunsInAGameWithAModelAPrefabAndAMaterial()
    {
        string game = Game();
        using ScriptSession session = ScriptSession.StartGame(game, User, scene: Scene);

        Frames(session, 400);

        World world = session.World;
        Entity ground = world.Lookup("ground");
        Entity crate = world.Lookup("crate");
        Entity piece = world.Lookup("piece");
        Assert.Equal(3, session.Physics.AuthoredBodyCount);
        Assert.Equal((byte)MotionKind.Static, world.Get<Body>(ground).Motion);
        Assert.Equal("ice", session.Physics.GetSurface(ground)); // the collider's .wphy
        Assert.Equal(7f, session.Physics.GetMass(crate), 0.001f); // the instance's override of the prefab's rigidbody
        Assert.InRange(world.Get<WorldTransform>(crate).Position.Y, 0.45, 0.55);
        Assert.False(session.Physics.IsAwake(piece)); // the L came to rest on the ground
        Assert.InRange(world.Get<WorldTransform>(piece).Position.Y, -0.1, 2.1);
        Assert.InRange(session.Physics.GetMass(piece), 1400f, 1800f); // 3 cubic meters of the ice's 500 kg per cubic meter
        Assert.Equal("ice", session.Physics.GetSurface(piece));
    }

    [Fact]
    public void AModelColliderOnAStaticBodyCanBeAMeshAndADynamicOneOfAMeshHasNoBody()
    {
        string game = Game("<Collision kind=\"mesh\"/>");
        using ScriptSession session = ScriptSession.StartGame(game, User, scene: Scene);

        Frames(session, 4);

        World world = session.World;
        Assert.False(session.Physics.HasBody(world.Lookup("piece"))); // a mesh cannot move: it is refused with a warning, and the rest goes on
        Assert.True(session.Physics.HasBody(world.Lookup("ground")));
        Assert.True(session.Physics.HasBody(world.Lookup("crate")));

        // Without a rigidbody the same collider is the static mesh of the level.
        Entity level = world.CreateEntity("level");
        world.Set(level, Transform.Identity);
        world.Set(level, new Collider { Shape = ColliderShape.Model, Model = world.Get<Collider>(world.Lookup("piece")).Model });
        Frames(session, 1);
        Assert.True(session.Physics.HasBody(level));
        Assert.Equal((byte)MotionKind.Static, world.Get<Body>(level).Motion);
    }

    [Fact]
    public void AModelWithoutACollisionShapeGivesNoBodyAndTheRestOfTheSceneStillRuns()
    {
        string game = Game(collision: "");
        using ScriptSession session = ScriptSession.StartGame(game, User, scene: Scene);

        Frames(session, 4);

        Assert.False(session.Physics.HasBody(session.World.Lookup("piece")));
        Assert.True(session.Physics.HasBody(session.World.Lookup("crate")));
    }

    [Fact]
    public void AColliderFitsTheModelDrawnOnItsEntity()
    {
        string game = Game();
        const string scene = """
            <?xml version="1.0" encoding="utf-8"?>
            <Scene version="2">
              <Entity id="1" name="piece">
                <Transform Position="0 4 0" Rotation="0 0 0 1" Scale="1 1 1"/>
                <ModelRenderer Model="mod://core/models/l.glb"/>
                <Collider/>
                <Rigidbody Motion="2"/>
              </Entity>
            </Scene>
            """;
        using ScriptSession session = ScriptSession.StartGame(game, User, scene: scene);

        Frames(session, 2);

        Entity piece = session.World.Lookup("piece");
        Assert.True(session.Physics.HasBody(piece));
        // The L's bounds are 2 by 2 by 1 and the model's origin is its corner: the collider says no size, so the box is as big as the bounds and centered on them. A ray at the L's cut corner, which the L
        // itself would miss, hits the top of the box, 2 meters over the piece's origin.
        (bool hit, Entity what, _, _, float distance) = session.Physics.Raycast(new Double3(1.9, 10, 0.5), new Vector3(0, -1, 0), 20);
        Assert.True(hit);
        Assert.Equal(piece, what);
        Assert.Equal(4f, distance, 0.05f);
    }

    [Fact]
    public void TheSceneSavesTheMaterialAndTheModelAsPathsAndAnOmittedFieldIsStillOmitted()
    {
        string game = Game();
        using ScriptSession session = ScriptSession.StartGame(game, User, scene: Scene);
        Frames(session, 2);

        string saved = session.World.SaveScene();

        Assert.Contains("Material=\"mod://core/physics/ice.wphy|uid://4k2m9x7q1w3zg\"", saved, StringComparison.Ordinal);
        Assert.Contains("Model=\"mod://core/models/l.glb", saved, StringComparison.Ordinal);
        Assert.DoesNotContain("<Body", saved, StringComparison.Ordinal); // the runtime record is not part of a scene
        Assert.Contains("prefab=\"mod://core/prefabs/crate.wprf", saved, StringComparison.Ordinal);
        Assert.Contains("<Rigidbody Mass=\"7\"/>", saved, StringComparison.Ordinal); // only what the instance changed
    }
}
