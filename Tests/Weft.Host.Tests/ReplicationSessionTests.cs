using System;
using System.Diagnostics;
using System.IO;
using Weft.Ecs;
using Weft.Native.Tests;
using Weft.Network;
using Weft.Network.Replication;
using Weft.Reflection;
using Weft.Scripting;
using Xunit;
using Flecs = Weft.Native.Flecs.Ecs;
using Lua = Weft.Native.Luau.Lua;

namespace Weft.Host.Tests;

/// <summary>Replication between two running sessions, as a game's scripts use it: remote calls, ownership and the server's judge of it, and the replicated properties of a behaviour.</summary>
public sealed class ReplicationSessionTests : IDisposable
{
    private const float Frame = 1f / 60;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "weft-replication-" + Guid.NewGuid().ToString("N")).Replace('\\', '/');

    public ReplicationSessionTests()
    {
        NativeRequirements.Require(typeof(Lua).Assembly, "luau");
        NativeRequirements.Require(typeof(Flecs).Assembly, "flecs");
        NativeRequirements.Require(typeof(Weft.Native.Net.Net).Assembly, "weft_net");
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "door.luau"), """
            local Seen = world:component("Seen", { opened = "bool", angle = "f32", local_timer = "f32" })
            local M = {}
            M.properties = {
                opened = { type = "bool", default = false, replicated = true },
                angle = { type = "number", default = 0, replicated = true },
                timer = 7,
            }
            function M.on_update(self, dt)
                if replication.is_client then
                    world:set(self.entity, Seen, { opened = self.opened, angle = self.angle, local_timer = self.timer })
                end
            end
            return M
            """);
        File.WriteAllText(Path.Combine(_root, "mover.luau"), """
            local M = {}
            M.properties = {
                speed = 6,
                ticks = { type = "number", default = 0, replicated = true },
            }
            function M.on_net_tick(self, input, dt)
                if input.move == nil then
                    return
                end
                local Transform = world:component("Transform")
                local transform = world:get(self.entity, Transform)
                transform.Position += input.move * self.speed * dt
                world:set(self.entity, Transform, transform)
                world:set(self.entity, world:component("Mover"), { ticks = self.ticks + 1 })
            end
            return M
            """);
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

    // One program without the parts of a session that there can only be one of in a process (the UI): a world, its scripts, their behaviours and replication, stepped the way a session does it.
    private sealed class Peer : IDisposable
    {
        private readonly LuauVm _vm;
        private readonly BehaviourHost _behaviours;

        public Peer(string root, string source)
        {
            World = new World();
            Net = new NetSystem();
            Replication = new ReplicationSystem(World, Net);
            _vm = new LuauVm(new LuauVmOptions { Files = new PhysicalScriptFileSystem(), Output = (_, _, _) => { } });
            _vm.AddRoot(root);
            _vm.SetGlobal("world", World);
            _vm.SetGlobal("replication", Replication);
            _behaviours = new BehaviourHost(_vm, World);
            ScriptSession.ConnectPrediction(World, Replication, _behaviours);
            _ = _vm.Execute(_vm.BaseOwner, "=main", $$"""
                local Transform = world:component("Transform")
                local Replicated = world:component("Replicated")
                local gate = world:create_entity("Gate")
                world:set(gate, Transform, { Position = Vector3(0, 0, 0), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
                world:set(gate, Replicated, {})
                world:add_behaviour(gate, "{{root}}/door.luau")
                local Door = world:component("Door")
                {{source}}
                """);
        }

        public World World { get; }

        public NetSystem Net { get; }

        public ReplicationSystem Replication { get; }

        public void Step()
        {
            Net.Update();
            Replication.Receive(Frame);
            World.Progress(Frame);
            Replication.Send();
        }

        public void Dispose()
        {
            Replication.Dispose();
            Net.Dispose();
            _behaviours.Dispose();
            _vm.Dispose();
            World.Dispose();
        }
    }

    private static void Pump(Func<bool> done, params Peer[] peers)
    {
        var clock = Stopwatch.StartNew();
        while (!done())
        {
            Assert.True(clock.Elapsed.TotalSeconds < 20, "timed out waiting");
            foreach (Peer peer in peers)
            {
                peer.Step();
            }

            System.Threading.Thread.Sleep(1);
        }
    }

    private static unsafe Value Field(Peer session, string component, string field)
    {
        Entity gate = session.World.Lookup("Gate");
        Entity id = session.World.FindComponent(component);
        if (id.IsNull || !session.World.Has(gate, id))
        {
            return default;
        }

        return FieldAccess.Read(session.World.GetPointer(gate, id), session.World.GetComponentInfo(id)!.FindField(field)!);
    }

    [Fact]
    public void ScriptsCallEachOtherOwnEntitiesAndShareTheReplicatedPropertiesOfABehaviour()
    {
        using var server = new Peer(_root, """
            local Got = world:component("Got", { calls = "i32", same = "bool", owner = "i32", asked = "i32" })
            world:set(gate, Got, {})
            replication:on("open", function(peer, angle, extra, bytes, id)
                local right = extra[1] == "a" and extra[2].b == true and buffer.tostring(bytes) == "hi" and replication:entity_of_net_id(id) == gate
                world:set(gate, Got, { calls = world:get(gate, Got).calls + 1, same = right, owner = peer.number })
                world:set(gate, Door, { opened = true, angle = angle })
                replication:set_owner(gate, peer)
                replication:call_client(peer, "opened", replication:net_id_of(gate), { at = Vector3(1, 2, 3) })
            end, { from_clients = true })
            replication:on_owner_change(function(peer, entity, component, values)
                world:set(entity, Got, { asked = world:get(entity, Got).asked + 1 })
                if values.Position.x > 2 then
                    world:set(entity, Transform, { Position = Vector3(2, 0, 0) })
                    return false
                end
                return true
            end)
            """);
        using var client = new Peer(_root, """
            local Heard = world:component("Heard", { right = "bool" })
            world:set(gate, Heard, {})
            replication:on("opened", function(id, info)
                world:set(gate, Heard, { right = replication:entity_of_net_id(id) == gate and info.at == Vector3(1, 2, 3) })
            end)
            replication.joined:connect(function()
                replication.spawned:connect(function(entity)
                    replication:call_server("open", 90, { "a", { b = true } }, buffer.fromstring("hi"), replication:net_id_of(entity))
                end)
            end)
            local moved = false
            world:system("Move", { Replicated, Transform }, function(entity, replicated, transform)
                if not moved and replicated.Owner ~= 0 and replicated.Owner == replication.local_number then
                    moved = true
                    world:set(entity, Transform, { Position = Vector3(5, 0, 0) })
                end
            end, "on_update")
            """);

        int port = server.Replication.Host(0);
        Assert.True(port > 0);
        Assert.True(client.Replication.Join($"127.0.0.1:{port}"));

        Pump(() => Field(client, "Heard", "right") is { IsNil: false } heard && heard.ToBool(), server, client);
        Assert.Equal(1, Field(server, "Got", "calls").ToInt32());
        Assert.True(Field(server, "Got", "same").ToBool());
        Assert.Equal(1, Field(server, "Got", "owner").ToInt32());

        // The behaviour's replicated properties are on the client, in the component and in `self`; the other property is the client's own.
        Pump(() => Field(client, "Seen", "angle") is { IsNil: false } angle && angle.ToSingle() == 90f, server, client);
        Assert.True(Field(client, "Seen", "opened").ToBool());
        Assert.Equal(7f, Field(client, "Seen", "local_timer").ToSingle());

        // The owner moved to 5; the server's judge clamps it to 2, and the owner is told.
        Pump(() => Field(server, "Got", "asked").ToInt32() > 0 && X(client) == 2, server, client);
        Assert.Equal(2, X(server));
    }

    [Fact]
    public void ABehaviourStepsWithTheOwnersInputOnBothSidesAndTheyAgree()
    {
        using var server = new Peer(_root, $$"""
            world:add_behaviour(gate, "{{_root}}/mover.luau")
            replication.joined:connect(function(peer)
                replication:set_owner(gate, peer)
            end)
            """);
        using var client = new Peer(_root, $$"""
            world:add_behaviour(gate, "{{_root}}/mover.luau")
            local Sampled = world:component("Sampled", { moves = "i32" })
            world:set(gate, Sampled, {})
            replication:on_input(function()
                local moves = world:get(gate, Sampled).moves
                if moves >= 20 then
                    return {}
                end
                world:set(gate, Sampled, { moves = moves + 1 })
                return { move = Vector3(1, 0, 0), jump = false, say = "hi" }
            end)
            """);

        int port = server.Replication.Host(0);
        Assert.True(client.Replication.Join($"127.0.0.1:{port}"));

        Pump(() => Field(server, "Mover", "ticks") is { IsNil: false } ticks && ticks.ToSingle() == 20f && Field(client, "Mover", "ticks").ToSingle() == 20f && Math.Abs(X(client) - 4) < 1e-4 && Math.Abs(X(server) - 4) < 1e-4, server, client);
        Assert.Equal(6f, Field(client, "Mover", "speed").ToSingle());
        Assert.Equal(20, Field(client, "Sampled", "moves").ToInt32());
    }

    private static unsafe double X(Peer session)
    {
        Entity gate = session.World.Lookup("Gate");
        return session.World.Get<Transform>(gate).Position.X;
    }
}
