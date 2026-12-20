using System;
using System.IO;
using Weft.Native.Tests;
using Weft.Scripting;
using Xunit;
using Flecs = Weft.Native.Flecs.Ecs;
using Lua = Weft.Native.Luau.Lua;

namespace Weft.Host.Tests;

/// <summary>Behaviours in a running session: the fixed update at the physics step, contacts and sensors from the physics world, the end of the game.</summary>
public sealed class BehaviourSessionTests : IDisposable
{
    private const float Frame = 1f / 64;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "weft-behaviours-" + Guid.NewGuid().ToString("N")).Replace('\\', '/');

    public BehaviourSessionTests()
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
            // A leftover temp folder is not a test failure.
        }
    }

    private ScriptSession Start(string main, params (string Name, string Source)[] modules)
    {
        foreach ((string name, string source) in modules)
        {
            File.WriteAllText(Path.Combine(_root, name + ".luau"), source);
        }

        string path = Path.Combine(_root, "main.luau");
        File.WriteAllText(path, main.Replace("$ROOT", _root, StringComparison.Ordinal));
        return ScriptSession.Start(path.Replace('\\', '/'));
    }

    private static void Frames(ScriptSession session, int count)
    {
        for (int i = 0; i < count; i++)
        {
            session.Progress(Frame);
            session.EndFrame();
        }
    }


    [Fact]
    public void FixedUpdateRunsOncePerPhysicsStepAndContactsReachTheBodiesBehaviours()
    {
        using ScriptSession session = Start("""
            local probe = world:component("Probe", { fixed = "i32", touched = "i32", sensed = "i32" })
            local transform = world:component("Transform")
            local function place(name, at)
                local e = world:create_entity(name)
                world:set(e, transform, { Position = at, Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
                world:set(e, probe, {})
                return e
            end
            local floor = place("floor", Vector3(0, -1, 0))
            local desc = BodyDesc.new()
            desc.shape = PhysicsShape.box(Vector3(100, 1, 100))
            desc.motion = "static"
            desc.events = true
            physics:add_body(floor, desc)
            local ball = place("ball", Vector3(0, 2, 0))
            local body = BodyDesc.new()
            body.shape = PhysicsShape.sphere(0.5)
            body.events = true
            physics:add_body(ball, body)
            local zone = place("zone", Vector3(10, 0, 0))
            local sensor = BodyDesc.new()
            sensor.shape = PhysicsShape.sphere(2)
            sensor.motion = "static"
            sensor.is_sensor = true
            sensor.events = true
            physics:add_body(zone, sensor)
            local walker = place("walker", Vector3(10, 0, 0))
            local walks = BodyDesc.new()
            walks.shape = PhysicsShape.sphere(0.2)
            walks.gravity_factor = 0
            walks.events = true
            physics:add_body(walker, walks)
            world:add_behaviour(ball, "$ROOT/count.luau")
            world:add_behaviour(floor, "$ROOT/count.luau")
            world:add_behaviour(zone, "$ROOT/count.luau")
            """,
            ("count", """
                local M = {}
                local function bump(self, field)
                    local probe = world:component("Probe")
                    world:set(self.entity, probe, { [field] = world:get(self.entity, probe)[field] + 1 })
                end
                function M.on_fixed_update(self, dt) bump(self, "fixed") end
                function M.on_contact_began(self, other, point, normal) bump(self, "touched") end
                function M.on_sensor_entered(self, other) bump(self, "sensed") end
                return M
                """));

        Frames(session, 64 * 3);

        Assert.Equal(3, session.Behaviours!.InstanceCount);
        Assert.True(session.Physics.Steps > 100);
        Assert.Equal((int)session.Physics.Steps, Probe(session, "ball").Fixed);
        Assert.True(Probe(session, "ball").Touched >= 1);   // the ball hit the floor (and bounced, perhaps)
        Assert.True(Probe(session, "floor").Touched >= Probe(session, "ball").Touched);   // and the floor felt them (and the walker's)
        Assert.True(Probe(session, "zone").Sensed >= 1);   // the walker was inside the zone from the start (the floor too)
    }

    private static unsafe (int Fixed, int Touched, int Sensed) Probe(ScriptSession session, string name)
    {
        Weft.Reflection.Entity component = session.World.FindComponent("Probe");
        int* data = (int*)session.World.GetPointer(session.World.Lookup(name), component);
        Weft.Reflection.ComponentInfo info = session.World.GetComponentInfo(component)!;
        return (data[info.FindField("fixed")!.Offset / 4], data[info.FindField("touched")!.Offset / 4], data[info.FindField("sensed")!.Offset / 4]);
    }

    private static unsafe float Field(ScriptSession session, string entity, string field)
    {
        Weft.Reflection.Entity component = session.World.FindComponent("Hits");
        byte* data = session.World.GetPointer(session.World.Lookup(entity), component);
        Weft.Reflection.FieldDef def = session.World.GetComponentInfo(component)!.FindField(field)!;
        return def.Kind == Weft.Reflection.FieldKind.Int32 ? *(int*)(data + def.Offset) : *(float*)(data + def.Offset);
    }

    [Fact]
    public void AuthoredBodiesTellTheirBehavioursOfCollisionsAndTriggers()
    {
        using ScriptSession session = Start("""
            local Hits = world:component("Hits", { enter = "i32", exit = "i32", trigger_in = "i32", trigger_out = "i32", speed = "f32", normal_y = "f32", other_len = "i32", table_ok = "i32" })
            local Transform = world:component("Transform")
            local Collider = world:component("Collider")
            local Rigidbody = world:component("Rigidbody")
            local function place(name, at)
                local e = world:create_entity(name)
                world:set(e, Transform, { Position = at, Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
                world:set(e, Hits, {})
                return e
            end
            local ground = place("ground", Vector3(0, -1, 0))
            world:set(ground, Collider, { Size = Vector3(100, 2, 100) })
            local crate = place("crate", Vector3(0, 4, 0))
            world:set(crate, Collider, { Size = Vector3(1, 1, 1) })
            world:set(crate, Rigidbody, {})
            local zone = place("zone", Vector3(0, 2.5, 0))
            world:set(zone, Collider, { Size = Vector3(4, 0.5, 4), IsTrigger = true })
            -- a crate and a ground that only have a behaviour with no collision callback
            local quiet_ground = place("quiet_ground", Vector3(200, -1, 0))
            world:set(quiet_ground, Collider, { Size = Vector3(10, 2, 10) })
            local quiet_crate = place("quiet_crate", Vector3(200, 3, 0))
            world:set(quiet_crate, Collider, { Size = Vector3(1, 1, 1) })
            world:set(quiet_crate, Rigidbody, {})
            for _, e in { ground, crate, zone } do
                world:add_behaviour(e, "$ROOT/watch.luau")
            end
            world:add_behaviour(quiet_crate, "$ROOT/idle.luau")
            """,
            ("idle", "local M = {} function M.on_update(self, dt) end return M"),
            ("watch", """
                local M = {}
                local function bump(self, field)
                    local Hits = world:component("Hits")
                    world:set(self.entity, Hits, { [field] = world:get(self.entity, Hits)[field] + 1 })
                end
                function M.on_collision_enter(self, other, contact)
                    local Hits = world:component("Hits")
                    bump(self, "enter")
                    world:set(self.entity, Hits, {
                        speed = contact.speed,
                        normal_y = contact.normal.y,
                        other_len = #world:get_name(other),
                        table_ok = if typeof(contact.point) == "vector" and type(contact.surface) == "string" then 1 else 0,
                    })
                end
                function M.on_collision_exit(self, other) bump(self, "exit") end
                function M.on_trigger_enter(self, other) bump(self, "trigger_in") end
                function M.on_trigger_exit(self, other) bump(self, "trigger_out") end
                return M
                """));
        var collided = new System.Collections.Generic.List<Weft.Reflection.Entity>();
        _ = session.Physics.Collided.Connect((a, b, _) => { collided.Add(a); collided.Add(b); });

        Frames(session, 64 * 3);

        // The crate fell through the zone and landed on the ground: both ends of each pair heard it, with the other's name.
        Assert.Equal(1f, Field(session, "crate", "enter"));
        Assert.Equal(1f, Field(session, "ground", "enter"));
        Assert.Equal(6f, Field(session, "crate", "other_len")); // "ground"
        Assert.Equal(5f, Field(session, "ground", "other_len")); // "crate"
        Assert.Equal(1f, Field(session, "crate", "table_ok"));
        Assert.InRange(Field(session, "crate", "speed"), 4f, 9f);
        Assert.InRange(Field(session, "crate", "normal_y"), -1.1f, -0.9f);   // points from self toward other: down, for the crate
        Assert.Equal(0f, Field(session, "crate", "exit")); // it lies there, asleep
        Assert.Equal(1f, Field(session, "crate", "trigger_in"));
        Assert.Equal(1f, Field(session, "crate", "trigger_out"));
        Assert.Equal(1f, Field(session, "zone", "trigger_in"));
        Assert.Equal(1f, Field(session, "zone", "trigger_out"));
        Assert.Equal(0f, Field(session, "ground", "trigger_in"));
        Assert.DoesNotContain(session.World.Lookup("quiet_crate"), collided); // nothing listens there: its contacts are not even reported
    }

    [Fact]
    public unsafe void AnEditingSessionRunsNoBehavioursAndTheSceneItSavesRunsThemInAGame()
    {
        string game = Path.Combine(_root, "game").Replace('\\', '/');
        Directory.CreateDirectory(Path.Combine(game, "packages", "scene"));
        File.WriteAllText(Path.Combine(game, "packages", "scene", "mod.wmod"), "<Mod id=\"scene\" version=\"1.0.0\"><Script path=\"main.luau\"/></Mod>");
        File.WriteAllText(Path.Combine(game, "packages", "scene", "main.luau"), "print('entry')");
        File.WriteAllText(Path.Combine(game, "packages", "scene", "mover.luau"), """
            local M = {}
            M.properties = { speed = 2 }
            function M.on_update(self, dt)
                local transform = world:component("Transform")
                world:set(self.entity, transform, { Position = world:get(self.entity, transform).Position + Vector3(self.speed * dt, 0, 0) })
            end
            return M
            """);

        string scene;
        using (ScriptSession editing = ScriptSession.StartGame(game, Path.Combine(_root, "user"), runScripts: false))
        {
            Assert.Null(editing.Behaviours);   // nothing runs while a scene is edited
            Weft.Ecs.World world = editing.World;
            Weft.Reflection.Entity entity = world.CreateEntity("mover");
            world.Set(entity, new Weft.Ecs.Transform { Position = default, Rotation = System.Numerics.Quaternion.Identity, Scale = System.Numerics.Vector3.One });
            BehaviourModule module = editing.BehaviourModules.Load("mod://scene/mover.luau");
            Weft.Reflection.Entity id = BehaviourModules.Define(world, module);
            byte[] defaults = module.DefaultsFor(world.GetComponentInfo(id)!);
            fixed (byte* data = defaults)
            {
                world.SetPointer(entity, id, defaults.Length, data);
            }


            Frames(editing, 30);
            Assert.Equal(0d, world.Get<Weft.Ecs.Transform>(entity).Position.X);
            scene = world.SaveScene();
        }

        using ScriptSession playing = ScriptSession.StartGame(game, Path.Combine(_root, "user"), runScripts: true, scene: scene);
        Frames(playing, 64);
        Assert.Equal(1, playing.Behaviours!.InstanceCount);
        double x = playing.World.Get<Weft.Ecs.Transform>(playing.World.Lookup("mover")).Position.X;
        Assert.InRange(x, 1.9f, 2.1f);   // two units a second, for a second of frames
    }
}
