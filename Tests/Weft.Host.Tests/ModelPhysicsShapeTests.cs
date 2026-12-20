using System;
using System.IO;
using System.Numerics;
using System.Text;
using Weft.Content;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Content.Models;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Native.Tests;
using Weft.Physics;
using Weft.Reflection;
using Weft.Scripting;
using Xunit;
using Flecs = Weft.Native.Flecs.Ecs;
using Jolt = Weft.Native.Jolt.Jolt;
using Lua = Weft.Native.Luau.Lua;
using Vhacd = Weft.Native.Vhacd.Vhacd;

namespace Weft.Host.Tests;

/// <summary>The collision shape a model was imported with, as a game's scripts get it: <c>assets:load_physics_shape</c> over an imported package, and bodies made of it.</summary>
public sealed class ModelPhysicsShapeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "weft-model-physics-" + Guid.NewGuid().ToString("N")).Replace('\\', '/');

    public ModelPhysicsShapeTests()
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

    /// <summary>An L, 2 by 2 by 1 with a 1 by 1 corner cut away (a volume of 3), as a glTF file.</summary>
    internal static byte[] LGlb()
    {
        (float X, float Y)[] profile = [(0, 0), (2, 0), (2, 1), (1, 1), (1, 2), (0, 2)];
        int n = profile.Length;
        var positions = new Vector3[2 * n];
        for (int layer = 0; layer < 2; layer++)
        {
            for (int i = 0; i < n; i++)
            {
                positions[(layer * n) + i] = new Vector3(profile[i].X, profile[i].Y, layer);
            }
        }

        var indices = new System.Collections.Generic.List<uint>();
        for (uint i = 2; i < n; i++)
        {
            indices.AddRange([0, i, i - 1, (uint)n, (uint)n + i - 1, (uint)n + i]);
        }

        for (int i = 0; i < n; i++)
        {
            uint a = (uint)i;
            uint b = (uint)((i + 1) % n);
            indices.AddRange([a, b, (uint)n + b, a, (uint)n + b, (uint)n + a]);
        }

        return new Weft.Content.Tests.GltfBuilder { Materials = "[{\"name\":\"flat\"}]" }.AddMesh(positions, indices: [.. indices], material: 0).ToBytes();
    }

    /// <summary>A game with one package that holds the L as <c>models/l.glb</c> and a script; the model is imported with <paramref name="collision"/> (the text of a <c>&lt;Collision/&gt;</c> element, or none).</summary>
    private string Game(string script, string? collision, string model = "l")
    {
        Write("mod.wmod", "<Mod id=\"core\" version=\"1.0.0\"><Script path=\"main.luau\"/></Mod>");
        Write($"models/{model}.glb", LGlb());
        if (collision is not null)
        {
            Write($"models/{model}.glb.wimp", $"<Import>{collision}</Import>");
        }

        Write("main.luau", script);

        // The package is imported as a project of its own (its folder is res://), which is where its mod://core/imported/ comes from.
        var files = new VirtualFileSystem();
        files.Mount("res://", new DirectorySource(Package, writable: true));
        ImportReport report = new AssetImporter(files, ScriptSession.Importers).Run();
        Assert.True(report.Success, string.Join("; ", report.Failed));
        return Path.Combine(_root, "game").Replace('\\', '/');
    }

    private const string Model = "mod://core/models/l.glb";

    [Fact]
    public void ADecomposedModelIsOneShapeOfSeveralHullsAndADynamicBodyOfItFalls()
    {
        string game = Game($$"""
            local Transform = world:component("Transform")
            local floor = world:create_entity()
            world:set(floor, Transform, { Position = Vector3(0, -1, 0), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
            local floorDesc = BodyDesc.new()
            floorDesc.shape = PhysicsShape.box(Vector3(50, 1, 50))
            floorDesc.motion = "static"
            physics:add_body(floor, floorDesc)

            local shape = assets:load_physics_shape("{{Model}}")
            local piece = world:create_entity("piece")
            world:set(piece, Transform, { Position = Vector3(0, 4, 0), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
            local desc = BodyDesc.new()
            desc.shape = shape
            physics:add_body(piece, desc)
            fs.write_text("user://report.txt", string.format("%s %.2f %.0f", shape.kind, shape.volume, physics:get_mass(piece)))
            """, "<Collision kind=\"decomposed\" maxHulls=\"8\" resolution=\"100000\"/>");

        using ScriptSession session = ScriptSession.StartGame(game, User);

        string[] report = File.ReadAllText(Path.Combine(User, "report.txt")).Split(' ');
        Assert.Equal("compound", report[0]);
        Assert.InRange(float.Parse(report[1], System.Globalization.CultureInfo.InvariantCulture), 2.8f, 3.6f); // the L is 3 cubic meters
        Assert.InRange(float.Parse(report[2], System.Globalization.CultureInfo.InvariantCulture), 2800, 3600); // at the default 1000 kg per cubic meter
        Assert.Equal(2, session.Physics.BodyCount);
        for (int i = 0; i < 400; i++)
        {
            session.Physics.Update(1f / 64);
            session.World.Progress(1f / 64);
        }

        Entity piece = session.World.Lookup("piece");
        Assert.False(session.Physics.IsAwake(piece)); // it fell, tipped as an L does, and lay down
        Assert.InRange(session.World.Get<WorldTransform>(piece).Position.Y, -0.1, 2.1); // the origin is the L's corner, on the ground or up an arm
    }

    [Fact]
    public void TheSameModelGivesTheSameShapeEveryTimeAndAByUidAndAReferenceToo()
    {
        string game = Game("local x = 1", "<Collision kind=\"box\"/>");
        using ScriptSession session = ScriptSession.StartGame(game, User);

        PhysicsShape first = session.Assets.LoadPhysicsShape(Model);
        PhysicsShape second = session.Assets.LoadPhysicsShape(Model);
        string reference = session.Assets.RefOf(Model);

        Assert.Same(first, second); // a hundred crates share one
        Assert.Same(first, session.Assets.LoadPhysicsShape(reference));
        Assert.StartsWith(Model, reference, StringComparison.Ordinal);
        Assert.Equal("offset", first.Kind); // the box is centered on the model's bounds, not on its origin
        Assert.Equal(2f * 2f * 1f, first.Volume, 0.2f);
        first.Destroy(); // a script that destroys it does not leave the library with a dead shape
        Assert.False(session.Assets.LoadPhysicsShape(Model).IsDestroyed);
    }

    [Fact]
    public void ABoxOfAModelThatSitsAtTheOriginHasNoOffset()
    {
        ModelCollision centered = ModelCollision.FromBox(Vector3.Zero, new Vector3(1, 2, 3));

        PhysicsShape shape = ModelPhysics.CreateShape(centered);

        Assert.Equal("box", shape.Kind);
        Assert.Equal(48f, shape.Volume, 0.5f);
        Assert.Equal("box", ModelPhysics.CreateShape(ModelCollision.FromBox(Vector3.Zero, new Vector3(1, 0, 1))).Kind); // a flat model gets a box with a little thickness
    }

    [Fact]
    public void AConvexHullModelIsAConvexHullShape()
    {
        string game = Game("local x = 1", "<Collision kind=\"convex_hull\"/>");
        using ScriptSession session = ScriptSession.StartGame(game, User);

        PhysicsShape shape = session.Assets.LoadPhysicsShape(Model);

        Assert.Equal("convex_hull", shape.Kind);
        Assert.InRange(shape.Volume, 3.4f, 3.6f); // the L (3) with its cut corner filled in
    }

    [Fact]
    public void AMeshModelIsAMeshShapeThatOnlyStaticAndKinematicBodiesCanHave()
    {
        string game = Game($$"""
            local Transform = world:component("Transform")
            local shape = assets:load_physics_shape("{{Model}}")
            local piece = world:create_entity()
            world:set(piece, Transform, { Position = Vector3(0, 4, 0), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
            local desc = BodyDesc.new()
            desc.shape = shape
            desc.motion = "static"
            physics:add_body(piece, desc)
            local other = world:create_entity()
            local dynamic = BodyDesc.new()
            dynamic.shape = shape
            local ok, message = pcall(function() physics:add_body(other, dynamic) end)
            fs.write_text("user://report.txt", shape.kind .. "|" .. tostring(ok) .. "|" .. tostring(message))
            """, "<Collision kind=\"mesh\"/>");

        using ScriptSession session = ScriptSession.StartGame(game, User);

        string report = File.ReadAllText(Path.Combine(User, "report.txt"));
        Assert.StartsWith("mesh|false|", report, StringComparison.Ordinal);
        Assert.Contains("only be the shape of a static or kinematic body", report, StringComparison.Ordinal);
        Assert.Equal(1, session.Physics.BodyCount);
    }

    [Fact]
    public void AModelWithoutACollisionSettingSaysHowToGiveItOne()
    {
        string game = Game("local x = 1", null);
        using ScriptSession session = ScriptSession.StartGame(game, User);

        string message = Assert.Throws<ValueException>(() => session.Assets.LoadPhysicsShape(Model)).Message;

        Assert.Contains("has no collision shape", message, StringComparison.Ordinal);
        Assert.Contains("<Collision kind=", message, StringComparison.Ordinal);
        Assert.Contains("l.glb.wimp", message, StringComparison.Ordinal);
    }

    [Fact]
    public void WhatIsNotAnImportedModelIsAnError()
    {
        string game = Game("local x = 1", "<Collision kind=\"box\"/>");
        using ScriptSession session = ScriptSession.StartGame(game, User);

        Assert.Contains("does not exist", Assert.Throws<ValueException>(() => session.Assets.LoadPhysicsShape("mod://core/models/gone.glb")).Message, StringComparison.Ordinal);
        Assert.Throws<ValueException>(() => session.Assets.LoadPhysicsShape("a|b|c"));
        Assert.Throws<ValueException>(() => session.Assets.LoadPhysicsShape("mod://core/mod.wmod")); // not a model
    }

    [Fact]
    public void TheDefinitionsDescribeTheLoader()
    {
        string game = Game("local x = 1", null);
        using ScriptSession session = ScriptSession.StartGame(game, User);

        Assert.Contains("function load_physics_shape(self, reference: string): PhysicsShape", DefinitionWriter.Write(), StringComparison.Ordinal);
    }
}
