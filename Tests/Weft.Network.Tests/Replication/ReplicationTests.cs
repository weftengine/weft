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

/// <summary>A server and its clients in one process, over the loopback interface: what the server makes shows up in the clients' worlds.</summary>
public sealed class ReplicationTests : IDisposable
{
    private readonly List<Program> _programs = [];

    private Program Make(string gameVersion = "", int tickRate = 30, float delay = 0.1f, int bandwidth = ReplicationSystem.DefaultBandwidth)
    {
        var program = new Program(gameVersion, tickRate, delay, bandwidth);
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

    [Fact]
    public void AnEntityTheServerMarksAppearsOnTheClientWithItsComponents()
    {
        Program server = Make();
        Program client = Make();
        Connect(server, client);
        Assert.True(server.Replication.IsServer);
        Assert.True(client.Replication.IsClient);
        Assert.Equal(1, client.Replication.LocalNumber);
        Assert.Equal(1, server.Replication.Connections[0].Number);

        var spawned = new List<Entity>();
        client.Replication.Spawned.Connect(spawned.Add);
        var serverSpawned = new List<Entity>();
        server.Replication.Spawned.Connect(serverSpawned.Add);

        Entity entity = server.Spawn(new Double3(4, 5, 6), "Crate", health: 42);
        uint netId = server.NetIdOf(entity);
        Assert.NotEqual(0u, netId); // given when the component is set

        Pump(() => client.Find(netId) is { IsNull: false } found && client.World.TryGet(found, out Health _) && client.World.TryGet(found, out Transform _), With(server, client));

        Entity copy = client.Find(netId);
        Assert.Equal(42, client.World.Get<Health>(copy).Current);
        Assert.Equal(100, client.World.Get<Health>(copy).Max);
        Assert.Equal(new Double3(4, 5, 6), client.World.Get<Transform>(copy).Position);
        Assert.Equal(netId, client.World.Get<Replicated>(copy).NetId);
        Assert.Equal("Crate", client.World.GetName(copy));
        Assert.Equal([copy], spawned);
        Assert.Equal([entity], serverSpawned);
    }

    [Fact]
    public void AChangeArrivesAndAnUnchangedEntityIsNotSentAgain()
    {
        Program server = Make();
        Program client = Make();
        Connect(server, client);
        Entity entity = server.Spawn(Double3.Zero, health: 1);
        uint netId = server.NetIdOf(entity);
        Pump(() => client.Find(netId) is { IsNull: false } c && client.World.TryGet(c, out Health h) && h.Current == 1, With(server, client));

        server.World.Set(entity, new Health { Current = 2, Max = 100 });
        Pump(() => client.World.Get<Health>(client.Find(netId)).Current == 2, With(server, client));

        // Everything is in the client's world and confirmed: the server has nothing but its heartbeat to send.
        Run(30, With(server, client));
        ReplicationPeer peer = server.Replication.Connections[0];
        long before = peer.TotalSnapshotBytes;
        Run(60, With(server, client));
        long quiet = peer.TotalSnapshotBytes - before;
        Assert.True(quiet < 60 * 20, $"a quiet second cost {quiet} bytes");
    }

    [Fact]
    public void AnAssetInAFileArrivesAsThatOneAndNotAsItsFile()
    {
        Program server = Make();
        Program client = Make();
        Connect(server, client);
        Entity entity = server.Spawn(Double3.Zero);
        server.World.Set(entity, new PartOfFile { Part = 3, Name = 4 });
        uint netId = server.NetIdOf(entity);

        Pump(() => client.Find(netId) is { IsNull: false } c && client.World.TryGet(c, out PartOfFile _), With(server, client));

        Assert.Equal(3u, client.World.Get<PartOfFile>(client.Find(netId)).Part); // the UID is the one of the file, and every clip of it has the same
        Assert.Equal(4u, client.World.Get<PartOfFile>(client.Find(netId)).Name); // and one that is in no file (a joint) arrives by its name
    }

    [Fact]
    public void ALocalComponentIsNeverSent()
    {
        Program server = Make();
        Program client = Make();
        Connect(server, client);
        Entity entity = server.Spawn(Double3.Zero);
        server.World.Set(entity, new LocalNote { Value = 5 });
        server.World.Set(entity, new Counter { Value = 8 });
        uint netId = server.NetIdOf(entity);

        Pump(() => client.Find(netId) is { IsNull: false } c && client.World.TryGet(c, out Counter _), With(server, client));

        Entity copy = client.Find(netId);
        Assert.False(client.World.Has<LocalNote>(copy));
        Assert.True(TypeRegistry.GetComponent<LocalNote>().IsLocal);
        Assert.False(TypeRegistry.GetComponent<Counter>().IsLocal);
    }

    [Fact]
    public void ATagAndARemovedComponentFollow()
    {
        Program server = Make();
        Program client = Make();
        Connect(server, client);
        Entity entity = server.Spawn(Double3.Zero);
        server.World.Add<Marker>(entity);
        uint netId = server.NetIdOf(entity);
        Pump(() => client.Find(netId) is { IsNull: false } c && client.World.Has<Marker>(c) && client.World.Has<Health>(c), With(server, client));

        server.World.Remove<Marker>(entity);
        server.World.Remove<Health>(entity);
        Pump(() => !client.World.Has<Marker>(client.Find(netId)) && !client.World.Has<Health>(client.Find(netId)), With(server, client));
        Assert.True(client.World.Has<Transform>(client.Find(netId)));
    }

    [Fact]
    public void ADespawnRemovesTheClientsCopy()
    {
        Program server = Make();
        Program client = Make();
        Connect(server, client);
        Entity a = server.Spawn(Double3.Zero);
        Entity b = server.Spawn(Double3.One);
        Entity c = server.Spawn(new Double3(2, 2, 2));
        uint idA = server.NetIdOf(a);
        uint idB = server.NetIdOf(b);
        uint idC = server.NetIdOf(c);
        Pump(() => !client.Find(idA).IsNull && !client.Find(idB).IsNull && !client.Find(idC).IsNull && client.World.Has<Health>(client.Find(idC)), With(server, client));
        Entity copyA = client.Find(idA);
        Entity copyB = client.Find(idB);

        var gone = new List<Entity>();
        client.Replication.Despawned.Connect(gone.Add);
        var serverGone = new List<Entity>();
        server.Replication.Despawned.Connect(serverGone.Add);
        server.World.Destroy(a);                 // the entity dies
        server.World.Remove<Replicated>(b);      // the entity is no longer shown, and lives on
        Pump(() => !client.World.IsAlive(copyA) && !client.World.IsAlive(copyB), With(server, client));

        Assert.True(client.World.IsAlive(client.Find(idC)));
        Assert.True(server.World.IsAlive(b));
        Assert.Equal(2, gone.Count);
        Assert.Equal(2, serverGone.Count);
        Assert.True(client.Find(idA).IsNull);
    }

    [Fact]
    public void ChildrenAreSpawnedUnderTheirParentsAndMoveWithThem()
    {
        Program server = Make();
        Program client = Make();
        Connect(server, client);

        // The child is made first: its parent is told about first all the same.
        Entity parent = server.World.CreateEntity("Vehicle");
        Entity child = server.Spawn(new Double3(0, 1, 0), "Wheel", parent: parent);
        server.World.Set(parent, Transform.At(new Double3(10, 0, 0)));
        server.World.Set(parent, new Replicated());
        Entity other = server.Spawn(Double3.Zero, "Other");
        uint parentId = server.NetIdOf(parent);
        uint childId = server.NetIdOf(child);
        uint otherId = server.NetIdOf(other);

        Pump(() => !client.Find(childId).IsNull && !client.Find(parentId).IsNull && client.World.TryGet(client.Find(childId), out Transform _), With(server, client));
        Assert.Equal(client.Find(parentId), client.World.GetParent(client.Find(childId)));
        Assert.Equal("Wheel", client.World.GetName(client.Find(childId)));

        // Another parent, later.
        server.World.SetParent(child, other);
        Pump(() => client.World.GetParent(client.Find(childId)) == client.Find(otherId) && !client.Find(otherId).IsNull, With(server, client));

        // And none.
        server.World.Reparent(child, null);
        Pump(() => client.World.GetParent(client.Find(childId)).IsNull, With(server, client));
    }

    [Fact]
    public void ALateJoinerGetsTheWholeWorldInPieces()
    {
        Program server = Make();
        int port = server.Replication.Host(0);
        Assert.True(port > 0);
        var ids = new List<uint>();
        for (int i = 0; i < 400; i++)
        {
            Entity e = server.Spawn(new Double3(i, 0, 0), $"Thing {i}", health: i);
            ids.Add(server.NetIdOf(e));
        }

        Run(30, [server]);
        Program client = Make();
        Assert.True(client.Replication.Join($"127.0.0.1:{port}"));
        Pump(() => ids.All(id => !client.Find(id).IsNull && client.World.TryGet(client.Find(id), out Health _) && client.World.TryGet(client.Find(id), out Transform _)), With(server, client), seconds: 20);

        for (int i = 0; i < ids.Count; i++)
        {
            Assert.Equal(i, client.World.Get<Health>(client.Find(ids[i])).Current);
        }

        // Another one comes after that, and gets the same.
        Program second = Make();
        Assert.True(second.Replication.Join($"127.0.0.1:{port}"));
        Pump(() => ids.All(id => !second.Find(id).IsNull && second.World.TryGet(second.Find(id), out Health _)), With(server, client, second), seconds: 20);
        Assert.Equal(2, second.Replication.LocalNumber);
        Assert.Equal(2, server.Replication.Connections.Count);
    }

    [Fact]
    public void AWorldLargerThanTheConnectionTakesAtOnceArrivesWhole()
    {
        const int Count = 3500;
        Program server = Make();
        Program client = Make();
        for (int i = 0; i < Count; i++)
        {
            _ = server.Spawn(new Double3(i, 0, 0), $"{i:D5} {new string('n', 200)}"); // 700 kB of names: the transport takes 512 kB
        }

        bool? there = null;
        client.Replication.On("look", (_, arguments) => there = !client.Find((uint)arguments[0].ToInt64()).IsNull);
        Connect(server, client);
        Entity last = server.Spawn(Double3.Zero, "Last", health: 77);
        uint id = server.NetIdOf(last);
        server.Replication.CallAll("look", [Value.Int(id)]);
        Program[] all = With(server, client);

        Pump(() => client.Replication.Connections[0].EntityCount == Count + 1, all, seconds: 30);
        Pump(() => client.World.TryGet(client.Find(id), out Health h) && h.Current == 77 && there is not null, all, seconds: 20);
        Assert.True(there); // a call comes after the spawns of its tick, also when those had to wait
    }

    [Fact]
    public void NamesThatAreTooLongForTheWireDoNotTakeTheEntityWithThem()
    {
        Program server = Make();
        Program client = Make();
        Connect(server, client);
        string name = string.Concat(Enumerable.Repeat("née ", 90)); // 450 bytes
        Entity entity = server.Spawn(Double3.Zero, name, health: 5);
        Entity odd = server.World.DefineComponent(new string('c', 200), new[] { ("Value", FieldKind.Float32) });
        server.World.Add(entity, odd);
        uint id = server.NetIdOf(entity);

        Pump(() => client.World.TryGet(client.Find(id), out Health h) && h.Current == 5, With(server, client));
        string arrived = client.World.GetName(client.Find(id))!;
        Assert.StartsWith(arrived.TrimEnd(), name, StringComparison.Ordinal);
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(arrived), 250, 256);
    }

    [Fact]
    public void AComponentThatTheClientDefinesLaterHasItsValueThen()
    {
        Program server = Make();
        Program client = Make();
        Connect(server, client);
        var fields = new[] { ("Value", FieldKind.Float32) };
        Entity entity = server.Spawn(Double3.Zero);
        Entity mana = server.World.DefineComponent("Mana", fields);
        float value = 7;
        unsafe
        {
            server.World.SetPointer(entity, mana, sizeof(float), &value);
        }

        uint id = server.NetIdOf(entity);
        Program[] all = With(server, client);
        Pump(() => client.World.TryGet(client.Find(id), out Health h) && h.Current == 10, all);
        Run(30, all);

        Entity here = client.World.DefineComponent("Mana", fields);
        Pump(() => client.World.Has(client.Find(id), here), all, seconds: 4);
        unsafe
        {
            Assert.Equal(7, *(float*)client.World.GetPointer(client.Find(id), here));
        }
    }

    [Fact]
    public void TwoClientsSeeTheSameWorld()
    {
        Program server = Make();
        Program one = Make();
        Program two = Make();
        Connect(server, one, two);
        Entity entity = server.Spawn(new Double3(1, 2, 3), health: 7);
        uint id = server.NetIdOf(entity);
        Pump(() => one.World.TryGet(one.Find(id), out Health h1) && h1.Current == 7 && two.World.TryGet(two.Find(id), out Health h2) && h2.Current == 7, With(server, one, two));

        server.World.Set(entity, new Health { Current = 8 });
        Pump(() => one.World.Get<Health>(one.Find(id)).Current == 8 && two.World.Get<Health>(two.Find(id)).Current == 8, With(server, one, two));
        Assert.Equal([1, 2], server.Replication.Connections.Select(p => p.Number).Order());
        Assert.Equal([1, 2], new[] { one.Replication.LocalNumber, two.Replication.LocalNumber }.Order()); // each its own, whoever said hello first
    }

    [Fact]
    public void AClientThatChangesAReplicatedEntityIsOverwritten()
    {
        Program server = Make();
        Program client = Make();
        Connect(server, client);
        Entity entity = server.Spawn(Double3.Zero, health: 5);
        uint id = server.NetIdOf(entity);
        Pump(() => client.World.TryGet(client.Find(id), out Health h) && h.Current == 5, With(server, client));

        client.World.Set(client.Find(id), new Health { Current = 999 });
        server.World.Set(entity, new Health { Current = 6 });
        Pump(() => client.World.Get<Health>(client.Find(id)).Current == 6, With(server, client));
    }

    [Fact]
    public void LeavingEndsTheSessionAndAClientsCopiesGoWithIt()
    {
        Program server = Make();
        Program client = Make();
        Connect(server, client);
        Entity entity = server.Spawn(Double3.Zero);
        uint id = server.NetIdOf(entity);
        Pump(() => client.World.TryGet(client.Find(id), out Health _), With(server, client));
        Entity copy = client.Find(id);

        client.Replication.Leave();
        Assert.False(client.Replication.IsClient);
        Assert.False(client.World.IsAlive(copy));
        Assert.Empty(client.Replication.Connections);

        ReplicationPeer? peer = null;
        string? reason = null;
        server.Replication.Left.Connect((p, r) => { peer = p; reason = r; });
        Pump(() => peer is not null, With(server));
        Assert.Empty(server.Replication.Connections);
        Assert.False(string.IsNullOrEmpty(reason));

        // The server can end it too, and the world is still there.
        server.Replication.Leave();
        Assert.False(server.Replication.IsServer);
        Assert.True(server.World.IsAlive(entity));
    }

    [Fact]
    public void AClientIsToldWhenTheServerGoesAway()
    {
        Program server = Make();
        Program client = Make();
        Connect(server, client);
        string? reason = null;
        client.Replication.Left.Connect((_, r) => reason = r);
        server.Replication.Leave();
        Pump(() => reason is not null, With(server, client));
        Assert.False(client.Replication.IsClient);
        Assert.Contains("closed", reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ThePortOfASessionIsNotClosedByTheGamesOwnUseOfTheNetwork()
    {
        Program server = Make();
        Program client = Make();
        Connect(server, client);
        int port = server.Net.ListeningPort;

        server.Net.StopListening();
        Assert.Equal(0, server.Net.Listen());

        Assert.Equal(port, server.Net.ListeningPort);
        Entity entity = server.Spawn(Double3.Zero);
        Pump(() => !client.Find(server.NetIdOf(entity)).IsNull, With(server, client));
    }

    [Fact]
    public void ASessionDoesNotTakeOrCloseThePortTheGameListensOn()
    {
        Program server = Make();
        Assert.NotEqual(0, server.Replication.Host());
        server.Replication.Leave();

        // The session's port stays open for three seconds, for its goodbyes: the game may have one of its own meanwhile, and that one is not closed when they are over.
        int port = server.Net.Listen();
        Assert.NotEqual(0, port);
        Assert.Equal(0, server.Replication.Host());
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (clock.Elapsed.TotalSeconds < 3.5)
        {
            server.Step(1f / 60);
            System.Threading.Thread.Sleep(20);
        }

        Assert.Equal(port, server.Net.ListeningPort);
    }

    [Fact]
    public void AClientOfAnotherGameVersionIsRefusedWithTheVersions()
    {
        Program server = Make(gameVersion: "1.2.0");
        Program client = Make(gameVersion: "1.3.0");
        int port = server.Replication.Host(0);
        string? reason = null;
        bool joined = false;
        client.Replication.Left.Connect((_, r) => reason = r);
        client.Replication.Joined.Connect(_ => joined = true);
        server.Replication.Joined.Connect(_ => joined = true);
        Assert.True(client.Replication.Join($"127.0.0.1:{port}"));

        Pump(() => reason is not null, With(server, client));

        Assert.False(joined);
        Assert.Contains("1.2.0", reason, StringComparison.Ordinal);
        Assert.Contains("1.3.0", reason, StringComparison.Ordinal);
        Assert.Contains("Refused", reason, StringComparison.Ordinal);
        Assert.False(client.Replication.IsClient);
        Assert.Empty(server.Replication.Connections);
    }

    [Fact]
    public void AnotherProtocolVersionIsRefusedToo()
    {
        Program server = Make();
        int port = server.Replication.Host(0);
        using var raw = new NetSystem();
        string? reason = null;
        raw.Disconnected.Connect((_, text, _) => reason = text);
        bool up = false;
        raw.Connected.Connect(_ => up = true);
        NetConnection connection = raw.Connect($"127.0.0.1:{port}")!;
        Assert.True(connection.ConfigureLanes(3));
        Pump(() => up, With(server), extra: raw.Update);

        var hello = new WireWriter();
        hello.WriteByte(1);
        hello.WriteUInt32(0x50455257);
        hello.WriteUInt16(999);
        hello.WriteString("Weft 9.9");
        hello.WriteString("");
        Assert.True(connection.SendBytes(hello.Span, true, 0));
        Pump(() => reason is not null, With(server), extra: raw.Update);

        Assert.Contains("protocol", reason, StringComparison.Ordinal);
        Assert.Contains("999", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void GarbageAndCutPacketsAreDroppedWithoutHarm()
    {
        Program server = Make();
        Program client = Make();
        Connect(server, client);
        Entity entity = server.Spawn(Double3.Zero, health: 3);
        uint id = server.NetIdOf(entity);
        Pump(() => client.World.TryGet(client.Find(id), out Health h) && h.Current == 3, With(server, client));

        // Anything at all sent to the server on its lanes.
        using var raw = new NetSystem();
        bool up = false;
        raw.Connected.Connect(_ => up = true);
        int port = server.Net.ListeningPort;
        NetConnection connection = raw.Connect($"127.0.0.1:{port}")!;
        Assert.True(connection.ConfigureLanes(3));
        Pump(() => up, With(server, client), extra: raw.Update);
        var random = new Random(5);
        for (int i = 0; i < 200; i++)
        {
            byte[] noise = new byte[random.Next(0, 80)];
            random.NextBytes(noise);
            if (noise.Length > 0 && i % 3 == 0)
            {
                noise[0] = (byte)(i % 3 == 0 ? 1 + (i % 2) * 31 : noise[0]); // looks like a hello or an acknowledgement
            }

            _ = connection.SendBytes(noise, reliable: i % 2 == 0, lane: i % 3);
        }

        Run(60, With(server, client), 1f / 60f);
        raw.Update();

        // Still working.
        server.World.Set(entity, new Health { Current = 4 });
        Pump(() => client.World.Get<Health>(client.Find(id)).Current == 4, With(server, client), extra: raw.Update);
        Assert.True(server.Replication.DamagedPackets > 0);
    }

    [Fact]
    public void AClientThatSendsWhatCannotBeReadIsDisconnected()
    {
        Program server = Make();
        Program client = Make();
        Connect(server, client);
        using var raw = new RawClient(server, client);
        raw.Hello(server);
        var left = new List<string>();
        server.Replication.Left.Connect((_, reason) => left.Add(reason));

        Assert.True(raw.Send(Protocol.LaneOwner, reliable: false, writer =>
        {
            writer.WriteByte(Protocol.MessageOwnerState);
            writer.WriteUInt32(1);
            writer.WriteVarUInt(200); // entities, and none follows
        }));
        Pump(() => raw.Ended is not null, With(server, client), extra: raw.Net.Update);

        Assert.Contains("cannot read", raw.Ended, StringComparison.Ordinal);
        Assert.Single(left);
        Assert.Single(server.Replication.Connections); // the other one stays
    }

    [Fact]
    public void AFullServerSaysSo()
    {
        var server = new Program(maxClients: 1);
        _programs.Add(server);
        Program first = Make();
        Program second = Make();
        Connect(server, first);
        string? reason = null;
        second.Replication.Left.Connect((_, why) => reason = why);
        Assert.True(second.Replication.Join($"127.0.0.1:{server.Net.ListeningPort}"));
        Pump(() => reason is not null, With(server, first, second));

        Assert.Contains("full", reason, StringComparison.Ordinal);
        Assert.Single(server.Replication.Connections);
    }

    // ---- Handlers that change what is replicated, in the middle of a tick

    private Program Hosting()
    {
        Program server = Make();
        Assert.NotEqual(0, server.Replication.Host(0));
        return server;
    }

    private static void Ticks(Program server, int count)
    {
        for (int i = 0; i < count; i++)
        {
            server.Step(1f / 30);
        }
    }

    [Fact]
    public void ASpawnedHandlerMaySpawnAnotherEntityWhichIsToldNext()
    {
        Program server = Hosting();
        var told = new List<string?>();
        server.Replication.Spawned.Connect(entity =>
        {
            told.Add(server.World.GetName(entity));
            if (told.Count == 1)
            {
                server.Spawn(Double3.Zero, "Weapon");
            }
        });

        server.Spawn(Double3.Zero, "Player");
        Ticks(server, 5);

        Assert.Equal(["Player", "Weapon"], told);
    }

    [Fact]
    public void ADespawnedHandlerMaySpawnAnotherEntityWhichIsToldToo()
    {
        Program server = Hosting();
        var told = new List<string?>();
        server.Replication.Spawned.Connect(entity => told.Add(server.World.GetName(entity)));
        server.Replication.Despawned.Connect(_ =>
        {
            told.Add("gone");
            server.Spawn(Double3.Zero, "Wreck");
        });
        Entity car = server.Spawn(Double3.Zero, "Car");
        Ticks(server, 2);

        server.World.Destroy(car);
        Ticks(server, 5);

        Assert.Equal(["Car", "gone", "Wreck"], told);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AHandlerOnTheServerMayLeaveTheSessionAndHostAnother(bool again)
    {
        Program server = Hosting();
        int spawned = 0;
        server.Replication.Spawned.Connect(_ =>
        {
            if (++spawned == 1)
            {
                Restart();
            }
        });
        int gone = 0;
        server.Replication.Despawned.Connect(_ =>
        {
            if (++gone == 1)
            {
                Restart();
            }
        });

        Entity a = server.Spawn(Double3.Zero, "A");
        server.Spawn(Double3.Zero, "B");
        Ticks(server, 3);
        Assert.Equal(again, server.Replication.IsServer);
        Assert.Equal(again ? 3 : 1, spawned); // the first, and in the new session both

        if (!again)
        {
            Assert.NotEqual(0, server.Replication.Host(0));
        }

        Ticks(server, 3);
        server.World.Destroy(a);
        server.World.Destroy(server.World.FindChild(null, "B")!.Value);
        Ticks(server, 3);
        Assert.Equal(1, gone);
        Assert.Equal(again, server.Replication.IsServer);

        void Restart()
        {
            server.Replication.Leave();
            if (again)
            {
                Assert.NotEqual(0, server.Replication.Host(0));
            }
        }
    }
}
