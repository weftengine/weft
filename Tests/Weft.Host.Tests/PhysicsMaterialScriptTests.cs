using System;
using System.IO;
using Weft.Content.PhysicsMaterials;
using Weft.Native.Tests;
using Weft.Physics;
using Weft.Reflection;
using Weft.Scripting;
using Xunit;
using Flecs = Weft.Native.Flecs.Ecs;
using Jolt = Weft.Native.Jolt.Jolt;
using Lua = Weft.Native.Luau.Lua;

namespace Weft.Host.Tests;

/// <summary>Physics materials (<c>.wphy</c>) as a game's scripts use them: <c>assets:load_physics_material</c> over the files of a package, <c>BodyDesc.material</c>, and <c>physics:get_surface</c>.</summary>
public sealed class PhysicsMaterialScriptTests : IDisposable
{
    private const string Ice = "mod://core/physics/ice.wphy";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "weft-physics-material-" + Guid.NewGuid().ToString("N")).Replace('\\', '/');

    public PhysicsMaterialScriptTests()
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

    private string Write(string relative, string text)
    {
        string path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private string Game(string script)
    {
        Write("game/packages/core/mod.wmod", "<Mod id=\"core\" version=\"1.0.0\"><Script path=\"main.luau\"/></Mod>");
        Write("game/packages/core/physics/stone.wphy", "<PhysicsMaterial version=\"1\" uid=\"uid://4k2m9x7q1w3zg\" friction=\"0.9\" density=\"2400\" surface=\"stone\"/>");
        Write("game/packages/core/physics/ice.wphy", "<PhysicsMaterial version=\"1\" parent=\"mod://core/physics/stone.wphy\" friction=\"0.05\" restitution=\"0.1\" surface=\"ice\"/>");
        Write("game/packages/core/main.luau", script);
        return Path.Combine(_root, "game").Replace('\\', '/');
    }

    private string User => Path.Combine(_root, "user").Replace('\\', '/');

    private const string Crate = """
        local Transform = world:component("Transform")
        local function crate(desc)
            local entity = world:create_entity()
            world:set(entity, Transform, { Position = Vector3(0, 5, 0), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
            desc.shape = PhysicsShape.box(Vector3(0.5, 0.5, 0.5))
            physics:add_body(entity, desc)
            return entity
        end
        """;

    [Fact]
    public void AScriptLoadsAMaterialWithItsParentsAndMakesABodyOfIt()
    {
        string game = Game($$"""
            {{Crate}}
            local ice = assets:load_physics_material("{{Ice}}")
            local desc = BodyDesc.new()
            desc.material = ice
            local entity = crate(desc)
            fs.write_text("user://report.txt", string.format("%.2f %.2f %.2f %.0f %s|%s|%.0f", ice.friction, ice.restitution, desc.friction, ice.density, ice.surface, physics:get_surface(entity), physics:get_mass(entity)))
            """);

        using ScriptSession session = ScriptSession.StartGame(game, User);

        // The child's friction, restitution and surface, the parent's density: 1 m³ of 2400 kg/m³.
        Assert.Equal("0.05 0.10 0.05 2400 ice|ice|2400", File.ReadAllText(Path.Combine(User, "report.txt")));
    }

    [Fact]
    public void AValueTheScriptSetsOnTheDescriptionWinsOverTheMaterial()
    {
        string game = Game($$"""
            {{Crate}}
            local desc = BodyDesc.new()
            desc.material = assets:load_physics_material("{{Ice}}")
            desc.friction = 0.7
            desc.density = 100
            local entity = crate(desc)
            fs.write_text("user://report.txt", string.format("%.2f %.2f %.0f %s", desc.friction, desc.restitution, physics:get_mass(entity), physics:get_surface(entity)))
            """);

        using ScriptSession session = ScriptSession.StartGame(game, User);

        Assert.Equal("0.70 0.10 100 ice", File.ReadAllText(Path.Combine(User, "report.txt")));
    }

    [Fact]
    public void ABodyWithoutAMaterialHasNoSurface()
    {
        string game = Game($$"""
            {{Crate}}
            local entity = crate(BodyDesc.new())
            fs.write_text("user://report.txt", "[" .. physics:get_surface(entity) .. "]")
            """);

        using ScriptSession session = ScriptSession.StartGame(game, User);

        Assert.Equal("[]", File.ReadAllText(Path.Combine(User, "report.txt")));
    }

    [Fact]
    public void ByUidAndByReferenceTheSameMaterialLoads()
    {
        string game = Game($$"""
            local byUid = assets:load_physics_material("uid://4k2m9x7q1w3zg")
            local byRef = assets:load_physics_material("mod://old/place/stone.wphy|uid://4k2m9x7q1w3zg")
            fs.write_text("user://report.txt", byUid.surface .. " " .. byRef.surface)
            """);

        using ScriptSession session = ScriptSession.StartGame(game, User);

        Assert.Equal("stone stone", File.ReadAllText(Path.Combine(User, "report.txt")));
    }

    [Fact]
    public void LoadPhysicsMaterialGivesTheResolvedMaterialAndRefusesWhatIsNotOne()
    {
        string game = Game("local x = 1");

        using ScriptSession session = ScriptSession.StartGame(game, User);
        PhysicsMaterial ice = session.Assets.LoadPhysicsMaterial(Ice);

        Assert.Equal((0.05f, 0.1f, 2400f, "ice"), (ice.Friction, ice.Restitution, ice.Density, ice.Surface));

        Write("game/packages/core/physics/bad.wphy", "<PhysicsMaterial friction=\"11\"/>");
        Write("game/packages/core/physics/loop.wphy", "<PhysicsMaterial parent=\"mod://core/physics/loop.wphy\"/>");
        Assert.Contains("bad.wphy", Assert.Throws<ValueException>(() => session.Assets.LoadPhysicsMaterial("mod://core/physics/bad.wphy")).Message, StringComparison.Ordinal);
        Assert.Contains("circle", Assert.Throws<ValueException>(() => session.Assets.LoadPhysicsMaterial("mod://core/physics/loop.wphy")).Message, StringComparison.Ordinal);
        Assert.Contains("does not exist", Assert.Throws<ValueException>(() => session.Assets.LoadPhysicsMaterial("mod://core/physics/gone.wphy")).Message, StringComparison.Ordinal);
        Assert.Contains("is not a physics material", Assert.Throws<ValueException>(() => session.Assets.LoadPhysicsMaterial("mod://core/mod.wmod")).Message, StringComparison.Ordinal);
        Assert.Throws<ValueException>(() => session.Assets.LoadPhysicsMaterial("a|b|c"));
    }

    [Fact]
    public void AMaterialThatWasEditedIsSeenAtTheNextLoadAndExistingBodiesKeepTheirs()
    {
        string game = Game($$"""
            {{Crate}}
            local desc = BodyDesc.new()
            desc.material = assets:load_physics_material("{{Ice}}")
            crate(desc)
            """);

        using ScriptSession session = ScriptSession.StartGame(game, User);
        Assert.Equal(0.05f, session.Assets.LoadPhysicsMaterial(Ice).Friction);

        Write("game/packages/core/physics/ice.wphy", "<PhysicsMaterial parent=\"mod://core/physics/stone.wphy\" friction=\"0.2\" surface=\"ice\"/>");

        Assert.Equal(0.2f, session.Assets.LoadPhysicsMaterial(Ice).Friction);
        Assert.Equal(1, session.Physics.BodyCount);
    }

    [Fact]
    public void TheDefaultsOfTheDocumentAndOfTheBodyAreTheSame()
    {
        Assert.Equal(PhysicsMaterial.DefaultFriction, PhysicsMaterialAsset.DefaultFriction);
        Assert.Equal(PhysicsMaterial.DefaultRestitution, PhysicsMaterialAsset.DefaultRestitution);
        Assert.Equal(PhysicsMaterial.DefaultDensity, PhysicsMaterialAsset.DefaultDensity);
        Assert.Equal(PhysicsMaterial.MaxFriction, PhysicsMaterialAsset.MaxFriction);
        Assert.Equal(PhysicsMaterial.MaxDensity, PhysicsMaterialAsset.MaxDensity);
        Assert.Equal(PhysicsMaterialAsset.MaxSurfaceLength, 64);
    }

    [Fact]
    public void TheDefinitionsDescribeTheMaterialTheLoaderAndTheSurfaceLookup()
    {
        _ = Game("local x = 1");
        using ScriptSession session = ScriptSession.StartGame(Path.Combine(_root, "game").Replace('\\', '/'), User);

        string text = DefinitionWriter.Write();

        Assert.Contains("function load_physics_material(self, reference: string): PhysicsMaterial", text, StringComparison.Ordinal);
        Assert.Contains("function get_surface(self, entity: ", text, StringComparison.Ordinal);
        Assert.Contains("material: PhysicsMaterial?", text, StringComparison.Ordinal);
    }
}
