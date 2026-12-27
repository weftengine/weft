using System;
using System.Collections.Generic;
using System.Linq;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Network.Replication;
using Weft.Reflection;
using Xunit;
using static Weft.Network.Tests.Replication.ReplicationKit;

namespace Weft.Network.Tests.Replication;

/// <summary>Ownership: what an owner changes reaches the server and the others, what the server refuses is put back, and what a client that goes away owned stays or goes. And the replicated properties of behaviours.</summary>
public sealed class OwnershipTests : IDisposable
{
    private readonly List<Program> _programs = [];

    private Program Make()
    {
        var program = new Program();
        _programs.Add(program);
        return program;
    }

    public void Dispose()
    {
        foreach (Program program in _programs)
        {
            program.Dispose();
        }
    }

    private static Double3 PositionOf(Program program, Entity entity) => program.World.Get<Transform>(entity).Position;

    private static bool At(Program program, uint id, double x) => !program.Find(id).IsNull && program.World.TryGet(program.Find(id), out Transform t) && t.Position.X == x;

    // A player the server made for the first client, seen by both clients.
    private (Program Server, Program Owner, Program Other, Entity Player, uint Id) Session(Action<Program>? before = null)
    {
        Program server = Make();
        Program owner = Make();
        Program other = Make();
        before?.Invoke(server);
        Connect(server, owner, other);
        Entity player = server.Spawn(Double3.Zero, "Player");
        server.Replication.SetOwner(player, owner.Replication.LocalNumber);
        uint id = server.NetIdOf(player);
        Pump(() => At(owner, id, 0) && At(other, id, 0) && owner.World.Get<Replicated>(owner.Find(id)).Owner == owner.Replication.LocalNumber, With(server, owner, other));
        Run(20, With(server, owner, other));
        return (server, owner, other, player, id);
    }

    [Fact]
    public void WhatTheOwnerMovesReachesTheServerAndTheOthersAndStaysAsTheOwnerHasIt()
    {
        (Program server, Program owner, Program other, Entity player, uint id) = Session();
        Program[] all = With(server, owner, other);
        for (int x = 1; x <= 30; x++)
        {
            owner.World.Set(owner.Find(id), Transform.At(new Double3(x, 0, 0)));
            Run(2, all);
            Assert.Equal(x, PositionOf(owner, owner.Find(id)).X); // the server's copy, which is behind, is not put back over it
        }

        Pump(() => PositionOf(server, player).X == 30 && At(other, id, 30), all);
        Assert.Equal(30, PositionOf(owner, owner.Find(id)).X);

        // Only Transform is the owner's: its health is the server's, and what it writes there is overwritten.
        owner.World.Set(owner.Find(id), new Health { Current = 999, Max = 100 });
        server.World.Set(player, new Health { Current = 7, Max = 100 });
        Pump(() => owner.World.Get<Health>(owner.Find(id)).Current == 7, all);
        Assert.Equal(7, server.World.Get<Health>(player).Current);
    }

    [Fact]
    public void WhatANonOwnerChangesNeverReachesTheServer()
    {
        (Program server, Program owner, Program other, Entity player, uint id) = Session();
        Program[] all = With(server, owner, other);
        other.World.Set(other.Find(id), Transform.At(new Double3(50, 0, 0)));
        Run(60, all);
        Assert.Equal(0, PositionOf(server, player).X);
        Assert.Equal(0, PositionOf(owner, owner.Find(id)).X);
        server.World.Set(player, new Replicated { Owner = 0 });
        server.World.Set(player, Transform.At(new Double3(3, 0, 0)));
        Pump(() => At(other, id, 3) && At(owner, id, 3), all); // and what the server says goes over it
    }

    [Fact]
    public void TheServersHookRefusesAChangeAndMayTakeAnotherValueInstead()
    {
        (Program server, Program owner, Program other, Entity player, uint id) = Session(program => program.Replication.OwnerComponents = ["Transform", "Health"]);
        Program[] all = With(server, owner, other);
        var asked = new List<(int Owner, string Component)>();
        server.Replication.OwnerChange = (peer, entity, component, values) =>
        {
            Assert.Equal(player, entity);
            asked.Add((peer.Number, component));
            Dictionary<string, Value> fields = values.Fields.ToDictionary();
            if (component == "Health")
            {
                return fields["Current"].ToInt32() <= 100;
            }

            double x = fields["Position"].ToVector3().X;
            if (x > 10)
            {
                server.World.Set(entity, Transform.At(new Double3(10, 0, 0))); // clamp
                return false;
            }

            return true;
        };

        owner.World.Set(owner.Find(id), Transform.At(new Double3(8, 0, 0)));
        Pump(() => PositionOf(server, player).X == 8 && At(other, id, 8), all);
        owner.World.Set(owner.Find(id), Transform.At(new Double3(500, 0, 0)));
        Pump(() => At(owner, id, 10) && At(other, id, 10), all);
        Assert.Equal(10, PositionOf(server, player).X);

        owner.World.Set(owner.Find(id), new Health { Current = 50, Max = 100 });
        Pump(() => server.World.Get<Health>(player).Current == 50, all);
        owner.World.Set(owner.Find(id), new Health { Current = 5000, Max = 100 });
        Pump(() => owner.World.Get<Health>(owner.Find(id)).Current == 50, all);
        Run(30, all);
        Assert.Equal(50, server.World.Get<Health>(player).Current);
        Assert.Contains((owner.Replication.LocalNumber, "Health"), asked);
        Assert.Equal(10, PositionOf(owner, owner.Find(id)).X);
    }

    [Fact]
    public void WhenTheOwnerGoesTheEntityGoesBackToTheServerOrWithIt()
    {
        (Program server, Program owner, Program other, Entity player, uint id) = Session();
        Entity pet = server.Spawn(new Double3(1, 0, 0), "Pet");
        server.World.Set(pet, new Replicated { Owner = owner.Replication.LocalNumber, DespawnWithOwner = true });
        uint petId = server.NetIdOf(pet);
        Pump(() => !other.Find(petId).IsNull, With(server, owner, other));

        int gone = owner.Replication.LocalNumber; // 1 or 2: the two clients join together, in either order
        owner.Replication.Leave();
        Program[] rest = With(server, other);
        Pump(() => server.Replication.Connections.Count == 1 && !server.World.IsAlive(pet) && other.Find(petId).IsNull, rest);
        Assert.Equal(0, server.World.Get<Replicated>(player).Owner);
        Pump(() => other.World.Get<Replicated>(other.Find(id)).Owner == 0, rest);
        Assert.Throws<ValueException>(() => server.Replication.SetOwner(player, gone)); // a player who left owns nothing
        Assert.Throws<ValueException>(() => server.Replication.SetOwner(server.World.CreateEntity("Plain"), 0));
    }

    [Fact]
    public void AnEntityHandedToAClientStartsWhereTheServerHasItAndAPlayerTheServerRemovesLetsGoOfIt()
    {
        (Program server, Program owner, Program other, Entity player, uint id) = Session();
        Program[] all = With(server, owner, other);
        server.Replication.SetOwner(player, 0);
        Run(30, all);

        // Moved and given away at once: the new owner must not send back the place it was still showing.
        server.World.Set(player, Transform.At(new Double3(100, 0, 0)));
        server.Replication.SetOwner(player, other.Replication.LocalNumber);
        Pump(() => At(other, id, 100) && At(owner, id, 100), all);
        Run(30, all);
        Assert.Equal(100, PositionOf(server, player).X);

        ReplicationPeer removed = server.Replication.Connections.Single(peer => peer.Number == other.Replication.LocalNumber);
        removed.Connection.Close("Removed.", linger: true);
        Pump(() => server.Replication.Connections.Count == 1, all);
        Assert.Equal(0, server.World.Get<Replicated>(player).Owner);
        Assert.Throws<ValueException>(() => server.Replication.OwnerComponents = ["Replicated"]);
    }

    [Fact]
    public void AChangeThatArrivesAfterANewerPacketIsNotConfirmed()
    {
        Program server = Make();
        Assert.NotEqual(0, server.Replication.Host());
        using var owner = new RawClient(server);
        owner.Hello(server);
        Entity a = server.Spawn(Double3.Zero);
        Entity b = server.Spawn(Double3.Zero);
        server.Replication.SetOwner(a, 1);
        server.Replication.SetOwner(b, 1);
        Pump(() => owner.WireIds.ContainsKey(nameof(Transform)), With(server), extra: owner.Net.Update);

        owner.SendOwned(2, server.NetIdOf(b), Transform.At(new Double3(2, 0, 0)));
        Pump(() => owner.OwnerAck.Newest == 2, With(server), extra: owner.Net.Update);
        owner.SendOwned(1, server.NetIdOf(a), Transform.At(new Double3(1, 0, 0)));
        owner.SendOwned(3, server.NetIdOf(b), Transform.At(new Double3(3, 0, 0)));
        Pump(() => owner.OwnerAck.Newest == 3, With(server), extra: owner.Net.Update);

        Assert.Equal(0, PositionOf(server, a).X);
        Assert.Equal(1u, owner.OwnerAck.Bits); // packet 2, and not packet 1: the owner sends that change again
    }

    [Fact]
    public void AValueTheOwnerGoesBackToIsSentWhenTheServerHasAnother()
    {
        (Program server, Program owner, Program other, Entity player, uint id) = Session();
        Program[] all = With(server, owner, other);
        owner.World.Set(owner.Find(id), Transform.At(new Double3(1, 0, 0)));
        Pump(() => PositionOf(server, player).X == 1, all);
        Run(30, all);

        // The server takes 2, and what it answers is lost.
        owner.World.Set(owner.Find(id), Transform.At(new Double3(2, 0, 0)));
        Run(1, [owner], 1f / 30);
        try
        {
            Assert.True(server.Net.Simulate(0, 1));
            Pump(() => PositionOf(server, player).X == 2, [server], 1f / 30);
        }
        finally
        {
            _ = server.Net.Simulate(0);
        }

        owner.World.Set(owner.Find(id), Transform.At(new Double3(1, 0, 0)));
        Pump(() => PositionOf(server, player).X == 1, all);
    }

    [Fact]
    public void AnOwnerWhoseEntityIsAtRestWaitsForNothing()
    {
        (Program server, Program owner, Program other, Entity player, uint id) = Session();
        Program[] all = With(server, owner, other);
        owner.World.Set(owner.Find(id), Transform.At(new Double3(5, 0, 0)));
        Pump(() => PositionOf(server, player).X == 5 && At(other, id, 5), all);
        Run(60, all);

        Assert.All(server.Replication.Connections, peer => Assert.Equal(0, peer.EntitiesWaiting));
    }

    [Fact]
    public void AClientThatJoinsAfterSixtyFiveThousandOthersHasANumberNobodyHas()
    {
        Program server = Make();
        Program first = Make();
        Program second = Make();
        Program third = Make();
        Connect(server, first);
        server.Replication.LastNumber = ushort.MaxValue - 1;
        string address = $"127.0.0.1:{server.Net.ListeningPort}";
        Assert.True(second.Replication.Join(address));
        Pump(() => second.Replication.LocalNumber != 0, With(server, first, second));
        int heard = 0;
        third.Replication.On("old", (_, _) => heard++);
        second.Replication.On("old", (_, _) => heard++);
        server.Replication.CallAll("old", []);
        Assert.True(third.Replication.Join(address));
        Pump(() => third.Replication.LocalNumber != 0 && heard > 0, With(server, first, second, third));

        Assert.Equal(1, first.Replication.LocalNumber);
        Assert.Equal(ushort.MaxValue, second.Replication.LocalNumber);
        Assert.Equal(2, third.Replication.LocalNumber); // 0 is the server and 1 is taken
        Assert.Equal([1, ushort.MaxValue, 2], server.Replication.Connections.Select(peer => peer.Number));
    }

    [Fact]
    public void ATransformThatNoWorldCanHaveIsNotTakenFromAnOwner()
    {
        Program server = Make();
        Assert.NotEqual(0, server.Replication.Host());
        using var owner = new RawClient(server);
        owner.Hello(server);
        Entity entity = server.Spawn(Double3.Zero);
        server.Replication.SetOwner(entity, 1);
        uint id = server.NetIdOf(entity);
        Pump(() => owner.WireIds.ContainsKey(nameof(Transform)), With(server), extra: owner.Net.Update);
        uint sequence = 0;
        Transform Sent(Transform value)
        {
            owner.SendOwned(++sequence, id, value);
            Pump(() => owner.OwnerAck.Newest == sequence, With(server), extra: owner.Net.Update);
            return server.World.Get<Transform>(entity);
        }

        Transform good = Sent(Transform.At(new Double3(1, 2, 3)));
        Assert.Equal(1, good.Position.X);
        Assert.Equal(good, Sent(Transform.At(new Double3(1e300, 0, 0))));
        Assert.Equal(good, Sent(new Transform(Double3.Zero, System.Numerics.Quaternion.Identity, new System.Numerics.Vector3(1e38f, 1, 1))));
        Assert.Equal(System.Numerics.Quaternion.Identity, Sent(new Transform(Double3.Zero, default, System.Numerics.Vector3.One)).Rotation);
        Assert.Equal(1f, Sent(new Transform(Double3.Zero, new System.Numerics.Quaternion(3, 0, 0, 4), System.Numerics.Vector3.One)).Rotation.Length(), 1e-3f);
    }

    [Fact]
    public void AnOwnerThatSendsFarMorePacketsThanTicksIsNotHeardForAllOfThem()
    {
        Program server = Make();
        Assert.NotEqual(0, server.Replication.Host());
        using var owner = new RawClient(server);
        owner.Hello(server);
        Entity entity = server.Spawn(Double3.Zero);
        server.Replication.SetOwner(entity, 1);
        uint id = server.NetIdOf(entity);
        Pump(() => owner.WireIds.ContainsKey(nameof(Transform)), With(server), extra: owner.Net.Update);
        Run(60, With(server), extra: owner.Net.Update);
        int asked = 0;
        server.Replication.OwnerChange = (_, _, _, _) => ++asked > 0;

        for (uint i = 1; i <= 400; i++)
        {
            owner.SendOwned(i, id, Transform.At(new Double3(i, 0, 0)));
        }

        System.Threading.Thread.Sleep(200); // all of them are there before the server looks
        Run(5, With(server), extra: owner.Net.Update);
        Assert.InRange(asked, 1, 70);

        // It is heard again later.
        Run(60, With(server), extra: owner.Net.Update);
        owner.SendOwned(1000, id, Transform.At(new Double3(-1, 0, 0)));
        Pump(() => PositionOf(server, entity).X == -1, With(server), extra: owner.Net.Update);
    }

    private static Entity DefineDoor(World world) => world.DefineComponent(
        "Door",
        [("enabled", FieldKind.Bool), ("opened", FieldKind.Bool), ("angle", FieldKind.Float32), ("timer", FieldKind.Float32)],
        new Dictionary<string, InspectorMeta> { ["opened"] = new(Replicated: true), ["angle"] = new(Replicated: true) },
        module: "res://door.luau");

    private static unsafe void SetDoor(World world, Entity entity, Entity door, bool enabled, bool opened, float angle, float timer)
    {
        ComponentInfo info = world.GetComponentInfo(door)!;
        byte[] data = new byte[info.Size];
        fixed (byte* bytes = data)
        {
            FieldAccess.Write(bytes, info.FindField("enabled")!, Value.Bool(enabled));
            FieldAccess.Write(bytes, info.FindField("opened")!, Value.Bool(opened));
            FieldAccess.Write(bytes, info.FindField("angle")!, Value.Float(angle));
            FieldAccess.Write(bytes, info.FindField("timer")!, Value.Float(timer));
            world.SetPointer(entity, door, info.Size, bytes);
        }
    }

    private static unsafe (bool Enabled, bool Opened, float Angle, float Timer) DoorOf(World world, Entity entity, Entity door)
    {
        ComponentInfo info = world.GetComponentInfo(door)!;
        byte* data = world.GetPointer(entity, door);
        return (FieldAccess.Read(data, info.FindField("enabled")!).ToBool(), FieldAccess.Read(data, info.FindField("opened")!).ToBool(),
            FieldAccess.Read(data, info.FindField("angle")!).ToSingle(), FieldAccess.Read(data, info.FindField("timer")!).ToSingle());
    }

    [Fact]
    public void TheReplicatedPropertiesOfABehaviourFollowTheServerAndTheRestStayWithEachProgram()
    {
        Program server = Make();
        Program client = Make();
        Entity serverDoor = DefineDoor(server.World);
        Entity clientDoor = DefineDoor(client.World);

        // Both programs have the door from the same scene.
        Entity there = client.World.CreateEntity("Gate");
        client.World.Set(there, new Replicated());
        SetDoor(client.World, there, clientDoor, enabled: false, opened: false, angle: 0, timer: 123);
        Entity here = server.Spawn(Double3.Zero, "Gate");
        SetDoor(server.World, here, serverDoor, enabled: true, opened: false, angle: 0, timer: 1);
        Connect(server, client);
        Program[] all = With(server, client);
        uint id = server.NetIdOf(here);
        Pump(() => client.Find(id) == there, all);

        SetDoor(server.World, here, serverDoor, enabled: true, opened: true, angle: 90, timer: 2);
        Pump(() => DoorOf(client.World, there, clientDoor).Opened, all);
        Assert.Equal((false, true, 90f, 123f), DoorOf(client.World, there, clientDoor));
    }

    [Fact]
    public void AnOwnerSendsTheReplicatedPropertiesOfABehaviourTheServerLetsItChange()
    {
        Program server = Make();
        Program client = Make();
        server.Replication.OwnerComponents = ["Door"];
        Entity serverDoor = DefineDoor(server.World);
        Entity clientDoor = DefineDoor(client.World);
        Entity there = client.World.CreateEntity("Gate");
        client.World.Set(there, new Replicated());
        SetDoor(client.World, there, clientDoor, enabled: true, opened: false, angle: 0, timer: 9);
        Entity here = server.Spawn(Double3.Zero, "Gate");
        SetDoor(server.World, here, serverDoor, enabled: true, opened: false, angle: 0, timer: 1);
        Connect(server, client);
        Program[] all = With(server, client);
        server.Replication.SetOwner(here, client.Replication.LocalNumber);
        uint id = server.NetIdOf(here);
        Pump(() => client.Find(id) == there && client.World.Get<Replicated>(there).Owner != 0, all);
        Run(20, all);

        SetDoor(client.World, there, clientDoor, enabled: true, opened: true, angle: 45, timer: 77);
        Pump(() => DoorOf(server.World, here, serverDoor).Opened, all);
        Assert.Equal((true, true, 45f, 1f), DoorOf(server.World, here, serverDoor));
        Run(20, all);
        Assert.Equal((true, true, 45f, 77f), DoorOf(client.World, there, clientDoor));
    }
}
