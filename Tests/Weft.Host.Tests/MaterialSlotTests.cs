using System;
using System.Globalization;
using System.IO;
using System.Linq;
using Weft.Ecs;
using Weft.Native.Tests;
using Weft.Reflection;
using Weft.Rendering;
using Xunit;
using Flecs = Weft.Native.Flecs.Ecs;
using Lua = Weft.Native.Luau.Lua;

namespace Weft.Host.Tests;

/// <summary>Per-slot material overrides (<see cref="MaterialSlots"/>) as a game uses them: in a scene, in a prefab and from a script that names a slot.</summary>
public sealed class MaterialSlotTests : IDisposable
{
    // A model of two triangles with two materials, "body" and "glass".
    private const string TwoSlotModel = """
        {"asset":{"version":"2.0"},"scene":0,"scenes":[{"nodes":[0,1]}],"nodes":[{"mesh":0},{"mesh":1,"translation":[2,0,0]}],"meshes":[{"primitives":[{"attributes":{"POSITION":0},"indices":1,"material":0}]},{"primitives":[{"attributes":{"POSITION":0},"indices":1,"material":1}]}],"materials":[{"name":"body"},{"name":"glass"}],"accessors":[{"bufferView":0,"componentType":5126,"count":3,"type":"VEC3","min":[0,0,0],"max":[1,1,0]},{"bufferView":1,"componentType":5123,"count":3,"type":"SCALAR"}],"bufferViews":[{"buffer":0,"byteOffset":0,"byteLength":36,"target":34962},{"buffer":0,"byteOffset":36,"byteLength":6,"target":34963}],"buffers":[{"byteLength":44,"uri":"data:application/octet-stream;base64,AAAAAAAAAAAAAAAAAACAPwAAAAAAAAAAAAAAAAAAgD8AAAAAAAABAAIAAAA="}]}
        """;

    private const string Red = "res://materials/red.wmat";
    private const string Blue = "res://materials/blue.wmat";
    private const string Car = "res://models/car.gltf";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "weft-slots-" + Guid.NewGuid().ToString("N")).Replace('\\', '/');

    public MaterialSlotTests()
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

    private void Write(string relative, string text)
    {
        string path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text.ReplaceLineEndings("\n"));
    }

    private string User => Path.Combine(_root, "user").Replace('\\', '/');

    private string Game(string script = "local x = 1")
    {
        Write("game/packages/core/mod.wmod", "<Mod id=\"core\" version=\"1.0.0\"><Script path=\"main.luau\"/></Mod>");
        Write("game/packages/core/main.luau", script);
        Write("game/models/car.gltf", TwoSlotModel);
        Write("game/materials/red.wmat", "<Material version=\"1\"><Color name=\"baseColor\" value=\"1 0 0 1\"/></Material>");
        Write("game/materials/blue.wmat", "<Material version=\"1\"><Color name=\"baseColor\" value=\"0 0 1 1\"/></Material>");
        return Path.Combine(_root, "game").Replace('\\', '/');
    }

    private static string Scene(string body) => "<Scene version=\"2\">" + body + "</Scene>";

    [Fact]
    public void TheModelsSlotsAreItsMaterialsByNameAndIndex()
    {
        using ScriptSession session = ScriptSession.StartGame(Game(), User);
        uint car = session.Models.Load(Car);

        Assert.Equal(["body", "glass"], session.Models.MaterialNamesOf(car));
        Assert.Equal(2, session.Models.SlotCount(car));
        Assert.Equal("glass", session.Models.SlotName(car, 1));
        Assert.Equal("", session.Models.SlotName(car, 2));
        Assert.Equal(1, session.Models.SlotIndex(car, "glass"));
        Assert.Equal(-1, session.Models.SlotIndex(car, "tyre"));
        Assert.Null(session.Models.MaterialNamesOf(0));
        Assert.Equal(0, session.Models.SlotCount(0));
    }

    [Fact]
    public void ASceneKeepsTheSlotsByPathAndAnOldSceneWithoutThemLoadsUnchanged()
    {
        string game = Game();
        string scene;
        using (ScriptSession session = ScriptSession.StartGame(game, User, runScripts: false))
        {
            uint car = session.Models.Load(Car);
            Entity entity = session.World.CreateEntity("Car");
            session.World.Set(entity, new ModelRenderer { Model = car });
            session.World.Set(entity, new MaterialSlots { Slot1 = session.Materials.Load(Red) });
            scene = session.World.SaveScene();
        }

        Assert.Contains($"<MaterialSlots Slot1=\"{Red}", scene, StringComparison.Ordinal);
        Assert.DoesNotContain("Slot0", scene, StringComparison.Ordinal);   // a slot that is not overridden is not written

        using (ScriptSession again = ScriptSession.StartGame(game, User, runScripts: false, scene: scene))
        {
            Entity entity = again.World.Lookup("Car");
            MaterialSlots slots = again.World.Get<MaterialSlots>(entity);
            Assert.Equal(0u, slots.Slot0);
            Assert.Equal(again.Materials.IdOf(Red), slots.Slot1);
            Assert.NotEqual(0u, slots.Slot1);
            Assert.Equal(scene, again.World.SaveScene());
        }

        // A scene from before the component: no MaterialSlots appears, and saving it again does not add one.
        string old = Scene($"<Entity id=\"1\" name=\"Car\"><ModelRenderer Model=\"{Car}\"/></Entity>");
        using ScriptSession plain = ScriptSession.StartGame(game, User, runScripts: false, scene: old);
        Entity car1 = plain.World.Lookup("Car");
        Assert.False(plain.World.Has<MaterialSlots>(car1));
        Assert.True(plain.World.Has<ModelRenderer>(car1));
        Assert.DoesNotContain("MaterialSlots", plain.World.SaveScene(), StringComparison.Ordinal);
    }

    [Fact]
    public void AScriptSetsASlotByNameOrByIndexAndAnUnknownOneIsIgnored()
    {
        string game = Game($$"""
            local ModelRenderer, MaterialSlots = world:component("ModelRenderer"), world:component("MaterialSlots")
            local car = models:load("{{Car}}")
            local red, blue = materials:load("{{Red}}"), materials:load("{{Blue}}")
            local entity = world:create_entity("Car")
            world:set(entity, ModelRenderer, { Model = car })
            local report = {}
            table.insert(report, tostring(models:slot_count(car)) .. models:slot_name(car, 1) .. tostring(models:slot_index(car, "glass")))
            table.insert(report, tostring(models:set_material_slot(world, entity, "glass", red)))
            table.insert(report, tostring(models:set_material_slot(world, entity, 0, blue)))
            table.insert(report, tostring(models:set_material_slot(world, entity, "tyre", red)))
            table.insert(report, tostring(models:set_material_slot(world, entity, 2, red)))
            table.insert(report, tostring(models:set_material_slot(world, entity, -1, red)))
            local slots = world:get(entity, MaterialSlots)
            table.insert(report, string.format("%d %d %d", slots.Slot0, slots.Slot1, slots.Slot2))
            table.insert(report, tostring(models:set_material_slot(world, entity, "glass", 0)))
            table.insert(report, tostring(world:get(entity, MaterialSlots).Slot1))
            -- an entity with no model renderer, and the second one: another entity's slots are its own
            local bare = world:create_entity("Bare")
            table.insert(report, tostring(models:set_material_slot(world, bare, 0, red)))
            table.insert(report, tostring(world:get(bare, MaterialSlots) == nil))
            fs.write_text("user://report.txt", table.concat(report, "|") .. "|" .. red .. "," .. blue)
            """);

        using ScriptSession session = ScriptSession.StartGame(game, User);
        string[] report = File.ReadAllText(Path.Combine(User, "report.txt")).Split('|');
        uint[] ids = [.. report[^1].Split(',').Select(s => uint.Parse(s, CultureInfo.InvariantCulture))];

        Assert.Equal("2glass1", report[0]);
        Assert.Equal(["true", "true", "false", "false", "false"], report[1..6]);
        Assert.Equal($"{ids[1]} {ids[0]} 0", report[6]);   // body (slot 0) is blue, glass (slot 1) is red, there is no slot 2
        Assert.Equal("true", report[7]);
        Assert.Equal("0", report[8]);                       // 0 puts the slot back
        Assert.Equal("false", report[9]);
        Assert.Equal("true", report[10]);
    }

    [Fact]
    public void APrefabCarriesSlotsAndAnInstanceOverridesOneOfThem()
    {
        string game = Game();
        Write("game/prefabs/car.wprf", $"""
            <?xml version="1.0" encoding="utf-8"?>
            <Prefab version="1" uid="uid://k3m5n7p9q1r3s" nextId="2">
              <Entity id="1" name="Car">
                <ModelRenderer Model="{Car}"/>
                <MaterialSlots Slot0="{Red}" Slot1="{Red}"/>
              </Entity>
            </Prefab>
            """);

        using ScriptSession session = ScriptSession.StartGame(game, User, runScripts: false,
            scene: Scene("<Entity id=\"1\" name=\"Plain\" prefab=\"res://prefabs/car.wprf\"/><Entity id=\"2\" name=\"Glassy\" prefab=\"res://prefabs/car.wprf\"><Override entity=\"1\"><MaterialSlots Slot1=\"" + Blue + "\"/></Override></Entity>"));
        World world = session.World;
        uint red = session.Materials.IdOf(Red);
        uint blue = session.Materials.IdOf(Blue);
        Assert.NotEqual(0u, red);
        Assert.NotEqual(0u, blue);

        MaterialSlots plain = world.Get<MaterialSlots>(world.Lookup("Plain"));
        MaterialSlots glassy = world.Get<MaterialSlots>(world.Lookup("Glassy"));
        Assert.Equal((red, red), (plain.Slot0, plain.Slot1));
        Assert.Equal((red, blue), (glassy.Slot0, glassy.Slot1));   // only the slot the instance overrides differs

        // What differs from the prefab is kept in the scene as a patch of the instance's component.
        string saved = world.SaveScene();
        Assert.Contains($"<MaterialSlots Slot1=\"{Blue}\"/>", saved, StringComparison.Ordinal);   // a patch of the instance: the one field that differs
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(saved, "MaterialSlots"));
        Assert.Contains(world.PrefabOverrides(world.Lookup("Glassy")), o => o.Component == "MaterialSlots" && o.Field == "Slot1");
        Assert.DoesNotContain(world.PrefabOverrides(world.Lookup("Plain")), o => o.Component == "MaterialSlots");
    }
}
